using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using static Elysian.Application.Features.Briefings.BriefingText;

namespace Elysian.Application.Features.Briefings
{
    /// <summary>The person's choices that decide what a digest holds</summary>
    /// <param name="Muted">Sections left out for one stock, as "moves:ACME" (<see cref="BriefingMutes.Key"/>)</param>
    public record BriefingRules(IReadOnlyCollection<string> Sections, decimal HoldingMovePercent, decimal WatchMovePercent,
        decimal InsiderMinDollars, decimal InsiderMinPercent, decimal StockLimitPercent, IReadOnlySet<string>? Muted = null)
    {
        public bool Has(string section) => Sections.Contains(section);

        /// <summary>The person asked not to be told about this section for this stock</summary>
        public bool IsMuted(string section, string? symbol) => symbol != null && Muted?.Contains(BriefingMutes.Key(section, symbol)) == true;

        public static BriefingRules From(BriefingSettings settings, IEnumerable<string>? muted = null) =>
            new(BriefingSections.Parse(settings.Sections), settings.HoldingMovePercent, settings.WatchMovePercent,
                settings.InsiderMinDollars, settings.InsiderMinPercent, settings.StockLimitPercent,
                muted == null ? null : new HashSet<string>(muted, StringComparer.Ordinal));
    }

    /// <summary>An event already told: its facts then, the briefing and item it was in, and the New York day</summary>
    public record ToldEvent(string Key, string Hash, int BriefingId, int ItemNumber, DateOnly ToldOn);

    /// <summary>One line, with what it is about</summary>
    public record EventLine(string Topic, string? Symbol, BriefingLineModel Line);

    /// <summary>What a stock is to the person: held, watched, its weight and last price</summary>
    public record StockFacts(string Symbol, string Name, bool Owned, bool Watched, bool IsStock, decimal Weight, decimal? Price,
        decimal? DayChangePercent, decimal? Shares, decimal? Worth, RangeModel? Range52);

    /// <summary>
    /// Finds a digest's events in the facts, by the pages' own rules and the person's thresholds, and writes each as a
    /// line. Pure: no clock, no database. An event already told with the same facts is left out; one whose facts
    /// changed comes back marked "Update:" or "Corrected:".
    /// </summary>
    public static partial class BriefingEvents
    {
        /// <summary>The page's "ten market days" for a new high or low</summary>
        public const int HighLowQuietMarketDays = 10;

        /// <summary>Several insiders buying: two or more people within this many days</summary>
        public const int SeveralInsidersDays = 14;

        /// <summary>The look-back the page's insider list covers</summary>
        public const int InsiderDays = 90;

        /// <summary>A Congress line names at most this many stocks; the rest are "and N more"</summary>
        public const int CongressTickersNamed = 4;

        public static Dictionary<string, StockFacts> Stocks(InvestmentsModel investments)
        {
            var stocks = new Dictionary<string, StockFacts>(StringComparer.Ordinal);
            foreach (var row in investments.Holdings.Concat(investments.Other))
            {
                if (row.Symbol == null || row.Kind == HoldingKinds.Cash || stocks.ContainsKey(row.Symbol)) continue;
                stocks[row.Symbol] = new StockFacts(row.Symbol, string.IsNullOrWhiteSpace(row.Name) ? row.Symbol : row.Name, true, false,
                    row.Kind == HoldingKinds.Stock, row.WeightPercent, row.Price, row.DayChangePercent, row.Shares, row.Worth, row.Range52);
            }
            foreach (var row in investments.Watch)
            {
                if (stocks.TryGetValue(row.Symbol, out var held))
                {
                    stocks[row.Symbol] = held with { Watched = true };
                    continue;
                }
                stocks[row.Symbol] = new StockFacts(row.Symbol, string.IsNullOrWhiteSpace(row.Name) ? row.Symbol : row.Name, false, true,
                    row.Kind == HoldingKinds.Stock, 0, row.Price, row.DayChangePercent, null, null, row.Range52);
            }
            return stocks;
        }

