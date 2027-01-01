using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.Investments
{
    /// <summary>The report a preview is about</summary>
    /// <param name="Result">Set once results are seen</param>
    public sealed record PreviewReport(string Stage, DateOnly ReportOn, string? When, MarketEarningsResult? Result);

    /// <summary>
    /// The earnings preview's rules (robsmitha.com docs/market-daily-plan.md, Release 3). Pure. A past move is a size: it
    /// says nothing about which way the next one goes.
    /// </summary>
    public static class EarningsPreview
    {
        public const int DaysBefore = 14;
        public const int MarketDaysAfter = 5;

        /// <summary>Under this many past results, they are listed and there is no usual move</summary>
        public const int Enough = 4;

        /// <summary>The report to show today: one just out, else one that is due, else the next one within two weeks</summary>
        /// <param name="next">The calendar's next report</param>
        public static PreviewReport? Report(IReadOnlyList<MarketEarningsResult> results, IReadOnlyList<MarketEarningsEstimate> estimates, NextReportModel? next, DateOnly today)
        {
            bool Recent(DateOnly day) => day <= today && MarketCalendar.MarketDaysBetween(day, today) <= MarketDaysAfter;
            if (Releases(results).LastOrDefault(r => Recent(r.ReportedOn)) is { } result) return new(PreviewStages.After, result.ReportedOn, result.When, result);

            var newest = estimates.OrderByDescending(e => e.SeenOn).ThenByDescending(e => e.SavedAt).ToList();
            // Due lately with no results seen, unless its date has since moved to a later day
            var due = newest.FirstOrDefault(e => Recent(e.ReportDate) && EarningsFacts.Current(newest, e.ReportDate) == e);
            if (due != null && !results.Any(r => EarningsFacts.SameReport(r.ReportedOn, due.ReportDate)) && !(next != null && EarningsFacts.SameReport(next.Date, due.ReportDate)))
            {
                return new(PreviewStages.Due, due.ReportDate, due.Hour, null);
            }
            if (next == null || next.Date > today.AddDays(DaysBefore)) return null;
            return new(next.Date <= today ? PreviewStages.Due : PreviewStages.Before, next.Date, next.Hour, null);
        }

        /// <summary>One result a quarter, oldest first: of two close together (an early announcement, then the results), the one with earnings, else the later</summary>
        public static List<MarketEarningsResult> Releases(IEnumerable<MarketEarningsResult> results)
        {
            var kept = new List<MarketEarningsResult>();
            foreach (var r in results.OrderBy(r => r.ReportedOn))
            {
                if (kept.Count > 0 && EarningsFacts.SameReport(kept[^1].ReportedOn, r.ReportedOn))
                {
                    if (kept[^1].EpsActual == null || r.EpsActual != null) kept[^1] = r;
                    continue;
                }
                kept.Add(r);
            }
            return kept;
        }

        /// <summary>What was expected of the report before it came out, first and last seen</summary>
        public static (MarketEarningsEstimate? First, MarketEarningsEstimate? Last) Expected(IEnumerable<MarketEarningsEstimate> estimates, PreviewReport report)
        {
            var rows = estimates.Where(e => EarningsFacts.SameReport(e.ReportDate, report.ReportOn) && (report.Result == null || e.SeenOn <= report.ReportOn))
                .OrderBy(e => e.SeenOn).ThenBy(e => e.SavedAt).ToList();
            return (rows.FirstOrDefault(), rows.LastOrDefault());
        }

        /// <summary>The change over the first day of trading on a result; null when a close on either day isn't saved</summary>
        /// <param name="closes">Adjusted for splits, oldest first</param>
        public static (DateOnly Day, decimal Percent)? Reaction(MarketEarningsResult result, IReadOnlyDictionary<DateOnly, decimal> closes)
        {
            if (ResultTimes.ReactionDay(result.ReportedOn, result.When) is not DateOnly day) return null;
            // The close before by the calendar, not the last one saved: a missing day would join two days' moves
            return closes.TryGetValue(day, out var after) && closes.TryGetValue(MarketCalendar.PreviousMarketDay(day), out var before) && before > 0
                ? (day, Percent(before, after)) : null;
        }

        /// <param name="before">Results on or after this day are left out: the one the preview is about</param>
        public static ResultMovesModel Moves(IEnumerable<MarketEarningsResult> results, IReadOnlyList<CloseModel> closes, DateOnly before)
        {
            var byDay = closes.ToDictionary(c => c.Date, c => c.Close);
            var past = Releases(results).Where(r => r.ReportedOn < before).ToList();
            var known = past.Where(r => ResultTimes.ReactionDay(r.ReportedOn, r.When) != null).ToList();
            var moves = known.Select(r => (Result: r, Move: Reaction(r, byDay))).Where(x => x.Move != null)
                .Select(x => new ResultMoveModel(x.Result.ReportedOn, x.Result.When!, x.Move!.Value.Day, x.Move.Value.Percent)).OrderByDescending(m => m.ReportedOn).ToList();
            var sizes = moves.Select(m => Math.Abs(m.MovePercent)).ToList();
            var enough = sizes.Count >= Enough;

            var resultDays = moves.Select(m => m.TradedOn).ToHashSet();
            var ordinary = new List<decimal>();
            foreach (var close in closes.Where(c => c.Date >= before.AddYears(-1) && c.Date < before && !resultDays.Contains(c.Date)))
            {
                if (byDay.TryGetValue(MarketCalendar.PreviousMarketDay(close.Date), out var previous) && previous > 0) ordinary.Add(Math.Abs(Percent(previous, close.Close)));
            }
            return new ResultMovesModel(moves, enough ? Middle(sizes) : null, enough ? sizes.Min() : null, enough ? sizes.Max() : null,
                ordinary.Count >= 60 ? Middle(ordinary) : null, past.Count - known.Count, known.Count - moves.Count, Enough);
        }

        public static List<BusinessQuarterModel> Business(CompanyFiguresModel figures)
        {
            IReadOnlyList<FigurePeriodModel> Of(string key) => figures.Figures.FirstOrDefault(f => f.Key == key)?.Periods ?? [];
            decimal? At(string key, DateOnly end) => Of(key).FirstOrDefault(p => Math.Abs(p.End.DayNumber - end.DayNumber) <= 3)?.Value;
            return [.. Of("revenue").OrderByDescending(p => p.End).Take(4)
                .Select(p => new BusinessQuarterModel(p.End, p.Value, p.ChangeFromYearBefore, At("gross_margin", p.End), At("operating_margin", p.End)))];
        }

        private static decimal Percent(decimal from, decimal to) => Math.Round((to - from) / from * 100, 1, MidpointRounding.AwayFromZero);

        private static decimal Middle(List<decimal> values)
        {
            var sorted = values.Order().ToList();
            var half = sorted.Count / 2;
            return Math.Round(sorted.Count % 2 == 1 ? sorted[half] : (sorted[half - 1] + sorted[half]) / 2, 1, MidpointRounding.AwayFromZero);
        }
    }
}
