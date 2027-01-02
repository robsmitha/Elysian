using System.Reflection;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking.Models;
using Elysian.Application.Features.Payments;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Settings;
using FluentValidation.TestHelper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Payments
{
    /// <summary>
    /// The photographer cancelling a booking that was confirmed
    /// </summary>
    public partial class DepositBookingTests
    {
        [Fact]
        public async Task Cancelling_with_a_refund_gives_the_deposit_back_frees_the_time_and_tells_the_client()
        {
            var id = await Paid();

            var result = await Cancel(id, refund: true, "I've broken my wrist <sorry>.");

            Assert.Equal(new BookingActionResult(SessionBookingStatuses.Cancelled, Refunded: true), result);
            Assert.Equal([("acct_1", "pi_cs_test_1")], gateway.Refunded);
            Assert.Empty(calendar.Events);

            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Equal((SessionBookingStatuses.Cancelled, null, null), (record.Status, record.LinkTokenHash, record.HoldEndsAt));
            Assert.NotNull(record.CalendarSyncedAt);
            var payment = await host.OtherContext().BookingPayments.SingleAsync();
            Assert.Equal((BookingPaymentStatuses.Paid, 10000, clock.Now), (payment.Status, payment.RefundedCents!.Value, payment.RefundedAt!.Value));

            var email = Assert.Single(sent);
            Assert.Equal("dana@example.com", email.To);
            Assert.StartsWith("Your Family Session session on", email.Subject);
            Assert.EndsWith("is cancelled", email.Subject);
            Assert.Contains("I've broken my wrist <sorry>.", email.TextBody);
            Assert.Contains("I&#39;ve broken my wrist &lt;sorry&gt;.", email.HtmlBody);
            Assert.Contains("I've refunded $100 to the card", email.TextBody);
            Assert.Contains("refunded $100 to the card", email.HtmlBody);

            // Gone from the list, and the time is offered again: to the same client too
            Assert.Empty((await Bookings()).Bookings);
            Assert.Equal(BookingStatus.PaymentRequired, (await Book()).Status);
        }

        [Fact]
        public async Task A_deposit_is_given_back_on_the_account_it_was_paid_into_whichever_the_site_uses_now()
        {
            var id = await Paid();
            Assert.Equal("acct_1", (await host.OtherContext().BookingPayments.SingleAsync()).StripeAccountId);
            var account = await host.Context.PaymentAccounts.SingleAsync();
            account.StripeAccountId = "acct_2";
            await host.Context.SaveChangesAsync();

            await Cancel(id, refund: true);

            Assert.Equal([("acct_1", "pi_cs_test_1")], gateway.Refunded);
        }

        [Fact]
        public async Task Cancelling_without_a_refund_keeps_the_deposit_and_the_email_says_nothing_of_it()
        {
            var id = await Paid();

            var result = await Cancel(id, refund: false);

            Assert.Equal(new BookingActionResult(SessionBookingStatuses.Cancelled), result);
            Assert.Empty(gateway.Refunded);
            Assert.Null((await host.OtherContext().BookingPayments.SingleAsync()).RefundedCents);
            Assert.Empty(calendar.Events);
            var email = Assert.Single(sent);
            Assert.DoesNotContain("refund", email.TextBody + email.HtmlBody, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("deposit", email.TextBody + email.HtmlBody, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task Only_what_is_left_of_a_deposit_is_given_back_and_one_already_returned_isnt_asked_for_again()
        {
            var id = await Paid();
            var payment = await host.Context.BookingPayments.SingleAsync();
            payment.RefundedCents = 4000;
            await host.Context.SaveChangesAsync();

            Assert.True((await Cancel(id, refund: true)).Refunded);
            Assert.Contains("refunded $60 to the card", Assert.Single(sent).TextBody);
            Assert.Equal(10000, (await host.OtherContext().BookingPayments.SingleAsync()).RefundedCents);
        }

        [Fact]
        public async Task A_deposit_already_given_back_in_full_is_left_alone()
        {
            var id = await Paid();
            var payment = await host.Context.BookingPayments.SingleAsync();
            payment.RefundedCents = 10000;
            await host.Context.SaveChangesAsync();

            var result = await Cancel(id, refund: true);

            Assert.Equal((SessionBookingStatuses.Cancelled, false), (result.Status, result.Refunded));
            Assert.Empty(gateway.Refunded);
        }

        [Fact]
        public async Task When_Stripe_cannot_refund_nothing_is_cancelled_and_nobody_is_told()
        {
            var id = await Paid();
            gateway.FailRefunds = true;

            var failure = await Assert.ThrowsAsync<CustomValidationException>(() => Cancel(id, refund: true));

            var said = string.Join(' ', failure.Errors.SelectMany(e => e.Value));
            Assert.Contains("wasn't cancelled", said);
            Assert.DoesNotContain("secret", said);
            Assert.Equal(SessionBookingStatuses.Confirmed, (await host.OtherContext().SessionBookings.SingleAsync()).Status);
            Assert.Null((await host.OtherContext().BookingPayments.SingleAsync()).RefundedCents);
            Assert.Single(calendar.Events);
            Assert.Empty(sent);

            // And it goes through once Stripe can
            gateway.FailRefunds = false;
            Assert.True((await Cancel(id, refund: true)).Refunded);
        }

        [Fact]
        public async Task A_deposit_on_an_account_that_was_disconnected_cannot_be_refunded_here_but_the_booking_can_still_be_cancelled()
        {
            var id = await Paid();
            var account = await host.Context.PaymentAccounts.SingleAsync();
            account.DisconnectedAt = clock.Now;
            await host.Context.SaveChangesAsync();

            await Assert.ThrowsAsync<CustomValidationException>(() => Cancel(id, refund: true));
            Assert.Empty(gateway.Refunded);

            Assert.Equal(SessionBookingStatuses.Cancelled, (await Cancel(id, refund: false)).Status);
        }

        [Fact]
        public async Task A_calendar_that_cannot_be_reached_is_said_so_and_the_sweep_removes_the_event_later()
        {
            var id = await Paid();
            calendar.FailChanges = true;

            var result = await Cancel(id, refund: true);

            Assert.Equal(new BookingActionResult(SessionBookingStatuses.Cancelled, CalendarUpdated: false, Refunded: true), result);
            Assert.Single(calendar.Events);
            Assert.Null((await host.OtherContext().SessionBookings.SingleAsync()).CalendarSyncedAt);
            Assert.Single(sent);
            Assert.Empty((await Bookings()).Bookings);

            calendar.FailChanges = false;
            await Sweep();
            Assert.Empty(calendar.Events);
            Assert.Single(sent);
        }

        [Fact]
        public async Task The_client_is_told_of_the_time_the_session_was_moved_to_not_the_one_they_booked()
        {
            var id = await Paid();
            var (eventId, entry) = Assert.Single(calendar.Events);
            calendar.Events[eventId] = entry with { Start = entry.Start.AddDays(3), End = entry.End.AddDays(3) };

            await Cancel(id, refund: false);

            var moved = TimeZoneInfo.ConvertTime(start.AddDays(3), Eastern);
            Assert.Contains(moved.ToString("MMMM d, yyyy", System.Globalization.CultureInfo.InvariantCulture), Assert.Single(sent).TextBody.Replace("  ", " "));
        }

        [Fact]
        public async Task A_client_who_cannot_be_emailed_is_reported_and_the_booking_is_cancelled_all_the_same()
        {
            var id = await Paid();
            email.Setup(e => e.SendAsync(It.IsAny<Application.Interfaces.OutgoingEmail>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("Resend is down"));

            Assert.Equal(new BookingActionResult(SessionBookingStatuses.Cancelled, ClientTold: false), await Cancel(id, refund: false));
        }

        [Fact]
        public async Task The_list_offers_to_cancel_what_is_confirmed_and_nothing_else()
        {
            var id = await Paid();
            Assert.True(Assert.Single((await Bookings()).Bookings).CanCancel);

            // Removed from the calendar by hand: the client still has to be told, and the deposit is still held
            var (eventId, entry) = Assert.Single(calendar.Events);
            calendar.Events.Clear();
            var removed = Assert.Single((await Bookings()).Bookings);
            Assert.Equal((BookingListStates.NotOnCalendar, true), (removed.State, removed.CanCancel));
            Assert.Equal(SessionBookingStatuses.Cancelled, (await Cancel(id, refund: true)).Status);
        }

        [Fact]
        public async Task A_booking_still_waiting_is_declined_not_cancelled()
        {
            var id = await Requested();
            Assert.False(Assert.Single((await Bookings()).Bookings).CanCancel);

            await Approve(id);
            Assert.False(Assert.Single((await Bookings()).Bookings).CanCancel);
            var failure = await Assert.ThrowsAsync<CustomValidationException>(() => Cancel(id, refund: false));
            Assert.Contains("Decline it instead", string.Join(' ', failure.Errors.SelectMany(e => e.Value)));

            await Decline(id);
            await Assert.ThrowsAsync<CustomValidationException>(() => Cancel(id, refund: false));
            await Assert.ThrowsAsync<NotFoundException>(() => Cancel(Guid.NewGuid(), refund: false));
        }

        [Fact]
        public async Task A_hold_being_paid_cannot_be_cancelled_and_a_cancelled_booking_cannot_be_again()
        {
            await Book();
            var held = (await host.OtherContext().SessionBookings.SingleAsync()).SessionBookingId;
            await Assert.ThrowsAsync<CustomValidationException>(() => Cancel(held, refund: false));

            gateway.CheckoutStates["cs_test_1"] = Application.Interfaces.CheckoutStatus.Paid;
            await Sweep();
            await Cancel(held, refund: true);
            await Assert.ThrowsAsync<CustomValidationException>(() => Cancel(held, refund: true));
            Assert.Single(gateway.Refunded);
        }

        [Fact]
        public async Task On_a_site_that_takes_no_deposits_a_request_confirmed_in_the_calendar_can_be_cancelled_and_the_time_booked_again()
        {
            booking.DepositMode = BookingDepositModes.Off;
            await Book();
            Assert.False(Assert.Single((await Bookings()).Bookings).CanCancel);

            var (eventId, entry) = Assert.Single(calendar.Events);
            calendar.Events[eventId] = entry with { Tentative = false };
            Assert.True(Assert.Single((await Bookings()).Bookings).CanCancel);
            sent.Clear();

            var id = (await host.OtherContext().SessionBookings.SingleAsync()).SessionBookingId;
            Assert.Equal(new BookingActionResult(SessionBookingStatuses.Cancelled), await Cancel(id, refund: true));
            Assert.Empty(calendar.Events);
            Assert.Single(sent);
            sent.Clear();

            // The same client asks for the same time again: a booking of its own, on the calendar, with its emails
            Assert.Equal(BookingStatus.Booked, (await Book()).Status);
            var again = Assert.Single(calendar.Events);
            Assert.NotEqual(eventId, again.Key);
            Assert.Equal(2, sent.Count);
            var records = await host.OtherContext().SessionBookings.ToListAsync();
            Assert.Equal(SessionBookingStatuses.Requested, Assert.Single(records, r => r.CalendarEventId == again.Key).Status);
            Assert.Equal(2, records.Count);

            // And a third time
            var second = records.Single(r => r.CalendarEventId == again.Key).SessionBookingId;
            await Cancel(second, refund: false);
            Assert.Equal(BookingStatus.Booked, (await Book()).Status);
            Assert.Single(calendar.Events);
        }

        [Fact]
        public async Task A_client_whose_request_was_declined_can_ask_for_the_same_time_again()
        {
            var id = await Requested();
            await Decline(id);

            Assert.Equal(BookingStatus.Booked, (await Book()).Status);

            Assert.Single(calendar.Events);
            Assert.Single((await Bookings()).Bookings);
        }

        [Fact]
        public void Cancelling_needs_the_same_permission_as_declining_and_keeps_the_note_out_of_the_logs()
        {
            Assert.Equal(PolicyNames.ProductWrite, typeof(CancelBookingCommand).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
            Assert.DoesNotContain("private words", new CancelBookingCommand(Guid.NewGuid(), true, "private words").ToString());

            var validator = new CancelBookingCommandValidator();
            validator.TestValidate(new CancelBookingCommand(Guid.NewGuid(), true, new string('x', 1000))).ShouldNotHaveAnyValidationErrors();
            validator.TestValidate(new CancelBookingCommand(Guid.NewGuid(), true, new string('x', 1001))).ShouldHaveValidationErrorFor(c => c.Note);
        }

        /// <summary>A booking whose deposit was paid online, with its emails set aside</summary>
        private async Task<Guid> Paid()
        {
            await Book();
            gateway.CheckoutStates["cs_test_1"] = Application.Interfaces.CheckoutStatus.Paid;
            await Sweep();
            sent.Clear();
            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Equal(SessionBookingStatuses.Confirmed, record.Status);
            return record.SessionBookingId;
        }

        private Task<BookingActionResult> Cancel(Guid id, bool refund, string? note = null) =>
            new CancelBookingCommandHandler(Approvals(host.Context), NullLogger<CancelBookingCommandHandler>.Instance)
                .Handle(new CancelBookingCommand(id, refund, note), default);
    }
}