        /// <param name="since">The first New York date the briefing covers</param>
        /// <param name="told">The person's ledger: the candidates' keys, and every new-high, new-low and limit entry</param>
        public static List<EventLine> Find(BriefingFacts facts, BriefingRules rules, DateOnly since, IReadOnlyDictionary<string, ToldEvent> told)
        {
            var today = facts.Today;
            var stocks = Stocks(facts.Investments);
            var lines = new List<EventLine>();
            void Add(string topic, string? symbol, BriefingLineModel line)
            {
                if (told.TryGetValue(line.Key, out var before))
                {
                    if (before.Hash == line.Hash) return;
                    line = line with { Mark = line.Mark ?? MarkFor(line.Kind) };
                    if (line.Mark == BriefingMarks.Corrected) line = line with { Corrects = new CorrectionRefModel(before.BriefingId, before.ItemNumber, "") };
                }
                // Left out for this stock at the person's word; a correction to something they were told still comes
                if (topic == BriefingTopics.Stock && rules.IsMuted(BriefingSections.Of(line.Kind), symbol) && line.Mark != BriefingMarks.Corrected) return;
                lines.Add(new EventLine(topic, symbol, line));
            }

            if (rules.Has(BriefingSections.Filings)) Filings(facts, stocks, since, today, Add);
            if (rules.Has(BriefingSections.Earnings))
            {
                EarningsResults(facts, stocks, since, today, Add);
                EarningsSoon(facts, stocks, today, Add);
            }
            if (rules.Has(BriefingSections.Moves) && !facts.Investments.Market.IsOpen)
            {
                Moves(facts, stocks, rules, since, today, told, Add);
            }
            if (rules.Has(BriefingSections.Insiders)) Insiders(facts, stocks, rules, since, today, Add);
            if (rules.Has(BriefingSections.Dividends)) Dividends(facts, stocks, since, today, Add);
            if (rules.Has(BriefingSections.Economy)) Economy(facts, since, today, Add);
            if (rules.Has(BriefingSections.Congress) && facts.CongressLicensed) Congress(facts, told, Add);
            if (rules.Has(BriefingSections.Limits)) Limits(stocks, rules, today, told, Add);
            return lines;
        }

        /// <summary>Insiders' and dividends' facts change only when the source corrects them; anything else is an update</summary>
        private static string MarkFor(string kind) => kind switch
        {
            BriefingEventKinds.InsiderBuy or BriefingEventKinds.DividendDeclared or BriefingEventKinds.DividendChanged
                or BriefingEventKinds.DividendSpecial or BriefingEventKinds.ExDividendSoon => BriefingMarks.Corrected,
            _ => BriefingMarks.Update,
        };

        // ---- 8-Ks

        private static void Filings(BriefingFacts facts, Dictionary<string, StockFacts> stocks, DateOnly since, DateOnly today,
            Action<string, string?, BriefingLineModel> add)
        {
            foreach (var item in facts.Filings?.Items ?? [])
            {
                var filing = item.Filing;
                // Original filings only, as on the page: an amendment repeats an old event
                if (filing.Amended || filing.FiledOn < since || filing.FiledOn > today || filing.Items.Count == 0) continue;
                var symbol = item.Symbols.Where(s => stocks.ContainsKey(s)).OrderByDescending(s => stocks[s].Owned).FirstOrDefault() ?? item.Symbols.FirstOrDefault();
                if (symbol == null) continue;
                add(BriefingTopics.Stock, symbol, FilingLine(filing, today, others: [.. item.Symbols.Where(s => s != symbol)]));
            }
        }

        /// <summary>An 8-K's event: the digest and an alert both use it, so a filing told in one isn't told again in the other</summary>
        public static string FilingKey(string url) => $"8k:{Accession(url)}";

        /// <summary>
        /// An 8-K's line, as the digest and an alert both tell it: the same key and the same hash of its facts. With the
        /// time EDGAR accepted it (an alert's), the sentence says when.
        /// </summary>
        /// <param name="others">The other share classes it covers</param>
        public static BriefingLineModel FilingLine(FilingModel filing, DateOnly today, DateTimeOffset? acceptedAt = null, IReadOnlyList<string>? others = null)
        {
            var serious = CompanyFilings.Weight(filing) == CompanyFilings.Serious;
            var said = And([.. filing.Items.Select(i => $"{i.Text} (item {i.Code})")]);
            var also = others is { Count: > 0 } ? $" It covers {And(others)} too." : "";
            var at = "";
            if (acceptedAt is DateTimeOffset accepted)
            {
                var newYork = MarketTime.ToNewYork(accepted);
                var day = DateOnly.FromDateTime(newYork);
                at = $" at {Time(TimeOnly.FromDateTime(newYork))} ET{(day == today ? "" : $" on {Day(day, today)}")}";
            }
            return new BriefingLineModel(
                FilingKey(filing.Url), Hash(filing.FiledOn, string.Join(",", filing.Items.Select(i => i.Code))), BriefingEventKinds.Filing,
                filing.FiledOn,
                $"Filed an 8-K{at} saying it {said}.{also}",
                $"it filed an 8-K{at} saying it {said}",
                $"8-K, filed {Short(filing.FiledOn, today)}. SEC EDGAR.")
            {
                Tier = serious ? 1 : 2,
            };
        }

