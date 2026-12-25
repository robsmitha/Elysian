using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Platform.Commands;
using Elysian.Application.Features.Stays;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Payments;
using FluentValidation.TestHelper;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elysian.Tests.Stays
{
    /// <summary>
    /// A guest who asks first and an owner who answers, and a stay paid in two parts. The same cabin and the
    /// same four nights: $875.00 in all. Paid in two parts it is $262.50 now (30%) and $612.50 a week before
    /// the guest arrives, on Monday 28 December.
    /// </summary>
    public partial class StayPaymentTests
    {
        private const long First = 26250;
        private const long Rest = 61250;
        private static readonly DateOnly DueOn = new(2026, 12, 28);

        // ---- Asking first

        [Fact]
        public async Task On_a_site_set_to_ask_first_the_dates_are_kept_nothing_is_charged_and_the_guest_and_the_owner_are_told()
        {
            stays.ConfirmMode = StayConfirmModes.Request;
            var availability = await Availability();
            Assert.Equal((true, StayConfirmModes.Request), (availability.CanBook, availability.Mode));

            var result = await Book();

            Assert.Equal((StayBookingOutcomes.Requested, (string?)null), (result.Outcome, result.PayUrl));
            Assert.Equal((StayBookingStatuses.Requested, (DateTimeOffset?)clock.Now.AddHours(StaySettings.AnswerHours), Total, 0L, false),
                (result.Booking!.Status, result.Booking.HoldEndsAt, result.Booking.OwedCents, result.Booking.DueNowCents, result.Booking.CanPay));
            Assert.Empty(gateway.Checkouts);
            Assert.Empty(await host.OtherContext().StayPayments.ToListAsync());

            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Requested, StayConfirmModes.Request, Total, (DateOnly?)null), (record.Status, record.ConfirmMode, record.DueNowCents, record.BalanceDueOn));
            // Nobody else is offered the nights while the owner thinks about it
            Assert.Equal([Jan(4), Jan(5), Jan(6), Jan(7)], (await Availability()).Taken);
            Assert.Equal(StayBookingOutcomes.Taken, (await Book(requestId: "someone-else-0000001", email: "ben@example.com")).Outcome);

            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(m => m.To));
            Assert.Equal("We have your request to stay at The Lake Cabin: Jan 4 to Jan 8, 2027", sent[0].Subject);
            Assert.Contains("You have not been charged anything.", sent[0].TextBody);
            Assert.Contains("within 24 hours", sent[0].TextBody);
            Assert.Equal("Needs your answer: a request to book The Lake Cabin, Jan 4 to Jan 8, 2027", sent[1].Subject);
            Assert.Contains("We arrive late.", sent[1].TextBody);
            Assert.Equal("ana@example.com", sent[1].ReplyTo);

            // The email's link is a key to the request, and so is the one the browser was given
            Assert.Equal(StayBookingStatuses.Requested, (await Status(Key(sent[0]))).Status);
            Assert.Equal(StayBookingStatuses.Requested, (await Status(result.Token)).Status);
            // The owner sees it waiting, and until when
            var waiting = Assert.Single((await Bookings()).Items);
            Assert.Equal((StayBookingStatuses.Requested, result.Booking.HoldEndsAt, Total), (waiting.Status, waiting.HoldEndsAt, waiting.OwedCents));

            // The same press of the button again is the same request, not a second one
            var again = await Book();
            Assert.Equal((StayBookingOutcomes.Requested, StayBookingStatuses.Requested), (again.Outcome, again.Booking!.Status));
            Assert.Single(await host.OtherContext().StayBookings.ToListAsync());
            Assert.Equal(2, sent.Count);
        }

        [Fact]
        public async Task The_owner_approving_gives_the_guest_a_day_to_pay_and_paying_confirms_the_stay()
        {
            stays.ConfirmMode = StayConfirmModes.Request;
            var asked = await Book();
            sent.Clear();
            clock.Now = clock.Now.AddHours(2);

            var approved = await Approve(await OnlyId());

            Assert.Equal((StayBookingStatuses.Approved, (DateTimeOffset?)clock.Now.AddHours(StaySettings.PayHours), (DateTimeOffset?)clock.Now, Total),
                (approved.Status, approved.HoldEndsAt, approved.ApprovedAt, approved.OwedCents));
            var mail = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "Approved: pay to confirm your stay at The Lake Cabin"), (mail.To, mail.Subject));
            Assert.Contains("pay $875.00 within 24 hours", mail.TextBody);
            Assert.DoesNotContain("is due by", mail.TextBody);
            // Nothing is asked of Stripe until the guest comes to pay
            Assert.Empty(gateway.Checkouts);

            var page = await Status(Key(mail));
            Assert.Equal((StayBookingStatuses.Approved, true, Total, (string?)null, approved.HoldEndsAt), (page.Status, page.CanPay, page.DueNowCents, page.PayUrl, page.HoldEndsAt));

            var paying = await StartPayment(Key(mail));
            Assert.Equal(FakePaymentGateway.Url("cs_test_1"), paying.PayUrl);
            var checkout = Assert.Single(gateway.Checkouts);
            Assert.Equal(((int)Total, clock.Now.AddMinutes(StayPayments.HoldMinutes)), (checkout.AmountCents, checkout.ExpiresAt));
            // Pressing again, from either key, leads to the same page and makes no second one
            Assert.Equal(paying.PayUrl, (await StartPayment(asked.Token)).PayUrl);
            Assert.Equal(paying.PayUrl, (await Status(asked.Token)).PayUrl);
            Assert.Single(gateway.Checkouts);

            sent.Clear();
            Pay();
            var done = await Status(asked.Token);

            Assert.Equal((StayBookingStatuses.Confirmed, Total, 0L, false, (string?)null), (done.Status, done.PaidCents, done.OwedCents, done.CanPay, done.PayUrl));
            Assert.Equal(["Your stay at The Lake Cabin is confirmed: Jan 4 to Jan 8, 2027", "New stay booked: The Lake Cabin, Jan 4 to Jan 8, 2027"], sent.Select(m => m.Subject));
            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Confirmed, (DateTimeOffset?)null, StayPaidMethods.Card), (record.Status, record.HoldEndsAt, record.PaidMethod));

            // An answer is given once
            Assert.Equal(StayRequests.NotWaiting, (await Assert.ThrowsAsync<ConflictException>(() => Approve(record.StayBookingId))).Message);
            Assert.Equal(StayRequests.NotWaiting, (await Assert.ThrowsAsync<ConflictException>(() => Decline(record.StayBookingId))).Message);
            Assert.Equal(StayRequests.NothingToPay, (await Assert.ThrowsAsync<ConflictException>(() => StartPayment(asked.Token))).Message);
        }

        [Fact]
        public async Task The_owner_declining_frees_the_dates_and_tells_the_guest_in_the_owners_own_words()
        {
            stays.ConfirmMode = StayConfirmModes.Request;
            var asked = await Book();
            var id = await OnlyId();
            sent.Clear();

            // A waiting request is answered, not cancelled
            Assert.Equal(StayBookings.AnswerInstead, (await Assert.ThrowsAsync<ConflictException>(() => Cancel(id))).Message);
            var declined = await Decline(id, "  Sorry, <b>family</b> are visiting then.  ");

            Assert.Equal((StayBookingStatuses.Declined, "Sorry, <b>family</b> are visiting then.", (DateTimeOffset?)clock.Now, (DateTimeOffset?)null, 0L),
                (declined.Status, declined.CancelReason, declined.CancelledAt, declined.HoldEndsAt, declined.OwedCents));
            Assert.Empty(await host.OtherContext().StayNights.ToListAsync());
            var mail = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "About your request to stay at The Lake Cabin"), (mail.To, mail.Subject));
            Assert.Contains("You have not been charged anything.", mail.TextBody);
            Assert.Contains("Sorry, &lt;b&gt;family&lt;/b&gt; are visiting then.", mail.HtmlBody);
            Assert.DoesNotContain("<b>family</b>", mail.HtmlBody);

            Assert.Equal((StayBookingStatuses.Declined, false, 0L), ((await Status(asked.Token)).Status, (await Status(asked.Token)).CanPay, (await Status(asked.Token)).OwedCents));
            Assert.Equal(StayRequests.NothingToPay, (await Assert.ThrowsAsync<ConflictException>(() => StartPayment(asked.Token))).Message);
            Assert.Equal(StayBookings.Declined, (await Assert.ThrowsAsync<ConflictException>(() => Cancel(id))).Message);
            Assert.Equal(StayRequests.NotWaiting, (await Assert.ThrowsAsync<ConflictException>(() => Approve(id))).Message);
            // It is with the stays that are over, and the dates are someone else's to ask for
            Assert.Empty((await Bookings()).Items);
            Assert.Equal(StayBookingStatuses.Declined, Assert.Single((await Bookings("past")).Items).Status);
            Assert.Equal(StayBookingOutcomes.Requested, (await Book(requestId: "someone-else-0000001", email: "ben@example.com")).Outcome);

            Assert.False(new DeclineStayBookingCommandValidator().TestValidate(new DeclineStayBookingCommand(id, new string('x', 501))).IsValid);
        }

        [Fact]
        public async Task A_request_nobody_answers_is_declined_after_a_day_and_the_guest_and_the_owner_are_told()
        {
            stays.ConfirmMode = StayConfirmModes.Request;
            await Book();
            sent.Clear();

            clock.Now = clock.Now.AddHours(23);
            await Sweep();
            Assert.Equal(StayBookingStatuses.Requested, (await host.OtherContext().StayBookings.SingleAsync()).Status);
            Assert.Empty(sent);

            clock.Now = clock.Now.AddHours(1).AddMinutes(1);
            await Sweep();

            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Declined, (string?)null, (DateTimeOffset?)clock.Now), (record.Status, record.CancelReason, record.CancelledAt));
            Assert.Empty(await host.OtherContext().StayNights.ToListAsync());
            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(m => m.To));
            Assert.Equal("About your request to stay at The Lake Cabin", sent[0].Subject);
            Assert.Equal("A request ran out without an answer: The Lake Cabin, Jan 4 to Jan 8, 2027", sent[1].Subject);
            Assert.Contains(StayEmails.RequestRanOut, sent[1].TextBody);

            // Run again, nothing more happens and nobody is told twice
            await Sweep();
            Assert.Equal(2, sent.Count);
        }

        [Fact]
        public async Task An_approved_guest_who_never_pays_loses_the_dates_after_a_day_unless_they_are_paying_as_it_runs_out()
        {
            stays.ConfirmMode = StayConfirmModes.Request;
            var asked = await Book();
            await Approve(await OnlyId());
            sent.Clear();

            // Ten minutes before the day is up they open the page to pay: it is theirs for its whole half hour
            clock.Now = clock.Now.AddHours(StaySettings.PayHours).AddMinutes(-10);
            await StartPayment(asked.Token);
            var until = clock.Now.AddMinutes(StayPayments.HoldMinutes);
            Assert.Equal(until, (await host.OtherContext().StayBookings.SingleAsync()).HoldEndsAt);

            clock.Now = clock.Now.AddMinutes(20);
            await Sweep();
            Assert.Equal(StayBookingStatuses.Approved, (await host.OtherContext().StayBookings.SingleAsync()).Status);
            Assert.Empty(gateway.Expired);

            clock.Now = until.AddMinutes(1);
            await Sweep();

            // The page is closed before the dates are let go, so nothing can be paid for dates that are gone
            Assert.Equal(["cs_test_1"], gateway.Expired);
            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Expired, 0L), (record.Status, record.PaidCents));
            Assert.Empty(await host.OtherContext().StayNights.ToListAsync());
            Assert.Equal(["Your dates at The Lake Cabin have been released", "An approved guest didn't pay: The Lake Cabin, Jan 4 to Jan 8, 2027"], sent.Select(m => m.Subject));
            Assert.Contains("You have not been charged anything.", sent[0].TextBody);
            Assert.Contains("you can ask again at https://lake.example.com", sent[0].TextBody);
            Assert.Equal(StayBookings.NeverPaid, (await Assert.ThrowsAsync<ConflictException>(() => Cancel(record.StayBookingId))).Message);
        }

        [Fact]
        public async Task An_approved_guest_who_pays_in_the_very_moment_their_time_runs_out_keeps_the_stay()
        {
            stays.ConfirmMode = StayConfirmModes.Request;
            var asked = await Book();
            await Approve(await OnlyId());
            await StartPayment(asked.Token);
            sent.Clear();
            gateway.PayOnExpire = true;

            clock.Now = clock.Now.AddHours(StaySettings.PayHours).AddMinutes(1);
            await Sweep();

            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Confirmed, Total), (record.Status, record.PaidCents));
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync());
            Assert.Equal(["Your stay at The Lake Cabin is confirmed: Jan 4 to Jan 8, 2027", "New stay booked: The Lake Cabin, Jan 4 to Jan 8, 2027"], sent.Select(m => m.Subject));
        }

        [Fact]
        public async Task A_guest_can_withdraw_a_request_before_paying_and_the_owner_is_told_and_a_confirmed_stay_is_never_touched()
        {
            stays.ConfirmMode = StayConfirmModes.Request;
            var first = await Book();
            sent.Clear();

            var withdrawn = await Release(first.Token);

            Assert.Equal(StayBookingStatuses.Cancelled, withdrawn.Status);
            Assert.Empty(await host.OtherContext().StayNights.ToListAsync());
            var mail = Assert.Single(sent);
            Assert.Equal(("owner@example.com", "A guest withdrew their request: The Lake Cabin, Jan 4 to Jan 8, 2027"), (mail.To, mail.Subject));
            Assert.Equal(StayRequests.WithdrawnByGuest, (await host.OtherContext().StayBookings.SingleAsync()).CancelReason);

            // After it is approved, and with a page open to pay on: the page is closed first
            var second = await Book(requestId: "second-request-00001");
            var id = (await host.OtherContext().StayBookings.SingleAsync(b => b.Status == StayBookingStatuses.Requested)).StayBookingId;
            await Approve(id);
            await StartPayment(second.Token);
            Assert.Equal(StayBookingStatuses.Cancelled, (await Release(second.Token)).Status);
            Assert.Equal(["cs_test_1"], gateway.Expired);
            Assert.Empty(await host.OtherContext().StayNights.ToListAsync());

            // One who had paid after all keeps the stay, and letting go of a confirmed stay does nothing at all
            var third = await Book(requestId: "third-request-000001");
            id = (await host.OtherContext().StayBookings.SingleAsync(b => b.Status == StayBookingStatuses.Requested)).StayBookingId;
            await Approve(id);
            await StartPayment(third.Token);
            gateway.PayOnExpire = true;
            Assert.Equal((StayBookingStatuses.Confirmed, Total), ((await Release(third.Token)).Status, (await Status(third.Token)).PaidCents));
            Assert.Equal(StayBookingStatuses.Confirmed, (await Release(third.Token)).Status);
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync());
        }

        [Fact]
        public async Task Approving_on_a_site_that_cant_take_a_card_payment_confirms_the_stay_and_the_owner_arranges_payment()
        {
            gateway.IsConfigured = false;
            var asked = await Book();
            Assert.Equal(StayBookingOutcomes.Requested, asked.Outcome);
            sent.Clear();

            var approved = await Approve(await OnlyId());

            Assert.Equal((StayBookingStatuses.Confirmed, (DateTimeOffset?)null, 0L, Total), (approved.Status, approved.HoldEndsAt, approved.PaidCents, approved.OwedCents));
            var mail = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "Your stay at The Lake Cabin is confirmed: Jan 4 to Jan 8, 2027"), (mail.To, mail.Subject));
            Assert.Contains("Payment: Your host will be in touch to arrange it", mail.TextBody);
            Assert.DoesNotContain("Paid:", mail.TextBody);
            Assert.Empty(gateway.Checkouts);

            // The guest's page offers no button to pay with, and one pressed anyway says so in words meant for them
            var page = await Status(asked.Token);
            // Nothing is due "now" where nothing can be paid: the host arranges it
            Assert.Equal((StayBookingStatuses.Confirmed, false, Total, 0L, false), (page.Status, page.CanPay, page.OwedCents, page.DueNowCents, page.PayOnline));
            Assert.Equal(StayRequests.CantPayOnline, (await Assert.ThrowsAsync<ConflictException>(() => StartPayment(asked.Token))).Message);
            // A link can't be sent while the site can't take a card, and the owner is told why
            Assert.Equal(StayRequests.NotPayableHere, (await Assert.ThrowsAsync<ConflictException>(() => SendLink(approved.Id))).Message);

            var paid = await MarkPaid(approved.Id);
            Assert.Equal((Total, StayPaidMethods.Other, 0L, 0L), (paid.PaidCents, paid.PaidMethod, paid.OwedCents, paid.RefundableCents));
        }

        [Fact]
        public async Task Where_the_site_cant_take_a_card_a_guest_is_told_the_price_and_the_security_deposit_and_that_the_host_arranges_both()
        {
            WithDeposit();
            Split();

            // With a card: what it would be charged, deposit and all
            var online = await Quote();
            Assert.Equal((true, Deposit), (online.PayOnline, online.SecurityDepositCents));
            Assert.NotNull(online.Payment);

            // Without one there is no amount "to confirm": the price and the deposit are said, and nobody is promised a charge
            gateway.IsConfigured = false;
            var quote = await Quote();
            Assert.Equal((true, false, Total, Deposit), (quote.Ok, quote.PayOnline, quote.Quote!.TotalCents, quote.SecurityDepositCents));
            Assert.Null(quote.Payment);
            Assert.NotEmpty(quote.CancelTerms!);

            // The request's own page: the stay's price is what is owed, never the price plus a deposit the site can't take
            sent.Clear();
            var asked = await Book();
            Assert.Equal(StayBookingOutcomes.Requested, asked.Outcome);
            // The guest's email and the owner's say the same of the deposit, and neither says the site will take it
            Assert.Equal(2, sent.Count);
            Assert.All(sent, mail => Assert.Contains("Security deposit: $500.00, on top of the total. It is arranged with the host, not taken on the site.", mail.TextBody));
            Assert.All(sent, mail => Assert.DoesNotContain("taken with the last payment", mail.TextBody + mail.HtmlBody));
            Assert.Equal((false, Total, 0L, Deposit, (DateOnly?)null, (DateOnly?)null, false),
                (asked.Booking!.PayOnline, asked.Booking.OwedCents, asked.Booking.DueNowCents, asked.Booking.SecurityDepositCents, asked.Booking.DepositReturnOn,
                    asked.Booking.BalanceDueOn, asked.Booking.CanPay));

            // Approved, it is confirmed as it is, and the page says the same
            await Approve(await OnlyId());
            var page = await Status(asked.Token);
            Assert.Equal((StayBookingStatuses.Confirmed, false, Total, 0L, Deposit, (DateOnly?)null, false),
                (page.Status, page.PayOnline, page.OwedCents, page.DueNowCents, page.SecurityDepositCents, page.DepositReturnOn, page.CanPay));

            // The owner was paid some other way: nothing is owed, and the deposit is theirs to hold and to give back
            await MarkPaid(await OnlyId());
            var paid = await Status(asked.Token);
            Assert.Equal((true, 0L, Total, 0L, 0L), (paid.PayOnline, paid.OwedCents, paid.PaidCents, paid.SecurityDepositCents, paid.DepositPaidCents));
        }

        [Fact]
        public async Task A_stay_asked_for_while_no_card_could_be_taken_is_paid_for_in_full_deposit_and_all_once_one_can()
        {
            WithDeposit();
            gateway.IsConfigured = false;
            var asked = await Book();
            Assert.False(asked.Booking!.PayOnline);

            // The owner's Stripe account is ready before they answer: the guest pays on the site after all
            gateway.IsConfigured = true;
            var waiting = await Status(asked.Token);
            Assert.Equal((true, Total + Deposit, ReturnOn), (waiting.PayOnline, waiting.OwedCents, waiting.DepositReturnOn!.Value));
            var approved = await Approve(await OnlyId());
            Assert.Equal(StayBookingStatuses.Approved, approved.Status);
            var page = await Status(asked.Token);
            Assert.Equal((true, true, Total + Deposit, Total + Deposit), (page.PayOnline, page.CanPay, page.OwedCents, page.DueNowCents));
        }

        // ---- Paid in two parts

        [Fact]
        public void A_stay_is_paid_in_two_parts_only_when_the_site_says_so_the_day_for_the_rest_is_ahead_and_a_card_can_be_charged_each_part()
        {
            var today = new DateOnly(2026, 12, 24);
            var split = new StaySettings { PaySchedule = StayPaySchedules.Split, DepositPercent = 30, BalanceDaysBefore = 7 };

            Assert.Equal(new StayPayPlan(Total, 0, null), StayPayPlan.For(new StaySettings(), Total, Jan(4), today));
            Assert.Equal(new StayPayPlan(First, Rest, DueOn), StayPayPlan.For(split, Total, Jan(4), today));
            // The two parts always add up, whatever the rounding: a third of $100.01
            var odd = StayPayPlan.For(new StaySettings { PaySchedule = "SPLIT", DepositPercent = 33, BalanceDaysBefore = 7 }, 10001, Jan(4), today);
            Assert.Equal((3300L, 6701L), (odd.DueNowCents, odd.LaterCents));

            // Booked on or after the day the rest would be due: everything now
            Assert.Equal(new StayPayPlan(Total, 0, null), StayPayPlan.For(split, Total, new DateOnly(2026, 12, 31), today));
            Assert.Equal(new StayPayPlan(Total, 0, null), StayPayPlan.For(split, Total, new DateOnly(2026, 12, 30), today));
            Assert.Equal(new DateOnly(2026, 12, 25), StayPayPlan.For(split, Total, new DateOnly(2027, 1, 1), today).LaterDueOn);
            // A part too small for a card to be charged: everything now
            Assert.Equal(new StayPayPlan(400, 0, null), StayPayPlan.For(new StaySettings { PaySchedule = StayPaySchedules.Split, DepositPercent = 10, BalanceDaysBefore = 7 }, 400, Jan(4), today));
            // Numbers that somehow got past the form are brought into range, never trusted
            Assert.Equal((78750L, new DateOnly(2027, 1, 3)),
                (StayPayPlan.For(new StaySettings { PaySchedule = StayPaySchedules.Split, DepositPercent = 500, BalanceDaysBefore = -4 }, Total, Jan(4), today).DueNowCents,
                    StayPayPlan.For(new StaySettings { PaySchedule = StayPaySchedules.Split, DepositPercent = 500, BalanceDaysBefore = -4 }, Total, Jan(4), today).LaterDueOn!.Value));
        }

        // ---- Where the place is, and how to get in

        [Fact]
        public async Task A_guest_is_told_where_the_place_is_once_the_stay_is_confirmed_and_how_to_get_in_once_nothing_is_owed_and_neither_after_they_have_left()
        {
            var place = await host.Context.StayProperties.SingleAsync();
            (place.AddressLine1, place.City, place.Region, place.PostalCode, place.Country) = ("12 Shore Road", "Lakeside", "NY", "12345", "US");
            place.CheckInInstructions = "The key is in the lockbox by the door: 4471.";
            await host.Context.SaveChangesAsync();
            Split();

            // Holding the dates is not having them: nothing of where or how
            var booked = await Book();
            var held = await Status(booked.Token);
            Assert.Equal(StayBookingStatuses.Held, held.Status);
            Assert.Null(held.Address);
            Assert.Null(held.ArrivalInstructions);

            // The first part is paid and the stay is theirs: the address, but the door code waits for the rest
            Pay();
            var confirmed = await Status(booked.Token);
            Assert.Equal((StayBookingStatuses.Confirmed, Rest), (confirmed.Status, confirmed.OwedCents));
            Assert.Equal(["12 Shore Road", "Lakeside, NY 12345", "United States"], confirmed.Address);
            Assert.Null(confirmed.ArrivalInstructions);

            await MarkPaid((await host.OtherContext().StayBookings.SingleAsync()).StayBookingId);
            var paid = await Status(booked.Token);
            Assert.Equal((0L, "The key is in the lockbox by the door: 4471."), (paid.OwedCents, paid.ArrivalInstructions));
            Assert.DoesNotContain("4471", paid.ToString());
            Assert.DoesNotContain("Shore", paid.ToString());

            // Through the day they leave, and not a day longer
            clock.Now = new DateTimeOffset(2027, 1, 8, 15, 0, 0, TimeSpan.Zero);
            var last = await Status(booked.Token);
            Assert.NotNull(last.Address);
            Assert.NotNull(last.ArrivalInstructions);
            clock.Now = clock.Now.AddDays(1);
            var gone = await Status(booked.Token);
            Assert.Equal(StayBookingStatuses.Confirmed, gone.Status);
            Assert.Null(gone.Address);
            Assert.Null(gone.ArrivalInstructions);
        }

        [Fact]
        public async Task A_cancelled_stay_is_told_nothing_of_the_door_and_a_place_with_no_address_on_record_shows_none()
        {
            var place = await host.Context.StayProperties.SingleAsync();
            place.CheckInInstructions = "Ring the bell at number 3.";
            await host.Context.SaveChangesAsync();

            var booked = await Book();
            Pay();
            var confirmed = await Status(booked.Token);
            Assert.Equal((StayBookingStatuses.Confirmed, 0L, "Ring the bell at number 3."), (confirmed.Status, confirmed.OwedCents, confirmed.ArrivalInstructions));
            Assert.Null(confirmed.Address);

            await Cancel((await host.OtherContext().StayBookings.SingleAsync()).StayBookingId);
            var cancelled = await Status(booked.Token);
            Assert.Equal(StayBookingStatuses.Cancelled, cancelled.Status);
            Assert.Null(cancelled.Address);
            Assert.Null(cancelled.ArrivalInstructions);
        }

        [Fact]
        public async Task A_stay_paid_in_two_parts_charges_the_first_now_and_everyone_is_told_when_the_rest_is_due()
        {
            Split();
            var quote = await Quote();
            Assert.Equal((Total, new StayPayPlan(First, Rest, DueOn)), (quote.Quote!.TotalCents, quote.Payment));

            var booked = await Book();

            Assert.Equal((StayBookingOutcomes.Pay, First, Total), (booked.Outcome, booked.Booking!.DueNowCents, booked.Booking.OwedCents));
            var checkout = Assert.Single(gateway.Checkouts);
            Assert.Equal((int)First, checkout.AmountCents);
            Assert.StartsWith("First payment for 4 nights, 2 guests. Booking S", checkout.Description);
            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((First, (DateOnly?)DueOn, StayConfirmModes.Instant), (record.DueNowCents, record.BalanceDueOn, record.ConfirmMode));
            Assert.Equal(StayPaymentKinds.Deposit, (await host.OtherContext().StayPayments.SingleAsync()).Kind);

            Pay();
            var status = await Status(booked.Token);

            Assert.Equal((StayBookingStatuses.Confirmed, First, Rest, Rest, (DateOnly?)DueOn, true, (string?)null),
                (status.Status, status.PaidCents, status.OwedCents, status.DueNowCents, status.BalanceDueOn, status.CanPay, status.PayUrl));
            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(m => m.To));
            Assert.Contains("Paid: $262.50. The other $612.50 is due by Monday, December 28, 2026, and we will email you a link for it", sent[0].TextBody);
            Assert.Contains("$262.50 of $875.00. The guest is emailed a link to pay the other $612.50 by Monday, December 28, 2026", sent[1].TextBody);
            var owner = Assert.Single((await Bookings()).Items);
            Assert.Equal((StayBookingStatuses.Confirmed, First, Rest, First, (DateOnly?)DueOn), (owner.Status, owner.PaidCents, owner.OwedCents, owner.RefundableCents, owner.BalanceDueOn));

            // Changing the site's terms afterwards changes nothing about a stay already made
            stays.PaySchedule = StayPaySchedules.Full;
            Assert.Equal((Rest, (DateOnly?)DueOn), ((await Status(booked.Token)).OwedCents, (await Status(booked.Token)).BalanceDueOn));
        }

        [Fact]
        public async Task The_guest_is_sent_the_link_for_the_rest_three_days_before_it_is_due_once_and_paying_it_tells_them_and_the_owner()
        {
            Split();
            var booked = await Book();
            Pay();
            await Status(booked.Token);
            sent.Clear();

            Assert.Equal("0 reminded, 0 found overdue", await Remind());
            clock.Now = new DateTimeOffset(2026, 12, 25, 15, 0, 0, TimeSpan.Zero);
            Assert.Equal("1 reminded, 0 found overdue", await Remind());
            Assert.Equal("0 reminded, 0 found overdue", await Remind());

            var mail = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "The rest of your payment for The Lake Cabin is due by Monday, December 28, 2026"), (mail.To, mail.Subject));
            Assert.Contains("Still to pay: $612.50", mail.TextBody);
            Assert.Equal((DateTimeOffset?)clock.Now, (await host.OtherContext().StayBookings.SingleAsync()).BalanceRemindedAt);

            // The link in the email is the guest's key, and leads to a page for the rest and nothing more
            var paying = await StartPayment(Key(mail));
            Assert.Equal(FakePaymentGateway.Url("cs_test_2"), paying.PayUrl);
            Assert.Equal(((int)Rest, 1), (gateway.Checkouts[1].AmountCents, gateway.Checkouts[1].Attempt));
            Assert.StartsWith("The rest of the payment for 4 nights", gateway.Checkouts[1].Description);
            // A page left unpaid closes after half an hour and takes nothing with it: the stay is still theirs
            clock.Now = clock.Now.AddMinutes(40);
            gateway.CheckoutStates["cs_test_2"] = CheckoutStatus.Expired;
            await Sweep();
            Assert.Equal((StayBookingStatuses.Confirmed, First), ((await Status(booked.Token)).Status, (await Status(booked.Token)).PaidCents));
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync());

            sent.Clear();
            Assert.Equal(FakePaymentGateway.Url("cs_test_3"), (await StartPayment(booked.Token)).PayUrl);
            Pay();
            // Stripe's event gets there first
            await Sweep();

            var done = await Status(booked.Token);
            Assert.Equal((StayBookingStatuses.Confirmed, Total, 0L, false, (DateOnly?)null), (done.Status, done.PaidCents, done.OwedCents, done.CanPay, done.BalanceDueOn));
            Assert.Equal(["Payment received for your stay at The Lake Cabin", "Payment received: The Lake Cabin, Jan 4 to Jan 8, 2027"], sent.Select(m => m.Subject));
            Assert.Contains("we have your payment of $612.50", sent[0].TextBody);
            Assert.Contains("Your stay is paid in full.", sent[0].TextBody);
            Assert.Equal([(StayPaymentKinds.Deposit, StayPaymentStatuses.Paid), (StayPaymentKinds.Balance, StayPaymentStatuses.Expired), (StayPaymentKinds.Balance, StayPaymentStatuses.Paid)],
                (await host.OtherContext().StayPayments.OrderBy(p => p.Attempt).ToListAsync()).Select(p => (p.Kind, p.Status)));
            Assert.Equal(StayRequests.NothingToPay, (await Assert.ThrowsAsync<ConflictException>(() => StartPayment(booked.Token))).Message);
            // Nothing more to chase
            clock.Now = new DateTimeOffset(2026, 12, 30, 15, 0, 0, TimeSpan.Zero);
            Assert.Equal("0 reminded, 0 found overdue", await Remind());

            // Cancelled with a refund, both payments go back
            var cancelled = await Cancel(await OnlyId(), refund: true);
            Assert.Equal((long?)Total, cancelled.RefundedCents);
            Assert.Equal(2, gateway.Refunded.Count);
        }

        [Fact]
        public async Task The_rest_left_unpaid_after_its_day_is_marked_overdue_once_both_are_told_and_nothing_is_cancelled()
        {
            Split();
            var booked = await Book();
            Pay();
            await Status(booked.Token);
            sent.Clear();

            clock.Now = new DateTimeOffset(2026, 12, 28, 15, 0, 0, TimeSpan.Zero);
            Assert.Equal("1 reminded, 0 found overdue", await Remind());
            clock.Now = new DateTimeOffset(2026, 12, 29, 15, 0, 0, TimeSpan.Zero);
            sent.Clear();
            Assert.Equal("0 reminded, 1 found overdue", await Remind());
            Assert.Equal("0 reminded, 0 found overdue", await Remind());

            Assert.Equal(["Overdue: the rest of your payment for The Lake Cabin", "Unpaid: the rest of the stay at The Lake Cabin, Jan 4 to Jan 8, 2027"], sent.Select(m => m.Subject));
            Assert.Contains("was due on Monday, December 28, 2026 and hasn't been paid yet", sent[0].TextBody);
            Assert.Contains("nothing is cancelled unless you cancel it", sent[1].TextBody);
            var owner = Assert.Single((await Bookings()).Items);
            Assert.Equal((StayBookingStatuses.Confirmed, (DateTimeOffset?)clock.Now, Rest), (owner.Status, owner.BalanceOverdueAt, owner.OwedCents));
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync());

            // The owner can send the link again whenever they like
            sent.Clear();
            await SendLink(owner.Id);
            Assert.Equal(("ana@example.com", "Overdue: the rest of your payment for The Lake Cabin"), (Assert.Single(sent).To, sent[0].Subject));

            // Or record that it was paid some other way. A page the guest had open for the same money is closed first.
            await StartPayment(booked.Token);
            var paid = await MarkPaid(owner.Id);
            Assert.Equal(["cs_test_2"], gateway.Expired);
            Assert.Equal((Total, 0L, First, StayPaidMethods.Card, (DateTimeOffset?)null), (paid.PaidCents, paid.OwedCents, paid.RefundableCents, paid.PaidMethod, paid.BalanceOverdueAt));
            Assert.Equal(StayBookings.AlreadyPaid, (await Assert.ThrowsAsync<ConflictException>(() => MarkPaid(owner.Id))).Message);
            Assert.Equal(StayRequests.NothingOwed, (await Assert.ThrowsAsync<ConflictException>(() => SendLink(owner.Id))).Message);

            // Only what came by card can go back to a card
            var cancelled = await Cancel(owner.Id, refund: true);
            Assert.Equal((long?)First, cancelled.RefundedCents);
            Assert.Single(gateway.Refunded);
        }

        [Fact]
        public async Task The_owner_recording_a_payment_in_the_moment_the_guest_pays_by_card_takes_the_money_once()
        {
            Split();
            var booked = await Book();
            Pay();
            await Status(booked.Token);
            await StartPayment(booked.Token);
            gateway.PayOnExpire = true;

            Assert.Equal(StayPayments.BalancePaidJustNow, (await Assert.ThrowsAsync<ConflictException>(() => MarkPaid(booked.Booking is null ? Guid.Empty : OnlyIdNow()))).Message);

            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((Total, 0L), (record.PaidCents, record.OtherPaidCents));
            Assert.Equal(StayBookings.AlreadyPaid, (await Assert.ThrowsAsync<ConflictException>(() => MarkPaid(record.StayBookingId))).Message);
            // And a stay with the rest just paid isn't cancelled on what the owner saw a moment before
            Assert.Equal(StayBookingStatuses.Confirmed, record.Status);
        }

        [Fact]
        public async Task A_guest_who_has_just_paid_the_first_part_is_shown_their_stay_and_not_led_straight_on_to_pay_the_rest()
        {
            Split();
            stays.ConfirmMode = StayConfirmModes.Request;
            var asked = await Book();
            await Approve(await OnlyId());
            Assert.Contains("pay $262.50 within 24 hours. The other $612.50 is due by Monday, December 28, 2026", sent[^1].TextBody);
            await StartPayment(asked.Token);
            Pay();

            // They press Pay again before their page has heard that the first payment went through
            var after = await StartPayment(asked.Token);

            Assert.Equal((StayBookingStatuses.Confirmed, First, (string?)null, true), (after.Status, after.PaidCents, after.PayUrl, after.CanPay));
            Assert.Single(gateway.Checkouts);
            // Pressing it knowingly, afterwards, is how the rest is paid early
            Assert.Equal(FakePaymentGateway.Url("cs_test_2"), (await StartPayment(asked.Token)).PayUrl);
            Assert.Equal((int)Rest, gateway.Checkouts[1].AmountCents);
        }

        [Fact]
        public async Task The_rest_paid_while_two_things_ask_Stripe_at_once_is_counted_and_told_once()
        {
            Split();
            var booked = await Book();
            Pay();
            await Status(booked.Token);
            await StartPayment(booked.Token);
            Pay();
            sent.Clear();
            var raced = false;
            gateway.BeforeAnswer = async () =>
            {
                if (raced) return;
                raced = true;
                await using var other = host.OtherContext(audited: true);
                await Status(booked.Token, other);
            };

            var status = await Status(booked.Token);

            Assert.True(raced);
            Assert.Equal(Total, (await host.OtherContext().StayBookings.SingleAsync()).PaidCents);
            Assert.Equal(2, sent.Count);
            Assert.Equal((StayBookingStatuses.Confirmed, Total), (status.Status, status.PaidCents));
        }

        [Fact]
        public async Task A_guest_who_books_after_the_day_the_rest_would_be_due_and_an_approved_one_who_pays_after_it_pay_everything_at_once()
        {
            Split();
            stays.ConfirmMode = StayConfirmModes.Request;
            var asked = await Book();
            // The owner takes their time, and the guest theirs: by then the day for the rest has come
            var record = await host.Context.StayBookings.SingleAsync();
            record.HoldEndsAt = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero);
            await host.Context.SaveChangesAsync();
            clock.Now = new DateTimeOffset(2026, 12, 28, 15, 0, 0, TimeSpan.Zero);
            await Approve(record.StayBookingId);

            Assert.Contains("pay $875.00 within 24 hours", sent[^1].TextBody);
            Assert.Equal(Total, (await Status(asked.Token)).DueNowCents);
            await StartPayment(asked.Token);
            Assert.Equal((int)Total, Assert.Single(gateway.Checkouts).AmountCents);
            Assert.Equal(StayPaymentKinds.Full, (await host.OtherContext().StayPayments.SingleAsync()).Kind);
        }

        [Fact]
        public async Task A_guest_whose_first_press_was_never_answered_can_correct_their_details_before_pressing_again_but_never_after_paying()
        {
            await Book(email: "ana@exmaple.com");

            var again = await Book(name: "Ana M. Reyes", email: "ana@example.com", message: null);

            Assert.Equal(StayBookingOutcomes.Pay, again.Outcome);
            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal(("Ana M. Reyes", "ana@example.com", (string?)null, Total), (record.GuestName, record.GuestEmail, record.GuestNote, record.TotalCents));
            Assert.Single(gateway.Checkouts);

            // Once it is paid for, the same request changes nothing: the confirmation has gone where it was going
            Pay();
            await Status(again.Token);
            Assert.Equal(StayBookingOutcomes.Confirmed, (await Book(name: "Someone Else", email: "else@example.com")).Outcome);
            Assert.Equal("ana@example.com", (await host.OtherContext().StayBookings.SingleAsync()).GuestEmail);
            // Nor are the dates or the price ever changed by it
            Assert.Equal((Jan(4), Jan(8)), ((await host.OtherContext().StayBookings.SingleAsync()).CheckIn, (await host.OtherContext().StayBookings.SingleAsync()).CheckOut));
        }

        // ---- What the owner sets, and what finds the stays that are waiting

        [Fact]
        public async Task An_owner_chooses_how_stays_are_booked_and_paid_for_and_numbers_out_of_range_are_refused()
        {
            var validator = new SaveStaySettingsCommandValidator();
            Assert.True(validator.TestValidate(new SaveStaySettingsCommand(StayConfirmModes.Request, StayPaySchedules.Split, 50, 14)).IsValid);
            Assert.True(validator.TestValidate(new SaveStaySettingsCommand(StayConfirmModes.Instant, StayPaySchedules.Full, 10, 180)).IsValid);
            validator.TestValidate(new SaveStaySettingsCommand("maybe", null, 9, 181))
                .ShouldHaveValidationErrorFor(c => c.ConfirmMode);
            Assert.Equal(4, validator.TestValidate(new SaveStaySettingsCommand("maybe", null, 9, 181)).Errors.Count);
            Assert.Equal(2, validator.TestValidate(new SaveStaySettingsCommand(StayConfirmModes.Instant, StayPaySchedules.Full, 91, 0)).Errors.Count);

            // A site that has saved nothing: paid in full, at once
            var before = await new GetStaySettingsQueryHandler(new FixedTenantSettings<StaySettings>(new StaySettings()), Payments(host.Context)).Handle(new GetStaySettingsQuery(), default);
            Assert.Equal((StayConfirmModes.Instant, StayPaySchedules.Full, 30, 30, true, 24, 24),
                (before.ConfirmMode, before.PaySchedule, before.DepositPercent, before.BalanceDaysBefore, before.CanTakePayments, before.AnswerHours, before.PayHours));

            using var cache = new MemoryCache(new MemoryCacheOptions());
            var saved = await new SaveStaySettingsCommandHandler(host.Context, cache, host.TenantAccessor, new FixedTenantSettings<StaySettings>(new StaySettings()), Payments(host.Context))
                .Handle(new SaveStaySettingsCommand(StayConfirmModes.Request, StayPaySchedules.Split, 50, 14), default);

            Assert.Equal((StayConfirmModes.Request, StayPaySchedules.Split, 50, 14, true), (saved.ConfirmMode, saved.PaySchedule, saved.DepositPercent, saved.BalanceDaysBefore, saved.CanTakePayments));
            var row = await host.OtherContext().TenantSettings.SingleAsync(s => s.Section == StaySettings.SectionName);
            var read = TenantSettingsSection.Overlay(new StaySettings(), row.Json, StaySettings.SectionName);
            Assert.Equal((StayConfirmModes.Request, StayPaySchedules.Split, 50, 14), (read.ConfirmMode, read.PaySchedule, read.DepositPercent, read.BalanceDaysBefore));

            gateway.IsConfigured = false;
            Assert.False((await new GetStaySettingsQueryHandler(new FixedTenantSettings<StaySettings>(read), Payments(host.Context)).Handle(new GetStaySettingsQuery(), default)).CanTakePayments);
        }

        [Fact]
        public async Task The_sweep_finds_sites_with_a_request_or_an_approval_that_has_run_out_and_the_hourly_job_is_in_the_catalog()
        {
            var sweep = TenantJobCatalog.Find(TenantJobCatalog.StaySweep)!;
            Assert.Equal((false, ModuleNames.Stays), (sweep.OnRequest, sweep.Module));
            Assert.IsType<RunStaySweepCommand>(sweep.CreateRequest());

            await using var platform = Platform();
            platform.Tenants.AddRange(
                new ElysianTenantInfo { Id = "t-asked", Identifier = "asked" },
                new ElysianTenantInfo { Id = "t-approved", Identifier = "approved" },
                new ElysianTenantInfo { Id = "t-waiting", Identifier = "waiting" },
                new ElysianTenantInfo { Id = "t-done", Identifier = "done" });
            platform.StayBookings.AddRange(
                Row("t-asked", StayBookingStatuses.Requested, clock.Now.AddMinutes(-1)),
                Row("t-approved", StayBookingStatuses.Approved, clock.Now.AddMinutes(-1)),
                Row("t-waiting", StayBookingStatuses.Requested, clock.Now.AddHours(20)),
                Row("t-waiting", StayBookingStatuses.Approved, clock.Now.AddHours(3)),
                Row("t-done", StayBookingStatuses.Declined, null),
                Row("t-done", StayBookingStatuses.Cancelled, null));
            await platform.SaveChangesAsync();

            var queue = new RecordingQueue();
            var result = await new EnqueueDuePaymentSettlesCommandHandler(platform, queue, clock, NullLogger<EnqueueDuePaymentSettlesCommandHandler>.Instance)
                .Handle(new EnqueueDuePaymentSettlesCommand(), default);

            Assert.Equal(new EnqueueTenantJobsResult(2, 0), result);
            Assert.Equal(["approved", "asked"], queue.Messages.Select(m => m.Tenant).Order());
            Assert.All(queue.Messages, m => Assert.Equal(TenantJobCatalog.StayPaymentSettle, m.Job));
        }

        [Fact]
        public async Task What_a_guest_typed_is_encoded_in_every_email_about_a_request_and_is_in_no_subject_line()
        {
            Split();
            stays.ConfirmMode = StayConfirmModes.Request;
            var asked = await Book(name: "<b>Ana</b>", message: "<script>alert(1)</script> & see you");
            await Approve(await OnlyId());
            await StartPayment(asked.Token);
            Pay();
            await Status(asked.Token);
            clock.Now = new DateTimeOffset(2026, 12, 29, 15, 0, 0, TimeSpan.Zero);
            await Remind();
            await StartPayment(asked.Token);
            Pay();
            await Status(asked.Token);
            // And the ones a request that ends badly sends
            var other = await Book(Jan(10), Jan(13), name: "<b>Ben</b>", message: "<script>x</script>", requestId: "second-request-00001", email: "ben@example.com");
            clock.Now = clock.Now.AddHours(25);
            await Sweep();

            Assert.Equal(13, sent.Count);
            Assert.All(sent, message =>
            {
                Assert.DoesNotContain("<script>", message.HtmlBody);
                Assert.DoesNotContain("<b>Ana</b>", message.HtmlBody);
                Assert.DoesNotContain("<b>Ben</b>", message.HtmlBody);
                Assert.DoesNotContain("Ana", message.Subject);
                Assert.DoesNotContain("Ben", message.Subject);
                Assert.DoesNotContain("script", message.Subject);
            });
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt; &amp; see you", sent[1].HtmlBody);
            Assert.NotNull(other.Token);
        }

        // ---- Helpers

        private void Split()
        {
            stays.PaySchedule = StayPaySchedules.Split;
            stays.DepositPercent = 30;
            stays.BalanceDaysBefore = 7;
        }

        private async Task<Guid> OnlyId() => (await host.OtherContext().StayBookings.SingleAsync()).StayBookingId;

        private Guid OnlyIdNow() => host.OtherContext().StayBookings.Single().StayBookingId;

        private static string Key(OutgoingEmail message) => Regex.Match(message.TextBody, @"https://lake\.example\.com/booking#s=([A-Za-z0-9_-]{43})").Groups[1].Value;

        private Task<StayBookingModel> Approve(Guid id) =>
            new ApproveStayBookingCommandHandler(host.Context, Requests(host.Context)).Handle(new ApproveStayBookingCommand(id), default);

        private Task<StayBookingModel> Decline(Guid id, string? reason = null) =>
            new DeclineStayBookingCommandHandler(host.Context, Requests(host.Context)).Handle(new DeclineStayBookingCommand(id, reason), default);

        private Task<StayBookingModel> SendLink(Guid id) =>
            new SendStayPaymentLinkCommandHandler(host.Context, Requests(host.Context), clock).Handle(new SendStayPaymentLinkCommand(id), default);

        private Task<StayGuestBookingModel> StartPayment(string? token) =>
            new StartStayPaymentCommandHandler(host.Context, Requests(host.Context), clock).Handle(new StartStayPaymentCommand(token), default);

        private Task<string> Remind() =>
            new RunStaySweepCommandHandler(host.Context, Requests(host.Context), clock, NullLogger<RunStaySweepCommandHandler>.Instance).Handle(new RunStaySweepCommand(), default);

        private Task<StayQuoteModel> Quote() =>
            new GetStayQuoteQueryHandler(host.Context, clock, Payments(host.Context), new FixedTenantSettings<StaySettings>(stays)).Handle(new GetStayQuoteQuery(Slug, Jan(4), Jan(8), 2), default);
    }
}
