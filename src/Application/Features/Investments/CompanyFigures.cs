using System.Globalization;
using Elysian.Application.Interfaces;

namespace Elysian.Application.Features.Investments
{
    /// <summary>A place the SEC keeps a figure: "us-gaap" and "Revenues"</summary>
    /// <param name="Label">What this tag measures when it isn't quite the figure's own label</param>
    public sealed record ConceptTag(string Taxonomy, string Tag, string? Label = null)
    {
        public string Key => $"{Taxonomy}:{Tag}";
    }

    /// <summary>A company figure and where its filings report it</summary>
    /// <param name="Instant">A balance on a date (cash, debt, shares) rather than a total over a period</param>
    /// <param name="Unit">The SEC's unit: "USD", "shares" or "USD/shares"</param>
    /// <param name="Tags">Tried in order; the one with the newest period is read</param>
    /// <param name="Merge">The tags are one idea written different ways over the years: a period the read tag lacks comes from the others</param>
    /// <param name="Additive">Quarters add up to the year, so a quarter can be worked out from two totals (not earnings per share)</param>
    public sealed record FigureDefinition(string Key, string Label, bool Instant, string Unit, IReadOnlyList<ConceptTag> Tags, bool Merge = false,
        bool Additive = true);

    /// <summary>
    /// The company figures the assistant reads from SEC filings (robsmitha.com docs/markets-assistant-review.md, Phase 3),
    /// and where each is kept. Revenue alone has three common tags: companies moved from SalesRevenueNet to
    /// RevenueFromContractWithCustomerExcludingAssessedTax in 2018, and some use Revenues throughout.
    /// </summary>
    public static class CompanyFigures
    {
        public const string Usd = "USD", Shares = "shares", UsdPerShare = "USD/shares";
        private const string Gaap = "us-gaap", Dei = "dei";

        public static readonly IReadOnlyList<FigureDefinition> All =
        [
            new("revenue", "Revenue", false, Usd,
                [new(Gaap, "Revenues"), new(Gaap, "RevenueFromContractWithCustomerExcludingAssessedTax"), new(Gaap, "SalesRevenueNet")], Merge: true),
            new("gross_profit", "Gross profit", false, Usd, [new(Gaap, "GrossProfit")]),
            new("operating_income", "Operating income", false, Usd, [new(Gaap, "OperatingIncomeLoss")]),
            new("net_income", "Net income", false, Usd,
                [new(Gaap, "NetIncomeLoss"), new(Gaap, "ProfitLoss", "Net income, including the part that belongs to minority owners")]),
            // Year to date in every 10-Q: quarters are worked out from two totals
            new("operating_cash_flow", "Cash from operations", false, Usd,
                [new(Gaap, "NetCashProvidedByUsedInOperatingActivities"),
                 new(Gaap, "NetCashProvidedByUsedInOperatingActivitiesContinuingOperations", "Cash from continuing operations")]),
            new("eps", "Earnings per share, diluted", false, UsdPerShare,
                [new(Gaap, "EarningsPerShareDiluted"), new(Gaap, "EarningsPerShareBasic", "Earnings per share, basic")], Additive: false),
            new("rd", "Research and development", false, Usd,
                [new(Gaap, "ResearchAndDevelopmentExpense"), new(Gaap, "ResearchAndDevelopmentExpenseExcludingAcquiredInProcessCost")]),
            new("capex", "Capital spending (property and equipment bought)", false, Usd,
                [new(Gaap, "PaymentsToAcquirePropertyPlantAndEquipment"), new(Gaap, "PaymentsToAcquireProductiveAssets", "Capital spending (productive assets bought)")]),
            new("buybacks", "Stock bought back", false, Usd,
                [new(Gaap, "PaymentsForRepurchaseOfCommonStock"), new(Gaap, "PaymentsForRepurchaseOfEquity")]),
            new("dividends_paid", "Dividends paid", false, Usd,
                [new(Gaap, "PaymentsOfDividendsCommonStock"), new(Gaap, "PaymentsOfDividends")]),
            new("cash", "Cash and cash equivalents", true, Usd,
                [new(Gaap, "CashAndCashEquivalentsAtCarryingValue"),
                 new(Gaap, "CashCashEquivalentsRestrictedCashAndRestrictedCashEquivalents", "Cash and cash equivalents, with restricted cash")]),
            new("debt", "Long-term debt, with the part due within a year", true, Usd,
                [new(Gaap, "LongTermDebt"), new(Gaap, "LongTermDebtNoncurrent", "Long-term debt, not counting the part due within a year")]),
            new("shares", "Shares outstanding", true, Shares,
                [new(Dei, "EntityCommonStockSharesOutstanding", "Shares outstanding, from the report's cover"),
                 new(Gaap, "CommonStockSharesOutstanding", "Shares outstanding, at the period's end")]),
        ];

        public static readonly IReadOnlyList<string> Keys = [.. All.Select(f => f.Key)];

        public static FigureDefinition? Find(string key) => All.FirstOrDefault(f => f.Key == key?.Trim().ToLowerInvariant());