        /// <summary>The filing's accession number from its address on sec.gov, or a hash of the address</summary>
        public static string Accession(string url)
        {
            var match = AccessionPattern().Match(url);
            return match.Success ? match.Groups[1].Value : Hash(url)[..20];
        }

        [GeneratedRegex(@"/Archives/edgar/data/\d+/(\d{18})/", RegexOptions.CultureInvariant)]
        private static partial Regex AccessionPattern();

        // ---- Earnings

        private static void EarningsResults(BriefingFacts facts, Dictionary<string, StockFacts> stocks, DateOnly since, DateOnly today,
            Action<string, string?, BriefingLineModel> add)
        {
            foreach (var alert in facts.Investments.Alerts.Where(a => a.Kind == AlertKinds.Reported))
            {
                if (alert.ReportedOn is not DateOnly on || on < since || on > today || alert.EpsActual is not decimal actual) continue;
                if (!stocks.ContainsKey(alert.Symbol)) continue;
                var result = Eps(actual);
                var against = alert.EpsExpected is decimal expected
                    ? $"{(actual > expected ? "above" : actual < expected ? "below" : "matching")} the {Eps(expected)} analysts estimated"
                    : "analysts' estimate isn't known";
                add(BriefingTopics.Stock, alert.Symbol, new BriefingLineModel(
                    $"earnings:{alert.Symbol}:{on:yyyy-MM-dd}", Hash(actual, alert.EpsExpected), BriefingEventKinds.EarningsResult, on,
                    $"Reported quarterly earnings on {Day(on, today)}: {result}, {against}.",
                    $"it reported quarterly earnings: {result}, {against}",
                    "Earnings and estimate: Finnhub."));
            }
        }

        /// <summary>"$1.12 a share", "a loss of $0.12 a share"</summary>
        private static string Eps(decimal eps) => eps < 0 ? $"a loss of {Price(-eps)} a share" : $"{Price(eps)} a share";

        private static void EarningsSoon(BriefingFacts facts, Dictionary<string, StockFacts> stocks, DateOnly today,
            Action<string, string?, BriefingLineModel> add)
        {
            var until = MarketCalendar.NextMarketDay(today);
            foreach (var report in facts.Earnings?.Upcoming ?? [])
            {
                if (report.Date <= today || report.Date > until || !stocks.ContainsKey(report.Symbol)) continue;
                var hour = Hour(report.Hour);
                add(BriefingTopics.Stock, report.Symbol, new BriefingLineModel(
                    $"earnings-soon:{report.Symbol}:{report.Date:yyyy-MM-dd}", Hash(report.Date, report.Hour), BriefingEventKinds.EarningsSoon, report.Date,
                    $"Reports earnings {When(report.Date, today)}{(hour == null ? "" : $", {hour}")}.",
                    $"it reports earnings {When(report.Date, today)}{(hour == null ? "" : $", {hour}")}",
                    "Date: Finnhub's earnings calendar.")
                {
                    Tier = 3,
                    Reminder = true,
                });
            }
        }

        // ---- Price: the page's own rules, filtered by the person's floors

