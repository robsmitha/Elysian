using Elysian.Application.Exceptions;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Newtonsoft.Json.Linq;

namespace Elysian.Application.Features.Booking
{
    /// <param name="Start">"07:30"</param>
    /// <param name="End">The last time a session may start in this range, "10:30"</param>
    public sealed record BookingStartRange(string? Start, string? End);

    /// <summary>
    /// One session's own days, hours and notice. Everything else about when it can be booked is the site's.
    /// </summary>
    public sealed record BookingSessionHours(
        int ProductId,
        IReadOnlyList<string?>? Days,
        IReadOnlyList<BookingStartRange?>? StartRanges,
        string? LatestEnd,
        int SlotIncrementMinutes,
        int MinimumNoticeDays,
        int HorizonMonths);

    /// <summary>
    /// A session as the availability page lists it
    /// </summary>
    /// <param name="Hours">Its own hours; null when it is offered at the site's</param>
    public sealed record BookingSessionAvailabilityModel(int ProductId, string Slug, string Name, int DurationMinutes, bool IsBookable,
        BookingSessionHours? Hours);

    /// <summary>
    /// When a site can be booked, as its owner sets it. Times are wall-clock times in <paramref name="TimeZone"/>.
    /// </summary>
    /// <param name="Days">The days of the week sessions are offered on, by English name</param>
    /// <param name="MaxSessionsPerDay">0 for no limit</param>
    /// <param name="OtherEvents">"CloseDay" or "BlockTime": what anything else on the calendar does</param>
    /// <param name="TimeZones">The zones an owner can choose from</param>
    /// <param name="Sessions">Every session, in display order, with the hours of those that have their own</param>
    public sealed record BookingAvailabilitySettingsModel(
        IReadOnlyList<string> Days,
        IReadOnlyList<BookingStartRange> StartRanges,
        string LatestEnd,
        int SlotIncrementMinutes,
        int MaxSessionsPerDay,
        int BufferMinutes,
        string OtherEvents,
        int MinimumNoticeDays,
        int HorizonMonths,
        string TimeZone,
        IReadOnlyList<BookingTimeZoneOption> TimeZones,
        IReadOnlyList<BookingSessionAvailabilityModel> Sessions)
    {
        public static BookingAvailabilitySettingsModel From(BookingSettings settings, IEnumerable<BookingSessions.SessionRow> sessions)
        {
            var rules = BookingRules.FromSettings(settings);
            return new BookingAvailabilitySettingsModel(
                [.. Enum.GetValues<DayOfWeek>().Where(rules.Days.Contains).Select(d => d.ToString())],
                [.. rules.StartWindows.Select(w => new BookingStartRange(BookingDays.Write(w.Start), BookingDays.Write(w.End)))],
                BookingDays.Write(rules.LatestEnd),
                (int)rules.SlotIncrement.TotalMinutes,
                rules.MaxSessionsPerDay,
                (int)rules.Buffer.TotalMinutes,
                rules.OtherEvents.ToString(),
                rules.MinimumNoticeDays,
                rules.HorizonMonths,
                settings.TimeZone,
                BookingTimeZones.All,
                [.. sessions.Select(row => new BookingSessionAvailabilityModel(row.Product.ProductId, row.Product.SerialNumber, row.Product.Name,
                    row.Session.DurationMinutes, row.Session.CanBeBooked(),
                    settings.HasOwnHours(row.Product.ProductId) ? HoursOf(BookingRules.FromSettings(settings, row.Product.ProductId), row.Product.ProductId) : null))]);
        }

        private static BookingSessionHours HoursOf(BookingRules rules, int productId) => new(
            productId,
            [.. DaysOf(rules)],
            [.. RangesOf(rules)],
            BookingDays.Write(rules.LatestEnd),
            (int)rules.SlotIncrement.TotalMinutes,
            rules.MinimumNoticeDays,
            rules.HorizonMonths);

        private static IEnumerable<string> DaysOf(BookingRules rules) => Enum.GetValues<DayOfWeek>().Where(rules.Days.Contains).Select(d => d.ToString());

        private static IEnumerable<BookingStartRange> RangesOf(BookingRules rules) =>
            rules.StartWindows.Select(w => new BookingStartRange(BookingDays.Write(w.Start), BookingDays.Write(w.End)));
    }

    /// <summary>
    /// What an owner may set, and its limits. The admin screen offers the same choices; these are the check.
    /// </summary>
    public static class BookingAvailabilityLimits
    {
        public const int MaxStartRanges = 4;
        public const int MaxSessionsPerDay = 4;
        public const int MaxBufferMinutes = 240;
        public const int MaxNoticeDays = 60;
        public const int MaxHorizonMonths = 12;
        public static readonly IReadOnlyList<int> SlotIncrements = [15, 30, 60];
    }

