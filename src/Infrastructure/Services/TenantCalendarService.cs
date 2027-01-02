using System.Text.Json;
using Elysian.Application.Features.Booking.Commands;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Services
{
    /// <summary>
    /// A sandbox's calendar: what was booked in the sandbox, and nothing else. The owner's real calendar isn't
    /// read, so their own busy times don't close any time here.
    /// </summary>
    public class SandboxCalendarService(ElysianContext context) : IGoogleCalendarService
    {
        public const string Name = "Your sandbox's own calendar";

        public async Task<List<CalendarEvent>> GetEventsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default) =>
            [.. (await BetweenAsync(from, to, cancellationToken)).Select(e => CalendarEvent.Timed(e.Start, e.End) with
            {
                IsBooking = Has(e, CreateBookingCommandHandler.SourceProperty, "true"),
            })];

        public async Task<List<TaggedCalendarEvent>> GetTaggedEventsAsync(DateTimeOffset from, DateTimeOffset to, string propertyName,
            string propertyValue, CancellationToken cancellationToken = default) =>
            [.. (await BetweenAsync(from, to, cancellationToken)).Where(e => Has(e, propertyName, propertyValue))
                .Select(e => new TaggedCalendarEvent(e.EventId, e.Summary, e.Start, e.End, e.Tentative))];

        public async Task<bool> CreateEventAsync(NewCalendarEvent calendarEvent, CancellationToken cancellationToken = default)
        {
            if (await context.SandboxCalendarEvents.AnyAsync(e => e.EventId == calendarEvent.Id, cancellationToken))
            {
                return false;
            }
            var row = new SandboxCalendarEvent
            {
                SandboxCalendarEventId = Guid.NewGuid(),
                EventId = calendarEvent.Id,
                Summary = Short(calendarEvent.Summary),
                Description = calendarEvent.Description ?? string.Empty,
                Start = calendarEvent.Start,
                End = calendarEvent.End,
                Tentative = calendarEvent.Tentative,
                PropertiesJson = JsonSerializer.Serialize(calendarEvent.PrivateProperties ?? new Dictionary<string, string>()),
            };
            context.SandboxCalendarEvents.Add(row);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateException)
            {
                // The same booking written twice at once: the other one is there
                context.Entry(row).State = EntityState.Detached;
                if (await context.SandboxCalendarEvents.AnyAsync(e => e.EventId == calendarEvent.Id, cancellationToken))
                {
                    return false;
                }
                throw;
            }
        }

        public async Task<bool> UpdateEventAsync(string id, CalendarEventChange change, CancellationToken cancellationToken = default)
        {
            var row = await context.SandboxCalendarEvents.FirstOrDefaultAsync(e => e.EventId == id && !e.IsGone, cancellationToken);
            if (row == null)
            {
                return false;
            }
            (row.Summary, row.Description, row.Tentative) = (Short(change.Summary), change.Description ?? string.Empty, change.Tentative);
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }

        public async Task<bool> DeleteEventAsync(string id, CancellationToken cancellationToken = default)
        {
            var row = await context.SandboxCalendarEvents.FirstOrDefaultAsync(e => e.EventId == id && !e.IsGone, cancellationToken);
            if (row == null)
            {
                return false;
            }
            row.IsGone = true;
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }

        public Task<string> VerifyAccessAsync(CancellationToken cancellationToken = default) => Task.FromResult(Name);

        public Task<string> VerifyAccessAsync(string accessToken, CancellationToken cancellationToken = default) => Task.FromResult(Name);

        private Task<List<SandboxCalendarEvent>> BetweenAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken) =>
            context.SandboxCalendarEvents.AsNoTracking().Where(e => !e.IsGone && e.End > from && e.Start < to).OrderBy(e => e.Start).ToListAsync(cancellationToken);

        private static string Short(string? text) => text is null ? string.Empty : text.Length <= 1000 ? text : text[..1000];

        private static bool Has(SandboxCalendarEvent row, string name, string value) =>
            JsonSerializer.Deserialize<Dictionary<string, string>>(row.PropertiesJson) is { } properties
            && properties.TryGetValue(name, out var found) && found == value;
    }

    /// <summary>
    /// The calendar everything is handed: Google's for a real site, and a stand-in for a site's sandbox, which
    /// never reaches Google however it was asked.
    /// </summary>
    public class TenantCalendarService(IMultiTenantContextAccessor<ElysianTenantInfo> tenants, Func<IGoogleCalendarService> google, SandboxCalendarService sandbox)
        : IGoogleCalendarService
    {
        private IGoogleCalendarService Calendar => SiteSandboxes.IsSandbox(tenants.MultiTenantContext?.TenantInfo) ? sandbox : google();

        public Task<List<CalendarEvent>> GetEventsAsync(DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken = default) =>
            Calendar.GetEventsAsync(from, to, cancellationToken);
        public Task<List<TaggedCalendarEvent>> GetTaggedEventsAsync(DateTimeOffset from, DateTimeOffset to, string propertyName, string propertyValue, CancellationToken cancellationToken = default) =>
            Calendar.GetTaggedEventsAsync(from, to, propertyName, propertyValue, cancellationToken);
        public Task<bool> CreateEventAsync(NewCalendarEvent calendarEvent, CancellationToken cancellationToken = default) =>
            Calendar.CreateEventAsync(calendarEvent, cancellationToken);
        public Task<bool> UpdateEventAsync(string id, CalendarEventChange change, CancellationToken cancellationToken = default) =>
            Calendar.UpdateEventAsync(id, change, cancellationToken);
        public Task<bool> DeleteEventAsync(string id, CancellationToken cancellationToken = default) => Calendar.DeleteEventAsync(id, cancellationToken);
        public Task<string> VerifyAccessAsync(CancellationToken cancellationToken = default) => Calendar.VerifyAccessAsync(cancellationToken);
        public Task<string> VerifyAccessAsync(string accessToken, CancellationToken cancellationToken = default) => Calendar.VerifyAccessAsync(accessToken, cancellationToken);
    }
}