        private static void Moves(BriefingFacts facts, Dictionary<string, StockFacts> stocks, BriefingRules rules, DateOnly since, DateOnly today,
            IReadOnlyDictionary<string, ToldEvent> told, Action<string, string?, BriefingLineModel> add)
        {
            var session = facts.Investments.Market.SessionDate;
            if (session < since || session > today) return;
            var spy = facts.Investments.Totals.SpyChangePercent;
            foreach (var alert in facts.Investments.Alerts)
            {
                if (!stocks.TryGetValue(alert.Symbol, out var stock)) continue;
                if (alert.Kind == AlertKinds.BigMove && alert.Percent is decimal moved)
                {
                    var floor = stock.Owned ? rules.HoldingMovePercent : rules.WatchMovePercent;
                    if (Math.Abs(moved) < floor) continue;
                    var market = spy is decimal s ? $", while SPY {RoseFell(s)}" : "";
                    add(BriefingTopics.Stock, alert.Symbol, new BriefingLineModel(
                        $"move:{alert.Symbol}:{session:yyyy-MM-dd}", Hash(Round1(moved)), BriefingEventKinds.BigMove, session,
                        $"Closed {UpDown(moved)} on {Day(session, today)}{market}.",
                        $"it closed {UpDown(moved)}{market}",
                        "Closes: Finnhub."));
                }
                else if (alert.Kind is AlertKinds.NewHigh or AlertKinds.NewLow)
                {
                    var high = alert.Kind == AlertKinds.NewHigh;
                    if (QuietHighLow(told, alert.Symbol, high, today)) continue;
                    var reached = high ? stock.Range52?.High : stock.Range52?.Low;
                    var at = reached is decimal r ? $" of {Price(r)}" : "";
                    var closed = alert.Price is decimal p ? $" and closed at {Price(p)}" : "";
                    add(BriefingTopics.Stock, alert.Symbol, new BriefingLineModel(
                        $"52w-{(high ? "high" : "low")}:{alert.Symbol}:{session:yyyy-MM-dd}", Hash(alert.Kind, reached), high ? BriefingEventKinds.NewHigh : BriefingEventKinds.NewLow,
                        session,
                        $"{(high ? "Reached a new 52-week high" : "Fell to a new 52-week low")}{at} on {Day(session, today)}{closed}.",
                        $"it {(high ? "reached a new 52-week high" : "fell to a new 52-week low")}{at}{closed}",
                        "Prices: Finnhub.")
                    {
                        // A watched stock's new high or low waits for a digest that's going anyway
                        Small = !stock.Owned,
                    });
                }
            }
        }

        /// <summary>
        /// Not again for the same stock within 10 market days, unless it flips from a high to a low: told the same way in
        /// that time, and not the other way since
        /// </summary>
        private static bool QuietHighLow(IReadOnlyDictionary<string, ToldEvent> told, string symbol, bool high, DateOnly today)
        {
            var same = $"52w-{(high ? "high" : "low")}:{symbol}:";
            var other = $"52w-{(high ? "low" : "high")}:{symbol}:";
            var quietFrom = BriefingSchedule.MarketDaysBefore(today, HighLowQuietMarketDays);
            var lastSame = told.Values.Where(t => t.Key.StartsWith(same, StringComparison.Ordinal)).Select(t => (DateOnly?)t.ToldOn).Max();
            if (lastSame is not DateOnly last || last < quietFrom) return false;
            var lastOther = told.Values.Where(t => t.Key.StartsWith(other, StringComparison.Ordinal)).Select(t => (DateOnly?)t.ToldOn).Max();
            return lastOther is not DateOnly flipped || flipped < last;
        }

        private static decimal Round1(decimal value) => decimal.Round(value, 1, MidpointRounding.AwayFromZero);

        // ---- Insiders: open-market purchases (code P) of shares, never awards, tax, options or gifts

        private record Purchase(string Name, DateOnly Date, decimal Shares, decimal Value, decimal? SharesAfter, DateOnly FiledOn, bool OnePrice);

        private static List<Purchase> Purchases(IReadOnlyList<InsiderTrade> trades) =>
            [.. trades.Where(t => t.Code == "P" && !t.IsDerivative && t.Change > 0 && t.Price is > 0)
                .GroupBy(t => (t.Name, t.Date))
                .Select(g => new Purchase(g.Key.Name, g.Key.Date, g.Sum(t => t.Change), g.Sum(t => t.Change * t.Price!.Value),
                    g.Max(t => t.SharesAfter), g.Max(t => t.FiledOn ?? t.Date), g.Select(t => t.Price).Distinct().Count() == 1))];

