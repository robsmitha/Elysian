using System.Globalization;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.Scanners.Engine
{
    // Context (robsmitha.com docs/market-scanners-plan.md, Part 4): what was on record about a stock the night a
    // signal fired. It is shown beside the signal and is never part of how the signal was found or how strong it is.
    // Every row here is decided by a rule: nothing reads the text of a headline or a filing.

    public static class ContextKinds
    {
        public const string EarningsResult = "earnings_result";
        public const string EarningsDate = "earnings_date";
        public const string Filing = "filing";
        public const string Insiders = "insiders";
        public const string Analysts = "analysts";
        public const string News = "news";
        public const string Congress = "congress";
        public const string Economy = "economy";
        public const string Sector = "sector";
        public const string Dividend = "dividend";
        public const string ShortInterest = "short_interest";
        public const string Quality = "quality";
    }

    public static class Stances
    {
        public const string Supports = "supports";
        public const string Contradicts = "contradicts";
        public const string Neutral = "neutral";
    }

    /// <summary>A trade by a member of Congress, as far as context uses it: dates and its kind, never the member or an amount</summary>
    public sealed record CongressTradeFact(DateOnly Disclosed, bool Purchase, bool Sale);

    /// <summary>A day something about the economy is due out: "the consumer prices (CPI) report"</summary>
    public sealed record EconomyDay(string What, DateOnly Day, string Source);

    /// <summary>The stock's sector fund on the firing day</summary>
    public sealed record SectorFact(string Fund, double Close, double Sma50);

    /// <summary>What is saved about one stock. A list that is null couldn't be read (or isn't kept for it), and nothing is said about it.</summary>
    /// <param name="Earnings">Results dates, past ones with what was reported</param>
    /// <param name="Filings">Its 8-Ks</param>
    /// <param name="InsiderForms">Its Form 4s as filed with the SEC</param>
    /// <param name="Ratings">Analysts' counts by month</param>
    /// <param name="CongressTrades">Members' trades in it; null where the site has no licence for them</param>
    /// <param name="Dividends">Dividends going ex from the firing day on</param>
    /// <param name="Headlines">When each headline about it in the last few days came out</param>
    /// <param name="Economy">Reports due out, the same for every stock</param>
    /// <param name="ShortInterest">Its short interest reports</param>
    /// <param name="Concepts">What its 10-Ks and 10-Qs reported, by SEC tag</param>
    /// <param name="Splits">Its splits, to compare share counts across them</param>
    public sealed record ContextFacts(IReadOnlyList<EarningsDate>? Earnings = null, IReadOnlyList<CompanyFiling>? Filings = null,
        IReadOnlyList<InsiderForm>? InsiderForms = null, IReadOnlyList<AnalystRatings>? Ratings = null,
        IReadOnlyList<CongressTradeFact>? CongressTrades = null, IReadOnlyList<CorporateDividend>? Dividends = null,
        IReadOnlyList<DateOnly>? Headlines = null, IReadOnlyList<EconomyDay>? Economy = null, IReadOnlyList<MarketShortInterest>? ShortInterest = null,
        IReadOnlyDictionary<string, IReadOnlyList<ConceptFact>>? Concepts = null, IReadOnlyList<SplitFound>? Splits = null);

    /// <param name="Stance">Whether the fact argues for the signal's direction, against it, or neither</param>
    /// <param name="Line">One sentence, built by code from the fact</param>
    /// <param name="Date">The fact's own date: when it was filed, reported, disclosed or is due</param>
    /// <param name="InWindow">Something still to come between the firing day and the end of the signal's time</param>
    /// <param name="Url">The filing on sec.gov, for an 8-K</param>
    public sealed record ContextRow(string Kind, string Stance, string Line, string Source, DateOnly? Date, bool InWindow, string? Url = null);

    public static class SignalContextRules
    {
        /// <summary>Results and 8-Ks count for this many market days, the firing day included</summary>
        public const int RecentMarketDays = 5;

        public const int InsiderDays = 30;

        /// <summary>This many insiders selling outside a plan argue against an "up" signal; fewer say little</summary>
        public const int SellersNeeded = 3;

        /// <summary>The newest month of analysts' counts must be no older than this</summary>
        public const int RatingsFreshDays = 45;

        /// <summary>Buy ratings less sell ratings must change by this much, month on month, to be said at all</summary>
        public const int RatingsChange = 2;

        public const int CongressDays = 45;

        /// <summary>Headlines are counted over this many days, the firing day included</summary>
        public const int NewsDays = 3;

        /// <summary>8-K items that argue against an "up" signal by their code alone</summary>
        public static readonly IReadOnlySet<string> WarningItems = new HashSet<string>(StringComparer.Ordinal) { "1.03", "4.02", "3.01", "1.05" };

        public const string ChangeOfControl = "5.01";

        public const string Finnhub = "Finnhub";
        public const string Edgar = "SEC EDGAR";
        public const string Form4 = "SEC Form 4";
        public const string CongressSource = "Congress disclosures";
        public const string FedCalendar = "Federal Reserve calendar";
        public const string Fred = "FRED release calendar";
        public const string Massive = "Massive";
        public const string OurBars = "Saved daily bars";

        /// <summary>The last market day a signal fired on <paramref name="firedOn"/> can still be open</summary>
        public static DateOnly WindowEnd(DateOnly firedOn, int validBars, int horizonBars)
        {
            var day = firedOn;
            for (var i = 0; i < Math.Max(1, validBars) + Math.Max(1, horizonBars); i++) day = MarketCalendar.NextMarketDay(day);
            return day;
        }

        /// <summary>The first of the <paramref name="count"/> market days that end on <paramref name="day"/></summary>
        private static DateOnly MarketDaysBack(DateOnly day, int count)
        {
            var from = MarketCalendar.IsMarketDay(day) ? day : MarketCalendar.PreviousMarketDay(day);
            for (var i = 1; i < count; i++) from = MarketCalendar.PreviousMarketDay(from);
            return from;
        }

        /// <summary>
        /// Every context row for a signal, from what was on record on <paramref name="firedOn"/>. Nothing dated after
        /// that day is used except what is announced for a day still to come.
        /// </summary>
        /// <param name="bars">The stock's bars ending on the firing day</param>
        /// <param name="sector">Its sector fund that day, when it has one with 50 days of bars</param>
        public static List<ContextRow> Build(string direction, DateOnly firedOn, DateOnly windowEnd, BarSeries bars, ContextFacts facts, SectorFact? sector = null)
        {
            var up = direction == "up";
            var rows = new List<ContextRow>();
            var recent = MarketDaysBack(firedOn, RecentMarketDays);

            if (facts.Earnings is { } earnings)
            {
                if (Result(earnings, recent, firedOn, bars, up) is ContextRow result) rows.Add(result);
                var due = earnings.Where(e => (e.Date > firedOn && e.Date <= windowEnd)
                        || (e.Date == firedOn && e.Hour == EarningsHours.AfterClose && e.EpsActual == null)).OrderBy(e => e.Date).FirstOrDefault();
                if (due != null)
                {
                    var when = due.Hour == EarningsHours.AfterClose ? " after the close" : due.Hour == EarningsHours.BeforeOpen ? " before the open" : "";
                    rows.Add(new ContextRow(ContextKinds.EarningsDate, Stances.Neutral,
                        $"Results are due on {ScannerWords.Date(due.Date)}{when}, inside this signal's window.", Finnhub, due.Date, true));
                }
            }

            foreach (var filing in (facts.Filings ?? []).Where(f => f.FiledOn >= recent && f.FiledOn <= firedOn).OrderByDescending(f => f.FiledOn).Take(3))
            {
                var said = CompanyFilings.Items.Where(i => filing.Items.Contains(i.Code)).Select(i => i.Text).ToList();
                if (said.Count == 0) continue;
                var warns = filing.Items.Any(WarningItems.Contains);
                var line = $"8-K filed on {ScannerWords.Date(filing.FiledOn)}: the company {string.Join("; ", said)}.";
                if (filing.Items.Contains(ChangeOfControl)) line += " The price may now follow the deal.";
                rows.Add(new ContextRow(ContextKinds.Filing, up && warns ? Stances.Contradicts : Stances.Neutral, line, Edgar, filing.FiledOn, false, filing.Url));
            }

            if (facts.InsiderForms is { } forms) rows.AddRange(Insiders(forms, firedOn, up));
            if (facts.Ratings is { } ratings && Analysts(ratings, firedOn, up) is ContextRow analysts) rows.Add(analysts);

            if (facts.ShortInterest is { } reports && CompanyFactRules.ShortInterest(up, firedOn, reports) is ContextRow shorted) rows.Add(shorted);
            if (facts.Concepts is { } concepts && CompanyFactRules.QualityRow(up, firedOn, concepts, facts.Splits ?? []) is ContextRow quality) rows.Add(quality);

            var disclosed = (facts.CongressTrades ?? []).Where(t => t.Disclosed >= firedOn.AddDays(-CongressDays) && t.Disclosed <= firedOn).ToList();
            if (disclosed.Count > 0)
            {
                var newest = disclosed.Max(t => t.Disclosed);
                rows.Add(new ContextRow(ContextKinds.Congress, Stances.Neutral,
                    $"{Count(disclosed.Count, "trade", "trades")} in this stock by members of Congress {(disclosed.Count == 1 ? "was" : "were")} disclosed in the last {CongressDays} days "
                    + $"({Count(disclosed.Count(t => t.Purchase), "purchase", "purchases")}, {Count(disclosed.Count(t => t.Sale), "sale", "sales")}), the newest on "
                    + $"{ScannerWords.Date(newest)}. A trade can be reported up to 45 days after it was made, so it may be older than this setup.",
                    CongressSource, newest, false));
            }

            var headlines = (facts.Headlines ?? []).Count(d => d > firedOn.AddDays(-NewsDays) && d <= firedOn);
            if (headlines > 0)
            {
                rows.Add(new ContextRow(ContextKinds.News, Stances.Neutral,
                    $"{Count(headlines, "headline", "headlines")} about it in the {NewsDays} days to {ScannerWords.Date(firedOn)}. Only the count: no headline was read, "
                    + "and no usual count is kept to compare it with.", Finnhub, firedOn, false));
            }

            if (FomcCalendar.DecisionDays.Where(d => d > firedOn && d <= windowEnd).Order().Cast<DateOnly?>().FirstOrDefault() is DateOnly fed)
            {
                rows.Add(new ContextRow(ContextKinds.Economy, Stances.Neutral,
                    $"The Fed announces a rate decision on {ScannerWords.Date(fed)}, inside this signal's window.", FedCalendar, fed, true));
            }
            // The first of each kind of report due before the signal's time runs out
            foreach (var due in (facts.Economy ?? []).Where(e => e.Day > firedOn && e.Day <= windowEnd).GroupBy(e => e.What).Select(g => g.MinBy(e => e.Day)!)
                .OrderBy(e => e.Day))
            {
                rows.Add(new ContextRow(ContextKinds.Economy, Stances.Neutral,
                    $"{Capital(due.What)} is due on {ScannerWords.Date(due.Day)}, inside this signal's window.", due.Source, due.Day, true));
            }

            if (sector is { Sma50: > 0 } fund && fund.Close != fund.Sma50)
            {
                var above = fund.Close > fund.Sma50;
                rows.Add(new ContextRow(ContextKinds.Sector, above == up ? Stances.Supports : Stances.Contradicts,
                    $"Its sector fund {fund.Fund} closed {(above ? "above" : "below")} its 50-day average on {ScannerWords.Date(firedOn)} "
                    + $"({RuleWords.Dollars(fund.Close)} against {RuleWords.Dollars(fund.Sma50)}).", OurBars, firedOn, false));
            }

            var ex = (facts.Dividends ?? []).Where(d => d.ExDividendDate > firedOn && d.ExDividendDate <= windowEnd && d.Currency == "USD" && d.CashAmount > 0)
                .OrderBy(d => d.ExDividendDate).FirstOrDefault();
            if (ex != null)
            {
                rows.Add(new ContextRow(ContextKinds.Dividend, Stances.Neutral,
                    $"It goes ex-dividend on {ScannerWords.Date(ex.ExDividendDate)}, inside this signal's window: the price drops by about the dividend "
                    + $"({ScannerWords.Dollars(ex.CashAmount)} a share) that morning.", Massive, ex.ExDividendDate, true));
            }
            return rows;
        }

        /// <summary>
        /// The newest results reported in the last few market days: for the signal when the surprise and the first
        /// day's move are both on its side, against it when both are on the other, and neutral otherwise
        /// </summary>
        private static ContextRow? Result(IReadOnlyList<EarningsDate> earnings, DateOnly recent, DateOnly firedOn, BarSeries bars, bool up)
        {
            var report = earnings.Where(e => e.Date >= recent && e.Date <= firedOn && e is { EpsActual: not null, EpsEstimate: not null })
                .OrderByDescending(e => e.Date).FirstOrDefault();
            if (report == null) return null;
            var (actual, expected) = (report.EpsActual!.Value, report.EpsEstimate!.Value);
            var said = $"Results on {ScannerWords.Date(report.Date)}: earnings of {Eps(actual)} a share against {Eps(expected)} expected";

            if (report.Hour is not (EarningsHours.AfterClose or EarningsHours.BeforeOpen))
            {
                return new ContextRow(ContextKinds.EarningsResult, Stances.Neutral,
                    said + ". The time of day isn't given, so which day's move answers them can't be told.", Finnhub, report.Date, false);
            }
            // Reported after the close, the first day anyone could trade on it is the next market day
            var reaction = report.Hour == EarningsHours.AfterClose || !MarketCalendar.IsMarketDay(report.Date) ? MarketCalendar.NextMarketDay(report.Date) : report.Date;
            if (reaction > firedOn)
            {
                return new ContextRow(ContextKinds.EarningsResult, Stances.Neutral,
                    said + ". They came out after the close, so the first day of trading on them is still to come.", Finnhub, report.Date, false);
            }
            var at = bars.IndexOf(reaction);
            if (at < 1 || !(bars.Close[at - 1] > 0))
            {
                return new ContextRow(ContextKinds.EarningsResult, Stances.Neutral, said + ". The first day's move isn't in the saved bars.", Finnhub, report.Date, false);
            }
            var move = (bars.Close[at] / bars.Close[at - 1] - 1) * 100;
            var rose = move > 0;
            var line = $"{said}, and the stock closed {(rose ? "up" : "down")} {Math.Abs(move).ToString("0.0", CultureInfo.InvariantCulture)}% on {ScannerWords.Date(reaction)}.";
            var better = actual > expected;
            var worse = actual < expected;
            var stance = (better && rose) ? (up ? Stances.Supports : Stances.Contradicts)
                : (worse && move < 0) ? (up ? Stances.Contradicts : Stances.Supports)
                : Stances.Neutral;
            return new ContextRow(ContextKinds.EarningsResult, stance, line, Finnhub, report.Date, false);
        }

        /// <summary>
        /// Officers and directors buying on the open market with no pre-arranged plan argue for "up" and against "down".
        /// Three or more selling outside a plan argue against "up"; sales say nothing for "down", because people sell
        /// for many reasons. Awards, exercises, gifts and planned trades aren't counted.
        /// </summary>
        private static IEnumerable<ContextRow> Insiders(IReadOnlyList<InsiderForm> forms, DateOnly firedOn, bool up)
        {
            var buyers = new Dictionary<string, DateOnly>(StringComparer.OrdinalIgnoreCase);
            var sellers = new Dictionary<string, DateOnly>(StringComparer.OrdinalIgnoreCase);
            var recent = forms.Where(f => f.FiledOn > firedOn.AddDays(-InsiderDays) && f.FiledOn <= firedOn).ToList();
            foreach (var buy in Buys(recent))
            {
                if (!buyers.TryGetValue(buy.Person, out var b) || buy.Filed > b) buyers[buy.Person] = buy.Filed;
            }
            foreach (var form in recent.Where(f => !f.PrePlanned && f.Trades.Any(t => t is { Code: "S", Derivative: false })))
            {
                foreach (var person in form.Owners.Where(o => o.Roles.Director || o.Roles.Officer).Select(o => o.Name))
                {
                    if (!sellers.TryGetValue(person, out var s) || form.FiledOn > s) sellers[person] = form.FiledOn;
                }
            }
            if (buyers.Count > 0)
            {
                yield return new ContextRow(ContextKinds.Insiders, up ? Stances.Supports : Stances.Contradicts,
                    $"{Count(buyers.Count, "officer or director", "officers and directors")} bought shares on the open market in the last {InsiderDays} days, "
                    + $"outside any pre-arranged plan. The newest form was filed on {ScannerWords.Date(buyers.Values.Max())}.", Form4, buyers.Values.Max(), false);
            }
            if (sellers.Count >= SellersNeeded)
            {
                yield return new ContextRow(ContextKinds.Insiders, up ? Stances.Contradicts : Stances.Neutral,
                    $"{sellers.Count} officers and directors sold shares in the last {InsiderDays} days, outside any pre-arranged plan. "
                    + $"The newest form was filed on {ScannerWords.Date(sellers.Values.Max())}.", Form4, sellers.Values.Max(), false);
            }
        }

        /// <summary>
        /// Each officer's or director's open-market purchase (code P, not a derivative) on a form with no pre-arranged
        /// plan, by the person and the day the form was filed: what the context row and scanner 7 both count
        /// </summary>
        public static List<InsiderBuy> Buys(IEnumerable<InsiderForm> forms) =>
            [.. forms.Where(f => !f.PrePlanned && f.Trades.Any(t => t is { Code: "P", Derivative: false, Disposed: false }))
                .SelectMany(f => f.Owners.Where(o => o.Roles.Director || o.Roles.Officer).Select(o => new InsiderBuy(o.Name, f.FiledOn)))];

        /// <summary>Analysts' positive ratings (strong buy, buy) less their negative ones (sell, strong sell), this month against the last. Monthly totals with no names, so it is weak.</summary>
        private static ContextRow? Analysts(IReadOnlyList<AnalystRatings> ratings, DateOnly firedOn, bool up)
        {
            var months = ratings.Where(r => r.Period <= firedOn).OrderByDescending(r => r.Period).Take(2).ToList();
            if (months.Count < 2 || months[0].Period < firedOn.AddDays(-RatingsFreshDays)) return null;
            static int Net(AnalystRatings r) => r.StrongBuy + r.Buy - r.Sell - r.StrongSell;
            var (now, before) = (Net(months[0]), Net(months[1]));
            var change = now - before;
            if (Math.Abs(change) < RatingsChange) return null;
            var stance = (change > 0) == up ? Stances.Supports : Stances.Contradicts;
            return new ContextRow(ContextKinds.Analysts, stance,
                $"Analysts' positive ratings less their negative ones went from {before} to {now} between {Month(months[1].Period)} and {Month(months[0].Period)}. "
                + "These are monthly totals, with no names and no dates.", Finnhub, months[0].Period, false);
        }

        private static string Count(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";

        private static string Capital(string words) => words.Length == 0 ? words : char.ToUpperInvariant(words[0]) + words[1..];

        private static string Month(DateOnly day) => day.ToString("MMMM", CultureInfo.InvariantCulture);

        private static string Eps(decimal value) => (value < 0 ? "-" : "") + "$" + Math.Abs(value).ToString("0.00", CultureInfo.InvariantCulture);
    }
}