    /// <summary>
    /// The current site's booking hours and limits
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetBookingAvailabilitySettingsQuery : IRequest<BookingAvailabilitySettingsModel>;

    public class GetBookingAvailabilitySettingsQueryHandler(ITenantSettings<BookingSettings> settings, ElysianContext context)
        : IRequestHandler<GetBookingAvailabilitySettingsQuery, BookingAvailabilitySettingsModel>
    {
        public async Task<BookingAvailabilitySettingsModel> Handle(GetBookingAvailabilitySettingsQuery request, CancellationToken cancellationToken) =>
            BookingAvailabilitySettingsModel.From(settings.Value, await context.QuerySessions().ToListAsync(cancellationToken));
    }

    /// <summary>
    /// Changes when the site can be booked. Only these values of the site's booking settings are touched; its
    /// email addresses and anything else it has set stay as they are. Bookings already made keep their times.
    /// </summary>
    /// <param name="SessionHours">
    /// The sessions that have hours of their own, and those hours. Every session left out goes back to the
    /// site's. Null leaves every session as it is.
    /// </param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveBookingAvailabilitySettingsCommand(
        IReadOnlyList<string?>? Days,
        IReadOnlyList<BookingStartRange?>? StartRanges,
        string? LatestEnd,
        int SlotIncrementMinutes,
        int MaxSessionsPerDay,
        int BufferMinutes,
        string? OtherEvents,
        int MinimumNoticeDays,
        int HorizonMonths,
        string? TimeZone,
        IReadOnlyList<BookingSessionHours?>? SessionHours = null) : IRequest<BookingAvailabilitySettingsModel>;

    public class SaveBookingAvailabilitySettingsCommandHandler(ElysianContext context, IMemoryCache cache,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, ITenantSettings<BookingSettings> settings)
        : IRequestHandler<SaveBookingAvailabilitySettingsCommand, BookingAvailabilitySettingsModel>
    {
        public async Task<BookingAvailabilitySettingsModel> Handle(SaveBookingAvailabilitySettingsCommand request, CancellationToken cancellationToken)
        {
            // A session deleted since the page was opened is left out, and its hours go with it
            var sessions = await context.QuerySessions().ToListAsync(cancellationToken);
            var values = Check(request, sessions.ToDictionary(s => s.Product.ProductId, s => s.Product.Name));

            await BookingSettingsWriter.WriteAsync(context, cache, multiTenantContextAccessor, values,
                "This site's booking settings can't be read, so nothing was changed.", cancellationToken);

            // What the site reads from now on: its other settings, with these laid over them
            var saved = TenantSettingsSection.Overlay(settings.Value, new JObject(values.Select(v => new JProperty(v.Key, v.Value))).ToString(), BookingSettings.SectionName);
            return BookingAvailabilitySettingsModel.From(saved, sessions);
        }

        /// <summary>
        /// The values to store, by setting name, or a validation error naming every field that is wrong
        /// </summary>
        /// <param name="sessions">
        /// The site's sessions, by product id, with their names. Hours for a session that isn't one of them
        /// are left out. Null takes every session given.
        /// </param>
        public static Dictionary<string, JToken> Check(SaveBookingAvailabilitySettingsCommand request, IReadOnlyDictionary<int, string>? sessions = null)
        {
            var failures = new List<ValidationFailure>();
            void Fail(string field, string message) => failures.Add(new ValidationFailure(field, message));

            // ---- Days, hours, and how far ahead
            var hours = CheckHours(request.Days, request.StartRanges, request.LatestEnd, request.SlotIncrementMinutes,
                request.MinimumNoticeDays, request.HorizonMonths, Fail);

            // ---- Sessions with hours of their own: the same checks, said with the session's name
            JObject? sessionHours = null;
            if (request.SessionHours != null)
            {
                sessionHours = [];
                foreach (var session in request.SessionHours)
                {
                    if (session == null || sessionHours.ContainsKey(BookingSettings.SessionKey(session.ProductId)))
                    {
                        Fail(nameof(request.SessionHours), "A session's hours couldn't be read. Refresh the page and try again.");
                        break;
                    }
                    var name = $"Session {session.ProductId}";
                    if (sessions != null && !sessions.TryGetValue(session.ProductId, out name!))
                    {
                        continue;
                    }

                    var own = CheckHours(session.Days, session.StartRanges, session.LatestEnd, session.SlotIncrementMinutes,
                        session.MinimumNoticeDays, session.HorizonMonths, (_, message) => Fail(nameof(request.SessionHours), $"{name}: {message}"));
                    sessionHours[BookingSettings.SessionKey(session.ProductId)] = own;
                }
            }

            // ---- How many
            if (request.MaxSessionsPerDay is < 0 or > BookingAvailabilityLimits.MaxSessionsPerDay)
            {
                Fail(nameof(request.MaxSessionsPerDay), $"A day can have up to {BookingAvailabilityLimits.MaxSessionsPerDay} sessions, or no limit.");
            }
            if (request.BufferMinutes is < 0 or > BookingAvailabilityLimits.MaxBufferMinutes || request.BufferMinutes % 15 != 0)
            {
                Fail(nameof(request.BufferMinutes), "The time kept clear around a session can be up to 4 hours, in quarter hours.");
            }
            var otherEvents = BookingDays.FindOtherEvents(request.OtherEvents);
            if (otherEvents == null)
            {
                Fail(nameof(request.OtherEvents), "Choose what other things on your calendar do.");
            }

            // The list is what the screen offers; the second check is that this machine knows the zone too
            var zone = BookingTimeZones.Find(request.TimeZone);
            if (zone == null || !TimeZoneInfo.TryFindSystemTimeZoneById(zone.Id, out _))
            {
                Fail(nameof(request.TimeZone), "Please choose a time zone from the list.");
            }

            if (failures.Count > 0)
            {
                throw new CustomValidationException(failures);
            }

            var values = new Dictionary<string, JToken>
            {
                [nameof(BookingSettings.MaxSessionsPerDay)] = request.MaxSessionsPerDay,
                [nameof(BookingSettings.BufferMinutes)] = request.BufferMinutes,
                [nameof(BookingSettings.OtherEvents)] = otherEvents!.Value.ToString(),
                [nameof(BookingSettings.TimeZone)] = zone!.Id,
            };
            foreach (var value in hours.Properties())
            {
                values[value.Name] = value.Value;
            }
            if (sessionHours != null)
            {
                values[nameof(BookingSettings.SessionHours)] = sessionHours;
            }
            return values;
        }

        /// <summary>
        /// Checks the days, hours and notice of the site or of one session, and gives them back as they are
        /// stored. What it gives back is only complete when <paramref name="fail"/> was never called.
        /// </summary>
        /// <param name="fail">Takes the name of the field that is wrong and what to tell the owner</param>
        private static JObject CheckHours(IReadOnlyList<string?>? givenDays, IReadOnlyList<BookingStartRange?>? givenRanges, string? givenLatestEnd,
            int slotIncrementMinutes, int minimumNoticeDays, int horizonMonths, Action<string, string> fail)
        {
            // ---- Days
            var days = new SortedSet<DayOfWeek>();
            var daysRead = true;
            foreach (var name in givenDays ?? [])
            {
                if (BookingDays.Find(name) is DayOfWeek day)
                {
                    days.Add(day);
                }
                else
                {
                    fail(nameof(SaveBookingAvailabilitySettingsCommand.Days), "One of the days isn't a day of the week.");
                    daysRead = false;
                    break;
                }
            }
            if (days.Count == 0 && daysRead)
            {
                fail(nameof(SaveBookingAvailabilitySettingsCommand.Days), "Choose at least one day, or nobody can book.");
            }

            // ---- Hours
            const string rangesField = nameof(SaveBookingAvailabilitySettingsCommand.StartRanges);
            var ranges = new List<(TimeOnly Start, TimeOnly End)>();
            var given = givenRanges ?? [];
            if (given.Count == 0)
            {
                fail(rangesField, "Add at least one range of hours a session can start in.");
            }
            else if (given.Count > BookingAvailabilityLimits.MaxStartRanges)
            {
                fail(rangesField, $"There can be up to {BookingAvailabilityLimits.MaxStartRanges} ranges of hours.");
            }
            else
            {
                foreach (var range in given)
                {
                    if (QuarterHour(range?.Start) is not TimeOnly start || QuarterHour(range?.End) is not TimeOnly end)
                    {
                        fail(rangesField, "Each range needs a start and an end on the quarter hour.");
                        break;
                    }
                    if (end < start)
                    {
                        fail(rangesField, "A range can't end before it starts.");
                        break;
                    }
                    ranges.Add((start, end));
                }

                ranges.Sort();
                if (ranges.Count == given.Count && ranges.Zip(ranges.Skip(1)).Any(pair => pair.Second.Start <= pair.First.End))
                {
                    fail(rangesField, "Two of the ranges overlap. Join them into one, or move them apart.");
                }
            }

            var latestEnd = QuarterHour(givenLatestEnd);
            if (latestEnd == null)
            {
                fail(nameof(SaveBookingAvailabilitySettingsCommand.LatestEnd), "Choose the time every session finishes by.");
            }
            else if (ranges.Count > 0 && latestEnd <= ranges[0].Start)
            {
                fail(nameof(SaveBookingAvailabilitySettingsCommand.LatestEnd), "Sessions have to finish after the first one can start.");
            }

            if (!BookingAvailabilityLimits.SlotIncrements.Contains(slotIncrementMinutes))
            {
                fail(nameof(SaveBookingAvailabilitySettingsCommand.SlotIncrementMinutes), "Start times can be offered every 15, 30 or 60 minutes.");
            }

            // ---- How far ahead
            if (minimumNoticeDays is < 0 or > BookingAvailabilityLimits.MaxNoticeDays)
            {
                fail(nameof(SaveBookingAvailabilitySettingsCommand.MinimumNoticeDays), $"The earliest booking can be up to {BookingAvailabilityLimits.MaxNoticeDays} days ahead.");
            }
            if (horizonMonths is < 1 or > BookingAvailabilityLimits.MaxHorizonMonths)
            {
                fail(nameof(SaveBookingAvailabilitySettingsCommand.HorizonMonths), $"The latest booking can be 1 to {BookingAvailabilityLimits.MaxHorizonMonths} months ahead.");
            }
            else if (minimumNoticeDays > 27 * horizonMonths)
            {
                fail(nameof(SaveBookingAvailabilitySettingsCommand.MinimumNoticeDays), "The earliest booking has to come before the latest one.");
            }

            return new JObject
            {
                [nameof(BookingSettings.Days)] = new JArray(days.Select(d => d.ToString())),
                [nameof(BookingSettings.StartWindows)] = new JArray(ranges.Select(r => new JObject
                {
                    [nameof(BookingSettings.StartWindow.Start)] = BookingDays.Write(r.Start),
                    [nameof(BookingSettings.StartWindow.End)] = BookingDays.Write(r.End),
                })),
                [nameof(BookingSettings.LatestEnd)] = latestEnd is TimeOnly finish ? BookingDays.Write(finish) : null,
                [nameof(BookingSettings.SlotIncrementMinutes)] = slotIncrementMinutes,
                [nameof(BookingSettings.MinimumNoticeDays)] = minimumNoticeDays,
                [nameof(BookingSettings.HorizonMonths)] = horizonMonths,
            };
        }

        private static TimeOnly? QuarterHour(string? value) =>
            BookingDays.FindTime(value?.Trim()) is TimeOnly time && time.Minute % 15 == 0 && time.Second == 0 ? time : null;
    }

    /// <summary>
    /// Writes values into the current site's own booking settings, leaving every other value it has alone
    /// </summary>
    public static class BookingSettingsWriter
    {
        /// <param name="unreadable">What to say when the stored settings aren't JSON</param>
        public static Task WriteAsync(ElysianContext context, IMemoryCache cache,
            IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, IReadOnlyDictionary<string, JToken> values,
            string unreadable, CancellationToken cancellationToken) =>
            WriteSectionAsync(context, cache, multiTenantContextAccessor, BookingSettings.SectionName, values, unreadable, cancellationToken);

        /// <summary>
        /// The same for any section a site may set for itself: the site's row for that section, then this
        /// instance's cached copy removed. The caller names the section; never pass one a visitor or an
        /// owner chose.
        /// </summary>
        /// <param name="section">A settings class's SectionName</param>
        /// <param name="unreadable">What to say when the stored settings aren't JSON</param>
        public static async Task WriteSectionAsync(ElysianContext context, IMemoryCache cache,
            IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, string section, IReadOnlyDictionary<string, JToken> values,
            string unreadable, CancellationToken cancellationToken)
        {
            var row = await context.TenantSettings.FirstOrDefaultAsync(s => s.Section == section, cancellationToken);
            if (row == null)
            {
                row = new TenantSetting { Section = section, Json = "{}" };
                context.TenantSettings.Add(row);
            }

            JObject json;
            try
            {
                json = string.IsNullOrWhiteSpace(row.Json) ? [] : JObject.Parse(row.Json);
            }
            catch (Newtonsoft.Json.JsonException)
            {
                throw new ConflictException(unreadable);
            }

            foreach (var (name, value) in values)
            {
                // Settings are read without regard to case, so "timeZone" and "TimeZone" are the same value
                foreach (var existing in json.Properties().Where(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    existing.Remove();
                }
                json[name] = value;
            }
            row.Json = json.ToString(Newtonsoft.Json.Formatting.None);

            await context.SaveChangesAsync(cancellationToken);

            // This instance reads the new values at once; others pick them up when their copy runs out
            var tenantId = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Id!;
            cache.Remove(TenantSettingsSection.CacheKey(tenantId, section));
        }
    }
}
