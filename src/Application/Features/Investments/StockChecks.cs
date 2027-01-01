using System.Globalization;
using System.Text.Json;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;

namespace Elysian.Application.Features.Investments
{
    /// <summary>The checks code can run on a stock for its owner</summary>
    public static class StockCheckKinds
    {
        public const string PriceBelow = "price_below", PriceAbove = "price_above", RevenueGrowthBelow = "revenue_growth_below",
            GrossMarginBelow = "gross_margin_below", OperatingMarginBelow = "operating_margin_below", WarningFiling = "warning_filing";

        public static readonly IReadOnlyList<string> All = [PriceBelow, PriceAbove, RevenueGrowthBelow, GrossMarginBelow, OperatingMarginBelow, WarningFiling];

        public static bool IsPrice(string kind) => kind is PriceBelow or PriceAbove;
        public static bool IsFigure(string kind) => kind is RevenueGrowthBelow or GrossMarginBelow or OperatingMarginBelow;
    }

    public static class StockCheckStates
    {
        /// <summary>Missing data is <see cref="NotKnown"/>, never <see cref="NotMet"/></summary>
        public const string Met = "met", NotMet = "not_met", NotKnown = "not_known";
    }

    /// <summary>A check as saved</summary>
    /// <param name="Id">Kept through edits that leave the check alone, so it isn't told twice</param>
    /// <param name="Value">A price in the share units of <paramref name="SetOn"/>, or a percent; null for a filing check</param>
    /// <param name="SetOn">The New York day it was set</param>
    public sealed record StockCheck(string Id, string Kind, decimal? Value, DateOnly SetOn);

    /// <summary>What a check says now</summary>
    /// <param name="Value">The level in today's share units</param>
    /// <param name="Since">The day it was first known to be met, this time round</param>
    /// <param name="Event">What makes this time different from the last, for a check told once an event; null for a price, which goes by its day</param>
    public sealed record StockCheckResult(StockCheck Check, decimal? Value, string State, string Detail, DateOnly? Since = null, string? Event = null);

    /// <summary>
    /// Whether a person's own checks on a stock are met, from what is saved. Pure. A check it can't answer is not known.
    /// </summary>
    public static class StockChecks
    {
        public const int Most = 5;

        /// <summary>A last close older than this many market days says nothing about now</summary>
        public const int StaleCloseMarketDays = 5;

        /// <summary>Newest quarter older than this: the company stopped reporting it, or its filing is late</summary>
        public const int StaleQuarterDays = 200;

        /// <summary>A quarter's report is public by about this long after it ended. Later filings repeat a quarter, so their dates don't say when it was first known.</summary>
        private const int ReportedWithinDays = 60;

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        public static string Serialize(IEnumerable<StockCheck> checks) => JsonSerializer.Serialize(checks, Json);
        public static List<StockCheck> Parse(string json) => JsonSerializer.Deserialize<List<StockCheck>>(json, Json) ?? [];

        /// <summary>The level in today's share units: a 4-for-1 split since it was set makes $200 into $50</summary>
        public static decimal? ValueNow(StockCheck check, IEnumerable<SplitFound> splits)
        {
            if (check.Value is not decimal value || !StockCheckKinds.IsPrice(check.Kind)) return check.Value;
            var factor = splits.Where(s => s.Date > check.SetOn && s.Factor > 0).Aggregate(1m, (f, s) => f * s.Factor);
            return Math.Round(value / factor, 4, MidpointRounding.AwayFromZero);
        }

        public static string Words(string kind, decimal? value) => kind switch
        {
            StockCheckKinds.PriceBelow => $"The price closes below {Price(value)}",
            StockCheckKinds.PriceAbove => $"The price closes above {Price(value)}",
            StockCheckKinds.RevenueGrowthBelow => $"Revenue growth on a year ago falls below {Percent(value)}",
            StockCheckKinds.GrossMarginBelow => $"Gross margin falls below {Percent(value)}",
            StockCheckKinds.OperatingMarginBelow => $"Operating margin falls below {Percent(value)}",
            _ => "The company files an 8-K with a warning: bankruptcy, results that can't be relied on, a delisting or a cyber incident",
        };

        public static StockCheckResult ByPrice(StockCheck check, PriceHistory history, DateOnly today)
        {
            var value = ValueNow(check, history.Splits);
            var closes = InvestmentStock.Closes(history).Closes;
            if (closes.Count == 0) return new(check, value, StockCheckStates.NotKnown, "No closing price is saved yet.");
            var last = closes[^1];
            if (MarketCalendar.MarketDaysBetween(last.Date, today) > StaleCloseMarketDays)
            {
                return new(check, value, StockCheckStates.NotKnown, $"The last closing price saved is from {Day(last.Date)}.");
            }
            bool Met(decimal close) => check.Kind == StockCheckKinds.PriceBelow ? close < value : close > value;
            var detail = $"Closed at {Price(last.Close)} on {Day(last.Date)}.";
            if (!Met(last.Close)) return new(check, value, StockCheckStates.NotMet, detail);
            var since = last.Date;
            for (var i = closes.Count - 2; i >= 0 && Met(closes[i].Close); i--) since = closes[i].Date;
            return new(check, value, StockCheckStates.Met, detail, since);
        }

