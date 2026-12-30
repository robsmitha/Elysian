using System.Reflection;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Booking.Models;
using Elysian.Application.Features.Merchants.Commands;
using Elysian.Application.Features.Merchants.Models;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Platform.Commands;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using FluentValidation.TestHelper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Payments
{
    /// <summary>
    /// The photographer approves first: the client is emailed a link to pay, and paying confirms the session.
    /// Also declining, marking a deposit as paid another way, a session's own deposit, and refunds.
    /// </summary>
    public partial class DepositBookingTests
    {
        // ---- A request on a site where the photographer approves first

        [Fact]
        public async Task Where_the_photographer_approves_first_a_booking_is_a_request_that_says_a_link_to_pay_will_follow()
        {
            ApprovalFirst();

            var result = await Book();

            Assert.Equal(BookingStatus.Booked, result.Status);
            Assert.Null(result.Payment);
            Assert.Empty(gateway.Checkouts);

            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Equal(SessionBookingStatuses.Requested, record.Status);
            Assert.Null(record.DepositCents);

            var held = Assert.Single(calendar.Events.Values);
            Assert.True(held.Tentative);
            Assert.Contains("WAITING FOR YOUR APPROVAL", held.Description);
            Assert.Contains("$100 deposit", held.Description);

            Assert.Equal(2, sent.Count);
            Assert.Contains("Once I've approved it, I'll email you a link to pay your $100 deposit", sent[0].TextBody);
            Assert.DoesNotContain("within a day or two", sent[0].TextBody);
            Assert.Contains("waiting for your approval", sent[1].TextBody);
            Assert.Contains("Approve or decline it in the admin app", sent[1].TextBody);
            Assert.Contains("Approve or decline it in the admin app", sent[1].HtmlBody);
            Assert.DoesNotContain("couldn't be taken online", sent[1].TextBody);
        }

        [Fact]
        public async Task Approving_emails_the_client_a_link_to_the_sessions_own_page_and_keeps_the_time_held()
        {
            var id = await Requested();

            var result = await Approve(id);

            Assert.Equal(new BookingActionResult(SessionBookingStatuses.AwaitingDeposit), result);
            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Equal((SessionBookingStatuses.AwaitingDeposit, 10000, clock.Now), (record.Status, record.DepositCents!.Value, record.ApprovedAt!.Value));
            Assert.NotNull(record.CalendarSyncedAt);

            // One email, to the client, with the link. Only the token's hash is kept.
            var email = Assert.Single(sent);
            Assert.Equal("dana@example.com", email.To);
            Assert.Equal("Your Family Session session is approved: pay your deposit to confirm", email.Subject);
            var token = PayToken();
            Assert.Contains($"https://{Site}/booking/confirmed?pay={token}", email.TextBody);
            Assert.Contains($"https://{Site}/booking/confirmed?pay={token}", email.HtmlBody);
            Assert.Contains("$100", email.TextBody);
            Assert.True(BookingLinkTokens.IsWellFormed(token));
            Assert.Equal(BookingLinkTokens.Hash(token), record.LinkTokenHash);

            // Nothing can be paid until the client asks to
            Assert.Empty(gateway.Checkouts);
            Assert.Empty(await host.OtherContext().BookingPayments.ToListAsync());

            var held = Assert.Single(calendar.Events.Values);
            Assert.True(held.Tentative);
            Assert.StartsWith(BookingEvents.PendingPrefix, held.Summary);
            Assert.Contains("Status: APPROVED on", held.Description);
            Assert.Contains("Awaiting the $100 deposit", held.Description);

            // And nobody else is offered the time
            Assert.Equal(BookingStatus.Conflict, (await Book(email: "someone.else@example.com")).Status);
        }

        [Fact]
        public async Task The_link_shows_what_is_due_and_choosing_to_pay_makes_Stripes_page_then_and_there()
        {
            await Approve(await Requested());
            var token = PayToken();

            var shown = await Status(token);
            Assert.Equal(PublicBookingStates.AwaitingDeposit, shown.State);
            Assert.Equal((Slug, "Family Session", start, 10000), (shown.Slug, shown.Title, shown.Start, shown.DepositCents!.Value));
            Assert.Null(shown.PaymentUrl);
            Assert.Null(shown.HoldEndsAt);
            Assert.Empty(gateway.Checkouts);

            var paying = await StartPayment(token);

            Assert.Equal(PublicBookingStates.AwaitingDeposit, paying.State);
            Assert.Equal(FakePaymentGateway.Url("cs_test_1"), paying.PaymentUrl);
            var checkout = Assert.Single(gateway.Checkouts);
            Assert.Equal(("acct_1", 10000, "Deposit: Family Session", "dana@example.com", 0),
                (checkout.AccountId, checkout.AmountCents, checkout.Title, checkout.CustomerEmail, checkout.Attempt));
            Assert.Equal($"https://{Site}/booking/confirmed?paid={token}", checkout.SuccessUrl);
            // Going back from Stripe lands on the same page to pay from, and lets nothing go
            Assert.Equal($"https://{Site}/booking/confirmed?pay={token}", checkout.CancelUrl);
            Assert.Equal(clock.Now.AddMinutes(BookingPayments.PayMinutes), checkout.ExpiresAt);

            var payment = await host.OtherContext().BookingPayments.SingleAsync();
            Assert.Equal((10000, "cs_test_1", BookingPaymentStatuses.Pending, checkout.ExpiresAt),
                (payment.AmountCents, payment.CheckoutSessionId, payment.Status, payment.ExpiresAt));
            // So the sweep asks Stripe about it if nothing else does
            Assert.Equal(checkout.ExpiresAt, (await host.OtherContext().SessionBookings.SingleAsync()).HoldEndsAt);
        }

        [Fact]
        public async Task Paying_from_the_link_confirms_the_booking_its_calendar_event_and_emails_both_once()
        {
            await Approve(await Requested());
            var token = PayToken();
            await StartPayment(token);
            sent.Clear();
            Pay();

            Assert.Equal(PublicBookingStates.Confirmed, (await Status(token)).State);
            Assert.Equal(PublicBookingStates.Confirmed, (await Status(token)).State);
            await Sweep();

            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Equal(SessionBookingStatuses.Confirmed, record.Status);
            Assert.Null(record.PaidOutsideAt);
            Assert.Equal(BookingPaymentStatuses.Paid, (await host.OtherContext().BookingPayments.SingleAsync()).Status);

            var confirmed = Assert.Single(calendar.Events.Values);
            Assert.False(confirmed.Tentative);
            Assert.Equal("Family Session – Dana Castillo", confirmed.Summary);
            Assert.Contains("CONFIRMED. Deposit of $100 paid online", confirmed.Description);

            Assert.Equal(2, sent.Count);
            Assert.Contains("is confirmed", sent[0].Subject);
            Assert.StartsWith("New booking, deposit paid", sent[1].Subject);
        }

        [Fact]
        public async Task Choosing_to_pay_twice_returns_the_page_already_open()
        {
            await Approve(await Requested());
            var token = PayToken();

            var first = await StartPayment(token);
            var second = await StartPayment(token);

            Assert.Equal(first.PaymentUrl, second.PaymentUrl);
            Assert.Single(gateway.Checkouts);
            Assert.Single(await host.OtherContext().BookingPayments.ToListAsync());
        }

        [Fact]
        public async Task A_page_that_runs_out_lets_nothing_go_and_the_link_makes_another()
        {
            await Approve(await Requested());
            var token = PayToken();
            await StartPayment(token);

            clock.Now = clock.Now.AddMinutes(BookingPayments.PayMinutes + 1);
            await Sweep();

            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Equal(SessionBookingStatuses.AwaitingDeposit, record.Status);
            Assert.Null(record.HoldEndsAt);
            Assert.Equal(["cs_test_1"], gateway.Expired);
            Assert.Equal(BookingPaymentStatuses.Expired, (await host.OtherContext().BookingPayments.SingleAsync()).Status);
            // Still on the calendar, still held
            Assert.True(Assert.Single(calendar.Events.Values).Tentative);
            Assert.Equal(PublicBookingStates.AwaitingDeposit, (await Status(token)).State);

            var again = await StartPayment(token);

            Assert.Equal(FakePaymentGateway.Url("cs_test_2"), again.PaymentUrl);
            Assert.Equal(1, gateway.Checkouts[^1].Attempt);
            Pay();
            Assert.Equal(PublicBookingStates.Confirmed, (await Status(token)).State);
        }

        [Fact]
        public async Task When_the_deposit_cannot_be_taken_online_the_link_gives_nowhere_to_pay_and_nothing_is_made()
        {
            await Approve(await Requested());
            var account = await host.Context.PaymentAccounts.SingleAsync();
            account.CanTakePayments = false;
            await host.Context.SaveChangesAsync();

            var result = await StartPayment(PayToken());

            Assert.Equal(PublicBookingStates.AwaitingDeposit, result.State);
            Assert.Null(result.PaymentUrl);
            Assert.Empty(gateway.Checkouts);

            // And when Stripe refuses
            account.CanTakePayments = true;
            await host.Context.SaveChangesAsync();
            gateway.FailCheckouts = true;
            Assert.Null((await StartPayment(PayToken())).PaymentUrl);
            Assert.Empty(await host.OtherContext().BookingPayments.ToListAsync());
        }

        [Fact]
        public async Task The_link_of_a_request_that_was_never_approved_takes_no_payment()
        {
            // A time held to book has a token too, and it must not open the way to a second page
            await Book();
            var token = Token();

            var result = await StartPayment(token);

            Assert.Equal(PublicBookingStates.AwaitingPayment, result.State);
            Assert.Single(gateway.Checkouts);
            await Assert.ThrowsAsync<NotFoundException>(() => StartPayment("not-a-token"));
        }

        // ---- Approving: when it is refused, and sending the link again

        [Fact]
        public async Task Approving_again_sends_a_new_link_closes_the_page_opened_from_the_old_one_and_keeps_the_amount()
        {
            var id = await Requested();
            await Approve(id);
            var old = PayToken();
            await StartPayment(old);
            booking.DepositCents = 25000;
            clock.Now = clock.Now.AddHours(3);

            var result = await Approve(id);

            Assert.Equal(new BookingActionResult(SessionBookingStatuses.AwaitingDeposit), result);
            Assert.Equal(["cs_test_1"], gateway.Expired);
            var fresh = PayToken();
            Assert.NotEqual(old, fresh);
            await Assert.ThrowsAsync<NotFoundException>(() => Status(old));
            var shown = await Status(fresh);
            Assert.Equal((PublicBookingStates.AwaitingDeposit, 10000), (shown.State, shown.DepositCents!.Value));
            // First approved when it was first approved
            Assert.Equal(clock.Now.AddHours(-3), (await host.OtherContext().SessionBookings.SingleAsync()).ApprovedAt);
        }

        [Fact]
        public async Task Approving_again_a_booking_that_was_just_paid_finds_it_confirmed_and_sends_nothing()
        {
            var id = await Requested();
            await Approve(id);
            await StartPayment(PayToken());
            sent.Clear();
            Pay();

            var result = await Approve(id);

            Assert.Equal(new BookingActionResult(SessionBookingStatuses.Confirmed, PaidInTheMeantime: true), result);
            Assert.Equal(2, sent.Count);
            Assert.DoesNotContain(sent, e => e.Subject.Contains("approved"));
        }

        [Fact]
        public async Task A_link_cannot_be_sent_while_deposits_are_off_or_the_account_cannot_take_them()
        {
            var id = await Requested();

            booking.DepositMode = BookingDepositModes.Off;
            await Assert.ThrowsAsync<CustomValidationException>(() => Approve(id));

            ApprovalFirst();
            var account = await host.Context.PaymentAccounts.SingleAsync();
            account.CanTakePayments = false;
            await host.Context.SaveChangesAsync();
            await Assert.ThrowsAsync<CustomValidationException>(() => Approve(id));

            Assert.Equal(SessionBookingStatuses.Requested, (await host.OtherContext().SessionBookings.SingleAsync()).Status);
            Assert.Empty(sent);
        }

        [Fact]
        public async Task A_link_cannot_be_sent_from_a_site_with_no_address_or_for_a_time_that_has_passed()
        {
            ApprovalFirst();
            await Book();
            sent.Clear();
            var id = (await host.OtherContext().SessionBookings.SingleAsync()).SessionBookingId;

            // No primary address on record
            await Assert.ThrowsAsync<CustomValidationException>(() => Approve(id));

            AddSite();
            clock.Now = start.AddMinutes(1);
            await Assert.ThrowsAsync<CustomValidationException>(() => Approve(id));

            Assert.Empty(sent);
            await Assert.ThrowsAsync<NotFoundException>(() => Approve(Guid.NewGuid()));
        }

        [Fact]
        public async Task A_request_whose_deposit_could_not_be_taken_at_booking_can_be_approved_the_same_way()
        {
            // Deposits are required to book, and Stripe refused this one: it came through as a request
            AddSite();
            gateway.FailCheckouts = true;
            await Book();
            gateway.FailCheckouts = false;
            sent.Clear();
            var id = (await host.OtherContext().SessionBookings.SingleAsync()).SessionBookingId;

            var result = await Approve(id);

            Assert.Equal(SessionBookingStatuses.AwaitingDeposit, result.Status);
            Assert.Contains("?pay=", Assert.Single(sent).TextBody);
            // The page it is paid on is its own, not the one Stripe refused
            Assert.NotNull((await StartPayment(PayToken())).PaymentUrl);
        }

        [Fact]
        public async Task The_photographer_is_told_when_the_clients_email_could_not_be_sent()
        {
            var id = await Requested();
            email.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("Resend is down"));

            var result = await Approve(id);

            Assert.Equal(new BookingActionResult(SessionBookingStatuses.AwaitingDeposit, ClientTold: false), result);
            Assert.Equal(SessionBookingStatuses.AwaitingDeposit, (await host.OtherContext().SessionBookings.SingleAsync()).Status);
        }

        // ---- Declining

        [Fact]
        public async Task Declining_a_request_lets_the_time_go_and_tells_the_client_in_the_photographers_words()
        {
            var id = await Requested();

            var result = await Decline(id, "I'm away that week <sorry>.");

            Assert.Equal(new BookingActionResult(SessionBookingStatuses.Declined), result);
            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Equal(SessionBookingStatuses.Declined, record.Status);
            Assert.NotNull(record.CalendarSyncedAt);
            Assert.Empty(calendar.Events);

            var email = Assert.Single(sent);
            Assert.Equal("dana@example.com", email.To);
            Assert.StartsWith("About your Family Session session request for", email.Subject);
            Assert.Contains("I'm away that week <sorry>.", email.TextBody);
            Assert.Contains("I&#39;m away that week &lt;sorry&gt;.", email.HtmlBody);
            Assert.Contains("Nothing was charged", email.TextBody);

            // Gone from the list, and the time is offered again
            Assert.Empty((await Bookings()).Bookings);
            Assert.Equal(BookingStatus.Booked, (await Book(email: "someone.else@example.com")).Status);
        }

        [Fact]
        public async Task Declining_after_approving_closes_the_page_first_and_the_link_then_takes_nothing()
        {
            var id = await Requested();
            await Approve(id);
            var token = PayToken();
            await StartPayment(token);
            sent.Clear();

            var result = await Decline(id);

            Assert.Equal(SessionBookingStatuses.Declined, result.Status);
            Assert.Equal(["cs_test_1"], gateway.Expired);
            Assert.Equal(BookingPaymentStatuses.Expired, (await host.OtherContext().BookingPayments.SingleAsync()).Status);
            Assert.Empty(calendar.Events);
            Assert.DoesNotContain("pay", Assert.Single(sent).TextBody, StringComparison.OrdinalIgnoreCase);

            // The token is forgotten with the booking
            await Assert.ThrowsAsync<NotFoundException>(() => StartPayment(token));
            Assert.Single(gateway.Checkouts);
        }

        [Fact]
        public async Task Declining_a_booking_that_is_paid_in_the_same_moment_confirms_it_instead()
        {
            var id = await Requested();
            await Approve(id);
            await StartPayment(PayToken());
            sent.Clear();
            gateway.PayOnExpire = true;

            var result = await Decline(id, "Sorry!");

            Assert.Equal(new BookingActionResult(SessionBookingStatuses.Confirmed, PaidInTheMeantime: true), result);
            Assert.Equal(SessionBookingStatuses.Confirmed, (await host.OtherContext().SessionBookings.SingleAsync()).Status);
            Assert.False(Assert.Single(calendar.Events.Values).Tentative);
            Assert.Equal(2, sent.Count);
            Assert.DoesNotContain(sent, e => e.TextBody.Contains("Sorry!"));
        }

        [Fact]
        public async Task A_page_opened_in_the_moment_a_booking_is_declined_is_closed_too_and_a_payment_on_it_wins()
        {
            var id = await Requested();
            await Approve(id);
            var token = PayToken();
            sent.Clear();

            // The client presses Pay after the decline has looked for open pages and before it is saved
            var other = host.OtherContext();
            var built = Services(other);
            var approvals = new BookingApprovals(other, built.Payments, built.Mailer, clock, NullLogger<BookingApprovals>.Instance);
            var declined = await approvals.FindOpenAsync(id, "declined", default);
            Assert.False(await approvals.SettleFirstAsync(declined, default));
            await StartPayment(token);
            declined.Status = SessionBookingStatuses.Declined;
            await approvals.SaveAsync(declined, default);

            gateway.PayOnExpire = true;
            Assert.True(await approvals.CloseAfterAsync(declined, default));

            Assert.Equal(SessionBookingStatuses.Confirmed, (await host.OtherContext().SessionBookings.SingleAsync()).Status);
            Assert.Equal(BookingPaymentStatuses.Paid, (await host.OtherContext().BookingPayments.SingleAsync()).Status);
            Assert.Equal(2, sent.Count);
        }

        [Fact]
        public async Task A_page_cannot_be_opened_for_a_booking_declined_in_the_same_moment()
        {
            var id = await Requested();
            await Approve(id);
            var token = PayToken();

            // The decline lands while Stripe is making the page
            gateway.BeforeCreate = async () =>
            {
                var other = host.OtherContext();
                var row = await other.SessionBookings.SingleAsync();
                row.Status = SessionBookingStatuses.Declined;
                await other.SaveChangesAsync();
            };

            var result = await StartPayment(token);

            Assert.Null(result.PaymentUrl);
            Assert.Equal(PublicBookingStates.Declined, result.State);
            // Made at Stripe, and closed again at once: nothing here would know of a payment on it
            Assert.Equal(["cs_test_1"], gateway.Expired);
            Assert.Single(gateway.Checkouts);
        }

        [Fact]
        public async Task When_Stripe_cannot_be_asked_to_close_the_page_nothing_is_declined()
        {
            var id = await Requested();
            await Approve(id);
            await StartPayment(PayToken());
            sent.Clear();
            gateway.FailCheckoutReads = true;

            await Assert.ThrowsAsync<CustomValidationException>(() => Decline(id));
            await Assert.ThrowsAsync<CustomValidationException>(() => MarkPaid(id));

            Assert.Equal(SessionBookingStatuses.AwaitingDeposit, (await host.OtherContext().SessionBookings.SingleAsync()).Status);
            Assert.Single(calendar.Events);
            Assert.Empty(sent);
        }

        [Fact]
        public async Task Only_an_open_booking_can_be_approved_declined_or_marked_as_paid()
        {
            // Held while the client pays to book
            await Book();
            var held = (await host.OtherContext().SessionBookings.SingleAsync()).SessionBookingId;
            await Assert.ThrowsAsync<CustomValidationException>(() => Decline(held));
            await Assert.ThrowsAsync<CustomValidationException>(() => MarkPaid(held));
            await Assert.ThrowsAsync<CustomValidationException>(() => Approve(held));

            // Paid
            Pay();
            await Status();
            await Assert.ThrowsAsync<CustomValidationException>(() => Decline(held));
            await Assert.ThrowsAsync<CustomValidationException>(() => MarkPaid(held));
            Assert.Equal(SessionBookingStatuses.Confirmed, (await host.OtherContext().SessionBookings.SingleAsync()).Status);
        }

        [Fact]
        public void A_note_to_a_declined_client_has_a_limit_and_stays_out_of_the_log()
        {
            var validator = new DeclineBookingCommandValidator();
            validator.TestValidate(new DeclineBookingCommand(Guid.NewGuid(), new string('x', 1000))).ShouldNotHaveAnyValidationErrors();
            validator.TestValidate(new DeclineBookingCommand(Guid.NewGuid())).ShouldNotHaveAnyValidationErrors();
            validator.TestValidate(new DeclineBookingCommand(Guid.NewGuid(), new string('x', 1001))).ShouldHaveValidationErrorFor(c => c.Note);

            Assert.DoesNotContain("private words", new DeclineBookingCommand(Guid.NewGuid(), "private words").ToString());
            Assert.DoesNotContain("secret-token", new StartBookingPaymentCommand("secret-token") { SiteHost = Site }.ToString());
        }

        // ---- Paid another way

        [Fact]
        public async Task Marking_a_deposit_as_paid_another_way_confirms_the_booking_without_Stripe()
        {
            var id = await Requested();
            await Approve(id);
            var token = PayToken();
            await StartPayment(token);
            sent.Clear();

            var result = await MarkPaid(id);

            Assert.Equal(new BookingActionResult(SessionBookingStatuses.Confirmed), result);
            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Equal((SessionBookingStatuses.Confirmed, clock.Now), (record.Status, record.PaidOutsideAt!.Value));
            // The page is closed, so the deposit can't be taken a second time
            Assert.Equal(["cs_test_1"], gateway.Expired);
            Assert.Equal(BookingPaymentStatuses.Expired, (await host.OtherContext().BookingPayments.SingleAsync()).Status);

            var confirmed = Assert.Single(calendar.Events.Values);
            Assert.False(confirmed.Tentative);
            Assert.Equal("Family Session – Dana Castillo", confirmed.Summary);
            Assert.Contains("CONFIRMED. Deposit marked as paid by you", confirmed.Description);
            Assert.DoesNotContain("Stripe", confirmed.Description);

            // The client is told; the photographer just did it and isn't
            var email = Assert.Single(sent);
            Assert.Equal("dana@example.com", email.To);
            Assert.Contains("is confirmed", email.Subject);
            Assert.DoesNotContain("Stripe", email.TextBody);

            // The link now says confirmed and takes nothing
            Assert.Equal(PublicBookingStates.Confirmed, (await StartPayment(token)).State);
            Assert.Single(gateway.Checkouts);

            var listed = Assert.Single((await Bookings()).Bookings);
            Assert.Equal(BookingListStates.Confirmed, listed.State);
            Assert.Equal((false, true), (listed.Details!.DepositPaid, listed.Details.DepositPaidOutside));
            Assert.False(listed.CanApprove || listed.CanDecline || listed.CanMarkPaid);
        }

        [Fact]
        public async Task A_request_can_be_marked_as_paid_without_ever_being_approved()
        {
            var id = await Requested();

            var result = await MarkPaid(id);

            Assert.Equal(SessionBookingStatuses.Confirmed, result.Status);
            Assert.False(Assert.Single(calendar.Events.Values).Tentative);
            Assert.Empty(gateway.Checkouts);
        }

        [Fact]
        public async Task Marking_as_paid_a_booking_the_client_pays_online_in_the_same_moment_keeps_the_online_payment()
        {
            var id = await Requested();
            await Approve(id);
            await StartPayment(PayToken());
            sent.Clear();
            gateway.PayOnExpire = true;

            var result = await MarkPaid(id);

            Assert.Equal(new BookingActionResult(SessionBookingStatuses.Confirmed, PaidInTheMeantime: true), result);
            var record = await host.OtherContext().SessionBookings.SingleAsync();
            Assert.Null(record.PaidOutsideAt);
            Assert.Contains("paid online", Assert.Single(calendar.Events.Values).Description);
            Assert.Equal(2, sent.Count);
        }

        // ---- The Bookings page

        [Fact]
        public async Task The_bookings_list_offers_what_can_be_done_only_where_deposits_are_on()
        {
            var id = await Requested();

            var requested = Assert.Single((await Bookings()).Bookings);
            Assert.Equal(BookingListStates.Pending, requested.State);
            Assert.True(requested.CanApprove && requested.CanDecline && requested.CanMarkPaid);
            Assert.Null(requested.Details!.DepositCents);

            await Approve(id);
            var approved = Assert.Single((await Bookings()).Bookings);
            Assert.Equal(BookingListStates.AwaitingDeposit, approved.State);
            Assert.Equal((10000, false, clock.Now), (approved.Details!.DepositCents!.Value, approved.Details.DepositPaid, approved.Details.ApprovedAt!.Value));
            Assert.True(approved.CanApprove && approved.CanDecline && approved.CanMarkPaid);

            // The account stops taking payments: no new link, and it can still be ended
            var account = await host.Context.PaymentAccounts.SingleAsync();
            account.CanTakePayments = false;
            await host.Context.SaveChangesAsync();
            var paused = Assert.Single((await Bookings()).Bookings);
            Assert.Equal((false, true, true), (paused.CanApprove, paused.CanDecline, paused.CanMarkPaid));

            // Deposits switched off: one already approved can still be ended
            booking.DepositMode = BookingDepositModes.Off;
            var off = Assert.Single((await Bookings()).Bookings);
            Assert.Equal((false, true, true), (off.CanApprove, off.CanDecline, off.CanMarkPaid));
        }

        [Fact]
        public async Task With_deposits_off_the_bookings_list_offers_nothing_new()
        {
            booking.DepositMode = BookingDepositModes.Off;
            await Book();

            var listed = Assert.Single((await Bookings()).Bookings);

            Assert.Equal(BookingListStates.Pending, listed.State);
            Assert.False(listed.CanApprove || listed.CanDecline || listed.CanMarkPaid);
        }

        [Fact]
        public async Task A_request_the_photographer_already_confirmed_in_their_calendar_is_not_offered_for_approval()
        {
            await Requested();
            var key = calendar.Events.Keys.Single();
            calendar.Events[key] = calendar.Events[key] with { Tentative = false };

            var listed = Assert.Single((await Bookings()).Bookings);

            Assert.Equal(BookingListStates.Confirmed, listed.State);
            Assert.False(listed.CanApprove || listed.CanDecline || listed.CanMarkPaid);
        }

        // ---- A session's own deposit

        [Theory]
        // The session's own amount is used in place of the site's
        [InlineData(10000, 450d, false, 5000, 5000)]
        [InlineData(10000, 450d, false, 25000, 25000)]
        // And is still capped by a fixed price
        [InlineData(10000, 60d, false, 25000, 6000)]
        [InlineData(10000, 60d, true, 25000, 25000)]
        [InlineData(10000, 450d, false, null, 10000)]
        public void A_session_with_its_own_deposit_asks_for_that(int site, double? price, bool from, int? session, int expected) =>
            Assert.Equal(expected, Deposits.Amount(site, price is double p ? (decimal)p : null, from, session));

        [Fact]
        public async Task A_sessions_own_deposit_is_what_is_shown_held_for_and_charged()
        {
            var session = await host.Context.ProductSessions.SingleAsync();
            session.DepositCents = 5000;
            await host.Context.SaveChangesAsync();

            var shown = await Session();
            Assert.Equal((5000, BookingDepositModes.Required), (shown.DepositCents!.Value, shown.DepositMode));

            var result = await Book();
            Assert.Equal(5000, result.Payment!.DepositCents);
            Assert.Equal(5000, Assert.Single(gateway.Checkouts).AmountCents);
        }

        [Fact]
        public async Task A_session_says_when_its_deposit_is_paid()
        {
            Assert.Equal(BookingDepositModes.Required, (await Session()).DepositMode);

            ApprovalFirst();
            var approval = await Session();
            Assert.Equal((10000, BookingDepositModes.AfterApproval), (approval.DepositCents!.Value, approval.DepositMode));

            booking.DepositMode = BookingDepositModes.Off;
            var off = await Session();
            Assert.Null(off.DepositCents);
            Assert.Null(off.DepositMode);
        }

        [Fact]
        public async Task A_sessions_own_deposit_is_held_to_the_same_limits()
        {
            var validator = new SaveProductCommandValidator(host.Context);
            SaveProductCommand With(int? deposit) => new(new SaveProductRequest("Family Session", "", Slug, "", [], 7,
                ProductTypeId: (int)ProductTypes.Session, Price: 450m,
                Session: new SaveProductSession(60, null, "Portraits", null, null, null, 0, true, deposit)));
            async Task<bool> Refused(int? deposit) =>
                (await validator.TestValidateAsync(With(deposit))).Errors.Any(e => e.PropertyName.EndsWith("DepositCents"));

            Assert.False(await Refused(null));
            Assert.False(await Refused(5000));
            Assert.True(await Refused(99));
            Assert.True(await Refused(500_001));
        }

        // ---- The owner's settings

        [Fact]
        public async Task An_owner_can_choose_to_approve_first()
        {
            booking.DepositMode = BookingDepositModes.Off;

            var saved = await SaveDeposits("afterapproval", 15000);

            Assert.Equal(new DepositSettingsModel(BookingDepositModes.AfterApproval, 15000, IsLive: true), saved);
            var stored = await host.OtherContext().TenantSettings.SingleAsync(s => s.Section == BookingSettings.SectionName);
            Assert.Contains("\"DepositMode\":\"AfterApproval\"", stored.Json);

            await Assert.ThrowsAsync<CustomValidationException>(() => SaveDeposits(BookingDepositModes.AfterApproval, null));
        }

        [Fact]
        public async Task The_owner_is_told_when_Stripe_pauses_the_account_of_a_site_that_approves_first()
        {
            ApprovalFirst();
            gateway.Status = new PaymentAccountStatus(false, true);

            Assert.Equal("Paused by Stripe; the owner was told", await CheckAccount());
        }

        [Fact]
        public void Only_someone_who_manages_sessions_acts_on_a_booking_and_the_link_needs_no_sign_in()
        {
            Assert.Equal(PolicyNames.ProductWrite, typeof(ApproveBookingCommand).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
            Assert.Equal(PolicyNames.ProductWrite, typeof(DeclineBookingCommand).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
            Assert.Equal(PolicyNames.ProductWrite, typeof(MarkBookingPaidCommand).GetCustomAttribute<AuthorizeAttribute>()!.Policy);
            // A client has no sign-in: the token is the key
            Assert.Empty(typeof(StartBookingPaymentCommand).GetCustomAttributes<AuthorizeAttribute>());
        }

        // ---- Refunds

        [Fact]
        public async Task A_refund_made_in_Stripe_shows_on_the_booking_and_cancels_nothing()
        {
            await Book();
            Pay();
            await Status();
            gateway.Refunds["pi_cs_test_1"] = 4000;

            Assert.Equal("1 deposit(s) checked, 1 changed", await Refunds());

            var payment = await host.OtherContext().BookingPayments.SingleAsync();
            Assert.Equal((4000, clock.Now, BookingPaymentStatuses.Paid), (payment.RefundedCents!.Value, payment.RefundedAt!.Value, payment.Status));
            var listed = Assert.Single((await Bookings()).Bookings);
            Assert.Equal((BookingListStates.Confirmed, true, 4000), (listed.State, listed.Details!.DepositPaid, listed.Details.RefundedCents!.Value));
            Assert.Single(calendar.Events);

            // Asked again, nothing changes; refunded in full, the amount follows and the first date is kept
            Assert.Equal("1 deposit(s) checked, 0 changed", await Refunds());
            var first = clock.Now;
            clock.Now = clock.Now.AddDays(1);
            gateway.Refunds["pi_cs_test_1"] = 10000;
            await Refunds();
            payment = await host.OtherContext().BookingPayments.SingleAsync();
            Assert.Equal((10000, first), (payment.RefundedCents!.Value, payment.RefundedAt!.Value));
        }

        [Fact]
        public async Task When_Stripe_cannot_be_asked_about_refunds_the_job_fails_so_it_is_run_again()
        {
            await Book();
            Pay();
            await Status();
            gateway.FailRefundReads = true;

            await Assert.ThrowsAsync<PaymentGatewayException>(Refunds);
            Assert.Null((await host.OtherContext().BookingPayments.SingleAsync()).RefundedCents);
        }

        [Theory]
        [InlineData(null, 0)]
        [InlineData(0L, 0)]
        [InlineData(4000L, 4000)]
        [InlineData(-5L, 0)]
        public void What_Stripe_says_was_refunded_is_read_as_cents(long? fromStripe, int expected) =>
            Assert.Equal(expected, StripePaymentGateway.Refunded(fromStripe));

        // ---- Events from Stripe, and the sweep across sites

        [Theory]
        [InlineData("charge.refunded", TenantJobCatalog.PaymentRefundCheck)]
        [InlineData("account.application.deauthorized", TenantJobCatalog.PaymentAccountCheck)]
        [InlineData("account.updated", TenantJobCatalog.PaymentAccountCheck)]
        [InlineData("checkout.session.expired", TenantJobCatalog.PaymentSettle)]
        public async Task Each_kind_of_event_queues_the_job_that_asks_Stripe_about_it(string type, string job)
        {
            gateway.Event = new PaymentEvent("evt_1", type, "acct_1", false);

            var (result, queued) = await Receive("good");

            Assert.Equal(WebhookResult.Accepted, result);
            // A checkout may be a deposit's, an invoice's, a stay's or a shop order's, so all four are asked about; nothing else is
            // and a refund may be a deposit's, an invoice payment's or a stay's
            Assert.Equal(job == TenantJobCatalog.PaymentSettle
                ? [new TenantJobMessage("test", job), new TenantJobMessage("test", TenantJobCatalog.InvoicePaymentSettle), new TenantJobMessage("test", TenantJobCatalog.StayPaymentSettle), new TenantJobMessage("test", TenantJobCatalog.ShopOrderSettle)]
                : job == TenantJobCatalog.PaymentRefundCheck
                    ? [new TenantJobMessage("test", job), new TenantJobMessage("test", TenantJobCatalog.InvoiceRefundCheck), new TenantJobMessage("test", TenantJobCatalog.StayRefundCheck), new TenantJobMessage("test", TenantJobCatalog.ShopRefundCheck)]
                    : [new TenantJobMessage("test", job)], queued);
        }

        [Fact]
        public void Checking_refunds_is_a_job_queued_for_one_site_at_a_time()
        {
            var refunds = TenantJobCatalog.Find(TenantJobCatalog.PaymentRefundCheck)!;
            Assert.True(refunds.OnRequest);
            Assert.IsType<CheckBookingRefundsCommand>(refunds.CreateRequest());
        }

        [Fact]
        public async Task The_sweep_also_queues_a_site_whose_approved_client_was_paying_or_whose_calendar_is_behind_after_a_decline()
        {
            await using var platform = Platform();
            platform.Tenants.AddRange(
                new ElysianTenantInfo { Id = "t-page", Identifier = "page" },
                new ElysianTenantInfo { Id = "t-waiting", Identifier = "waiting" },
                new ElysianTenantInfo { Id = "t-declined", Identifier = "declined" },
                new ElysianTenantInfo { Id = "t-done", Identifier = "done" });
            platform.SessionBookings.AddRange(
                // A page to pay on, past its end
                Row("t-page", SessionBookingStatuses.AwaitingDeposit, holdEnds: clock.Now.AddMinutes(-1), synced: clock.Now),
                // Approved, nothing open: nothing to ask Stripe
                Row("t-waiting", SessionBookingStatuses.AwaitingDeposit, holdEnds: null, synced: clock.Now),
                // Declined, and its event couldn't be removed
                Row("t-declined", SessionBookingStatuses.Declined, holdEnds: null, synced: null),
                Row("t-done", SessionBookingStatuses.Declined, holdEnds: null, synced: clock.Now));
            await platform.SaveChangesAsync();

            var queue = new RecordingQueue();
            await new EnqueueDuePaymentSettlesCommandHandler(platform, queue, clock,
                NullLogger<EnqueueDuePaymentSettlesCommandHandler>.Instance).Handle(new EnqueueDuePaymentSettlesCommand(), default);

            Assert.Equal(["declined", "page"], queue.Messages.Select(m => m.Tenant).Order());
        }

        [Fact]
        public async Task The_sweep_tries_again_a_calendar_event_that_could_not_be_removed_when_declining()
        {
            var id = await Requested();
            calendar.FailChanges = true;
            await Decline(id);
            Assert.Single(calendar.Events);
            Assert.Null((await host.OtherContext().SessionBookings.SingleAsync()).CalendarSyncedAt);

            calendar.FailChanges = false;
            await Sweep();

            Assert.Empty(calendar.Events);
            Assert.NotNull((await host.OtherContext().SessionBookings.SingleAsync()).CalendarSyncedAt);
        }

        // ---- What Stripe is asked for

        [Fact]
        public void Each_new_page_for_the_same_booking_is_asked_for_under_its_own_key()
        {
            var id = Guid.NewGuid();
            NewCheckout Attempt(int attempt) => new("acct_1", id, "test", 10000, "Deposit", "", null, "https://a.example/x", "https://a.example/y",
                clock.Now.AddHours(1), attempt);

            // The first is the key every checkout had before attempts were counted
            Assert.Equal($"deposit-{id:N}", StripePaymentGateway.IdempotencyKey(Attempt(0)));
            Assert.Equal($"deposit-{id:N}-1", StripePaymentGateway.IdempotencyKey(Attempt(1)));
            Assert.NotEqual(StripePaymentGateway.IdempotencyKey(Attempt(1)), StripePaymentGateway.IdempotencyKey(Attempt(2)));
        }

        [Theory]
        [InlineData("www.example.com", "/booking/{slug}", "https://www.example.com/booking/family")]
        [InlineData(" WWW.Example.com ", "/sessions/{slug}/book", "https://www.example.com/sessions/family/book")]
        [InlineData(null, "/booking/{slug}", null)]
        [InlineData("localhost", "/booking/{slug}", null)]
        [InlineData("www.example.com/evil", "/booking/{slug}", null)]
        [InlineData("www.example.com", "//evil.example/{slug}", null)]
        [InlineData("www.example.com", "booking/{slug}", null)]
        [InlineData("www.example.com", "/booking/{slug}?x=1", null)]
        public void A_sessions_page_is_only_ever_a_plain_address_on_the_sites_own_host(string? siteHost, string path, string? expected) =>
            Assert.Equal(expected, BookingLinks.SessionPage(siteHost, path, Slug));

        // ---- A booking's own page

        [Fact]
        public async Task A_request_comes_back_with_the_key_to_its_own_page_and_a_reference()
        {
            booking.DepositMode = BookingDepositModes.Off;

            var result = await Book();

            var record = await host.OtherContext().SessionBookings.SingleAsync();
            var token = result.Booking!.Token!;
            Assert.True(BookingLinkTokens.IsWellFormed(token));
            // Only the token's hash is kept
            Assert.Equal(BookingLinkTokens.Hash(token), record.LinkTokenHash);
            Assert.Equal(BookingReferences.For(record.SessionBookingId), result.Booking.Reference);
            Assert.DoesNotContain(token, result.Booking.ToString());

            var shown = await Status(token);
            Assert.Equal(PublicBookingStates.Requested, shown.State);
            Assert.Equal((Slug, "Family Session", start, "Dana Castillo", 45000, false, result.Booking.Reference),
                (shown.Slug, shown.Title, shown.Start, shown.Name, shown.PriceCents!.Value, shown.IsPriceFrom, shown.Reference));
            Assert.Null(shown.DepositCents);
            Assert.False(shown.DepositPaidOnline);

            // Both emails name it, so the client and the photographer can find it by the same words
            Assert.All(sent, email => Assert.Contains($"Reference: {result.Booking.Reference}", email.TextBody));
            Assert.All(sent, email => Assert.Contains(result.Booking.Reference!, email.HtmlBody));
            Assert.Equal(result.Booking.Reference, Assert.Single((await Bookings()).Bookings).Details!.Reference);
        }

        [Fact]
        public async Task A_request_whose_deposit_could_not_be_taken_still_gets_the_key_to_its_page()
        {
            gateway.FailCheckouts = true;

            var result = await Book();

            Assert.Equal(BookingStatus.Booked, result.Status);
            Assert.Equal(PublicBookingStates.Requested, (await Status(result.Booking!.Token)).State);
        }

        [Fact]
        public async Task The_booking_page_says_whether_the_deposit_was_paid_online()
        {
            await Book();
            Pay();
            var paid = await Status();
            Assert.Equal((PublicBookingStates.Confirmed, true, 10000), (paid.State, paid.DepositPaidOnline, paid.DepositCents!.Value));
        }

        [Fact]
        public async Task A_booking_marked_as_paid_another_way_is_confirmed_on_its_page_without_saying_it_was_paid_online()
        {
            var id = await Requested();
            await Approve(id);
            var token = PayToken();
            await MarkPaid(id);

            var shown = await Status(token);

            Assert.Equal((PublicBookingStates.Confirmed, false), (shown.State, shown.DepositPaidOnline));
        }

        [Fact]
        public async Task A_site_with_no_page_for_a_booking_is_sent_back_to_the_sessions_own_page()
        {
            booking.ConfirmationPagePath = "";

            await Book();
            var checkout = Assert.Single(gateway.Checkouts);
            Assert.StartsWith($"https://{Site}/booking/{Slug}?paid=", checkout.SuccessUrl);
            Assert.StartsWith($"https://{Site}/booking/{Slug}?cancelled=", checkout.CancelUrl);
        }

        [Theory]
        [InlineData("www.example.com", "/booking/confirmed", "https://www.example.com/booking/confirmed")]
        [InlineData("www.example.com", "/thanks", "https://www.example.com/thanks")]
        [InlineData("www.example.com", "", null)]
        [InlineData("www.example.com", null, null)]
        // A page for every booking has no session in its address
        [InlineData("www.example.com", "/booking/{slug}/done", null)]
        [InlineData("www.example.com", "//evil.example/confirmed", null)]
        [InlineData("evil.example/x", "/booking/confirmed", null)]
        public void A_bookings_page_is_only_ever_a_plain_address_on_the_sites_own_host(string? siteHost, string? path, string? expected) =>
            Assert.Equal(expected, BookingLinks.ConfirmationPage(siteHost, path));

        [Fact]
        public void A_reference_is_short_always_the_same_for_a_booking_and_easy_to_read_out()
        {
            var id = Guid.Parse("0f8fad5b-d9cb-469f-a165-70867728950e");

            var reference = BookingReferences.For(id);

            Assert.Equal(reference, BookingReferences.For(id));
            Assert.Matches("^[0-9A-HJKMNP-TV-Z]{4}-[0-9A-HJKMNP-TV-Z]{4}$", reference);
            Assert.NotEqual(reference, BookingReferences.For(Guid.Parse("1f8fad5b-d9cb-469f-a165-70867728950e")));
            Assert.Equal("0000-0000", BookingReferences.For(Guid.Empty));
        }

        // ---- Helpers

        private void ApprovalFirst() => booking.DepositMode = BookingDepositModes.AfterApproval;

        /// <summary>The site's own address, as the platform has it on record: where an emailed link leads</summary>
        private void AddSite()
        {
            host.Context.TenantDomains.Add(new TenantDomain { Host = Site, Kind = TenantDomainKinds.Subdomain, Status = TenantDomainStatuses.Active, IsPrimary = true });
            host.Context.SaveChanges();
        }

        /// <summary>A request on a site where the photographer approves first, with its emails set aside</summary>
        private async Task<Guid> Requested()
        {
            ApprovalFirst();
            AddSite();
            await Book();
            sent.Clear();
            return (await host.OtherContext().SessionBookings.SingleAsync()).SessionBookingId;
        }

        /// <summary>The token in the link the client was last emailed</summary>
        private string PayToken() => sent.Last(e => e.TextBody.Contains("?pay=")).TextBody.Split("?pay=")[1].Split('\n', '\r', ' ')[0];

        private BookingApprovals Approvals(ElysianContext context)
        {
            var built = Services(context);
            return new BookingApprovals(context, built.Payments, built.Mailer, clock, NullLogger<BookingApprovals>.Instance);
        }

        private Task<BookingActionResult> Approve(Guid id)
        {
            var context = host.Context;
            return new ApproveBookingCommandHandler(context, Approvals(context), Services(context).Deposits,
                NullLogger<ApproveBookingCommandHandler>.Instance).Handle(new ApproveBookingCommand(id), default);
        }

        private Task<BookingActionResult> Decline(Guid id, string? note = null) =>
            new DeclineBookingCommandHandler(Approvals(host.Context), NullLogger<DeclineBookingCommandHandler>.Instance)
                .Handle(new DeclineBookingCommand(id, note), default);

        private Task<BookingActionResult> MarkPaid(Guid id) =>
            new MarkBookingPaidCommandHandler(Approvals(host.Context), NullLogger<MarkBookingPaidCommandHandler>.Instance)
                .Handle(new MarkBookingPaidCommand(id), default);

        private Task<BookingStatusModel> StartPayment(string? token)
        {
            var context = host.Context;
            var built = Services(context);
            return new StartBookingPaymentCommandHandler(context, built.Payments, built.Connections, gateway, built.Mailer, clock,
                NullLogger<StartBookingPaymentCommandHandler>.Instance).Handle(new StartBookingPaymentCommand(token) { SiteHost = Site }, default);
        }

        private Task<string> Refunds()
        {
            var context = host.Context;
            return new CheckBookingRefundsCommandHandler(context, gateway, Services(context).Connections, clock,
                NullLogger<CheckBookingRefundsCommandHandler>.Instance).Handle(new CheckBookingRefundsCommand(), default);
        }
    }
}