        private static void Insiders(BriefingFacts facts, Dictionary<string, StockFacts> stocks, BriefingRules rules, DateOnly since, DateOnly today,
            Action<string, string?, BriefingLineModel> add)
        {
            foreach (var (symbol, trades) in facts.Insiders)
            {
                if (!stocks.TryGetValue(symbol, out var stock) || !stock.IsStock) continue;
                var purchases = Purchases(trades).Where(p => p.Date >= today.AddDays(-InsiderDays)).OrderByDescending(p => p.Date).ToList();
                if (purchases.Count == 0) continue;

                foreach (var p in purchases.Where(p => p.FiledOn >= since && p.FiledOn <= today))
                {
                    decimal? before = p.SharesAfter is decimal after ? after - p.Shares : null;
                    var addsPercent = before is > 0 ? p.Shares / before.Value * 100m : (decimal?)null;
                    var big = p.Value >= rules.InsiderMinDollars || addsPercent >= rules.InsiderMinPercent || before == 0;
                    if (!big) continue;
                    var price = p.Value / p.Shares;
                    var held = before switch
                    {
                        0 => " They held none before.",
                        > 0 => $" That adds {Percent(addsPercent!.Value)} to what they held.",
                        _ => "",
                    };
                    var others = purchases.Count == 1
                        ? $" It's the only open-market purchase of {symbol} in the {InsiderDays} days we look at."
                        : $" It's one of {purchases.Count} open-market purchases of {symbol} in the {InsiderDays} days we look at.";
                    var bought = $"{p.Name} bought {Count(p.Shares)} shares at {(p.OnePrice ? "" : "an average of ")}{Price(price)} on {Day(p.Date, today)}, {About(p.Value)}.";
                    add(BriefingTopics.Stock, symbol, new BriefingLineModel(
                        $"insider:{symbol}:{p.Name}:{p.Date:yyyy-MM-dd}:P", Hash(p.Shares, decimal.Round(price, 4), p.SharesAfter), BriefingEventKinds.InsiderBuy, p.Date,
                        $"An insider bought shares on the open market. {bought}{held}{others}",
                        $"an insider bought shares on the open market. {bought}{held}",
                        $"Form 4, filed {Short(p.FiledOn, today)}. Finnhub."));
                }

                // Several insiders buying: two or more people within 14 days of the newest purchase
                var newest = purchases[0];
                var cluster = purchases.Where(p => p.Date >= newest.Date.AddDays(-SeveralInsidersDays)).ToList();
                var people = cluster.Select(p => p.Name).Distinct().Order(StringComparer.Ordinal).ToList();
                if (people.Count >= 2 && cluster.Max(p => p.FiledOn) >= since)
                {
                    var first = cluster.Min(p => p.Date);
                    var shares = cluster.Sum(p => p.Shares);
                    add(BriefingTopics.Stock, symbol, new BriefingLineModel(
                        $"insiders-several:{symbol}:{newest.Date:yyyy-MM-dd}", Hash(string.Join("|", people), shares), BriefingEventKinds.InsidersSeveral, newest.Date,
                        $"{people.Count} insiders bought on the open market within {SeveralInsidersDays} days: {And(people)}, {Count(shares)} shares in all, from {Short(first, today)} to {Short(newest.Date, today)}.",
                        null,
                        "Form 4s. Finnhub.")
                    {
                        Tier = 1,
                    });
                }
            }
        }

        // ---- Dividends, from Massive's saved list

