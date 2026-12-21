using System.Globalization;
using Elysian.Application.Features.Investments;

namespace Elysian.Application.Features.Scanners.Engine
{
    // Options (robsmitha.com docs/market-scanners-plan.md, Part 6): four facts for someone weighing an option on a
    // signal's stock, each worked out by code from saved bars, the record and the calendar. Never a contract, a
    // strategy or a size. Nothing here is implied volatility: the site has no options prices.

    /// <param name="Kind">One of <see cref="OptionsFacts"/>'s kinds</param>
    /// <param name="Source">Where the figures in <paramref name="Line"/> come from</param>
    public sealed record OptionsFact(string Kind, string Title, string Line, string Source);

    /// <param name="Now">The newest day's volatility, percent a day</param>
    /// <param name="Percent">The share of the <paramref name="Days"/> days before it on which volatility was lower</param>
    public sealed record VolatilityRank(double Now, int Percent, int Days, double Lowest, double Highest);

    /// <param name="Name">The way an option can lose, in a word or two; <paramref name="Line"/> says how</param>
    public sealed record OptionsCaution(string Name, string Line);

    public static class OptionsWords
    {
        public const string About = "Facts for anyone weighing an option on this stock. No contract, strategy or size is named here.";

        public const string RecordIsThePrice = "The record on this page is about the stock's price. \"Reached target\" means the stock reached it. "
            + "It says nothing about what an option did.";

        public const string CanLose = "How a stock can reach its target and an option still lose";

        public const string NotImplied = "This is realised volatility: how much the stock has moved. It is not implied volatility, which is what options "
            + "are priced for and which this site doesn't have.";

        public const string NoExpected = "Too few bars were saved to work out an expected move.";

        public const string NoneReached = "No signal from this scanner has reached its target yet, so there is no usual time to give.";

        public const string NoResultsDue = "No results date inside its window was on record the night it fired.";

        public const string ExpirySource = "This scanner's live record; the third Friday of each month, or the Thursday when the market is closed that Friday";

        public const string ResultsSource = "The results calendar as saved that night";

        public static readonly IReadOnlyList<OptionsCaution> Ways =
        [
            new("Time", "An option loses value every day. A target reached on day 9 of 10 is worth less than one reached on day 2."),
            new("The move was already priced", "If the option cost more than the move delivered, its holder loses with the direction right. "
                + "This is the reason to compare the target with the expected move."),
            new("Volatility falls after news", "Options are priced high before results and drop the morning after, whichever way the stock goes."),
            new("The strike", "An option whose strike is beyond the target can expire worthless with the target reached."),
            new("Too late", "The target is reached after the option expired."),
            new("The spread", "Thinly traded options cost several percent to get into and out of."),
        ];
    }

    public static class OptionsFacts
    {
        public const string ExpectedMove = "expected_move";
        public const string TimeToTarget = "time_to_target";
        public const string Results = "results";
        public const string VolatilityRange = "volatility_range";

        /// <summary>A year of market days to place the newest volatility in</summary>
        public const int RankDays = 252;

        /// <summary>With fewer earlier days than this, no rank is given</summary>
        public const int FewestRankDays = 60;

        /// <summary>Under this many signals that reached the target, the median is marked as resting on few</summary>
        public const int FewHits = 10;

        /// <summary>How many monthly expiries are named</summary>
        public const int Expiries = 2;

        /// <summary>Calendar days of bars to read before the firing day so that <see cref="RankDays"/> can be ranked</summary>
        public static readonly int DaysToRead = (RankDays + ScanEvaluator.VolatilityDays + 12) * 7 / 5 + 21;

        /// <summary>
        /// The last trading day of a month's standard options: its third Friday, or the Thursday before when the market
        /// is closed that Friday (Good Friday can be one)
        /// </summary>
        public static DateOnly MonthlyExpiry(int year, int month)
        {
            var first = new DateOnly(year, month, 1);
            var friday = first.AddDays(((int)DayOfWeek.Friday - (int)first.DayOfWeek + 7) % 7 + 14);
            return MarketCalendar.IsMarketDay(friday) ? friday : MarketCalendar.PreviousMarketDay(friday);
        }

        /// <summary>The next <paramref name="count"/> monthly expiries after <paramref name="day"/>: an expiry on the day itself has passed by its close</summary>
        public static IReadOnlyList<DateOnly> NextExpiries(DateOnly day, int count)
        {
            var found = new List<DateOnly>();
            for (var month = new DateOnly(day.Year, day.Month, 1); found.Count < count; month = month.AddMonths(1))
            {
                var expiry = MonthlyExpiry(month.Year, month.Month);
                if (expiry > day) found.Add(expiry);
            }
            return found;
        }

