namespace Elysian.Application.Features.CongressTrades
{
    /// <summary>
    /// Which Congress and session a date falls in, so no URL or query ever has a Congress number written into it
    /// (robsmitha.com docs/congress-trades-plan.md, "Jobs"). A Congress starts at noon on January 3 of an odd year
    /// (the 120th on Sunday, Jan 3, 2027); its first session is that year and its second the next. January 1 and 2
    /// of an odd year still belong to the outgoing Congress's second session.
    /// </summary>
    public static class CongressCalendar
    {
        /// <summary>After a new Congress starts, the outgoing one's last session is still read this long, for votes posted late</summary>
        public const int OverlapDays = 14;

        public static (int Congress, int Session) For(DateOnly date)
        {
            var year = date.Year;
            if (year % 2 == 1 && date < new DateOnly(year, 1, 3))
            {
                // Before the new Congress meets: the outgoing one's second session
                year--;
            }
            var congress = (year - 1789) / 2 + 1;
            var session = year % 2 == 1 ? 1 : 2;
            return (congress, session);
        }

        /// <summary>The first day of a Congress</summary>
        public static DateOnly Starts(int congress) => new(1789 + (congress - 1) * 2, 1, 3);

        /// <summary>The sessions to read on <paramref name="today"/>: the current one, and the one before it while it may still get late votes</summary>
        public static List<(int Congress, int Session)> SessionsToRead(DateOnly today)
        {
            var now = For(today);
            var sessions = new List<(int, int)> { now };
            var before = For(today.AddDays(-OverlapDays));
            if (before != now) sessions.Add(before);
            return sessions;
        }

        /// <summary>The Congress a lobbying report's period belongs to: the one in session when the quarter ended</summary>
        public static int ForQuarter(int year, string period)
        {
            var month = period switch
            {
                "first_quarter" => 3,
                "second_quarter" => 6,
                "third_quarter" => 9,
                _ => 12,
            };
            return For(new DateOnly(year, month, 28)).Congress;
        }

        /// <summary>The year of a vote's day-and-month in a session (the Senate's list gives "15-Dec" with no year)</summary>
        public static int YearOf(int congress, int session) => 1789 + (congress - 1) * 2 + (session - 1);
    }
}