        private static void Dividends(BriefingFacts facts, Dictionary<string, StockFacts> stocks, DateOnly since, DateOnly today,
            Action<string, string?, BriefingLineModel> add)
        {
            var exSoonUntil = MarketCalendar.NextMarketDay(today);
            foreach (var group in facts.Dividends.Where(d => IsDollars(d.Currency)).GroupBy(d => d.Symbol))
            {
                if (!stocks.TryGetValue(group.Key, out var stock)) continue;
                var ordered = group.OrderBy(d => d.ExDividendDate).ToList();
                for (var i = 0; i < ordered.Count; i++)
                {
                    var d = ordered[i];
                    var special = d.DistributionType == MarketDividend.Special;
                    var dates = $"going ex-dividend {Short(d.ExDividendDate, today)}{(d.PayDate is DateOnly pay ? $" and paid {Short(pay, today)}" : "")}";
                    var hash = Hash(d.CashAmount, d.ExDividendDate, d.PayDate, d.DistributionType);
                    if (d.DeclarationDate is DateOnly declared && declared >= since && declared <= today)
                    {
                        var source = $"Massive, declared {Short(declared, today)}.";
                        if (special)
                        {
                            add(BriefingTopics.Stock, d.Symbol, new BriefingLineModel($"div:{d.Id}", hash, BriefingEventKinds.DividendSpecial, declared,
                                $"Declared a special dividend of {PerShare(d.CashAmount)} a share, {dates}.",
                                $"it declared a special dividend of {PerShare(d.CashAmount)} a share, {dates}", source)
                            { Tier = 1 });
                        }
                        else if (ordered.Take(i).LastOrDefault(p => p.DistributionType != MarketDividend.Special) is { } last && last.CashAmount != d.CashAmount)
                        {
                            var raised = d.CashAmount > last.CashAmount;
                            var sameSchedule = last.Frequency == d.Frequency;
                            var text = sameSchedule && last.CashAmount > 0
                                ? $"{(raised ? "Raised" : "Cut")} its regular dividend to {PerShare(d.CashAmount)} a share from {PerShare(last.CashAmount)} ({UpDown((d.CashAmount - last.CashAmount) / last.CashAmount * 100m)}), {dates}."
                                : $"Declared a dividend of {PerShare(d.CashAmount)} a share, {dates}. The one before was {PerShare(last.CashAmount)}.";
                            add(BriefingTopics.Stock, d.Symbol, new BriefingLineModel($"div:{d.Id}", hash, BriefingEventKinds.DividendChanged, declared,
                                text, null, source)
                            { Tier = 1 });
                        }
                        else if (stock.Owned)
                        {
                            add(BriefingTopics.Stock, d.Symbol, new BriefingLineModel($"div:{d.Id}", hash, BriefingEventKinds.DividendDeclared, declared,
                                $"Declared its usual dividend: {PerShare(d.CashAmount)} a share, {dates}.",
                                $"it declared its usual dividend: {PerShare(d.CashAmount)} a share, {dates}", source)
                            { Small = true });
                        }
                    }
                    if (stock.Owned && d.ExDividendDate > today && d.ExDividendDate <= exSoonUntil)
                    {
                        add(BriefingTopics.Stock, d.Symbol, new BriefingLineModel($"exdiv:{d.Id}", hash, BriefingEventKinds.ExDividendSoon, d.ExDividendDate,
                            $"Goes ex-dividend {When(d.ExDividendDate, today)}: {PerShare(d.CashAmount)} a share{(d.PayDate is DateOnly paid ? $", paid {Short(paid, today)}" : "")}.",
                            $"it goes ex-dividend {When(d.ExDividendDate, today)}: {PerShare(d.CashAmount)} a share",
                            "Dividend dates: Massive.")
                        {
                            Tier = 3,
                            Reminder = true,
                        });
                    }
                }
            }
        }

        private static bool IsDollars(string? currency) => string.IsNullOrEmpty(currency) || currency.Equals("USD", StringComparison.OrdinalIgnoreCase);

        // ---- The economy: CPI, the jobs report and the Fed, the day before and after

        /// <summary>When CPI and the jobs report come out, and the Fed's decision</summary>
        public static readonly TimeOnly ReportTime = EconomyFigures.ReportTime;

