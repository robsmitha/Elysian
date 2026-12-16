using Elysian.Application.Interfaces;
using Elysian.Application.Features.Investments.Models;

namespace Elysian.Application.Features.Investments
{
    /// <summary>A cash dividend per share, already divided by every split after its ex-date, so it matches adjusted closes</summary>
    public record AdjustedDividend(DateOnly ExDate, decimal Amount);

    /// <summary>The closes a window starts and ends on: the last close on or before each date asked for</summary>
    public record PriceWindow(DateOnly From, DateOnly To, decimal StartClose, decimal EndClose);

    /// <summary>Why a window has no figures: the end is after today, the start is before the saved closes, and so on</summary>
    public static class WindowProblems
    {
        public const string Future = "future";
        public const string BeforeHistory = "before-history";
        public const string NoHistory = "no-history";
        public const string TooShort = "too-short";
    }

    public record DayMove(DateOnly Date, decimal Percent);

    /// <param name="Percent">Peak to low, a negative percent</param>
    /// <param name="RecoveredOn">The first close back at the peak, or null if it hasn't been</param>
    public record Drawdown(decimal Percent, DateOnly PeakOn, decimal Peak, DateOnly LowOn, decimal Low, DateOnly? RecoveredOn);

    /// <param name="AverageMove">The average size of a day's move, up or down, in percent</param>
    /// <param name="BigDays">Days that moved 2% or more either way</param>
    public record Swings(decimal AverageMove, int Days, int UpDays, int DownDays, int BigDays);

    /// <summary>
    /// Changes over a window from saved daily closes (robsmitha.com docs/markets-assistant-review.md, Part 2 §1). Every
    /// figure the assistant gives about a price move is worked out here, so the model never does arithmetic. Closes are
    /// split-adjusted (<see cref="InvestmentStock.Closes"/>), oldest first. Percents are percents, rounded to 2 places,
    /// with their sign kept.
    /// </summary>
    public static class PriceMath
    {
        /// <summary>A day's move of this size or more counts as a big day</summary>
        public const decimal BigDay = 2m;

        /// <summary>Fewer common days than this and "moves together" isn't worked out</summary>
        public const int MinDaysTogether = 20;

        /// <summary>
        /// The window's first and last closes. The start is the last close on or before <paramref name="from"/> (a
        /// weekend or holiday uses the trading day before); the end likewise for <paramref name="to"/>.
        /// </summary>
        public static (PriceWindow? Window, string? Problem) Window(IReadOnlyList<CloseModel> closes, DateOnly from, DateOnly to, DateOnly today)
        {
            if (from > today || to > today) return (null, WindowProblems.Future);
            if (closes.Count == 0) return (null, WindowProblems.NoHistory);
            var start = LastOnOrBefore(closes, from);
            if (start == null) return (null, WindowProblems.BeforeHistory);
            var end = LastOnOrBefore(closes, to);
            if (end == null || end.Date <= start.Date) return (null, WindowProblems.TooShort);
            return (new PriceWindow(start.Date, end.Date, start.Close, end.Close), null);
        }

        public static CloseModel? LastOnOrBefore(IReadOnlyList<CloseModel> closes, DateOnly date)
        {
            CloseModel? found = null;
            foreach (var c in closes)
            {
                if (c.Date > date) break;
                found = c;
            }
            return found;
        }

        /// <summary>The closes from the window's start to its end, both included</summary>
        public static List<CloseModel> In(IReadOnlyList<CloseModel> closes, PriceWindow w) =>
            [.. closes.Where(c => c.Date >= w.From && c.Date <= w.To)];

        public static decimal Change(decimal from, decimal to) => Round2((to - from) / from * 100m);

        /// <summary>
        /// The change with each dividend bought back in at the close on its ex-date (or the next close, if that day has
        /// none). Null when there were no dividends in the window, since it's then the same as the change.
        /// </summary>
        public static decimal? TotalReturn(IReadOnlyList<CloseModel> closes, IReadOnlyList<AdjustedDividend> dividends, PriceWindow w)
        {
            var inside = In(closes, w);
            var paid = dividends.Where(d => d.ExDate > w.From && d.ExDate <= w.To && d.Amount > 0).ToList();
            if (paid.Count == 0 || inside.Count < 2) return null;
            var units = 1m;
            for (var i = 1; i < inside.Count; i++)
            {
                var cash = paid.Where(d => d.ExDate > inside[i - 1].Date && d.ExDate <= inside[i].Date).Sum(d => d.Amount);
                if (cash > 0 && inside[i].Close > 0) units *= 1m + cash / inside[i].Close;
            }
            return Round2((units * w.EndClose - w.StartClose) / w.StartClose * 100m);
        }

        /// <summary>Dividends per share that went ex in the window</summary>
        public static decimal DividendsIn(IReadOnlyList<AdjustedDividend> dividends, PriceWindow w) =>
            dividends.Where(d => d.ExDate > w.From && d.ExDate <= w.To && d.Amount > 0).Sum(d => d.Amount);

        /// <summary>
        /// Each day's change from the close before. A pair with more than one weekday missing between them is left out,
        /// since that isn't one day's move (one missing weekday can be a holiday).
        /// </summary>
        public static List<DayMove> DailyMoves(IReadOnlyList<CloseModel> closes, PriceWindow w)
        {
            var inside = In(closes, w);
            var moves = new List<DayMove>();
            for (var i = 1; i < inside.Count; i++)
            {
                if (WeekdaysBetween(inside[i - 1].Date, inside[i].Date) > 1 || inside[i - 1].Close <= 0) continue;
                moves.Add(new DayMove(inside[i].Date, Change(inside[i - 1].Close, inside[i].Close)));
            }
            return moves;
        }

