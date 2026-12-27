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
        Payments.Deposits deposits, ILogger<GetBookingsQueryHandler> logger) : IRequestHandler<GetBookingsQuery, BookingListModel>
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
            // A hold that was never paid for is not a booking, and neither is one that was declined or cancelled.
            // Its event is removed; until it is, neither is listed.
            var letGo = records.Where(b => Gone(b.Status)).Select(b => b.CalendarEventId).ToHashSet(StringComparer.Ordinal);
            var bookings = new List<BookingListItemModel>();

            // What the photographer can do about a booking that hasn't happened yet. Deposits off: nothing,
            // and the page is as it always was.
            var offered = past ? new Offered(false, false) : await OfferedAsync(preview: false, cancellationToken);
            // A test booking is the owner's to approve while the site's payments are in sandbox: its link to pay leads to the sandbox
            var offeredTest = !past && records.Any(r => r.IsTest) ? await OfferedAsync(preview: true, cancellationToken) : offered;
            var recordIds = records.Select(r => r.SessionBookingId).ToList();
            var refunds = (await context.BookingPayments.AsNoTracking()
                    .Where(p => recordIds.Contains(p.SessionBookingId) && p.RefundedCents != null)
                    .Select(p => new { p.SessionBookingId, p.RefundedCents })
                    .ToListAsync(cancellationToken))
                .GroupBy(p => p.SessionBookingId)
                .ToDictionary(g => g.Key, g => g.Sum(p => p.RefundedCents ?? 0));

            foreach (var calendarEvent in events ?? [])
            {
                if (letGo.Contains(calendarEvent.Id))
                {
                    continue;
                }

                var state = calendarEvent.Tentative ? BookingListStates.Pending : BookingListStates.Confirmed;
                if (recordsByEvent.Remove(calendarEvent.Id, out var record))
                {
                    bookings.Add(Item(record, calendarEvent.Start, calendarEvent.End, state, record.IsTest ? offeredTest : offered, refunds, past));
                }
                else
                {
                    bookings.Add(new BookingListItemModel(calendarEvent.Id, Title(calendarEvent.Summary), calendarEvent.Start,
                        calendarEvent.End, state, null));
                }
            }

            // Records with no event in the range: their state is unknown without the calendar, and with it
            // they are no longer at this time
            foreach (var record in recordsByEvent.Values.Where(r => !Gone(r.Status)))
            {
                bookings.Add(Item(record, record.Start, record.End,
                    events == null ? BookingListStates.Unknown : BookingListStates.NotOnCalendar, record.IsTest ? offeredTest : offered, refunds, past));
            }

            // An event is found by overlap, so one under way, or one that ended a moment ago, can come back
            // on the wrong side of now
            var listed = bookings.Where(b => past ? b.Start < now : b.Start >= now);
            listed = past ? listed.OrderByDescending(b => b.Start) : listed.OrderBy(b => b.Start);

            var tests = await context.SessionBookings.CountAsync(b => b.IsTest, cancellationToken);
            return new BookingListModel(events != null, [.. listed.Take(MaxBookings)], tests);
        }

        /// <param name="Approve">A link to pay can be sent right now: deposits are on and the account can take them</param>
        /// <param name="End">The owner has deposits switched on, so requests are theirs to decline or mark as paid</param>
        private sealed record Offered(bool Approve, bool End);

        /// <param name="preview">Asked for a test booking</param>
        private async Task<Offered> OfferedAsync(bool preview, CancellationToken cancellationToken)
        {
            try
            {
                return new Offered(await deposits.ActiveAsync(preview, cancellationToken) != null,
                    deposits.ModeFor(preview) != Infrastructure.Settings.BookingDepositModes.Off);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Whether bookings can be approved couldn't be worked out");
                return new Offered(false, false);
            }
        }

        private static bool Gone(string status) => SessionBookingStatuses.Ended.Contains(status);

        /// <param name="fromCalendar">The state the calendar gives it, before what the record knows is applied</param>
        private static BookingListItemModel Item(SessionBooking record, DateTimeOffset start, DateTimeOffset end, string fromCalendar,
            Offered offered, Dictionary<Guid, int> refunds, bool past)
        {
            var paidOnline = record.Status == SessionBookingStatuses.Confirmed && record.DepositCents != null && record.PaidOutsideAt == null;
            var approved = record.Status == SessionBookingStatuses.AwaitingDeposit;
            // A request the photographer already confirmed by hand in their calendar is done with
            var open = record.Status == SessionBookingStatuses.Requested
                && fromCalendar is BookingListStates.Pending or BookingListStates.Unknown;
            // Confirmed here, wherever its event is now (removing the event by hand tells nobody and gives
            // nothing back), or a request confirmed by hand in the calendar
            var confirmed = record.Status == SessionBookingStatuses.Confirmed
                || (record.Status == SessionBookingStatuses.Requested && fromCalendar == BookingListStates.Confirmed);

            return new(record.SessionBookingId.ToString(), $"{record.SessionName} – {record.ClientName}", start, end, StateOf(record, fromCalendar),
                new BookingDetailsModel(record.SessionName, record.PriceCents, record.IsPriceFrom, record.ClientName, record.ClientEmail,
                    record.ClientPhone, record.Message, record.ReferralSource, record.ClientTimeZone, record.CreatedAt,
                    // A deposit is on a booking that was held or approved for one, and stays on it once paid
                    record.Status is SessionBookingStatuses.PendingPayment or SessionBookingStatuses.Confirmed or SessionBookingStatuses.AwaitingDeposit
                        ? record.DepositCents
                        : null,
                    paidOnline,
                    record.Status == SessionBookingStatuses.Confirmed && record.PaidOutsideAt != null,
                    refunds.TryGetValue(record.SessionBookingId, out var refunded) && refunded > 0 ? refunded : null,
                    approved ? record.ApprovedAt : null,
                    BookingReferences.For(record.SessionBookingId),
                    record.IsPreview && !record.IsTest,
                    record.SocialHandle,
                    record.IsTest),
                CanApprove: offered.Approve && (open || approved),
                CanDecline: approved || (offered.End && open),
                CanMarkPaid: approved || (offered.End && open),
                CanCancel: !past && confirmed);
        }

        /// <summary>
        /// What the record knows that the calendar can't say: a time still held for payment isn't a request
        /// waiting on the photographer, and a paid booking is confirmed even while its event still says tentative
        /// </summary>
        private static string StateOf(SessionBooking record, string fromCalendar) => record.Status switch
        {
            SessionBookingStatuses.PendingPayment => BookingListStates.AwaitingPayment,
            SessionBookingStatuses.AwaitingDeposit => BookingListStates.AwaitingDeposit,
            SessionBookingStatuses.Confirmed when fromCalendar == BookingListStates.Pending => BookingListStates.Confirmed,
            _ => fromCalendar,
        };

        private static string Title(string summary) =>
            summary.StartsWith(CreateBookingCommandHandler.PendingPrefix, StringComparison.OrdinalIgnoreCase)
                ? summary[CreateBookingCommandHandler.PendingPrefix.Length..]
                : summary;
    }
}