        private static void Economy(BriefingFacts facts, DateOnly since, DateOnly today, Action<string, string?, BriefingLineModel> add)
        {
            var economy = facts.Economy;
            if (economy == null || economy.ProviderDown) return;
            const string fred = "FRED (BLS).";

            // Came out since the last digest. A release covers the month before: until FRED has that month, say so,
            // never giving the old figure as new.
            if (economy.Inflation is { ReleasedOn: DateOnly cpiOut } cpi && cpiOut >= since && cpiOut <= today)
            {
                var month = FirstOfMonth(cpiOut).AddMonths(-1);
                var current = cpi.Month == month;
                var core = cpi.Core is decimal c ? $"; {Percent(c)} {HigherLower(c)} leaving out food and energy" : "";
                add(BriefingTopics.Economy, null, new BriefingLineModel($"cpi:{cpiOut:yyyy-MM-dd}",
                    current ? Hash(cpi.Month, cpi.Value, cpi.Core) : "waiting", BriefingEventKinds.EconomyOut, cpiOut,
                    current
                        ? $"CPI for {Month(month)} came out {Day(cpiOut, today)}: prices were {Percent(cpi.Value)} {HigherLower(cpi.Value)} than a year before{core}."
                        : $"CPI came out {Day(cpiOut, today)}. FRED doesn't have {Month(month)}'s figures yet.",
                    null,
                    current ? $"{Month(month)}'s figures. {fred}" : "Release date: FRED."));
            }
            if (economy.Unemployment is { ReleasedOn: DateOnly jobsOut } jobs && jobsOut >= since && jobsOut <= today)
            {
                var month = FirstOfMonth(jobsOut).AddMonths(-1);
                var current = jobs.Month == month;
                add(BriefingTopics.Economy, null, new BriefingLineModel($"jobs:{jobsOut:yyyy-MM-dd}",
                    current ? Hash(jobs.Month, jobs.Value) : "waiting", BriefingEventKinds.EconomyOut, jobsOut,
                    current
                        ? $"The jobs report for {Month(month)} came out {Day(jobsOut, today)}: unemployment was {Percent(jobs.Value)}."
                        : $"The jobs report came out {Day(jobsOut, today)}. FRED doesn't have {Month(month)}'s figure yet.",
                    null,
                    current ? $"{Month(month)}'s figure. {fred}" : "Release date: FRED."));
            }
            foreach (var decided in FomcCalendar.DecisionDays.Where(d => d >= since && d <= today))
            {
                if (BriefingSchedule.At(decided, FomcCalendar.DecisionTime) > facts.GatheredAt) continue;
                var rate = economy.FedRate;
                if (rate == null) continue;
                var range = $"{Rate(rate.Low)} to {Rate(rate.High)}";
                // The new range takes effect the day after the decision
                var changed = rate.SetOn is DateOnly set && set >= decided && set <= decided.AddDays(1);
                var known = changed || rate.AsOf >= decided.AddDays(1);
                var state = changed ? "changed" : known ? "kept" : "waiting";
                add(BriefingTopics.Economy, null, new BriefingLineModel($"fed:{decided:yyyy-MM-dd}",
                    known ? Hash(state, rate.Low, rate.High) : "waiting", BriefingEventKinds.EconomyOut, decided,
                    state switch
                    {
                        "changed" => $"The Fed changed its target range to {range} at its decision on {Day(decided, today)}.",
                        "kept" => $"The Fed kept its target range at {range} at its decision on {Day(decided, today)}.",
                        _ => $"The Fed's decision came out {Day(decided, today)} at 2:00 PM ET. FRED doesn't have the range after it yet.",
                    },
                    null,
                    "Target range: FRED (Federal Reserve)."));
            }

            // Coming before the next digest
            var until = MarketCalendar.NextMarketDay(today);
            foreach (var report in economy.Coming.Where(r => r.Date is DateOnly d && d > today && d <= until))
            {
                var date = report.Date!.Value;
                switch (report.Key)
                {
                    case EconomyReports.Cpi:
                    {
                        var month = FirstOfMonth(date).AddMonths(-1);
                        var last = economy.Inflation is { } lastCpi
                            ? $" Last time, prices were {Percent(lastCpi.Value)} {HigherLower(lastCpi.Value)} than a year before{(lastCpi.Core is decimal lastCore ? $"; {Percent(lastCore)} {HigherLower(lastCore)} leaving out food and energy" : "")}."
                            : "";
                        add(BriefingTopics.Economy, null, new BriefingLineModel($"cpi-soon:{date:yyyy-MM-dd}", Hash(date), BriefingEventKinds.EconomySoon, date,
                            $"CPI comes out {When(date, today)}, at 8:30 AM ET ({Month(month)}'s figures).{last}", null,
                            economy.Inflation is { } shown ? $"{Month(shown.Month)}'s figures. {fred}" : "Date: FRED.")
                        { Tier = 3, Reminder = true });
                        break;
                    }
                    case EconomyReports.Jobs:
                    {
                        var month = FirstOfMonth(date).AddMonths(-1);
                        var last = economy.Unemployment is { } u ? $" Last time, unemployment was {Percent(u.Value)}." : "";
                        add(BriefingTopics.Economy, null, new BriefingLineModel($"jobs-soon:{date:yyyy-MM-dd}", Hash(date), BriefingEventKinds.EconomySoon, date,
                            $"The jobs report comes out {When(date, today)}, at 8:30 AM ET ({Month(month)}'s).{last}", null,
                            economy.Unemployment is { } shown ? $"{Month(shown.Month)}'s figure. {fred}" : "Date: FRED.")
                        { Tier = 3, Reminder = true });
                        break;
                    }
                    case EconomyReports.Fed:
                    {
                        var now = economy.FedRate is { } rate
                            ? $" Its target range is {Rate(rate.Low)} to {Rate(rate.High)}{(rate.SetOn is DateOnly set ? $", set {Short(set, today)}" : "")}."
                            : "";
                        add(BriefingTopics.Economy, null, new BriefingLineModel($"fed-soon:{date:yyyy-MM-dd}", Hash(date), BriefingEventKinds.EconomySoon, date,
                            $"The Fed announces its interest rate decision {When(date, today)}, at 2:00 PM ET.{now}", null,
                            "Target range: FRED (Federal Reserve). Date: the Fed's calendar.")
                        { Tier = 3, Reminder = true });
                        break;
                    }
                }
            }
        }