        /// <summary>A profit figure that has a margin, when revenue is read beside it</summary>
        public static readonly IReadOnlyDictionary<string, string> Margins = new Dictionary<string, string>
        {
            ["gross_profit"] = "Gross margin",
            ["operating_income"] = "Operating margin",
            ["net_income"] = "Net margin",
        };

        /// <summary>The filing's index page on sec.gov, or null when the accession number isn't one</summary>
        public static string? FilingUrl(long cik, string accession)
        {
            var folder = accession.Replace("-", "");
            if (folder.Length != 18 || !folder.All(char.IsAsciiDigit) || accession.Length > 20) return null;
            return $"https://www.sec.gov/Archives/edgar/data/{cik.ToString(CultureInfo.InvariantCulture)}/{folder}/{accession}-index.htm";
        }
    }

    /// <summary>One period of a figure</summary>
    /// <param name="Start">The period's first day; null for a balance</param>
    /// <param name="WorkedOut">How a quarter no filing gives was worked out from two that do ("the 12 months to … less the 9 months to …")</param>
    /// <param name="FirstReported">The value first reported for the period, when a later filing changed it</param>
    /// <param name="ChangeFromYearBefore">In percent, against the same period a year earlier</param>
    public sealed record FigurePeriod(DateOnly? Start, DateOnly End, decimal Value, string Form, DateOnly Filed, string Accession,
        string? WorkedOut = null, decimal? FirstReported = null, DateOnly? FirstFiled = null, string? FirstForm = null, decimal? ChangeFromYearBefore = null);

    /// <summary>Which tag was read, and its periods, newest last</summary>
    public sealed record FigureSeries(ConceptTag? Tag, bool Merged, List<FigurePeriod> Periods);

    /// <summary>
    /// Company figures by quarter or year from the values filings reported. Pure, so it's tested on its own:
    /// - a period reported again in a later filing takes the newest value, and keeps the first when it differs;
    /// - a quarter no filing gives (a 10-K has only the year; cash flows in a 10-Q are year to date) is the longer
    ///   total less the one before it, and says so;
    /// - a balance belongs to the date a filing is about, its latest date.
    /// </summary>
    public static class FigureMath
    {
        public const string Quarters = "quarters", Years = "years";
        public const int MaxPeriods = 8;

        /// <summary>A period read from two filings this far apart in days counts as the same period</summary>
        private const int SameEndDays = 3;

        private static int Days(FigurePeriod p) => p.Start is DateOnly s ? p.End.DayNumber - s.DayNumber + 1 : 0;
        private static bool IsQuarter(FigurePeriod p) => Days(p) is >= 80 and <= 100;
        private static bool IsYear(FigurePeriod p) => Days(p) is >= 350 and <= 380;
        private static int Months(FigurePeriod p) => (int)Math.Round(Days(p) / 30.44);

        /// <summary>The tag to read, the one with the newest period, its facts in the figure's unit, and for a merged figure the others' periods it lacks</summary>
        public static (ConceptTag? Tag, bool Merged, List<ConceptFact> Facts) Choose(FigureDefinition figure, IReadOnlyDictionary<string, IReadOnlyList<ConceptFact>> byTag)
        {
            var withData = figure.Tags
                .Select((t, i) => (Tag: t, Order: i, Facts: byTag.TryGetValue(t.Key, out var f)
                    ? f.Where(x => x.Unit == figure.Unit && (x.Start == null) == figure.Instant).ToList() : []))
                .Where(x => x.Facts.Count > 0)
                .ToList();
            if (withData.Count == 0) return (null, false, []);

            var main = withData.OrderByDescending(x => x.Facts.Max(f => f.End)).ThenBy(x => x.Order).First();
            if (!figure.Merge) return (main.Tag, false, main.Facts);

            var facts = main.Facts.ToList();
            var have = facts.Select(f => (f.Start, f.End)).ToHashSet();
            var merged = false;
            foreach (var other in withData.Where(x => x.Tag != main.Tag).OrderBy(x => x.Order))
            {
                foreach (var f in other.Facts.Where(f => !have.Contains((f.Start, f.End))))
                {
                    facts.Add(f);
                    merged = true;
                }
                have.UnionWith(other.Facts.Select(f => (f.Start, f.End)));
            }
            return (main.Tag, merged, facts);
        }

        /// <summary>Each period's newest value, keeping the first reported when a later filing changed it</summary>
        public static List<FigurePeriod> Latest(IEnumerable<ConceptFact> facts) =>
            [.. facts.GroupBy(f => (f.Start, f.End)).Select(g =>
            {
                var byFiling = g.OrderBy(f => f.Filed).ThenBy(f => f.Accession, StringComparer.Ordinal).ToList();
                var (first, last) = (byFiling[0], byFiling[^1]);
                var restated = first.Value != last.Value;
                return new FigurePeriod(last.Start, last.End, last.Value, last.Form, last.Filed, last.Accession,
                    FirstReported: restated ? first.Value : null, FirstFiled: restated ? first.Filed : null, FirstForm: restated ? first.Form : null);
            })];

