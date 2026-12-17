using Elysian.Application.Features.Investments;

namespace Elysian.Application.Features.Briefings
{
    /// <summary>A digest's day, when it is due, when it is built, and the time after which it isn't emailed</summary>
    public record DigestSlot(DateOnly Day, DateTimeOffset DueAt, DateTimeOffset BuildFrom, DateTimeOffset SendBy)
    {
        /// <summary>The briefing row's period: the New York date</summary>
        public string Period => Day.ToString("yyyy-MM-dd");
    }

    /// <summary>
    /// When digests come. The person picks a New York time from 5:00 AM to 9:00 PM in quarter hours, so it is never an
    /// hour the clocks skip or repeat; the time is kept as "07:30, America/New_York" and turned into UTC each time, which
    /// moves with daylight saving. No digest on a weekend or a market holiday: the next one covers it.
    /// </summary>
    public static class BriefingSchedule
    {
        public static readonly TimeOnly Earliest = new(5, 0);
        public static readonly TimeOnly Latest = new(21, 0);
        public static readonly TimeOnly DefaultTime = new(7, 30);

        /// <summary>A digest is built this long before its time, so a slow build doesn't make it late</summary>
        public static readonly TimeSpan BuildAhead = TimeSpan.FromMinutes(30);

        /// <summary>A morning digest is emailed by the market's open; a later one within two hours of its time</summary>
        public static readonly TimeOnly OpenSendBy = new(9, 30);
        public static readonly TimeSpan SendWithin = TimeSpan.FromHours(2);

        public static readonly IReadOnlyList<(string Name, DayOfWeek Day)> Weekdays =
        [
            ("mon", DayOfWeek.Monday), ("tue", DayOfWeek.Tuesday), ("wed", DayOfWeek.Wednesday), ("thu", DayOfWeek.Thursday), ("fri", DayOfWeek.Friday),
        ];

        public static bool IsAllowedTime(TimeOnly time) =>
            time >= Earliest && time <= Latest && time.Minute % 15 == 0 && time.Second == 0 && time.Millisecond == 0;

        public static int Mask(IEnumerable<string> days)
        {
            var mask = 0;
            foreach (var name in days)
            {
                foreach (var (n, d) in Weekdays)
                {
                    if (n == name) mask |= 1 << (int)d;
                }
            }
            return mask;
        }

        public static List<string> Names(int mask) => [.. Weekdays.Where(w => (mask & (1 << (int)w.Day)) != 0).Select(w => w.Name)];

        /// <summary>A day the person wants a digest on, and the market is open</summary>
        public static bool IsDigestDay(int days, DateOnly day) => (days & (1 << (int)day.DayOfWeek)) != 0 && MarketCalendar.IsMarketDay(day);

        /// <summary>A New York date and time, in UTC</summary>
        public static DateTimeOffset At(DateOnly day, TimeOnly time) =>
            new(TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(time, DateTimeKind.Unspecified), MarketTime.NewYork), TimeSpan.Zero);

        public static DigestSlot Slot(DateOnly day, TimeOnly sendAt)
        {
            var due = At(day, sendAt);
            var open = At(day, OpenSendBy);
            var within = due + SendWithin;
            return new DigestSlot(day, due, due - BuildAhead, open > within ? open : within);
        }

        /// <summary>Today's digest, when today is a digest day</summary>
        public static DigestSlot? Today(int days, TimeOnly sendAt, DateTimeOffset now)
        {
            var today = MarketTime.NewYorkDate(now);
            return IsDigestDay(days, today) ? Slot(today, sendAt) : null;
        }

        /// <summary>The next digest still to come after <paramref name="now"/>, within 3 weeks; null when no day is picked</summary>
        public static DigestSlot? Next(int days, TimeOnly sendAt, DateTimeOffset now)
        {
            var day = MarketTime.NewYorkDate(now);
            for (var i = 0; i < 21; i++, day = day.AddDays(1))
            {
                if (!IsDigestDay(days, day)) continue;
                var slot = Slot(day, sendAt);
                if (slot.DueAt > now) return slot;
            }
            return null;
        }

        /// <summary>The Monday of <paramref name="day"/>'s week</summary>
        public static DateOnly WeekStart(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));

        /// <summary>The market day <paramref name="count"/> market days before <paramref name="day"/></summary>
        public static DateOnly MarketDaysBefore(DateOnly day, int count)
        {
            for (var i = 0; i < count; i++) day = MarketCalendar.PreviousMarketDay(day);
            return day;
        }
    }
}
