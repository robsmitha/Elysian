namespace Elysian.Application.Features.Investments
{
    /// <summary>
    /// The days the Fed announces its rate decision, at 2:00 PM ET: the second day of each scheduled FOMC meeting.
    /// FRED has no calendar of them, and the Fed publishes them a year ahead with no API, so this list is kept by
    /// hand: copied from https://www.federalreserve.gov/monetarypolicy/fomccalendars.htm (last updated Dec 9, 2026)
    /// and extended once a year when the Fed posts the next. When it runs out, the panel says the next meeting isn't
    /// listed yet and links the Fed's calendar. Each date is tentative until confirmed at the meeting before it.
    /// </summary>
    public static class FomcCalendar
    {
        public static readonly TimeOnly DecisionTime = new(14, 0);

        public static readonly IReadOnlyList<DateOnly> DecisionDays =
        [
            new(2026, 1, 28), new(2026, 3, 18), new(2026, 4, 29), new(2026, 6, 17),
            new(2026, 7, 29), new(2026, 9, 16), new(2026, 10, 28), new(2026, 12, 9),
            new(2027, 1, 27), new(2027, 3, 17), new(2027, 4, 28), new(2027, 6, 9),
            new(2027, 7, 28), new(2027, 9, 15), new(2027, 10, 27), new(2027, 11, 17),
            // The Fed lists one 2028 meeting so far: January 25-26
            new(2028, 1, 26),
        ];

        /// <summary>The next decision still to come at <paramref name="now"/>, or null when the list has run out</summary>
        public static DateOnly? Next(DateTimeOffset now)
        {
            var newYork = MarketTime.ToNewYork(now);
            var today = DateOnly.FromDateTime(newYork);
            var time = TimeOnly.FromDateTime(newYork);
            return DecisionDays.Where(d => d > today || (d == today && time < DecisionTime)).Order().Cast<DateOnly?>().FirstOrDefault();
        }
    }
}