        /// <summary>The figure's last <paramref name="count"/> quarters or years, each with its change from a year before</summary>
        public static FigureSeries Series(FigureDefinition figure, IReadOnlyDictionary<string, IReadOnlyList<ConceptFact>> byTag, string periods, int count)
        {
            var (tag, merged, facts) = Choose(figure, byTag);
            if (tag == null) return new FigureSeries(null, false, []);
            var all = figure.Instant ? Balances(facts, periods == Years)
                : periods == Years ? Distinct(Latest(facts).Where(IsYear))
                : QuarterList(Latest(facts), figure.Additive);
            var shown = all.TakeLast(Math.Clamp(count, 1, MaxPeriods)).Select(p => p with { ChangeFromYearBefore = ChangeFromYearBefore(p, all) }).ToList();
            return new FigureSeries(tag, merged, shown);
        }

        /// <summary>Discrete quarters, and the ones worked out from two totals that start on the same day</summary>
        public static List<FigurePeriod> QuarterList(List<FigurePeriod> latest, bool additive = true)
        {
            var quarters = latest.Where(IsQuarter).ToList();
            if (additive)
            {
                foreach (var longer in latest.Where(p => p.Start != null && Days(p) > 100).OrderBy(p => p.End))
                {
                    if (quarters.Any(q => Math.Abs(q.End.DayNumber - longer.End.DayNumber) <= SameEndDays)) continue;
                    var shorter = latest
                        .Where(p => p.Start == longer.Start && Days(p) >= 80 && longer.End.DayNumber - p.End.DayNumber is >= 80 and <= 100)
                        .OrderByDescending(p => p.Filed).FirstOrDefault();
                    if (shorter == null) continue;
                    quarters.Add(new FigurePeriod(shorter.End.AddDays(1), longer.End, longer.Value - shorter.Value, longer.Form, longer.Filed, longer.Accession,
                        WorkedOut: $"the {Months(longer)} months to {Day(longer.End)} less the {Months(shorter)} months to {Day(shorter.End)}"));
                }
            }
            return Distinct(quarters);
        }

        /// <summary>
        /// Balances on the dates the filings are about: each filing's latest date (its balance sheet, or for shares the
        /// cover's date). For years, only annual reports' dates.
        /// </summary>
        public static List<FigurePeriod> Balances(IReadOnlyList<ConceptFact> facts, bool yearsOnly)
        {
            var dates = facts.GroupBy(f => f.Accession)
                .Where(g => !yearsOnly || g.Any(f => f.Form.StartsWith("10-K", StringComparison.Ordinal)))
                .Select(g => g.Max(f => f.End)).ToHashSet();
            return Distinct(Latest(facts.Where(f => f.Start == null)).Where(p => dates.Contains(p.End)));
        }

        /// <summary>Oldest first, one a period: of two ending within a few days, the one a filing gave rather than worked out</summary>
        private static List<FigurePeriod> Distinct(IEnumerable<FigurePeriod> periods)
        {
            var kept = new List<FigurePeriod>();
            foreach (var p in periods.OrderBy(p => p.WorkedOut != null).ThenByDescending(p => p.Filed))
            {
                if (!kept.Any(k => Math.Abs(k.End.DayNumber - p.End.DayNumber) <= SameEndDays)) kept.Add(p);
            }
            return [.. kept.OrderBy(p => p.End)];
        }

        /// <summary>Against the same period a year earlier, in percent to one place; null without one, or from zero</summary>
        private static decimal? ChangeFromYearBefore(FigurePeriod p, List<FigurePeriod> all)
        {
            var target = p.End.AddYears(-1).DayNumber;
            var before = all.Where(q => Math.Abs(q.End.DayNumber - target) <= 10).OrderBy(q => Math.Abs(q.End.DayNumber - target)).FirstOrDefault();
            if (before == null || before.Value == 0) return null;
            return Math.Round((p.Value - before.Value) / Math.Abs(before.Value) * 100, 1, MidpointRounding.AwayFromZero);
        }

        /// <summary>A profit figure over revenue for the same period, in percent to one place</summary>
        public static List<FigurePeriod> Margin(List<FigurePeriod> profit, List<FigurePeriod> revenue, string how) =>
            [.. profit.Select(p => (p, r: revenue.FirstOrDefault(r => r.Start == p.Start && Math.Abs(r.End.DayNumber - p.End.DayNumber) <= SameEndDays)))
                .Where(x => x.r != null && x.r.Value != 0)
                .Select(x => new FigurePeriod(x.p.Start, x.p.End, Math.Round(x.p.Value / x.r!.Value * 100, 1, MidpointRounding.AwayFromZero),
                    x.p.Filed >= x.r.Filed ? x.p.Form : x.r.Form, x.p.Filed >= x.r.Filed ? x.p.Filed : x.r.Filed,
                    x.p.Filed >= x.r.Filed ? x.p.Accession : x.r.Accession, WorkedOut: how))];

        private static string Day(DateOnly d) => d.ToString("MMM d, yyyy", CultureInfo.InvariantCulture);
    }
}