        public static List<DayMove> BestDays(IReadOnlyList<DayMove> moves, int count = 3) =>
            [.. moves.Where(m => m.Percent > 0).OrderByDescending(m => m.Percent).ThenBy(m => m.Date).Take(count)];

        public static List<DayMove> WorstDays(IReadOnlyList<DayMove> moves, int count = 3) =>
            [.. moves.Where(m => m.Percent < 0).OrderBy(m => m.Percent).ThenBy(m => m.Date).Take(count)];

        /// <summary>The largest fall from a high to a later low inside the window; null if it never fell below a high</summary>
        public static Drawdown? BiggestDrop(IReadOnlyList<CloseModel> closes, PriceWindow w)
        {
            var inside = In(closes, w);
            if (inside.Count < 2) return null;
            var peak = inside[0];
            CloseModel? bestPeak = null, bestLow = null;
            var worst = 0m;
            foreach (var c in inside)
            {
                if (c.Close > peak.Close) peak = c;
                if (peak.Close <= 0) continue;
                var fall = (c.Close - peak.Close) / peak.Close;
                if (fall < worst)
                {
                    worst = fall;
                    bestPeak = peak;
                    bestLow = c;
                }
            }
            if (bestPeak == null || bestLow == null) return null;
            var recovered = inside.FirstOrDefault(c => c.Date > bestLow.Date && c.Close >= bestPeak.Close)?.Date;
            return new Drawdown(Round2(worst * 100m), bestPeak.Date, bestPeak.Close, bestLow.Date, bestLow.Close, recovered);
        }

        public static Swings? SwingsOf(IReadOnlyList<DayMove> moves)
        {
            if (moves.Count == 0) return null;
            return new Swings(Round2(moves.Average(m => Math.Abs(m.Percent))), moves.Count, moves.Count(m => m.Percent > 0),
                moves.Count(m => m.Percent < 0), moves.Count(m => Math.Abs(m.Percent) >= BigDay));
        }

        /// <summary>
        /// How closely two symbols' daily moves follow each other, from -1 (opposite) through 0 (unrelated) to 1 (in
        /// step), over the days both moved. Null with fewer than <see cref="MinDaysTogether"/> such days.
        /// </summary>
        public static decimal? MovesTogether(IReadOnlyList<DayMove> a, IReadOnlyList<DayMove> b)
        {
            var other = b.ToDictionary(m => m.Date, m => (double)m.Percent);
            var pairs = a.Where(m => other.ContainsKey(m.Date)).Select(m => ((double)m.Percent, other[m.Date])).ToList();
            if (pairs.Count < MinDaysTogether) return null;
            var meanA = pairs.Average(p => p.Item1);
            var meanB = pairs.Average(p => p.Item2);
            double cov = 0, varA = 0, varB = 0;
            foreach (var (x, y) in pairs)
            {
                cov += (x - meanA) * (y - meanB);
                varA += (x - meanA) * (x - meanA);
                varB += (y - meanB) * (y - meanB);
            }
            if (varA <= 0 || varB <= 0) return null;
            return Round2((decimal)(cov / Math.Sqrt(varA * varB)));
        }

        /// <summary>
        /// The window's closes as an index starting at 100, for a chart: at most <paramref name="points"/> of them,
        /// evenly spaced, always keeping the first and the last.
        /// </summary>
        public static List<CloseModel> Indexed(IReadOnlyList<CloseModel> closes, PriceWindow w, int points = 60)
        {
            var inside = In(closes, w);
            if (inside.Count == 0 || w.StartClose <= 0) return [];
            var picked = Thin(inside, points);
            return [.. picked.Select(c => new CloseModel(c.Date, Round2(c.Close / w.StartClose * 100m)))];
        }

        /// <summary>The index for one series on another's dates (the last close on or before each), for a second line</summary>
        public static List<decimal?> IndexedOn(IReadOnlyList<CloseModel> closes, PriceWindow w, IEnumerable<DateOnly> dates) =>
            [.. dates.Select(d => LastOnOrBefore(closes, d) is { } c && c.Date >= w.From && w.StartClose > 0 ? Round2(c.Close / w.StartClose * 100m) : (decimal?)null)];

        /// <summary>Dividends as the market paid them, divided by each split after their ex-date</summary>
        public static List<AdjustedDividend> AdjustDividends(IEnumerable<(DateOnly ExDate, decimal Amount)> paid, IReadOnlyList<SplitFound> splits) =>
            [.. paid.Select(d => new AdjustedDividend(d.ExDate,
                Math.Round(d.Amount / splits.Where(s => s.Date > d.ExDate && s.Factor > 0).Aggregate(1m, (f, s) => f * s.Factor), 6, MidpointRounding.AwayFromZero)))];

        /// <summary>"4-for-1", or "1-for-10" for a reverse split</summary>
        public static string SplitLabel(decimal factor) =>
            factor >= 1 ? $"{Trim(factor)}-for-1" : $"1-for-{Trim(Math.Round(1m / factor, 2, MidpointRounding.AwayFromZero))}";

        private static string Trim(decimal d) => d.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

        private static List<CloseModel> Thin(List<CloseModel> closes, int points)
        {
            if (closes.Count <= points) return closes;
            var step = (closes.Count - 1) / (double)(points - 1);
            var picked = new List<CloseModel>();
            for (var i = 0; i < points; i++) picked.Add(closes[(int)Math.Round(i * step)]);
            return [.. picked.DistinctBy(c => c.Date)];
        }

        private static int WeekdaysBetween(DateOnly from, DateOnly to)
        {
            var count = 0;
            for (var day = from.AddDays(1); day < to; day = day.AddDays(1))
            {
                if (day.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday)) count++;
            }
            return count;
        }

        private static decimal Round2(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);
    }
}
