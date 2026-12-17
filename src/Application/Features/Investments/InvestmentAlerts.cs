using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;

namespace Elysian.Application.Features.Investments
{
    /// <summary>A stock or fund being watched, as saved</summary>
    public record WatchItem(string Symbol, string Name, string Kind);

    /// <summary>What the Investments page needs beyond prices: the watch list, 52-week ranges and earnings dates</summary>
    /// <param name="SplitToday">Symbols the close job found split today, whose 52-week low means nothing today</param>
    /// <param name="Filings">Each stock's recent 8-Ks from SEC EDGAR</param>
    public record MarketExtras(IReadOnlyList<WatchItem> Watch, DataBatch<MarketMetric>? Metrics,
        DataBatch<IReadOnlyList<EarningsDate>>? Earnings, IReadOnlySet<string> SplitToday, DataBatch<IReadOnlyList<CompanyFiling>>? Filings = null)
    {
        public static readonly MarketExtras None = new([], null, null, new HashSet<string>());
    }

    /// <param name="DayDollars">A holding's change today in dollars; null on the watch list</param>
    public record AlertCandidate(string Symbol, bool Owned, bool IsStock, MarketQuote? Quote, decimal? DayDollars,
        MarketMetric? Metric, IReadOnlyList<EarningsDate>? Earnings, bool SplitToday, IReadOnlyList<CompanyFiling>? Filings = null);

    /// <summary>
    /// "Worth a look" (docs/investments-plan.md, "Alerts"): at most one alert per symbol, its most important,
    /// and at most five in all. The rules, most important first:
    /// 1. A serious 8-K in the last 3 weekdays (bankruptcy, results that can't be relied on, delisting, a cyber
    ///    incident, a change of control): docs/investments-data-plan.md, Phase 7.
    /// 2. A new 52-week high or low, set off only by today's own high or low from the quote: the range is to
    ///    the last close and can lag a day, so a stale figure never fires on its own. Equal counts.
    /// 3. Earnings reported in the last 7 days (stocks only).
    /// 4. Any other 8-K worth a line in the last 3 weekdays (an agreement, a deal, job cuts, an officer, results).
    /// 5. Within 3% of the 52-week high.
    /// 6. A move of more than twice the S&amp;P 500's, and at least 1%.
    /// A symbol with no quote (on the brokerage's price) can't set off a rule that needs one. Ties go to what
    /// you hold, then holdings by today's dollars and the watch list by the size of its move.
    /// </summary>
    public static class InvestmentAlerts
    {
        public const int Most = 5;
        public const int ReportedWithinDays = 7;
        public const decimal NearHighPercent = 3m;
        public const decimal BigMoveTimesMarket = 2m;
        public const decimal BigMoveAtLeast = 1m;

        public static List<AlertCandidate> Candidates(IEnumerable<HoldingRowModel> holdings, IEnumerable<WatchRowModel> watch,
            QuoteBatch batch, MarketExtras extras)
        {
            AlertCandidate Make(string symbol, bool owned, string kind, decimal? dayDollars) => new(symbol, owned,
                kind == HoldingKinds.Stock, batch.Quotes.GetValueOrDefault(symbol), dayDollars,
                extras.Metrics?.Values.GetValueOrDefault(symbol), extras.Earnings?.Values.GetValueOrDefault(symbol),
                extras.SplitToday.Contains(symbol), extras.Filings?.Values.GetValueOrDefault(symbol));

            var list = holdings.Where(h => h.Symbol != null).Select(h => Make(h.Symbol!, true, h.Kind, h.DayChange)).ToList();
            var held = list.Select(c => c.Symbol).ToHashSet();
            list.AddRange(watch.Where(w => !held.Contains(w.Symbol)).Select(w => Make(w.Symbol, false, w.Kind, null)));
            return list;
        }

        /// <summary>
        /// Every rule each stock matches, in the rules' order, with nothing dropped: the market briefing's view of the
        /// same rules (robsmitha.com docs/market-briefings-review.md). The page keeps the first per stock and five in all.
        /// </summary>
        public static List<AlertModel> All(IEnumerable<AlertCandidate> candidates, decimal? spyPercent, DateOnly today) =>
            [.. candidates.SelectMany(c => Matches(c, spyPercent, today).Select(m => m.Alert))];

