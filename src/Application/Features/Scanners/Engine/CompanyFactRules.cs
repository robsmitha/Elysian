using System.Globalization;
using Elysian.Application.Features.Investments;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.Scanners.Engine
{
    /// <summary>
    /// Short interest and company quality beside a signal (robsmitha.com docs/market-daily-plan.md, Release 4). Pure, and
    /// each fact carries the day it became public, so the same rules can be run for a past day: nothing made public on or
    /// after the firing day is used. The levels were chosen before any result was seen; changing one means a new
    /// <see cref="QualityVersion"/>, never a change to rows already saved.
    /// </summary>
    public static class CompanyFactRules
    {
        public const int QualityVersion = 1;

        // ---- Short interest

        /// <summary>Days of usual volume it would take to buy back every share sold short</summary>
        public const decimal ManyDaysToCover = 5;

        /// <summary>A report settled longer ago than this says nothing about now</summary>
        public const int ShortInterestFreshDays = 30;

        public const string ShortSource = "FINRA short interest, from Massive";

        /// <summary>Never a point in a signal's favour: a crowded short can be right</summary>
        public static ContextRow? ShortInterest(bool up, DateOnly firedOn, IEnumerable<MarketShortInterest> reports)
        {
            var known = reports.Where(r => ShortInterestRules.KnownOn(r) < firedOn).OrderByDescending(r => r.SettlementDate).Take(2).ToList();
            if (known.Count == 0 || known[0].SettlementDate < firedOn.AddDays(-ShortInterestFreshDays) || known[0].DaysToCover is not decimal cover) return null;
            var before = known.Count > 1 ? known[1].DaysToCover : null;
            var line = $"Shares sold short came to {Days(cover)} of its usual volume as of {ScannerWords.Date(known[0].SettlementDate)}"
                + (before is decimal b ? $", {(cover > b ? "up from" : cover < b ? "down from" : "the same as")} {Days(b)} in the report before." : ".");
            return new ContextRow(ContextKinds.ShortInterest, up && cover >= ManyDaysToCover && cover > before ? Stances.Contradicts : Stances.Neutral,
                line, ShortSource, known[0].SettlementDate, false);
        }

        private static string Days(decimal days) => $"{days.ToString("0.0", CultureInfo.InvariantCulture)} days";

        // ---- Company quality

        public const int MarksAgainst = 3;
        public const int ReadableToSupport = 4;
        public const int ReadableToSay = 3;
        public const int Checks = 5;

        /// <summary>A newest quarter older than this isn't news about the company now</summary>
        public const int FreshDays = 200;

        /// <summary>A share count that changed this much with no split known is a split or a merger we don't know of, not new shares sold</summary>
        private const decimal UnexplainedShareChange = 40;

        public static readonly string QualitySource = $"SEC 10-K and 10-Q, quality checks v{QualityVersion}";

        private static readonly string[] Figures = ["revenue", "gross_profit", "net_income", "operating_cash_flow", "shares"];

        /// <summary>Every SEC tag the checks read</summary>
        public static readonly IReadOnlyList<string> Concepts = [.. Figures.SelectMany(f => CompanyFigures.Find(f)!.Tags).Select(t => t.Key)];

        /// <param name="Mark">True counts against the company; null when it couldn't be read</param>
        public sealed record QualityCheck(string Name, bool? Mark);

        public static (IReadOnlyList<QualityCheck> Checks, DateOnly? NewestFiled) Quality(DateOnly firedOn, IReadOnlyDictionary<string, IReadOnlyList<ConceptFact>> concepts,
            IReadOnlyList<SplitFound> splits)
        {
            var known = concepts.ToDictionary(c => c.Key, c => KnownBefore(c.Value, firedOn));
            List<FigurePeriod> Quarters(string figure) => FigureMath.Series(CompanyFigures.Find(figure)!, known, FigureMath.Quarters, FigureMath.MaxPeriods).Periods;
            var read = new List<FigurePeriod>();
            FigurePeriod? Newest(List<FigurePeriod> periods)
            {
                if (periods.Count == 0 || periods[^1].End < firedOn.AddDays(-FreshDays)) return null;
                read.Add(periods[^1]);
                return periods[^1];
            }
            FigurePeriod? YearBefore(List<FigurePeriod> periods, FigurePeriod newest) =>
                periods.Where(p => Math.Abs(p.End.DayNumber - newest.End.AddYears(-1).DayNumber) <= 10).FirstOrDefault();
            // Four quarters in a row, ending with the newest
            decimal? LastFour(List<FigurePeriod> periods)
            {
                if (Newest(periods) == null || periods.Count < 4) return null;
                var four = periods.TakeLast(4).ToList();
                return four[3].End.DayNumber - four[0].End.DayNumber is >= 260 and <= 290 ? four.Sum(p => p.Value) : null;
            }

            var revenue = Quarters("revenue");
            bool? sales = Newest(revenue) is { ChangeFromYearBefore: decimal growth } ? growth < 0 : null;

            var margins = FigureMath.Margin(Quarters("gross_profit"), revenue, "");
            bool? margin = Newest(margins) is { } now && YearBefore(margins, now) is { } then ? now.Value - then.Value <= -1 : null;

            var cash = LastFour(Quarters("operating_cash_flow"));
            var income = LastFour(Quarters("net_income"));
            bool? burning = cash == null ? null : cash < 0;
            bool? unbacked = cash == null || income == null ? null : income > 0 && cash < income;

            var counts = Quarters("shares");
            bool? diluted = null;
            // Counts are given on the day of each report's cover, so a year before is within a month and a half
            if (Newest(counts) is { } shares && counts.Where(p => Math.Abs(p.End.DayNumber - shares.End.AddYears(-1).DayNumber) <= 45)
                .OrderBy(p => Math.Abs(p.End.DayNumber - shares.End.AddYears(-1).DayNumber)).FirstOrDefault() is { Value: > 0 } year)
            {
                var factor = splits.Where(s => s.Date > year.End && s.Date <= shares.End && s.Factor > 0).Aggregate(1m, (f, s) => f * s.Factor);
                var change = (shares.Value / (year.Value * factor) - 1) * 100;
                diluted = Math.Abs(change) >= UnexplainedShareChange ? null : change >= 3;
            }

            return ([
                new("sales were lower than a year earlier", sales),
                new("gross margin fell a point or more in a year", margin),
                new("operations used more cash than they brought in over four quarters", burning),
                new("reported earnings weren't matched by cash over four quarters", unbacked),
                new("the share count grew 3% or more in a year", diluted),
            ], read.Count == 0 ? null : read.Max(p => p.Filed));
        }

        public static ContextRow? QualityRow(bool up, DateOnly firedOn, IReadOnlyDictionary<string, IReadOnlyList<ConceptFact>> concepts, IReadOnlyList<SplitFound> splits)
        {
            var (checks, filed) = Quality(firedOn, concepts, splits);
            var readable = checks.Count(c => c.Mark != null);
            // Nothing filed at all (a foreign company, one just listed): nothing to say
            if (readable == 0) return null;
            if (readable < ReadableToSay)
            {
                return new ContextRow(ContextKinds.Quality, Stances.Neutral,
                    $"Only {readable} of {Checks} company checks could be read from its reports, too few to say anything. That is common for banks and insurers.", QualitySource, filed, false);
            }
            var marks = checks.Where(c => c.Mark == true).Select(c => c.Name).ToList();
            var line = marks.Count == 0 ? $"None of the {readable} company checks that could be read counted against it."
                : $"{marks.Count} of the {readable} company checks that could be read counted against it: {string.Join("; ", marks)}.";
            var stance = !up ? Stances.Neutral : marks.Count >= MarksAgainst ? Stances.Contradicts
                : marks.Count == 0 && readable >= ReadableToSupport ? Stances.Supports : Stances.Neutral;
            return new ContextRow(ContextKinds.Quality, stance, line, QualitySource, filed, false);
        }

        /// <summary>What had been filed before the day, each period as first reported: a correction made later wasn't known then</summary>
        public static IReadOnlyList<ConceptFact> KnownBefore(IReadOnlyList<ConceptFact> facts, DateOnly day) =>
            [.. facts.Where(f => f.Filed < day).GroupBy(f => (f.Unit, f.Start, f.End)).Select(g => g.OrderBy(f => f.Filed).ThenBy(f => f.Accession, StringComparer.Ordinal).First())];
    }

    /// <summary>
    /// A stock's results dates as a rule about them needs them on a past day (docs/market-daily-plan.md, Release 4). Days
    /// the saved dates don't reach are not known, so the rule skips them and says so.
    /// </summary>
    public sealed class PastResults
    {
        /// <summary>A company reports every quarter: a longer gap has a missing report in it</summary>
        private const int LongestGapDays = 130;

        private readonly List<(DateOnly Day, string? When)> dates;

        /// <param name="next">The next report expected, for days near today</param>
        public PastResults(IEnumerable<MarketEarningsResult> results, MarketEarningsEstimate? next)
        {
            dates = [.. EarningsPreview.Releases(results).Select(r => (r.ReportedOn, r.When))];
            if (next != null && (dates.Count == 0 || !EarningsFacts.SameReport(dates[^1].Day, next.ReportDate)) && (dates.Count == 0 || next.ReportDate > dates[^1].Day))
            {
                dates.Add((next.ReportDate, next.Hour));
            }
        }

        public SymbolFacts At(DateOnly day)
        {
            var last = dates.FindLastIndex(d => d.Day <= day);
            if (last < 0) return new SymbolFacts(null, null);
            var since = day.DayNumber - dates[last].Day.DayNumber;
            var reaches = since <= EarningsFacts.SameReportDays
                || (last + 1 < dates.Count && dates[last + 1].Day.DayNumber - dates[last].Day.DayNumber <= LongestGapDays);
            if (!reaches) return new SymbolFacts(null, null);
            // The report before, the newest, and the one expected next: a later one wasn't on anyone's calendar that day
            var near = dates.Take(last + 2).TakeLast(last + 1 < dates.Count ? 3 : 2).ToList();
            return new SymbolFacts([.. near.Select(d => d.Day)], null, [.. near.SelectMany(FirstDays).Distinct().Order()]);
        }

        private static IEnumerable<DateOnly> FirstDays((DateOnly Day, string? When) result) =>
            ResultTimes.ReactionDay(result.Day, result.When) is DateOnly day ? [day]
                : [ResultTimes.ReactionDay(result.Day, ResultTimes.BeforeOpen)!.Value, ResultTimes.ReactionDay(result.Day, ResultTimes.AfterClose)!.Value];
    }
}
