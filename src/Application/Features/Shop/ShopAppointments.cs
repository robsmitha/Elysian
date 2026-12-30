using Elysian.Application.Features.Business;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.Shop
{
    /// <summary>How a location books services: what its settings say</summary>
    /// <param name="StepMinutes">How far apart the times on offer start</param>
    /// <param name="LeadMinutes">How much notice a booking needs</param>
    /// <param name="DaysAhead">How many days from the first day that can be booked a time can be chosen on</param>
    /// <param name="Capacity">How many customers can be served at the same moment</param>
    public sealed record ShopServiceRules(int StepMinutes, int LeadMinutes, int DaysAhead, int Capacity)
    {
        public static ShopServiceRules For(ShopLocation location) =>
            new(location.ServiceStepMinutes, location.ServiceLeadMinutes, location.ServiceDaysAhead, location.ServiceCapacity);
    }

    /// <summary>A stretch of time the business is busy with something this platform didn't book: an event on its own calendar</summary>
    public sealed record ShopBusy(DateTimeOffset Start, DateTimeOffset End);

    /// <summary>
    /// The business's own calendar, for a site that has connected one and chosen to follow it. Never needed:
    /// a site with none books exactly as one with one, and nothing here may stop a booking. Every method
    /// answers quietly when the calendar can't be reached.
    /// </summary>
    public interface IShopCalendar
    {
        /// <summary>When the calendar shows the business busy with something that is not one of this site's appointments. Empty when it can't be read.</summary>
        /// <param name="zone">The location's time zone: an event that lasts all day lasts the location's day</param>
        Task<IReadOnlyList<ShopBusy>> BusyAsync(DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone, CancellationToken cancellationToken);

        /// <summary>Puts a copy of an appointment on the calendar, or brings the copy level. The event's id, or null when it couldn't be written.</summary>
        Task<string?> PutAsync(ShopOrder order, string title, string? description, CancellationToken cancellationToken);

        /// <summary>Takes an appointment's copy off the calendar. False when it couldn't be reached.</summary>
        Task<bool> RemoveAsync(string eventId, CancellationToken cancellationToken);
    }

    /// <summary>
    /// The times a location offers for a service, worked out from plain values: its opening hours and closed
    /// dates, how long the service takes, what is already booked and what its own calendar says. Nothing here
    /// reads a clock or a database.
    ///
    /// Time is counted in quarter hours. An appointment takes every quarter hour it touches, on one of the
    /// location's lanes: a lane is one person or one chair, and a location that serves two at once has two.
    /// A time is free when one lane is free for the whole of it. Counting how many are busy at each moment
    /// would not do: with two lanes, one busy until ten and the other from ten, nobody is free from half past
    /// nine to half past ten, though only one is busy at any moment of it. The database holds the same rule
    /// (a unique row per location, quarter hour and lane), so what is offered here is what can be taken.
    /// </summary>
    public static class ShopAppointments
    {
        /// <summary>The length of the pieces time is counted in</summary>
        public const int MarkMinutes = 15;

        public const int MinDurationMinutes = 15;

        /// <summary>The longest one appointment can be: a working day</summary>
        public const int MaxDurationMinutes = 8 * 60;

        public const int MaxCapacity = 20;

        public const int MaxDaysAhead = 90;

        public const int MaxLeadMinutes = 14 * 24 * 60;

        /// <summary>The gaps between times on offer an owner can choose</summary>
        public static readonly IReadOnlyList<int> Steps = [15, 30, 60];

        /// <summary>No day offers more than this many times</summary>
        public const int MostPerDay = 96;

        /// <summary>How many quarter hours a service of this length takes: every one it touches</summary>
        public static int Marks(int durationMinutes) =>
            (Math.Clamp(durationMinutes, MinDurationMinutes, MaxDurationMinutes) + MarkMinutes - 1) / MarkMinutes;

        /// <summary>Whether a moment is on a quarter hour. Every time zone's clock is a whole number of quarter hours from UTC, so this is true of local quarter hours too.</summary>
        public static bool OnMark(DateTimeOffset moment) => moment.UtcTicks % (TimeSpan.TicksPerMinute * MarkMinutes) == 0;

        /// <summary>The quarter hours an appointment starting here takes</summary>
        public static IEnumerable<DateTimeOffset> MarksOf(DateTimeOffset start, int durationMinutes)
        {
            var from = start.ToUniversalTime();
            for (var i = 0; i < Marks(durationMinutes); i++)
            {
                yield return from.AddMinutes(i * MarkMinutes);
            }
        }

        /// <summary>The first lane that is free for the whole of an appointment, or none</summary>
        /// <param name="taken">Every quarter hour that is taken, with the lane it is taken on</param>
        public static int? FreeLane(DateTimeOffset start, int durationMinutes, int capacity, IReadOnlySet<(DateTimeOffset Mark, int Lane)> taken)
        {
            var marks = MarksOf(start, durationMinutes).ToList();
            for (var lane = 0; lane < Math.Clamp(capacity, 1, MaxCapacity); lane++)
            {
                if (!marks.Any(mark => taken.Contains((mark, lane))))
                {
                    return lane;
                }
            }
            return null;
        }

        /// <summary>
        /// Every time on offer, soonest first: each starts on a quarter hour, with the notice the location asks
        /// for, and ends inside its opening hours on a day it is open. A time nobody is free for is offered as
        /// full, so the page can show it as taken.
        /// </summary>
        public static IReadOnlyList<ShopWindow> Offer(IReadOnlyList<HoursWindow> week, IReadOnlyList<SpecialDay> special, TimeZoneInfo zone, ShopServiceRules rules,
            int durationMinutes, DateTimeOffset now, IReadOnlySet<(DateTimeOffset Mark, int Lane)>? taken = null, IReadOnlyList<ShopBusy>? busy = null)
        {
            var duration = Math.Clamp(durationMinutes, MinDurationMinutes, MaxDurationMinutes);
            var step = Steps.Contains(rules.StepMinutes) ? rules.StepMinutes : 30;
            var earliest = now.AddMinutes(Math.Clamp(rules.LeadMinutes, 0, MaxLeadMinutes));
            taken ??= new HashSet<(DateTimeOffset, int)>();

            var windows = new List<ShopWindow>();
            var first = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(earliest, zone).DateTime);
            var last = first.AddDays(Math.Clamp(rules.DaysAhead, 0, MaxDaysAhead));
            for (var day = first; day <= last; day = day.AddDays(1))
            {
                var count = 0;
                foreach (var span in BusinessHours.SpansOn(week, special, day))
                {
                    // Opening at ten past nine, the first time is a quarter past: every appointment starts on a quarter hour
                    var opens = (span.Start + MarkMinutes - 1) / MarkMinutes * MarkMinutes;
                    var closes = ShopWindows.Utc(day, span.End, zone);
                    for (var start = opens; start < span.End && count < MostPerDay; start += step)
                    {
                        if (!ShopWindows.Exists(day, start, zone))
                        {
                            continue;
                        }
                        var from = ShopWindows.Utc(day, start, zone);
                        // Measured on the clock that never skips: an appointment across the night the clocks change is still as long as it is
                        var until = from.AddMinutes(duration);
                        if (until > closes)
                        {
                            break;
                        }
                        if (from < earliest)
                        {
                            continue;
                        }
                        var full = FreeLane(from, duration, rules.Capacity, taken) == null || (busy?.Any(b => b.Start < until && b.End > from) ?? false);
                        windows.Add(new ShopWindow(from, until, full));
                        count++;
                    }
                }
            }
            return windows;
        }
    }
}