        /// <param name="figures">Quarters; null when they couldn't be read</param>
        public static StockCheckResult ByFigures(StockCheck check, CompanyFiguresModel? figures, DateOnly today)
        {
            StockCheckResult Unknown(string why) => new(check, check.Value, StockCheckStates.NotKnown, why);
            if (figures == null) return Unknown("The SEC's figures couldn't be read just now.");
            if (!figures.Listed) return Unknown("The SEC has no reports for it: a fund, or a company that doesn't file in the US.");
            var (key, name) = check.Kind switch
            {
                StockCheckKinds.RevenueGrowthBelow => ("revenue", "Revenue growth"),
                StockCheckKinds.GrossMarginBelow => ("gross_margin", "Gross margin"),
                _ => ("operating_margin", "Operating margin"),
            };
            if (figures.Waiting.Count > 0) return Unknown("The SEC's figures couldn't be read just now.");
            var quarters = (figures.Figures.FirstOrDefault(f => f.Key == key)?.Periods ?? [])
                .Select(p => (p.End, p.Filed, Value: key == "revenue" ? p.ChangeFromYearBefore : p.Value)).OrderBy(p => p.End).ToList();
            if (quarters.Count == 0) return Unknown($"Its reports don't give a {name.ToLowerInvariant()}.");
            var last = quarters[^1];
            if (last.End < today.AddDays(-StaleQuarterDays)) return Unknown($"The newest quarter reported ended {Day(last.End, true)}.");
            if (last.Value is not decimal now) return Unknown("There's no quarter a year earlier to compare with.");
            var detail = $"{name} was {Percent(now)} in the quarter that ended {Day(last.End, true)}.";
            if (now >= check.Value) return new(check, check.Value, StockCheckStates.NotMet, detail);

            var first = last;
            for (var i = quarters.Count - 2; i >= 0 && quarters[i].Value < check.Value; i--) first = quarters[i];
            var by = first.End.AddDays(ReportedWithinDays);
            return new(check, check.Value, StockCheckStates.Met, detail, first.Filed < by ? first.Filed : by, Iso(first.End));
        }

        /// <param name="filings">The company's 8-Ks; null when they couldn't be read</param>
        public static StockCheckResult ByFilings(StockCheck check, IReadOnlyList<CompanyFiling>? filings, DateOnly today)
        {
            if (filings == null) return new(check, null, StockCheckStates.NotKnown, "Its filings couldn't be read just now.");
            var from = check.SetOn > today.AddDays(-CompanyFilings.PageDays) ? check.SetOn : today.AddDays(-CompanyFilings.PageDays);
            var warning = filings.Where(f => f.FiledOn >= from && f.FiledOn <= today && f.Items.Any(SignalContextRules.WarningItems.Contains))
                .OrderByDescending(f => f.FiledOn).ThenBy(f => f.Url, StringComparer.Ordinal).FirstOrDefault();
            if (warning == null) return new(check, null, StockCheckStates.NotMet, $"No warning filed since {Day(from)}.");
            var said = CompanyFilings.Items.First(i => SignalContextRules.WarningItems.Contains(i.Code) && warning.Items.Contains(i.Code)).Text;
            return new(check, null, StockCheckStates.Met, $"An 8-K on {Day(warning.FiledOn)} says the company {said}.", warning.FiledOn, Iso(warning.FiledOn));
        }

        /// <summary>
        /// The checks to save: one the person left as it was keeps its id and the day it was set; the rest are new today.
        /// </summary>
        /// <param name="asked">Levels as the page shows them, in today's share units</param>
        public static List<StockCheck> Merge(IEnumerable<(string Kind, decimal? Value)> asked, IReadOnlyList<StockCheck> before, IReadOnlyList<SplitFound> splits, DateOnly today)
        {
            var left = before.ToList();
            return [.. asked.Select(a =>
            {
                var value = a.Kind == StockCheckKinds.WarningFiling ? null : a.Value;
                var same = left.FirstOrDefault(c => c.Kind == a.Kind && ValueNow(c, splits) == value);
                if (same != null) left.Remove(same);
                return same ?? new StockCheck(Guid.NewGuid().ToString("N")[..8], a.Kind, value, today);
            })];
        }

        public static string Day(DateOnly day, bool year = false) => day.ToString(year ? "MMM d, yyyy" : "MMM d", CultureInfo.InvariantCulture);
        private static string Iso(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        private static string Price(decimal? value) => value is decimal v ? $"${v.ToString("#,##0.00##", CultureInfo.InvariantCulture)}" : "";
        private static string Percent(decimal? value) => $"{value?.ToString("0.##", CultureInfo.InvariantCulture)}%";
    }
}
