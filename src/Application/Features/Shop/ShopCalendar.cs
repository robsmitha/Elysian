using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Shop
{
    /// <summary>
    /// A shop's appointments on the Google Calendar its owner connected. Nothing here ever throws: a calendar
    /// that is not connected, was disconnected at Google, or is slow is a calendar that says nothing, and the
    /// site books as it would with none.
    /// </summary>
    /// <summary>
    /// Brings the business's calendar level with its appointments, for a site that follows one: every booked
    /// appointment still to come has a copy there, and one that was called off has none. Run after anything
    /// that books or ends an appointment, and again by the jobs, so a copy that couldn't be written is
    /// written the next time. Never throws. A site that follows no calendar gets no new copies, and still has
    /// the copy of a booking that was called off taken away: it may have stopped following since.
    /// </summary>
    public class ShopCalendarSync(Infrastructure.Context.ElysianContext context, TimeProvider timeProvider, ILogger<ShopCalendarSync> logger, IShopCalendar? calendar = null)
    {
        /// <summary>The most appointments looked at in one go: the rest wait for the next</summary>
        public const int Batch = 50;

        /// <returns>How many copies were written or taken away</returns>
        public async Task<int> LevelAsync(CancellationToken cancellationToken)
        {
            try
            {
                if (calendar == null)
                {
                    return 0;
                }

                var now = timeProvider.GetUtcNow();
                var changed = 0;
                var follows = (await context.ShopSettingAsync(cancellationToken)).ServicesFollowCalendar;
                var missing = !follows ? [] : await context.ShopOrders.Include(o => o.Lines)
                    // A test booking is its owner trying the site out: it takes its time here and is never put on their real calendar
                    .Where(o => o.Method == ShopMethods.Service && o.CalendarEventId == null && o.WindowEnd > now && !o.IsTest
                        && (o.Status == ShopOrderStatuses.New || o.Status == ShopOrderStatuses.Preparing || o.Status == ShopOrderStatuses.Ready))
                    .OrderBy(o => o.WindowStart).Take(Batch).ToListAsync(cancellationToken);
                foreach (var order in missing)
                {
                    var what = order.Lines.OrderBy(l => l.SortOrder).Select(l => l.Name).FirstOrDefault() ?? "Appointment";
                    // The customer's name is theirs to give and the owner's to read: it goes to the owner's own calendar and nowhere else
                    var where = order.ServiceAt == ShopServicePlaces.Customer ? ShopEmails.AddressOf(order) : null;
                    var about = string.Join("\n", new[] { $"Booking #{order.Number}", order.CustomerPhone, where }.Where(s => !string.IsNullOrWhiteSpace(s)));
                    if (await calendar.PutAsync(order, $"{what}: {order.CustomerName}", about, cancellationToken) is { } id)
                    {
                        order.CalendarEventId = id;
                        changed++;
                    }
                }

                var gone = await context.ShopOrders
                    .Where(o => o.Method == ShopMethods.Service && o.CalendarEventId != null
                        && (o.Status == ShopOrderStatuses.Cancelled || o.Status == ShopOrderStatuses.Expired))
                    .Take(Batch).ToListAsync(cancellationToken);
                foreach (var order in gone)
                {
                    if (await calendar.RemoveAsync(order.CalendarEventId!, cancellationToken))
                    {
                        order.CalendarEventId = null;
                        changed++;
                    }
                }

                if (changed > 0)
                {
                    await context.SaveChangesAsync(cancellationToken);
                }
                return changed;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The appointment is the database's; its copy can wait for the next run
                logger.LogWarning(ex, "A shop's calendar couldn't be brought level with its appointments");
                return 0;
            }
        }
    }

    public class GoogleShopCalendar(IGoogleCalendarService google, IMultiTenantContextAccessor<ElysianTenantInfo> tenant,
        ILogger<GoogleShopCalendar> logger, IMemoryCache? cache = null) : IShopCalendar
    {
        /// <summary>The private property an appointment's copy carries, with the order's id</summary>
        public const string OrderProperty = "elysianShopOrder";

        /// <summary>How long what the calendar said is believed: a customer choosing a time asks several times in a minute</summary>
        public static readonly TimeSpan Kept = TimeSpan.FromSeconds(60);

        /// <summary>An appointment's event id is made from its order's, so writing it twice makes one event. Google allows a to v and digits.</summary>
        public static string EventId(Guid orderId) => $"shop{orderId:N}";

        public async Task<IReadOnlyList<ShopBusy>> BusyAsync(DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone, CancellationToken cancellationToken)
        {
            // Kept per site and day asked from: the range a page asks for starts "now", which is never the same twice
            var key = $"shop-busy:{tenant.MultiTenantContext?.TenantInfo?.Id}:{DateOnly.FromDateTime(from.UtcDateTime):O}:{(int)(to - from).TotalDays}";
            if (cache != null && cache.TryGetValue(key, out IReadOnlyList<ShopBusy>? kept) && kept != null)
            {
                return kept;
            }

            try
            {
                var events = await google.GetEventsAsync(from, to, cancellationToken);
                // The site's own appointments are on the calendar too (PutAsync): their time is counted from the
                // database, lane by lane, and counting the copy as well would close every lane for one booking.
                // What the owner marked "free" takes no time.
                IReadOnlyList<ShopBusy> busy = [.. events.Where(e => !e.IsBooking && !e.IsFree).Select(e => Busy(e, zone)).OfType<ShopBusy>()];
                cache?.Set(key, busy, Kept);
                return busy;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "A shop's calendar couldn't be read; its times are offered without it");
                return [];
            }
        }

        public async Task<string?> PutAsync(ShopOrder order, string title, string? description, CancellationToken cancellationToken)
        {
            if (order.WindowStart is not { } start || order.WindowEnd is not { } end)
            {
                return null;
            }

            var id = EventId(order.ShopOrderId);
            try
            {
                // False is "it is there already": the same appointment written a second time
                await google.CreateEventAsync(new NewCalendarEvent(id, title, description ?? string.Empty, start, end, order.TimeZone, Tentative: false,
                    new Dictionary<string, string>
                    {
                        [Booking.Commands.CreateBookingCommandHandler.SourceProperty] = "true",
                        [OrderProperty] = order.ShopOrderId.ToString(),
                    }), cancellationToken);
                return id;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Order {Number}'s appointment couldn't be copied to the calendar", order.Number);
                return null;
            }
        }

        public async Task<bool> RemoveAsync(string eventId, CancellationToken cancellationToken)
        {
            try
            {
                // False is "already gone", which is what was wanted
                await google.DeleteEventAsync(eventId, cancellationToken);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "An appointment's copy couldn't be taken off the calendar");
                return false;
            }
        }

        private static ShopBusy? Busy(CalendarEvent calendarEvent, TimeZoneInfo zone)
        {
            if (calendarEvent is { Start: { } start, End: { } end })
            {
                return end > start ? new ShopBusy(start, end) : null;
            }
            if (calendarEvent is { AllDayStart: { } first, AllDayEnd: { } after } && after > first)
            {
                return new ShopBusy(ShopWindows.Utc(first, 0, zone), ShopWindows.Utc(after, 0, zone));
            }
            return null;
        }
    }
}
