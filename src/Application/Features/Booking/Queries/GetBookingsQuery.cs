using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking.Commands;
using Elysian.Application.Features.Booking.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Booking.Queries
{
    /// <summary>
    /// The sessions booked through the site, with who booked them, for the admin app's Bookings page.
    ///
    /// Two sources are put together. The records (<see cref="SessionBooking"/>) say who booked what. The
    /// calendar says where each booking stands now, because the calendar is what the photographer edits: they
    /// confirm a booking there, move it, or delete it. So a booking's time and state come from its calendar
    /// event when it has one, and a booking made before records existed is listed from its event alone.
    /// </summary>
    /// <param name="Range"><see cref="BookingRanges.Upcoming"/> (the default) or <see cref="BookingRanges.Past"/></param>
    [Authorize(Policy = PolicyNames.PhotoRead)]
    public record GetBookingsQuery(string? Range = null) : IRequest<BookingListModel>;

    public static class BookingRanges
    {
        public const string Upcoming = "upcoming";
        public const string Past = "past";
    }

    public class GetBookingsQueryHandler(ElysianContext context, IGoogleCalendarService calendarService, TimeProvider timeProvider,
        ILogger<GetBookingsQueryHandler> logger) : IRequestHandler<GetBookingsQuery, BookingListModel>
    {
        /// <summary>How far ahead a session can be booked at the most, and a little more</summary>
        public const int UpcomingDays = 400;
        public const int PastDays = 90;
        public const int MaxBookings = 200;

        public async Task<BookingListModel> Handle(GetBookingsQuery request, CancellationToken cancellationToken)
        {
            var past = string.Equals(request.Range, BookingRanges.Past, StringComparison.OrdinalIgnoreCase);
            var now = timeProvider.GetUtcNow();
            var (from, to) = past ? (now.AddDays(-PastDays), now) : (now, now.AddDays(UpcomingDays));

            // Null when the calendar can't be read: the records are still listed, without their state
            List<TaggedCalendarEvent>? events = null;
            try
            {
                events = await calendarService.GetTaggedEventsAsync(from, to, CreateBookingCommandHandler.SourceProperty, "true",
                    cancellationToken);
            }
            catch (CalendarAuthorizationException)
            {
                // Not connected, or the connection needs attention. The Integrations page says which.
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Bookings couldn't be read from Google Calendar");
            }

            // A record belongs in the list when it was booked for a time in the range, or when its event is
            // there now (the photographer moved it in from outside)
            var eventIds = (events ?? []).Select(e => e.Id).ToList();
            var inRange = context.SessionBookings.AsNoTracking()
                .Where(b => (b.Start >= from && b.Start < to) || eventIds.Contains(b.CalendarEventId));
            // Nearest to now first, so a limit drops the far end of the list
            var records = await (past ? inRange.OrderByDescending(b => b.Start) : inRange.OrderBy(b => b.Start))
                .Take(MaxBookings * 2)
                .ToListAsync(cancellationToken);

            var recordsByEvent = records.ToDictionary(b => b.CalendarEventId, StringComparer.Ordinal);
            // A hold that was never paid for is not a booking. Its event is removed; until it is, neither is listed.
            var letGo = records.Where(b => b.Status == SessionBookingStatuses.Expired).Select(b => b.CalendarEventId).ToHashSet(StringComparer.Ordinal);
            var bookings = new List<BookingListItemModel>();

            foreach (var calendarEvent in events ?? [])
            {
                if (letGo.Contains(calendarEvent.Id))
                {
                    continue;
                }

                var state = calendarEvent.Tentative ? BookingListStates.Pending : BookingListStates.Confirmed;
                if (recordsByEvent.Remove(calendarEvent.Id, out var record))
                {
                    bookings.Add(Item(record, calendarEvent.Start, calendarEvent.End, StateOf(record, state)));
                }
                else
                {
                    bookings.Add(new BookingListItemModel(calendarEvent.Id, Title(calendarEvent.Summary), calendarEvent.Start,
                        calendarEvent.End, state, null));
                }
            }

            // Records with no event in the range: their state is unknown without the calendar, and with it
            // they are no longer at this time
            foreach (var record in recordsByEvent.Values.Where(r => r.Status != SessionBookingStatuses.Expired))
            {
                bookings.Add(Item(record, record.Start, record.End,
                    StateOf(record, events == null ? BookingListStates.Unknown : BookingListStates.NotOnCalendar)));
            }

            // An event is found by overlap, so one under way, or one that ended a moment ago, can come back
            // on the wrong side of now
            var listed = bookings.Where(b => past ? b.Start < now : b.Start >= now);
            listed = past ? listed.OrderByDescending(b => b.Start) : listed.OrderBy(b => b.Start);

            return new BookingListModel(events != null, [.. listed.Take(MaxBookings)]);
        }

        private static BookingListItemModel Item(SessionBooking record, DateTimeOffset start, DateTimeOffset end, string state) =>
            new(record.SessionBookingId.ToString(), $"{record.SessionName} – {record.ClientName}", start, end, state,
                new BookingDetailsModel(record.SessionName, record.PriceCents, record.IsPriceFrom, record.ClientName, record.ClientEmail,
                    record.ClientPhone, record.Message, record.ReferralSource, record.ClientTimeZone, record.CreatedAt,
                    // A deposit is on a booking that was held for one, and stays on it once paid
                    record.Status is SessionBookingStatuses.PendingPayment or SessionBookingStatuses.Confirmed ? record.DepositCents : null,
                    record.Status == SessionBookingStatuses.Confirmed && record.DepositCents != null));

        /// <summary>
        /// What the record knows that the calendar can't say: a time still held for payment isn't a request
        /// waiting on the photographer, and a paid booking is confirmed even while its event still says tentative
        /// </summary>
        private static string StateOf(SessionBooking record, string fromCalendar) => record.Status switch
        {
            SessionBookingStatuses.PendingPayment => BookingListStates.AwaitingPayment,
            SessionBookingStatuses.Confirmed when fromCalendar == BookingListStates.Pending => BookingListStates.Confirmed,
            _ => fromCalendar,
        };

        private static string Title(string summary) =>
            summary.StartsWith(CreateBookingCommandHandler.PendingPrefix, StringComparison.OrdinalIgnoreCase)
                ? summary[CreateBookingCommandHandler.PendingPrefix.Length..]
                : summary;
    }
}