        private static DateOnly FirstOfMonth(DateOnly date) => new(date.Year, date.Month, 1);

        private static string HigherLower(decimal percent) => percent < 0 ? "lower" : "higher";

        // ---- Congress: a count and the stocks, never the trades themselves

        private static void Congress(BriefingFacts facts, IReadOnlyDictionary<string, ToldEvent> told, Action<string, string?, BriefingLineModel> add)
        {
            var fresh = facts.CongressTrades.Where(t => !told.ContainsKey($"congress:{t.Id}")).ToList();
            if (fresh.Count == 0) return;
            var byTicker = fresh.GroupBy(t => t.Ticker).Select(g => (Ticker: g.Key, Trades: g.Sum(t => Math.Max(1, t.Count))))
                .OrderByDescending(g => g.Trades).ThenBy(g => g.Ticker, StringComparer.Ordinal).ToList();
            var total = byTicker.Sum(t => t.Trades);
            var named = byTicker.Take(CongressTickersNamed).Select(t => $"{t.Trades} in {t.Ticker}").ToList();
            if (byTicker.Count > CongressTickersNamed) named.Add($"{byTicker.Skip(CongressTickersNamed).Sum(t => t.Trades)} in other stocks");
            var text = byTicker.Count == 1
                ? $"{Plural(total, "trade", "trades")} in {byTicker[0].Ticker} by members of Congress {(total == 1 ? "was" : "were")} newly disclosed. Who, when and how much are on the page."
                : $"{total} trades by members of Congress were newly disclosed: {And(named)}. Who, when and how much are on the page.";
            var keys = fresh.Select(t => $"congress:{t.Id}").ToList();
            add(BriefingTopics.Congress, null, new BriefingLineModel(keys[0], "1", BriefingEventKinds.CongressTrades,
                fresh.Max(t => t.DisclosureDate), text, null, "Data via Bargo: https://www.bargo.ai")
            {
                MoreKeys = keys.Skip(1).ToList(),
            });
        }

        // ---- One stock over the person's limit, said again only past 5 more points, or back under

        private static void Limits(Dictionary<string, StockFacts> stocks, BriefingRules rules, DateOnly today, IReadOnlyDictionary<string, ToldEvent> told,
            Action<string, string?, BriefingLineModel> add)
        {
            var limit = rules.StockLimitPercent;
            foreach (var stock in stocks.Values.Where(s => s.Owned))
            {
                var key = $"limit:{stock.Symbol}";
                int? toldBand = told.TryGetValue(key, out var before) && before.Hash.StartsWith("band:", StringComparison.Ordinal)
                    && int.TryParse(before.Hash[5..], out var b) ? b : null;
                var over = stock.Weight >= limit;
                var band = over ? (int)Math.Floor((stock.Weight - limit) / 5m) : -1;
                if (over && (toldBand == null || band > toldBand))
                {
                    add(BriefingTopics.Stock, stock.Symbol, new BriefingLineModel(key, $"band:{band}", BriefingEventKinds.OverLimit, today,
                        $"It's {Share(stock.Weight)} of your portfolio, over your {Count(limit)}% limit for one stock.",
                        null, "Your holdings, at the last prices.")
                    {
                        // Its own ledger rule: a later band is news, not an update
                        Mark = toldBand == null ? null : BriefingMarks.Update,
                    });
                }
                else if (!over && toldBand >= 0)
                {
                    add(BriefingTopics.Stock, stock.Symbol, new BriefingLineModel(key, "band:-1", BriefingEventKinds.BackUnderLimit, today,
                        $"It's back under your {Count(limit)}% limit for one stock: {Share(stock.Weight)} of your portfolio.",
                        null, "Your holdings, at the last prices.")
                    {
                        Mark = BriefingMarks.Update,
                    });
                }
            }
        }

        // ---- Hashes of facts as told

        public static string Hash(params object?[] facts)
        {
            var text = string.Join("|", facts.Select(f => f switch
            {
                null => "",
                decimal d => d.ToString(System.Globalization.CultureInfo.InvariantCulture),
                DateOnly day => day.ToString("yyyy-MM-dd"),
                _ => f.ToString(),
            }));
            return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }
    }
}
