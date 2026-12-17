namespace Elysian.Application.Features.Investments
{
    /// <summary>
    /// The days the US stock market is closed, and the days it closes early, as NYSE publishes them. Copied from
    /// https://www.nyse.com/markets/hours-calendars on Dec 16, 2026, which lists 2026 to 2028. Kept by hand like
    /// <see cref="FomcCalendar"/> and extended when NYSE posts the next year; a test fails when fewer than six months
    /// are left. A closing nobody planned for (a national day of mourning) isn't here: Finnhub's market status says so
    /// on the day.
    /// </summary>
    public static class MarketCalendar
    {
        /// <summary>When the market closes on an early-close day, New York time</summary>
        public static readonly TimeOnly EarlyCloseTime = new(13, 0);

        public static readonly IReadOnlyDictionary<DateOnly, string> Holidays = new Dictionary<DateOnly, string>
        {
            [new(2026, 1, 1)] = "New Year's Day",
            [new(2026, 1, 19)] = "Martin Luther King Jr. Day",
            [new(2026, 2, 16)] = "Washington's Birthday",
            [new(2026, 4, 3)] = "Good Friday",
            [new(2026, 5, 25)] = "Memorial Day",
            [new(2026, 6, 19)] = "Juneteenth",
            [new(2026, 7, 3)] = "Independence Day, observed",
            [new(2026, 9, 7)] = "Labor Day",
            [new(2026, 11, 26)] = "Thanksgiving Day",
            [new(2026, 12, 25)] = "Christmas Day",

            [new(2027, 1, 1)] = "New Year's Day",
            [new(2027, 1, 18)] = "Martin Luther King Jr. Day",
            [new(2027, 2, 15)] = "Washington's Birthday",
            [new(2027, 3, 26)] = "Good Friday",
            [new(2027, 5, 31)] = "Memorial Day",
            [new(2027, 6, 18)] = "Juneteenth, observed",
            [new(2027, 7, 5)] = "Independence Day, observed",
            [new(2027, 9, 6)] = "Labor Day",
            [new(2027, 11, 25)] = "Thanksgiving Day",
            [new(2027, 12, 24)] = "Christmas Day, observed",

            // No New Year's Day holiday in 2028: January 1 is a Saturday, and NYSE doesn't close the Friday before
            [new(2028, 1, 17)] = "Martin Luther King Jr. Day",
            [new(2028, 2, 21)] = "Washington's Birthday",
            [new(2028, 4, 14)] = "Good Friday",
            [new(2028, 5, 29)] = "Memorial Day",
            [new(2028, 6, 19)] = "Juneteenth",
            [new(2028, 7, 4)] = "Independence Day",
            [new(2028, 9, 4)] = "Labor Day",
            [new(2028, 11, 23)] = "Thanksgiving Day",
            [new(2028, 12, 25)] = "Christmas Day",
        };

        /// <summary>Days the market closes at 1 PM, and why</summary>
        public static readonly IReadOnlyDictionary<DateOnly, string> EarlyCloses = new Dictionary<DateOnly, string>
        {
            [new(2026, 11, 27)] = "the day after Thanksgiving",
            [new(2026, 12, 24)] = "Christmas Eve",
            [new(2027, 11, 26)] = "the day after Thanksgiving",
            [new(2028, 7, 3)] = "the day before Independence Day",
            [new(2028, 11, 24)] = "the day after Thanksgiving",
        };

        /// <summary>The last day the lists cover. After it, every weekday looks like a market day.</summary>
        public static readonly DateOnly ListedThrough = new(2028, 12, 31);

        public static bool IsMarketDay(DateOnly day) => MarketTime.IsWeekday(day) && !Holidays.ContainsKey(day);

        /// <summary>The holiday the market is closed for, or null</summary>
        public static string? HolidayOn(DateOnly day) => Holidays.GetValueOrDefault(day);

        /// <summary>1 PM on an early-close day, otherwise null</summary>
        public static TimeOnly? ClosesEarlyOn(DateOnly day) => EarlyCloses.ContainsKey(day) ? EarlyCloseTime : null;

        public static DateOnly NextMarketDay(DateOnly day)
        {
            var next = day.AddDays(1);
            while (!IsMarketDay(next)) next = next.AddDays(1);
            return next;
        }

        public static DateOnly PreviousMarketDay(DateOnly day)
        {
            var before = day.AddDays(-1);
            while (!IsMarketDay(before)) before = before.AddDays(-1);
            return before;
        }

        /// <summary>Market days after <paramref name="from"/>, up to and including <paramref name="to"/></summary>
        public static int MarketDaysBetween(DateOnly from, DateOnly to)
        {
            var count = 0;
            for (var day = from.AddDays(1); day <= to; day = day.AddDays(1))
            {
                if (IsMarketDay(day)) count++;
            }
            return count;
        }
    }
}
