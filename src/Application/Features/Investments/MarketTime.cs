namespace Elysian.Application.Features.Investments
{
    /// <summary>
    /// The US market runs on New York time, so trading days and "today" here are New York's, whatever the
    /// server's or the browser's time zone.
    /// </summary>
    public static class MarketTime
    {
        public static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

        public static readonly TimeOnly RegularOpen = new(9, 30);
        public static readonly TimeOnly RegularClose = new(16, 0);

        public static DateTime ToNewYork(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, NewYork).DateTime;

        public static DateOnly NewYorkDate(DateTimeOffset at) => DateOnly.FromDateTime(ToNewYork(at));

        public static DateTimeOffset FromUnixSeconds(long seconds) => DateTimeOffset.FromUnixTimeSeconds(seconds);

        public static bool IsWeekday(DateOnly date) => date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

        /// <summary>
        /// A guess for when the provider can't be asked: open on weekdays from 9:30 AM to 4 PM ET. It knows no
        /// holidays or early closes.
        /// </summary>
        public static bool LooksOpen(DateTimeOffset at)
        {
            var local = ToNewYork(at);
            var time = TimeOnly.FromDateTime(local);
            return IsWeekday(DateOnly.FromDateTime(local)) && time >= RegularOpen && time < RegularClose;
        }

        /// <summary>The weekday before <paramref name="date"/> (Friday for a Monday)</summary>
        public static DateOnly PreviousWeekday(DateOnly date)
        {
            var day = date.AddDays(-1);
            while (!IsWeekday(day)) day = day.AddDays(-1);
            return day;
        }
    }
}