        public static List<AlertModel> Find(IEnumerable<AlertCandidate> candidates, decimal? spyPercent, DateOnly today) =>
            [.. candidates
                .Select(c => (Candidate: c, Found: Check(c, spyPercent, today)))
                .Where(x => x.Found != null)
                .OrderBy(x => x.Found!.Value.Rank)
                .ThenBy(x => x.Candidate.Owned ? 0 : 1)
                .ThenByDescending(x => x.Candidate.Owned ? Math.Abs(x.Candidate.DayDollars ?? 0) : Math.Abs(x.Candidate.Quote?.ChangePercent ?? 0))
                .ThenBy(x => x.Candidate.Symbol, StringComparer.Ordinal)
                .Take(Most)
                .Select(x => x.Found!.Value.Alert)];

        /// <summary>The page's alert for a stock: the first rule it matches</summary>
        private static (int Rank, AlertModel Alert)? Check(AlertCandidate c, decimal? spyPercent, DateOnly today)
        {
            foreach (var match in Matches(c, spyPercent, today)) return match;
            return null;
        }

        /// <summary>Every rule a stock matches, most important first</summary>
        private static IEnumerable<(int Rank, AlertModel Alert)> Matches(AlertCandidate c, decimal? spyPercent, DateOnly today)
        {
            var quote = c.Quote;
            var change = Round2(quote?.ChangePercent);
            AlertModel Alert(string kind, decimal? percent) => new(c.Symbol, kind, c.Owned, quote?.Price, percent, null, null, null);

            // 1. A serious filing
            var filing = c.IsStock ? CompanyFilings.ForAlert(c.Filings, today) : null;
            var serious = filing != null && CompanyFilings.Weight(filing) == CompanyFilings.Serious;
            if (serious)
            {
                yield return (1, Alert(AlertKinds.Filing, change) with { Filing = filing });
            }

            // 2. A new 52-week high or low
            if (quote != null && c.Metric is { } metric)
            {
                if (quote.High is decimal high && high > 0 && metric.High52 is decimal high52 && high52 > 0 && high >= high52)
                {
                    yield return (2, Alert(AlertKinds.NewHigh, change));
                }
                else if (!c.SplitToday && quote.Low is decimal low && low > 0 && metric.Low52 is decimal low52 && low52 > 0 && low <= low52)
                {
                    yield return (2, Alert(AlertKinds.NewLow, change));
                }
            }

            // 3. Reported earnings this past week
            if (c.IsStock && c.Earnings?.Where(e => e.EpsActual != null && e.Date <= today && e.Date >= today.AddDays(-ReportedWithinDays))
                    .OrderByDescending(e => e.Date).FirstOrDefault() is { } report)
            {
                yield return (3, new AlertModel(c.Symbol, AlertKinds.Reported, c.Owned, quote?.Price, change, report.EpsActual, report.EpsEstimate, report.Date)
                {
                    RevenueActual = report.RevenueActual,
                    RevenueExpected = report.RevenueEstimate,
                });
            }

            // 4. Another filing worth a line
            if (filing != null && !serious)
            {
                yield return (4, Alert(AlertKinds.Filing, change) with { Filing = filing });
            }

            // 5. Near the 52-week high
            if (quote != null && c.Metric?.High52 is decimal yearHigh && yearHigh > 0)
            {
                var high = Math.Max(yearHigh, quote.High ?? 0);
                var below = (high - quote.Price) / high * 100m;
                if (below >= 0 && below < NearHighPercent) yield return (5, Alert(AlertKinds.NearHigh, Round2(below)));
            }

            // 6. A big move against the market
            if (change is decimal moved && spyPercent is decimal market
                && Math.Abs(moved) > BigMoveTimesMarket * Math.Abs(market) && Math.Abs(moved) >= BigMoveAtLeast)
            {
                yield return (6, Alert(AlertKinds.BigMove, moved));
            }
        }

        private static decimal? Round2(decimal? value) => value is decimal v ? Math.Round(v, 2, MidpointRounding.AwayFromZero) : null;
    }
}
