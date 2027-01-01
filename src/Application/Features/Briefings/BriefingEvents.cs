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

        /// <summary>How many market days before a report its preview is mentioned</summary>
        public const int EarningsAheadMarketDays = 5;

        /// <summary>Several insiders buying: two or more people within this many days</summary>
        public const int SeveralInsidersDays = 14;

        /// <summary>The look-back the page's insider list covers</summary>
        public const int InsiderDays = 90;

        /// <summary>A Monday's lobbying votes reach back this far, so a week whose first digest was skipped isn't missed</summary>
        public const int LobbyingVoteDays = 14;

        /// <summary>The SEC's Form 4s a digest reads: a month's, so a correction finds the form it corrects</summary>
        public const int InsiderFormDays = 30;

        /// <summary>An insider's sale is told from this much (shares × price, from the form)...</summary>
        public const decimal SaleMinDollars = 1_000_000m;

        /// <summary>...or this share of what they held directly before it</summary>
        public const decimal SaleMinPercent = 25m;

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
                EarningsAhead(facts, stocks, today, told, Add);
            }
            if (rules.Has(BriefingSections.Moves) && !facts.Investments.Market.IsOpen)
            {
                Moves(facts, stocks, rules, since, today, told, Add);
            }
            if (rules.Has(BriefingSections.Insiders)) Insiders(facts, stocks, rules, since, today, Add);
            if (rules.Has(BriefingSections.InsiderSales)) InsiderSales(facts, stocks, since, today, told, Add);
            if (rules.Has(BriefingSections.Dividends))
            {
                Dividends(facts, stocks, since, today, Add);
                Splits(facts, stocks, today, Add);
            }
            if (rules.Has(BriefingSections.Economy)) Economy(facts, since, today, Add);
            if (rules.Has(BriefingSections.Congress) && facts.CongressLicensed) Congress(facts, told, Add);
            if (rules.Has(BriefingSections.Lobbying)) LobbyingVotes(facts, stocks, today, Add);
            if (rules.Has(BriefingSections.Limits)) Limits(stocks, rules, today, told, Add);
            return lines;
        }

        /// <summary>Insiders' and dividends' facts change only when the source corrects them; anything else is an update</summary>
        private static string MarkFor(string kind) => kind switch
        {
            BriefingEventKinds.InsiderBuy or BriefingEventKinds.InsiderSale or BriefingEventKinds.DividendDeclared or BriefingEventKinds.DividendChanged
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
                // Revenue when Finnhub has it: the hash grows only then, so a report told before it was kept isn't an update
                var revenue = "";
                if (alert.RevenueActual is decimal sales)
                {
                    if (alert.RevenueExpected is decimal salesExpected)
                    {
                        var (said, estimated) = Big(sales, salesExpected);
                        revenue = $" Revenue was {said}, {(sales > salesExpected ? "above" : sales < salesExpected ? "below" : "matching")} the {estimated} analysts estimated.";
                    }
                    else
                    {
                        revenue = $" Revenue was {Big(sales)}.";
                    }
                }
                add(BriefingTopics.Stock, alert.Symbol, new BriefingLineModel(
                    $"earnings:{alert.Symbol}:{on:yyyy-MM-dd}", revenue.Length == 0 ? Hash(actual, alert.EpsExpected) : Hash(actual, alert.EpsExpected, alert.RevenueActual, alert.RevenueExpected),
                    BriefingEventKinds.EarningsResult, on,
                    $"Reported quarterly earnings on {Day(on, today)}: {result}, {against}.{revenue}",
                    $"it reported quarterly earnings: {result}, {against}",
                    revenue.Length == 0 ? "Earnings and estimate: Finnhub." : "Earnings, revenue and estimates: Finnhub."));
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

        /// <summary>
        /// A report within the week, told once so there's time to read its preview on the stock's page. One whose date
        /// moves by a few days isn't told again.
        /// </summary>
        private static void EarningsAhead(BriefingFacts facts, Dictionary<string, StockFacts> stocks, DateOnly today,
            IReadOnlyDictionary<string, ToldEvent> told, Action<string, string?, BriefingLineModel> add)
        {
            foreach (var report in facts.Earnings?.Upcoming ?? [])
            {
                if (report.Date <= MarketCalendar.NextMarketDay(today) || MarketCalendar.MarketDaysBetween(today, report.Date) > EarningsAheadMarketDays
                    || !stocks.ContainsKey(report.Symbol)) continue;
                var prefix = $"earnings-ahead:{report.Symbol}:";
                if (told.Keys.Any(k => k.StartsWith(prefix, StringComparison.Ordinal) && DateOnly.TryParseExact(k[prefix.Length..], "yyyy-MM-dd", out var before)
                    && EarningsFacts.SameReport(before, report.Date))) continue;
                add(BriefingTopics.Stock, report.Symbol, new BriefingLineModel(
                    $"{prefix}{report.Date:yyyy-MM-dd}", Hash(report.Date), BriefingEventKinds.EarningsSoon, report.Date,
                    $"Is expected to report earnings {When(report.Date, today)}. Its page has what to know before then.",
                    $"it is expected to report earnings {When(report.Date, today)}",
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
                    // Its sector fund's same session, when known: told beside it, never as a reason
                    if (facts.SectorMoves.GetValueOrDefault(alert.Symbol) is { } sector)
                    {
                        market += $"{(market.Length == 0 ? ", while " : " and ")}{SectorFunds.Label(sector.Fund)} {RoseFell(sector.ChangePercent)}";
                    }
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
                    // Their role as their own Form 4 gives it, once the market-watch job has read it; never part of the hash
                    var role = RoleOf(facts, symbol, p.Name, p.Date, "P") is { } words ? $" ({words})" : "";
                    var bought = $"{p.Name}{role} bought {Count(p.Shares)} shares at {(p.OnePrice ? "" : "an average of ")}{Price(price)} on {Day(p.Date, today)}, {About(p.Value)}.";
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

        /// <summary>
        /// What a person filing is to the company, from the newest Form 4 of theirs with a trade of that code on that
        /// day: the boxes they checked and the title they wrote. Names match whatever their order ("Example Jordan").
        /// </summary>
        private static string? RoleOf(BriefingFacts facts, string symbol, string name, DateOnly date, string code)
        {
            var wanted = NameKey(name);
            foreach (var form in facts.InsiderForms.GetValueOrDefault(symbol) ?? [])
            {
                var owner = form.Owners.FirstOrDefault(o => NameKey(o.Name) == wanted);
                if (owner != null && form.Trades.Any(t => t.Date == date && t.Code == code)) return owner.Roles.Words();
            }
            return null;
        }

        /// <summary>A name's words, upper case and in order, so "Jordan Q. Example" matches "EXAMPLE JORDAN Q"</summary>
        private static string NameKey(string name) =>
            string.Join(' ', new string([.. name.Select(c => char.IsLetter(c) ? char.ToUpperInvariant(c) : ' ')])
                .Split(' ', StringSplitOptions.RemoveEmptyEntries).Order(StringComparer.Ordinal));

        // ---- Insider sales (Phase 6): open-market sales (code S) of shares, from the SEC's own Form 4s

        /// <param name="Owner">The first person filing, as filed; <paramref name="Others"/> filed with them</param>
        /// <param name="Value">Shares × price, when every row has a price</param>
        /// <param name="HeldPercent">Of what they held directly before it, when every row is a direct holding with its after</param>
        public record Sale(string Owner, int Others, InsiderRoles Roles, DateOnly Date, decimal Shares, decimal? Value, bool OnePrice, decimal? SharesAfter,
            decimal? HeldPercent, bool PrePlanned, string Form, DateOnly FiledOn, string Url);

        /// <summary>
        /// Each person's open-market sales of shares on one day, from the newest form about them: a 4/A replaces what the
        /// form it corrects said. Never awards, tax, exercises, gifts or a derivative row.
        /// </summary>
        public static List<Sale> Sales(IReadOnlyList<InsiderForm> forms)
        {
            var sales = new Dictionary<(string, DateOnly), Sale>();
            foreach (var form in forms.OrderBy(f => f.FiledOn).ThenBy(f => f.Amended))
            {
                var owner = form.Owners[0];
                foreach (var day in form.Trades.Where(t => t.Code == "S" && !t.Derivative && t.Disposed && t.Shares > 0).GroupBy(t => t.Date))
                {
                    var rows = day.ToList();
                    var shares = rows.Sum(t => t.Shares);
                    decimal? value = rows.All(t => t.Price is > 0) ? rows.Sum(t => t.Shares * t.Price!.Value) : null;
                    decimal? after = rows.All(t => t.Direct && t.SharesAfter is >= 0) ? rows.Min(t => t.SharesAfter) : null;
                    decimal? held = after is decimal a && a + shares > 0 ? shares / (a + shares) * 100m : null;
                    var sale = new Sale(owner.Name, form.Owners.Count - 1, owner.Roles, day.Key, shares, value, rows.Select(t => t.Price).Distinct().Count() == 1,
                        after, held, form.PrePlanned, form.Form, form.FiledOn, form.Url);
                    // A later form about the same person and day replaces the earlier one's figures
                    sales[(NameKey(owner.Name), day.Key)] = sale;
                }
            }
            return [.. sales.Values.OrderByDescending(s => s.Date)];
        }

        public static string SaleKey(string symbol, Sale sale) => $"insider-sale:{symbol}:{NameKey(sale.Owner)}:{sale.Date:yyyy-MM-dd}";

        /// <summary>
        /// A large sale by an insider of a stock the person holds, filed in the briefing's days and not marked as made under
        /// a pre-planned trading plan. One already told comes again only when a correction changed it, marked so.
        /// </summary>
        private static void InsiderSales(BriefingFacts facts, Dictionary<string, StockFacts> stocks, DateOnly since, DateOnly today,
            IReadOnlyDictionary<string, ToldEvent> told, Action<string, string?, BriefingLineModel> add)
        {
            foreach (var (symbol, forms) in facts.InsiderForms)
            {
                if (!stocks.TryGetValue(symbol, out var stock) || !stock.IsStock || !stock.Owned) continue;
                foreach (var sale in Sales(forms))
                {
                    var key = SaleKey(symbol, sale);
                    if (!told.ContainsKey(key))
                    {
                        var big = sale.Value >= SaleMinDollars || sale.HeldPercent >= SaleMinPercent;
                        if (sale.FiledOn < since || sale.FiledOn > today || !big || sale.PrePlanned) continue;
                    }
                    var who = sale.Owner + (sale.Others > 0 ? $" and {Plural(sale.Others, "other", "others")} filing with them" : "")
                        + (sale.Roles.Words() is { } words ? $" ({words})" : "");
                    var price = sale.Value is decimal v ? $" at {(sale.OnePrice ? "" : "an average of ")}{Price(v / sale.Shares)}" : "";
                    var worth = sale.Value is decimal total ? $", {About(total)}" : "";
                    var sold = $"{who} sold {Count(sale.Shares)} shares{price} on {Day(sale.Date, today)}{worth}.";
                    var held = sale.SharesAfter == 0 ? " They held none directly after it."
                        : sale.HeldPercent is decimal p ? $" That's {Percent(p)} of what they held directly." : "";
                    var planned = sale.PrePlanned
                        ? " The filing marks it as made under a pre-planned trading plan (Rule 10b5-1)."
                        : " The filing doesn't mark it as made under a pre-planned trading plan (Rule 10b5-1).";
                    add(BriefingTopics.Stock, symbol, new BriefingLineModel(key,
                        Hash(sale.Shares, sale.Value is decimal h ? decimal.Round(h / sale.Shares, 4) : null, sale.SharesAfter, sale.PrePlanned),
                        BriefingEventKinds.InsiderSale, sale.Date,
                        $"An insider sold shares on the open market. {sold}{held}{planned}",
                        $"an insider sold shares on the open market. {sold}{held}",
                        $"Form {sale.Form}, filed {Short(sale.FiledOn, today)}. SEC EDGAR."));
                }
            }
        }

        // ---- Lobbying (Phase 6, row 36): a vote on passage of a bill the company's own lobbying report names

        public static string LobbyingKey(LobbyingVoteModel vote) => $"lobbying-vote:{vote.Symbol}:{vote.VoteId}";

        private static void LobbyingVotes(BriefingFacts facts, Dictionary<string, StockFacts> stocks, DateOnly today, Action<string, string?, BriefingLineModel> add)
        {
            foreach (var vote in facts.LobbyingVotes)
            {
                if (!stocks.TryGetValue(vote.Symbol, out var stock) || !stock.Owned) continue;
                var chamber = vote.Chamber == "senate" ? "Senate" : "House";
                var result = vote.Result ?? "";
                var outcome = result.Contains("Pass", StringComparison.OrdinalIgnoreCase) || result.Contains("Agreed to", StringComparison.OrdinalIgnoreCase) && !result.Contains("Not Agreed", StringComparison.OrdinalIgnoreCase)
                    ? $"The {chamber} passed it {vote.Yes}–{vote.No} on {Day(vote.Date, today)}."
                    : result.Contains("Fail", StringComparison.OrdinalIgnoreCase) || result.Contains("Reject", StringComparison.OrdinalIgnoreCase)
                        || result.Contains("Defeat", StringComparison.OrdinalIgnoreCase) || result.Contains("Not Agreed", StringComparison.OrdinalIgnoreCase)
                        ? $"The {chamber} voted it down {vote.Yes}–{vote.No} on {Day(vote.Date, today)}."
                        : $"The {chamber} voted on passing it on {Day(vote.Date, today)}: {vote.Yes}–{vote.No}{(result.Length > 0 ? $", {Lower(result)}" : "")}.";
                add(BriefingTopics.Stock, vote.Symbol, new BriefingLineModel(LobbyingKey(vote), Hash(vote.Yes, vote.No, result), BriefingEventKinds.LobbyingVote, vote.Date,
                    $"{vote.Client}'s lobbying report for {vote.Quarter} names {vote.Bill}. {outcome}",
                    $"its lobbying report for {vote.Quarter} names {vote.Bill}, and {Lower(outcome.TrimEnd('.'))}",
                    $"Lobbying report: LDA.gov. Vote: {(vote.Chamber == "senate" ? "senate.gov" : "the Clerk of the House")}."));
            }
        }

        /// <summary>The Form 4 on sec.gov a sale's line was told from, for its link</summary>
        public static string? SaleUrl(BriefingFacts facts, string symbol, string key) =>
            Sales(facts.InsiderForms.GetValueOrDefault(symbol) ?? []).FirstOrDefault(s => SaleKey(symbol, s) == key)?.Url;

        // ---- Splits announced, from Massive's saved list

        /// <summary>
        /// A split still to come, told the first time it's seen, and again on its day. Massive gives only when it takes
        /// effect, not when it was announced, so neither line says when.
        /// </summary>
        private static void Splits(BriefingFacts facts, Dictionary<string, StockFacts> stocks, DateOnly today, Action<string, string?, BriefingLineModel> add)
        {
            foreach (var (symbol, splits) in facts.AnnouncedSplits)
            {
                if (!stocks.TryGetValue(symbol, out var stock) || !stock.IsStock) continue;
                foreach (var split in splits.Where(s => s.Date >= today))
                {
                    var ratio = SplitRatio(split);
                    var becomes = SplitBecomes(split);
                    if (split.Date == today)
                    {
                        add(BriefingTopics.Stock, symbol, new BriefingLineModel($"split-day:{symbol}:{split.Date:yyyy-MM-dd}", Hash(split.Factor),
                            BriefingEventKinds.SplitDay, split.Date,
                            $"Its {ratio} takes effect today: {becomes}, and the price of each is adjusted to match, so what the shares are worth doesn't change.",
                            $"its {ratio} takes effect today: {becomes}",
                            "Split: Massive.")
                        {
                            Tier = 2,
                        });
                    }
                    else
                    {
                        add(BriefingTopics.Stock, symbol, new BriefingLineModel($"split-soon:{symbol}:{split.Date:yyyy-MM-dd}", Hash(split.Factor),
                            BriefingEventKinds.SplitSoon, split.Date,
                            $"It has a {ratio} taking effect {Day(split.Date, today)}: {becomes}.",
                            $"it has a {ratio} taking effect {Day(split.Date, today)}",
                            "Split: Massive."));
                    }
                }
            }
        }

        /// <summary>"4-for-1 split", "1-for-10 reverse split"</summary>
        private static string SplitRatio(CorporateSplit split)
        {
            var (from, to) = (split.From ?? 1m, split.To ?? split.Factor);
            return $"{Count(to)}-for-{Count(from)} {(to < from ? "reverse split" : "split")}";
        }

        /// <summary>"each share becomes 4", "every 10 shares become 1"</summary>
        private static string SplitBecomes(CorporateSplit split)
        {
            var (from, to) = (split.From ?? 1m, split.To ?? split.Factor);
            return from == 1m ? $"each share becomes {Count(to)}" : $"every {Count(from)} shares become {Count(to)}";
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
                // Payrolls, when FRED has the same month: the hash stays the rate's, so a payroll figure arriving later
                // isn't told as an update
                var payrolls = economy.Payrolls is { } p && p.Month == month ? $"the economy {(p.ChangeThousands < 0 ? "lost" : "added")} {Jobs(p.ChangeThousands)}, and " : "";
                add(BriefingTopics.Economy, null, new BriefingLineModel($"jobs:{jobsOut:yyyy-MM-dd}",
                    current ? Hash(jobs.Month, jobs.Value) : "waiting", BriefingEventKinds.EconomyOut, jobsOut,
                    current
                        ? $"The jobs report for {Month(month)} came out {Day(jobsOut, today)}: {payrolls}unemployment was {Percent(jobs.Value)}."
                        : $"The jobs report came out {Day(jobsOut, today)}. FRED doesn't have {Month(month)}'s figure yet.",
                    null,
                    current ? $"{Month(month)}'s {(payrolls.Length > 0 ? "figures" : "figure")}. {fred}" : "Release date: FRED."));
            }
            if (economy.Pce is { ReleasedOn: DateOnly pceOut } pce && pceOut >= since && pceOut <= today)
            {
                var month = FirstOfMonth(pceOut).AddMonths(-1);
                var current = pce.Month == month;
                var core = pce.Core is decimal c ? $"; {Percent(c)} {HigherLower(c)} leaving out food and energy" : "";
                add(BriefingTopics.Economy, null, new BriefingLineModel($"pce:{pceOut:yyyy-MM-dd}",
                    current ? Hash(pce.Month, pce.Value, pce.Core) : "waiting", BriefingEventKinds.EconomyOut, pceOut,
                    current
                        ? $"PCE inflation for {Month(month)} came out {Day(pceOut, today)}: prices were {Percent(pce.Value)} {HigherLower(pce.Value)} than a year before{core}."
                        : $"PCE inflation came out {Day(pceOut, today)}. FRED doesn't have {Month(month)}'s figures yet.",
                    null,
                    current ? $"{Month(month)}'s figures. FRED (BEA)." : "Release date: FRED."));
            }
            if (economy.Gdp is { ReleasedOn: DateOnly gdpOut } gdp && gdpOut >= since && gdpOut <= today)
            {
                // A quarter's first figure comes the month after it ends, and two later estimates follow
                var quarter = QuarterOf(gdpOut).AddMonths(-3);
                var current = gdp.Quarter == quarter;
                add(BriefingTopics.Economy, null, new BriefingLineModel($"gdp:{gdpOut:yyyy-MM-dd}",
                    current ? Hash(gdp.Quarter, gdp.Rate) : "waiting", BriefingEventKinds.EconomyOut, gdpOut,
                    current
                        ? $"GDP for {Quarter(quarter, today)} came out {Day(gdpOut, today)}: adjusted for inflation, the economy {(gdp.Rate < 0 ? "shrank" : "grew")} at a {Percent(Math.Abs(gdp.Rate))} annual rate."
                        : $"GDP came out {Day(gdpOut, today)}. FRED doesn't have {Quarter(quarter, today)}'s figure yet.",
                    null,
                    current ? $"Figure for {Quarter(quarter, today)}. FRED (BEA)." : "Release date: FRED."));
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
                    case EconomyReports.Pce:
                    {
                        var month = FirstOfMonth(date).AddMonths(-1);
                        var last = economy.Pce is { } lastPce
                            ? $" Last time, prices were {Percent(lastPce.Value)} {HigherLower(lastPce.Value)} than a year before{(lastPce.Core is decimal lastCore ? $"; {Percent(lastCore)} {HigherLower(lastCore)} leaving out food and energy" : "")}."
                            : "";
                        add(BriefingTopics.Economy, null, new BriefingLineModel($"pce-soon:{date:yyyy-MM-dd}", Hash(date), BriefingEventKinds.EconomySoon, date,
                            $"PCE inflation comes out {When(date, today)}, at 8:30 AM ET ({Month(month)}'s figures).{last}", null,
                            economy.Pce is { } shown ? $"{Month(shown.Month)}'s figures. FRED (BEA)." : "Date: FRED.")
                        { Tier = 3, Reminder = true });
                        break;
                    }
                    case EconomyReports.Gdp:
                    {
                        var quarter = QuarterOf(date).AddMonths(-3);
                        // The Atlanta Fed's model, only for the quarter about to be reported: never a forecast by economists
                        var model = economy.GdpNow is { } now && now.Quarter == quarter
                            ? $" The Atlanta Fed's running model (GDPNow) estimated {(now.Rate < 0 ? "a decline" : "growth")} at a {Percent(now.Rate)} annual rate, as of {Short(MarketTime.NewYorkDate(now.FetchedAt), today)}."
                            : "";
                        add(BriefingTopics.Economy, null, new BriefingLineModel($"gdp-soon:{date:yyyy-MM-dd}", Hash(date), BriefingEventKinds.EconomySoon, date,
                            $"GDP comes out {When(date, today)}, at 8:30 AM ET ({Quarter(quarter, today)}).{model}", null,
                            model.Length > 0 ? "Date: FRED. GDPNow: Federal Reserve Bank of Atlanta, via FRED." : "Date: FRED.")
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

        /// <summary>The first day of the quarter <paramref name="date"/> is in</summary>
        private static DateOnly QuarterOf(DateOnly date) => new(date.Year, (date.Month - 1) / 3 * 3 + 1, 1);

        /// <summary>"the third quarter", or "the fourth quarter of 2026" when it isn't this year's</summary>
        private static string Quarter(DateOnly start, DateOnly today) =>
            $"the {((start.Month - 1) / 3) switch { 0 => "first", 1 => "second", 2 => "third", _ => "fourth" }} quarter{(start.Year == today.Year ? "" : $" of {start.Year}")}";

        /// <summary>"150,000 jobs", from FRED's thousands</summary>
        private static string Jobs(decimal thousands) => $"{Count(decimal.Round(Math.Abs(thousands) * 1000m))} jobs";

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