        /// <summary>
        /// Where the newest <paramref name="n"/>-day volatility sits among the same figure on each of up to
        /// <see cref="RankDays"/> earlier days. Null when fewer than <see cref="FewestRankDays"/> earlier days can be worked out.
        /// </summary>
        /// <param name="close">Closes, oldest first, in one day's prices (a split would otherwise look like a fall)</param>
        public static VolatilityRank? Rank(double[] close, int n = ScanEvaluator.VolatilityDays)
        {
            var earlier = Math.Min(RankDays, close.Length - n - 1);
            if (earlier < FewestRankDays) return null;
            var now = Indicators.DailyVolatility(close, n);
            if (double.IsNaN(now)) return null;
            var past = new double[earlier];
            for (var back = 1; back <= earlier; back++) past[back - 1] = Indicators.DailyVolatility(close[..^back], n);
            return new VolatilityRank(now, (int)Math.Round(100.0 * past.Count(v => v < now) / earlier, MidpointRounding.AwayFromZero), earlier, past.Min(), past.Max());
        }

        /// <summary>The middle of the values; the mean of the middle two when there is an even number</summary>
        public static decimal? Median(IReadOnlyCollection<int> values)
        {
            if (values.Count == 0) return null;
            var sorted = values.OrderBy(v => v).ToList();
            var mid = sorted.Count / 2;
            return sorted.Count % 2 == 1 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2m;
        }

        /// <param name="expected">The expected move saved with the signal; null when it couldn't be worked out</param>
        /// <param name="barsToTarget">For each of this scanner's live signals that reached its target, the market days it was held</param>
        /// <param name="resultsDue">The line saved that night for a results date inside the window, with its source and date; null when there was none</param>
        /// <param name="close">Closes up to the firing day, oldest first, in the firing day's prices</param>
        public static IReadOnlyList<OptionsFact> Build(DateOnly firedOn, decimal closeAtFire, decimal target, int validBars, int horizonBars, ExpectedMove? expected,
            IReadOnlyCollection<int> barsToTarget, (string Line, string Source, DateOnly? Date)? resultsDue, double[] close)
        {
            var facts = new List<OptionsFact>();

            // 1. How far the stock usually moves in the signal's time, against how far the target is
            if (expected == null || expected.Dollars <= 0 || closeAtFire <= 0)
            {
                facts.Add(new(ExpectedMove, "Expected move against the target", OptionsWords.NoExpected, SignalContextRules.OurBars));
            }
            else
            {
                var distance = Math.Abs(target - closeAtFire);
                facts.Add(new(ExpectedMove, "Expected move against the target",
                    $"One standard deviation of its recent moves over {ScannerWords.Count(horizonBars, "market day", "market days")} is about {Number(expected.Percent)}% "
                    + $"({ScannerWords.Dollars(expected.Dollars)}). The target is {ScannerWords.Dollars(distance)} ({Number(Math.Round(distance / closeAtFire * 100, 1))}%) from the close of "
                    + $"the firing day: {Number(Math.Round(distance / expected.Dollars, 1))} times that move.",
                    $"{SignalContextRules.OurBars}: {expected.Method}"));
            }

            // 2. How long this scanner's hits have taken, against when monthly options stop trading
            var end = SignalContextRules.WindowEnd(firedOn, validBars, horizonBars);
            var expiries = NextExpiries(firedOn, Expiries);
            var median = Median(barsToTarget);
            var took = median is decimal days
                ? $"{ScannerWords.Count(barsToTarget.Count, "signal from this scanner has", "signals from this scanner have")} reached the target so far, in a median of "
                    + $"{Number(days)} market {(days == 1 ? "day" : "days")} from entry{(barsToTarget.Count < FewHits ? ": too few to call usual" : "")}."
                : OptionsWords.NoneReached;
            facts.Add(new(TimeToTarget, "Time to target against the monthly expiries",
                $"{took} This signal's time runs out on {ScannerWords.Date(end)}. The next standard monthly expiries are "
                + string.Join(" and ", expiries.Select((e, i) => $"{ScannerWords.Date(e)} ({MarketCalendar.MarketDaysBetween(firedOn, e)}"
                    + (i == 0 ? " market days after it fired)" : ")"))) + ".",
                OptionsWords.ExpirySource));

            // 3. Results inside the window: options are priced for them
            facts.Add(resultsDue is { } due
                ? new(Results, "Results inside its window", due.Line, due.Date is DateOnly on ? $"{due.Source} \u00b7 {ScannerWords.Date(on)}" : due.Source)
                : new(Results, "Results inside its window", OptionsWords.NoResultsDue, OptionsWords.ResultsSource));

            // 4. Whether the stock has been moving a lot or a little by its own standard
            var n = ScanEvaluator.VolatilityDays;
            var rank = Rank(close, n);
            facts.Add(new(VolatilityRange, "Recent volatility in its own range", rank == null
                ? $"Too few bars are saved to place its volatility in a range ({Math.Max(0, close.Length - n - 1)} earlier days of the {FewestRankDays} needed). {OptionsWords.NotImplied}"
                : $"Its {n}-day volatility on {ScannerWords.Date(firedOn)} was {Number(rank.Now)}% a day, higher than on {rank.Percent}% of the "
                    + $"{rank.Days} market days before it (which ran from {Number(rank.Lowest)}% to {Number(rank.Highest)}%). {OptionsWords.NotImplied}",
                SignalContextRules.OurBars));
            return facts;
        }

        private static string Number(decimal value) => value.ToString("0.#", CultureInfo.InvariantCulture);

        private static string Number(double value) => value.ToString("0.0", CultureInfo.InvariantCulture);
    }
}
