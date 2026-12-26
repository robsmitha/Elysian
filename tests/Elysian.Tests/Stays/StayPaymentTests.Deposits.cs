using Elysian.Application.Exceptions;
using Elysian.Application.Features.Stays;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Payments;
using FluentValidation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elysian.Tests.Stays
{
    /// <summary>
    /// A security deposit taken with the last payment and given back after the stay, and what a guest gets
    /// back when a stay is cancelled. The stay is the same one: Monday 4 to Friday 8 January, $875, booked on
    /// Thursday 24 December. The deposit is $500 and goes back seven days after check-out, on Friday 15 January.
    /// </summary>
    public partial class StayPaymentTests
    {
        private const long Deposit = 50000;
        private static readonly DateOnly ReturnOn = new(2027, 1, 15);

        // ---- Cancellation terms: the sum

        [Theory]
        [InlineData(StayCancelPolicies.Flexible, 1, 100)]
        [InlineData(StayCancelPolicies.Flexible, 0, 0)]
        [InlineData(StayCancelPolicies.Moderate, 30, 100)]
        [InlineData(StayCancelPolicies.Moderate, 5, 100)]
        [InlineData(StayCancelPolicies.Moderate, 4, 50)]
        [InlineData(StayCancelPolicies.Moderate, 0, 50)]
        [InlineData(StayCancelPolicies.Moderate, -1, 0)]
        [InlineData(StayCancelPolicies.Strict, 30, 100)]
        [InlineData(StayCancelPolicies.Strict, 29, 50)]
        [InlineData(StayCancelPolicies.Strict, 7, 50)]
        [InlineData(StayCancelPolicies.Strict, 6, 0)]
        [InlineData(StayCancelPolicies.None, 365, 0)]
        [InlineData("something nobody chose", 5, 100)]
        [InlineData(null, 4, 50)]
        public void Each_policy_gives_back_its_share_on_either_side_of_every_step(string? policy, int daysBefore, int percent) =>
            Assert.Equal(percent, StayCancelTerms.PercentBack(StayCancelTerms.For(policy), Jan(4), Jan(4).AddDays(-daysBefore)));

        [Theory]
        // Paid in full, nothing held
        [InlineData(87500, 87500, 0, 0, 0, 100, 87500)]
        [InlineData(87500, 87500, 0, 0, 0, 50, 43750)]
        [InlineData(87500, 87500, 0, 0, 0, 0, 0)]
        // An odd cent goes to the guest
        [InlineData(33333, 33333, 0, 0, 0, 50, 16667)]
        // Only a first part paid, smaller than what is kept: nothing back, and nothing more asked for
        [InlineData(87500, 26250, 0, 0, 0, 50, 0)]
        // A first part larger than what is kept
        [InlineData(87500, 60000, 0, 0, 0, 50, 16250)]
        // The security deposit always comes back whole, whatever the terms
        [InlineData(87500, 87500, 50000, 0, 0, 0, 50000)]
        [InlineData(87500, 87500, 50000, 0, 0, 50, 93750)]
        // Never more than is left of what went on the card
        [InlineData(87500, 87500, 0, 87500, 0, 100, 0)]
        [InlineData(87500, 87500, 50000, 0, 100000, 100, 37500)]
        public void What_comes_back_is_what_was_paid_beyond_the_share_kept_plus_the_security_deposit_and_never_more_than_the_card_was_charged(
            long total, long paid, long depositPaid, long otherPaid, long refunded, int percent, long expected)
        {
            var booking = new StayBooking
            {
                CheckIn = Jan(4), CheckOut = Jan(8), TotalCents = total, PaidCents = paid, DepositPaidCents = depositPaid, SecurityDepositCents = depositPaid,
                OtherPaidCents = otherPaid, RefundedCents = refunded == 0 ? null : refunded, Status = StayBookingStatuses.Confirmed,
            };

            Assert.Equal(expected, StayCancelTerms.RefundCents([new StayCancelTier(0, percent)], booking, Jan(1)));
        }

        [Fact]
        public void Terms_are_told_in_sentences_and_terms_that_cant_be_read_are_no_terms_at_all()
        {
            Assert.Equal(["Cancel at least 1 day before check-in for a full refund.", "After that, the stay can't be refunded."],
                StayCancelTerms.Describe(StayCancelTerms.For(StayCancelPolicies.Flexible)));
            Assert.Equal(["Cancel at least 5 days before check-in for a full refund.", "Cancel any time before check-in for 50% back."],
                StayCancelTerms.Describe(StayCancelTerms.For(StayCancelPolicies.Moderate)));
            Assert.Equal(["Cancel at least 30 days before check-in for a full refund.", "Cancel at least 7 days before check-in for 50% back.", "After that, the stay can't be refunded."],
                StayCancelTerms.Describe(StayCancelTerms.For(StayCancelPolicies.Strict)));
            Assert.Equal(["This booking can't be refunded if you cancel."], StayCancelTerms.Describe(StayCancelTerms.For(StayCancelPolicies.None)));

            var written = StayCancelTerms.ToJson(StayCancelTerms.For(StayCancelPolicies.Strict));
            Assert.Equal("""[{"daysBefore":30,"percent":100},{"daysBefore":7,"percent":50}]""", written);
            Assert.Equal(StayCancelTerms.For(StayCancelPolicies.Strict), StayCancelTerms.Read(written));
            Assert.Null(StayCancelTerms.Read(null));
            Assert.Null(StayCancelTerms.Read("  "));
            Assert.Null(StayCancelTerms.Read("{not json"));
            // A step nobody could mean is left out rather than obeyed
            Assert.Equal([new StayCancelTier(3, 100)], StayCancelTerms.Read("""[{"daysBefore":3,"percent":100},{"daysBefore":1,"percent":250},{"daysBefore":-2,"percent":50}]"""));
        }

        // ---- The security deposit: taken with the last payment

        [Fact]
        public async Task A_security_deposit_is_quoted_apart_from_the_price_charged_with_it_and_held_and_not_counted_as_paid_towards_the_stay()
        {
            WithDeposit();
            var quote = await Quote();
            Assert.Equal((Total, Deposit, 7, new StayPayPlan(Total + Deposit, 0, null, Deposit)), (quote.Quote!.TotalCents, quote.SecurityDepositCents, quote.DepositReturnDays, quote.Payment));
            Assert.Equal(Total, quote.Payment!.StayNowCents);
            Assert.Equal(["Cancel at least 5 days before check-in for a full refund.", "Cancel any time before check-in for 50% back."], quote.CancelTerms);

            var booked = await Book();

            Assert.Equal((Total + Deposit, Deposit, 0L, (DateOnly?)ReturnOn),
                (booked.Booking!.OwedCents, booked.Booking.SecurityDepositCents, booked.Booking.DepositPaidCents, booked.Booking.DepositReturnOn));
            var checkout = Assert.Single(gateway.Checkouts);
            Assert.Equal((int)(Total + Deposit), checkout.AmountCents);
            Assert.EndsWith("Includes a refundable security deposit of $500.00.", checkout.Description);
            Assert.Equal((Total + Deposit, Deposit), ((await host.OtherContext().StayPayments.SingleAsync()).AmountCents, (await host.OtherContext().StayPayments.SingleAsync()).SecurityDepositCents));

            Pay();
            var status = await Status(booked.Token);

            Assert.Equal((StayBookingStatuses.Confirmed, Total, 0L, Deposit, Deposit, false), (status.Status, status.PaidCents, status.OwedCents, status.SecurityDepositCents, status.DepositPaidCents, status.CanPay));
            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(m => m.To));
            Assert.Contains("Total: $875.00", sent[0].TextBody);
            Assert.Contains("Security deposit: $500.00, paid and held on top of the total. It is returned by Friday, January 15, 2027.", sent[0].TextBody);
            Assert.Contains("Paid: $1,375.00", sent[0].TextBody);
            Assert.Contains("Security deposit: $500.00, paid and held on top of the total.", sent[1].TextBody);
            var owner = Assert.Single((await Bookings()).Items);
            Assert.Equal((Total, 0L, Total + Deposit, Deposit, Deposit, (DateOnly?)ReturnOn, StayCancelPolicies.Moderate),
                (owner.PaidCents, owner.OwedCents, owner.RefundableCents, owner.SecurityDepositCents, owner.DepositPaidCents, owner.DepositReturnOn, owner.CancelPolicy));
        }

        [Fact]
        public async Task On_a_stay_paid_in_two_parts_the_security_deposit_rides_on_the_second_and_is_owed_until_then()
        {
            WithDeposit();
            Split();
            Assert.Equal(new StayPayPlan(First, Rest + Deposit, DueOn, Deposit), (await Quote()).Payment);

            var booked = await Book();
            Assert.Equal((int)First, Assert.Single(gateway.Checkouts).AmountCents);
            Assert.DoesNotContain("security deposit", gateway.Checkouts[0].Description);
            Pay();
            var afterFirst = await Status(booked.Token);
            Assert.Equal((First, Rest + Deposit, Rest + Deposit, 0L), (afterFirst.PaidCents, afterFirst.OwedCents, afterFirst.DueNowCents, afterFirst.DepositPaidCents));
            Assert.Contains("Paid: $262.50. The other $1,112.50 is due by Monday, December 28, 2026", sent[0].TextBody);
            Assert.Contains("Security deposit: $500.00, on top of the total. It is taken with the last payment and returned after the stay.", sent[0].TextBody);

            var paying = await StartPayment(booked.Token);
            Assert.Equal(FakePaymentGateway.Url("cs_test_2"), paying.PayUrl);
            Assert.Equal((int)(Rest + Deposit), gateway.Checkouts[1].AmountCents);
            Assert.StartsWith("The rest of the payment for 4 nights", gateway.Checkouts[1].Description);
            Assert.EndsWith("Includes a refundable security deposit of $500.00.", gateway.Checkouts[1].Description);
            Pay();
            var paid = await Status(booked.Token);

            Assert.Equal((Total, 0L, Deposit, false), (paid.PaidCents, paid.OwedCents, paid.DepositPaidCents, paid.CanPay));
            Assert.Equal([0L, Deposit], await host.OtherContext().StayPayments.OrderBy(p => p.Attempt).Select(p => p.SecurityDepositCents).ToListAsync());
        }

        [Fact]
        public async Task The_owner_recording_the_rest_as_paid_another_way_stops_asking_for_a_security_deposit_that_was_never_taken()
        {
            WithDeposit();
            Split();
            var booked = await Book();
            Pay();
            await Status(booked.Token);

            var marked = await MarkPaid(await OnlyId());

            Assert.Equal((Total, 0L, 0L, 0L, First), (marked.PaidCents, marked.OwedCents, marked.SecurityDepositCents, marked.DepositPaidCents, marked.RefundableCents));
            Assert.Equal("0 reminded, 0 found overdue", await ReturnDue(ReturnOn));
            Assert.Empty(gateway.PartRefunds);
        }

        // ---- The security deposit: given back

        [Fact]
        public async Task The_security_deposit_goes_back_by_itself_on_its_day_where_the_property_is_once_however_often_the_job_runs_and_the_guest_is_told()
        {
            WithDeposit();
            var booked = await BookAndPay();

            // Friday 15 January is the day. At four in the morning UTC it is still Thursday in New York.
            clock.Now = new DateTimeOffset(2027, 1, 15, 4, 0, 0, TimeSpan.Zero);
            Assert.Equal("0 reminded, 0 found overdue", await Remind());
            Assert.Empty(gateway.PartRefunds);

            clock.Now = new DateTimeOffset(2027, 1, 15, 15, 0, 0, TimeSpan.Zero);
            Assert.Equal("0 reminded, 0 found overdue, 1 deposits returned", await Remind());
            Assert.Equal("0 reminded, 0 found overdue", await Remind());
            Assert.Equal("0 reminded, 0 found overdue", await Remind());

            var refund = Assert.Single(gateway.PartRefunds);
            Assert.Equal(("pi_cs_test_1", Deposit), (refund.PaymentId, refund.Cents));
            var mail = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "Your security deposit for The Lake Cabin"), (mail.To, mail.Subject));
            Assert.Contains("Your $500.00 security deposit for The Lake Cabin is being returned to the card you paid with. It usually arrives within 5 to 10 business days.", mail.TextBody);
            Assert.DoesNotContain("From your host", mail.TextBody);

            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Confirmed, Total, Deposit, (long?)Deposit, (DateTimeOffset?)clock.Now), (record.Status, record.PaidCents, record.DepositPaidCents, record.RefundedCents, record.DepositReturnedAt));
            var row = await host.OtherContext().StayRefunds.SingleAsync();
            Assert.Equal((StayRefundReasons.Deposit, StayRefundStatuses.Done, Deposit), (row.Reason, row.Status, row.AmountCents));
            Assert.Equal($"stay-deposit-{row.StayRefundId:N}-0", refund.Key);
            Assert.Equal((long?)Deposit, (await host.OtherContext().StayPayments.SingleAsync()).RefundedCents);

            // Stripe and the stay agree, so the refund check has nothing to change; and the guest sees it
            Assert.Equal("1 stay payment(s) checked, 0 changed", await CheckRefunds());
            var status = await Status(booked.Token);
            Assert.Equal((Total, Deposit, (DateTimeOffset?)clock.Now, 0L, (string?)null), (status.PaidCents, status.DepositPaidCents, status.DepositReturnedAt, status.DepositKeptCents, status.DepositKeptNote));
            Assert.Equal(Total, (await Bookings(GetStayBookingsQueryHandler.Past)).Items.Single().RefundableCents);
        }

        [Fact]
        public async Task The_owner_can_keep_part_of_the_security_deposit_with_a_reason_the_guest_is_sent_and_return_the_rest_without_waiting()
        {
            WithDeposit();
            var booked = await BookAndPay();
            var id = await OnlyId();
            clock.Now = new DateTimeOffset(2027, 1, 9, 15, 0, 0, TimeSpan.Zero);

            var validator = new KeepStayDepositCommandValidator();
            Assert.Equal(KeepStayDepositCommandValidator.NoteNeeded, Assert.Single(validator.Validate(new KeepStayDepositCommand(id, 12000, "  ")).Errors).ErrorMessage);
            Assert.False(validator.Validate(new KeepStayDepositCommand(id, -1, "x")).IsValid);
            Assert.False(validator.Validate(new KeepStayDepositCommand(id, 100, new string('x', 501))).IsValid);
            Assert.True(validator.Validate(new KeepStayDepositCommand(id, 0)).IsValid);
            var tooMuch = await Assert.ThrowsAsync<CustomValidationException>(() => Keep(id, Deposit + 1, "Everything"));
            Assert.Equal(StayBookings.KeepTooMuch, tooMuch.Errors[nameof(KeepStayDepositCommand.AmountCents)].Single());

            var kept = await Keep(id, 12000, "  A broken <b>window</b> & its latch  ");
            Assert.Equal((12000L, "A broken <b>window</b> & its latch", (DateTimeOffset?)null), (kept.DepositKeptCents, kept.DepositKeptNote, kept.DepositReturnedAt));
            // Nothing has moved, and the guest is shown nothing until it is settled
            Assert.Empty(gateway.PartRefunds);
            Assert.Empty(sent);
            Assert.Equal((0L, (string?)null), ((await Status(booked.Token)).DepositKeptCents, (await Status(booked.Token)).DepositKeptNote));

            var returned = await ReturnDeposit(id);

            Assert.Equal(((DateTimeOffset?)clock.Now, 12000L, Total + 12000), (returned.DepositReturnedAt, returned.DepositKeptCents, returned.RefundableCents));
            Assert.Equal(Deposit - 12000, Assert.Single(gateway.PartRefunds).Cents);
            var mail = Assert.Single(sent);
            Assert.Contains("$380.00 of your $500.00 security deposit for The Lake Cabin is being returned to the card you paid with, and $120.00 has been kept.", mail.TextBody);
            Assert.Contains("From your host: A broken <b>window</b> & its latch", mail.TextBody);
            Assert.Contains("A broken &lt;b&gt;window&lt;/b&gt; &amp; its latch", mail.HtmlBody);
            Assert.DoesNotContain("<b>window", mail.HtmlBody);
            Assert.DoesNotContain("window", mail.Subject);
            var status = await Status(booked.Token);
            Assert.Equal((12000L, "A broken <b>window</b> & its latch"), (status.DepositKeptCents, status.DepositKeptNote));

            // It is settled: it can't be returned again, changed, or sent again by the job on its day
            Assert.Equal(StayBookings.DepositSettled, (await Assert.ThrowsAsync<ConflictException>(() => ReturnDeposit(id))).Message);
            Assert.Equal(StayBookings.DepositSettled, (await Assert.ThrowsAsync<ConflictException>(() => Keep(id, 0))).Message);
            Assert.Equal("0 reminded, 0 found overdue", await ReturnDue(ReturnOn));
            Assert.Single(gateway.PartRefunds);
        }

        [Fact]
        public async Task A_security_deposit_kept_whole_sends_nothing_to_Stripe_and_tells_the_guest_why()
        {
            WithDeposit();
            await BookAndPay();
            await Keep(await OnlyId(), Deposit, "The sofa was ruined.");

            Assert.Equal("0 reminded, 0 found overdue, 1 deposits returned", await ReturnDue(ReturnOn));

            Assert.Empty(gateway.PartRefunds);
            var mail = Assert.Single(sent);
            Assert.Contains("Your $500.00 security deposit for The Lake Cabin has been kept.", mail.TextBody);
            Assert.Contains("From your host: The sofa was ruined.", mail.TextBody);
            Assert.DoesNotContain("business days", mail.TextBody);
            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((true, (long?)null), (record.DepositReturnedAt != null, record.RefundedCents));
        }

        [Fact]
        public async Task A_stay_without_a_security_deposit_has_none_to_keep_or_return_and_keeping_can_be_undone_before_it_is_settled()
        {
            await BookAndPay();
            var id = await OnlyId();
            Assert.Equal(StayBookings.NoDeposit, (await Assert.ThrowsAsync<ConflictException>(() => Keep(id, 100, "x"))).Message);
            Assert.Equal(StayBookings.NoDeposit, (await Assert.ThrowsAsync<ConflictException>(() => ReturnDeposit(id))).Message);
            Assert.Equal("0 reminded, 0 found overdue", await ReturnDue(ReturnOn));
        }

        [Fact]
        public async Task Keeping_can_be_changed_back_to_nothing_before_the_deposit_is_settled()
        {
            WithDeposit();
            await BookAndPay();
            var id = await OnlyId();
            await Keep(id, 20000, "A stain");

            var undone = await Keep(id, 0, "left over words");

            Assert.Equal((0L, (string?)null), (undone.DepositKeptCents, undone.DepositKeptNote));
            await ReturnDue(ReturnOn);
            Assert.Equal(Deposit, Assert.Single(gateway.PartRefunds).Cents);
        }

        [Fact]
        public async Task A_refund_Stripe_wont_take_is_asked_again_under_the_same_name_and_after_a_day_the_owner_is_told_once_and_can_return_it_themselves()
        {
            WithDeposit();
            await BookAndPay();
            var id = await OnlyId();
            gateway.FailRefunds = true;

            Assert.Equal("0 reminded, 0 found overdue", await ReturnDue(ReturnOn));
            var waiting = await host.OtherContext().StayRefunds.SingleAsync();
            Assert.Equal((StayRefundStatuses.Pending, Deposit), (waiting.Status, waiting.AmountCents));
            Assert.Empty(sent);
            // The owner pressing the button in that hour is told it will be tried again, and nothing is sent twice
            Assert.Equal(ReturnStayDepositCommandHandler.NotNow, (await Assert.ThrowsAsync<ConflictException>(() => ReturnDeposit(id))).Message);

            // A few hours later Stripe takes it: the very same request
            clock.Now = clock.Now.AddHours(5);
            gateway.FailRefunds = false;
            Assert.Equal("0 reminded, 0 found overdue, 1 deposits returned", await Remind());
            Assert.Equal($"stay-deposit-{waiting.StayRefundId:N}-0", Assert.Single(gateway.PartRefunds).Key);
            Assert.Equal("ana@example.com", Assert.Single(sent).To);
        }

        [Fact]
        public async Task A_refund_Stripe_never_takes_is_given_up_on_after_a_day_and_the_owner_is_told_once_and_returns_it_as_a_new_request()
        {
            WithDeposit();
            await BookAndPay();
            var id = await OnlyId();
            gateway.FailRefunds = true;
            await ReturnDue(ReturnOn);

            clock.Now = clock.Now.AddHours(StayPayments.DepositRetryHours - 1);
            await Remind();
            Assert.Empty(sent);
            clock.Now = clock.Now.AddHours(2);
            await Remind();
            await Remind();

            var mail = Assert.Single(sent);
            Assert.Equal(("owner@example.com", "Needs you: a security deposit to return for The Lake Cabin, Jan 4 to Jan 8, 2027"), (mail.To, mail.Subject));
            Assert.Contains("We tried for a day to return $500.00 to this guest's card and Stripe wouldn't take it.", mail.TextBody);
            Assert.Contains("The guest has not been told anything.", mail.TextBody);
            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal(((DateTimeOffset?)null, true), (record.DepositReturnedAt, record.DepositNeedsOwnerAt != null));
            Assert.True((await Bookings(GetStayBookingsQueryHandler.Past)).Items.Single().DepositNeedsOwnerAt != null);
            Assert.Equal(StayRefundStatuses.Failed, (await host.OtherContext().StayRefunds.SingleAsync()).Status);
            Assert.Empty(gateway.PartRefunds);

            // The owner, once their balance covers it. They may still decide to keep some first.
            gateway.FailRefunds = false;
            await Keep(id, 5000, "A lost key");
            var returned = await ReturnDeposit(id);

            Assert.Equal((true, (DateTimeOffset?)null), (returned.DepositReturnedAt != null, returned.DepositNeedsOwnerAt));
            var row = await host.OtherContext().StayRefunds.SingleAsync();
            Assert.Equal((StayRefundStatuses.Done, Deposit - 5000, 1), (row.Status, row.AmountCents, row.Attempt));
            Assert.Equal(($"stay-deposit-{row.StayRefundId:N}-1", Deposit - 5000), (gateway.PartRefunds.Single().Key, gateway.PartRefunds.Single().Cents));
            Assert.Equal(["owner@example.com", "ana@example.com"], sent.Select(m => m.To));
        }

        [Fact]
        public async Task A_refund_that_went_through_though_nobody_heard_is_found_at_Stripe_before_the_owner_is_ever_asked_to_send_it_again()
        {
            WithDeposit();
            await BookAndPay();
            gateway.FailRefunds = true;
            await ReturnDue(ReturnOn);
            // Stripe took it, and the answer was lost on the way back
            gateway.Refunds["pi_cs_test_1"] = (int)Deposit;

            clock.Now = clock.Now.AddHours(StayPayments.DepositRetryHours + 1);
            Assert.Equal("0 reminded, 0 found overdue, 1 deposits returned", await Remind());

            Assert.Equal("ana@example.com", Assert.Single(sent).To);
            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((true, (long?)Deposit, (DateTimeOffset?)null), (record.DepositReturnedAt != null, record.RefundedCents, record.DepositNeedsOwnerAt));
            Assert.Equal(StayRefundStatuses.Done, (await host.OtherContext().StayRefunds.SingleAsync()).Status);
            Assert.Empty(gateway.PartRefunds);
        }

        [Fact]
        public async Task Money_already_returned_in_the_owners_Stripe_dashboard_stops_the_job_sending_the_deposit_and_counts_towards_it_when_the_owner_returns_it()
        {
            WithDeposit();
            var booked = await BookAndPay();
            var id = await OnlyId();
            // The owner gave $200 back by hand, and the refund check has seen it
            gateway.Refunds["pi_cs_test_1"] = 20000;
            Assert.Equal("1 stay payment(s) checked, 1 changed", await CheckRefunds());

            Assert.Equal("0 reminded, 0 found overdue", await ReturnDue(ReturnOn));
            Assert.Equal("0 reminded, 0 found overdue", await Remind());

            Assert.Empty(gateway.PartRefunds);
            var mail = Assert.Single(sent);
            Assert.Equal("owner@example.com", mail.To);
            Assert.Contains("$200.00 has already been returned to this guest in your Stripe account, and we can't tell whether that was their security deposit.", mail.TextBody);
            Assert.Contains("we have not returned the $500.00 deposit", mail.TextBody);
            Assert.True((await Status(booked.Token)).DepositReturnedAt == null);

            var returned = await ReturnDeposit(id);

            Assert.Equal(30000L, Assert.Single(gateway.PartRefunds).Cents);
            Assert.Equal((true, (long?)Deposit), (returned.DepositReturnedAt != null, returned.RefundedCents));
            Assert.Contains("Your $300.00 security deposit", sent[1].TextBody);
        }

        [Fact]
        public async Task A_deposit_the_owner_already_returned_whole_by_hand_is_settled_without_sending_or_telling_anyone_anything()
        {
            WithDeposit();
            await BookAndPay();
            gateway.Refunds["pi_cs_test_1"] = (int)Deposit;
            await CheckRefunds();

            var returned = await ReturnDeposit(await OnlyId());

            Assert.True(returned.DepositReturnedAt != null);
            Assert.Empty(gateway.PartRefunds);
            Assert.Empty(sent);
        }

        // ---- A guest cancelling their own stay

        [Fact]
        public async Task A_guest_who_cancels_in_good_time_gets_everything_back_the_nights_are_freed_and_both_are_told()
        {
            WithDeposit();
            var booked = await BookAndPay();
            var before = await Status(booked.Token);
            Assert.Equal((true, Total + Deposit), (before.CanCancel, before.CancelRefundCents));
            Assert.Equal(["Cancel at least 5 days before check-in for a full refund.", "Cancel any time before check-in for 50% back."], before.CancelTerms);

            var cancelled = await CancelOwn(booked.Token);

            Assert.Equal((StayBookingStatuses.Cancelled, StayCancelledBy.Guest, false, false, 0L), (cancelled.Status, cancelled.CancelledBy, cancelled.CanCancel, cancelled.CanPay, cancelled.OwedCents));
            Assert.Equal(Total + Deposit, Assert.Single(gateway.PartRefunds).Cents);
            Assert.Empty(await host.OtherContext().StayNights.ToListAsync());
            Assert.True((await Availability()).CanBook);
            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(m => m.To));
            Assert.Equal("You have cancelled your stay at The Lake Cabin", sent[0].Subject);
            Assert.Contains("$1,375.00 is being returned to the card you paid with.", sent[0].TextBody);
            Assert.Equal("A guest cancelled: The Lake Cabin, Jan 4 to Jan 8, 2027", sent[1].Subject);
            Assert.Contains("The dates are open again. By the cancellation terms they booked under, $1,375.00 was returned to their card from your Stripe account.", sent[1].TextBody);
            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Cancelled, StayCancelledBy.Guest, (long?)(Total + Deposit), StayBookings.CancelledByGuest), (record.Status, record.CancelledBy, record.RefundedCents, record.CancelReason));
            var row = await host.OtherContext().StayRefunds.SingleAsync();
            Assert.Equal((StayRefundReasons.Cancellation, StayRefundStatuses.Done, Total + Deposit), (row.Reason, row.Status, row.AmountCents));

            // Asked again, there is nothing to cancel and nothing more goes back
            Assert.Equal(CancelOwnStayBookingCommandHandler.NothingToCancel, (await Assert.ThrowsAsync<ConflictException>(() => CancelOwn(booked.Token))).Message);
            Assert.Single(gateway.PartRefunds);
            Assert.Equal("1 stay payment(s) checked, 0 changed", await CheckRefunds());
        }

        [Fact]
        public async Task A_guest_who_cancels_late_gets_half_the_price_and_the_whole_security_deposit_and_on_the_day_itself_must_ask_the_host()
        {
            WithDeposit();
            var booked = await BookAndPay();

            // Thursday 31 December: four days before
            clock.Now = new DateTimeOffset(2026, 12, 31, 15, 0, 0, TimeSpan.Zero);
            Assert.Equal((true, 43750 + Deposit), ((await Status(booked.Token)).CanCancel, (await Status(booked.Token)).CancelRefundCents));
            Assert.Equal((long?)(43750 + Deposit), (await Booking(await OnlyId())).TermsRefundCents);

            // The day of check-in, where the property is
            clock.Now = new DateTimeOffset(2027, 1, 4, 15, 0, 0, TimeSpan.Zero);
            Assert.False((await Status(booked.Token)).CanCancel);
            Assert.Equal(CancelOwnStayBookingCommandHandler.Begun, (await Assert.ThrowsAsync<ConflictException>(() => CancelOwn(booked.Token))).Message);
            Assert.Equal(StayBookingStatuses.Confirmed, (await host.OtherContext().StayBookings.SingleAsync()).Status);

            // Late on Sunday 3 January in New York is already Monday by the clock: it is still the day before
            clock.Now = new DateTimeOffset(2027, 1, 4, 3, 0, 0, TimeSpan.Zero);
            var cancelled = await CancelOwn(booked.Token);

            Assert.Equal(StayBookingStatuses.Cancelled, cancelled.Status);
            Assert.Equal(43750 + Deposit, Assert.Single(gateway.PartRefunds).Cents);
            Assert.Contains("$937.50 is being returned to the card you paid with.", sent[0].TextBody);
        }

        [Fact]
        public async Task A_guest_who_has_paid_only_a_first_part_smaller_than_what_is_kept_can_cancel_gets_nothing_back_and_is_asked_for_nothing_more()
        {
            Split();
            var booked = await BookAndPay();
            await StartPayment(booked.Token);
            clock.Now = new DateTimeOffset(2026, 12, 31, 15, 0, 0, TimeSpan.Zero);

            var cancelled = await CancelOwn(booked.Token);

            Assert.Equal((StayBookingStatuses.Cancelled, 0L, false), (cancelled.Status, cancelled.OwedCents, cancelled.CanPay));
            Assert.Empty(gateway.PartRefunds);
            // The page for the rest was closed before anything was called off
            Assert.Contains("cs_test_2", gateway.Expired);
            Assert.Contains("By the cancellation terms you booked under, nothing is returned.", sent[0].TextBody);
            Assert.Contains("By the cancellation terms they booked under, nothing was returned.", sent[1].TextBody);
        }

        [Fact]
        public async Task A_refund_across_two_payments_is_taken_from_the_newest_first_and_never_more_than_each_was()
        {
            WithDeposit();
            Split();
            var booked = await BookAndPay();
            await StartPayment(booked.Token);
            Pay();
            await Status(booked.Token);

            await CancelOwn(booked.Token);

            Assert.Equal([("pi_cs_test_2", Rest + Deposit), ("pi_cs_test_1", First)], gateway.PartRefunds.Select(r => (r.PaymentId, r.Cents)));
            Assert.Equal([(long?)First, Rest + Deposit], await host.OtherContext().StayPayments.OrderBy(p => p.Attempt).Select(p => p.RefundedCents).ToListAsync());
            Assert.Equal((long?)(Total + Deposit), (await host.OtherContext().StayBookings.SingleAsync()).RefundedCents);
            Assert.Equal(2, await host.OtherContext().StayRefunds.CountAsync(r => r.Reason == StayRefundReasons.Cancellation && r.Status == StayRefundStatuses.Done));
        }

        [Fact]
        public async Task If_Stripe_wont_refund_a_guests_cancellation_nothing_is_cancelled()
        {
            var booked = await BookAndPay();
            gateway.FailRefunds = true;

            Assert.Equal(CancelOwnStayBookingCommandHandler.NotNow, (await Assert.ThrowsAsync<ConflictException>(() => CancelOwn(booked.Token))).Message);

            Assert.Equal((StayBookingStatuses.Confirmed, (long?)null), ((await host.OtherContext().StayBookings.SingleAsync()).Status, (await host.OtherContext().StayBookings.SingleAsync()).RefundedCents));
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync());
            Assert.Empty(sent);
        }

        [Fact]
        public async Task A_stay_keeps_the_terms_it_was_booked_under_and_one_on_a_site_that_refunds_nothing_can_be_cancelled_for_nothing_back()
        {
            stays.CancelPolicy = StayCancelPolicies.None;
            var booked = await BookAndPay();
            stays.CancelPolicy = StayCancelPolicies.Flexible;

            var status = await Status(booked.Token);
            Assert.Equal((true, 0L), (status.CanCancel, status.CancelRefundCents));
            Assert.Equal(["This booking can't be refunded if you cancel."], status.CancelTerms);
            Assert.Equal(StayCancelPolicies.None, (await Booking(await OnlyId())).CancelPolicy);

            await CancelOwn(booked.Token);
            Assert.Empty(gateway.PartRefunds);
        }

        [Fact]
        public async Task A_stay_paid_outside_the_site_cant_be_cancelled_from_the_guests_page_because_that_money_cant_be_sent_back_from_here()
        {
            // The first part by card; the rest the guest paid the host by transfer, and the host said so
            Split();
            var booked = await BookAndPay();
            var id = (await host.OtherContext().StayBookings.SingleAsync()).StayBookingId;
            Assert.True((await Status(booked.Token)).CanCancel);
            await MarkPaid(id);
            sent.Clear();

            var page = await Status(booked.Token);
            Assert.Equal((StayBookingStatuses.Confirmed, 0L, false, 0L), (page.Status, page.OwedCents, page.CanCancel, page.CancelRefundCents));
            // The terms are still shown: they are what the host owes the guest, the host's way
            Assert.NotNull(page.CancelTerms);

            Assert.Equal(CancelOwnStayBookingCommandHandler.AskHost, (await Assert.ThrowsAsync<ConflictException>(() => CancelOwn(booked.Token))).Message);

            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Confirmed, (string?)null), (record.Status, record.CancelledBy));
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync());
            Assert.Empty(gateway.PartRefunds);
            Assert.Empty(sent);
        }

        [Fact]
        public async Task A_stay_the_owner_entered_has_no_terms_so_its_guest_cant_cancel_it_from_the_site()
        {
            var booked = await BookAndPay();
            var record = await host.Context.StayBookings.SingleAsync();
            (record.CancelPolicy, record.CancelTermsJson) = (null, null);
            await host.Context.SaveChangesAsync();

            Assert.Equal((false, 0L, (IReadOnlyList<string>?)null), ((await Status(booked.Token)).CanCancel, (await Status(booked.Token)).CancelRefundCents, (await Status(booked.Token)).CancelTerms));
            Assert.Equal(CancelOwnStayBookingCommandHandler.AskHost, (await Assert.ThrowsAsync<ConflictException>(() => CancelOwn(booked.Token))).Message);
            Assert.Null((await Booking(record.StayBookingId)).TermsRefundCents);
        }

        [Fact]
        public async Task Cancelling_with_the_key_withdraws_a_request_and_a_key_nobody_was_given_finds_nothing()
        {
            stays.ConfirmMode = StayConfirmModes.Request;
            var booked = await Book();
            sent.Clear();

            var withdrawn = await CancelOwn(booked.Token);

            Assert.Equal(StayBookingStatuses.Cancelled, withdrawn.Status);
            Assert.Empty(await host.OtherContext().StayNights.ToListAsync());
            Assert.Equal("owner@example.com", Assert.Single(sent).To);
            await Assert.ThrowsAsync<NotFoundException>(() => CancelOwn(BookingLinkTokensNew()));
            await Assert.ThrowsAsync<NotFoundException>(() => CancelOwn("not a key"));
            Assert.Equal(nameof(CancelOwnStayBookingCommand), new CancelOwnStayBookingCommand(booked.Token).ToString());
        }

        // ---- The owner cancelling: how much goes back is theirs to say

        [Fact]
        public async Task The_owner_cancelling_can_give_back_any_amount_up_to_what_the_card_was_charged_and_is_shown_what_the_terms_would_give()
        {
            WithDeposit();
            await BookAndPay();
            var id = await OnlyId();
            clock.Now = new DateTimeOffset(2026, 12, 31, 15, 0, 0, TimeSpan.Zero);
            Assert.Equal(((long?)(43750 + Deposit), Total + Deposit), ((await Booking(id)).TermsRefundCents, (await Booking(id)).RefundableCents));

            var tooMuch = await Assert.ThrowsAsync<CustomValidationException>(() => CancelWith(id, Total + Deposit + 1));
            Assert.Equal(StayBookings.RefundTooMuch, tooMuch.Errors[nameof(CancelStayBookingCommand.RefundCents)].Single());
            Assert.False(new CancelStayBookingCommandValidator().Validate(new CancelStayBookingCommand(id, null, true, 0)).IsValid);
            Assert.Empty(gateway.PartRefunds);

            var cancelled = await CancelWith(id, 100000);

            Assert.Equal((StayBookingStatuses.Cancelled, (long?)100000, StayCancelledBy.Owner, Total + Deposit - 100000),
                (cancelled.Status, cancelled.RefundedCents, cancelled.CancelledBy, cancelled.RefundableCents));
            Assert.Equal(100000L, Assert.Single(gateway.PartRefunds).Cents);
            Assert.Contains("$1,000.00 is being returned to the card you paid with.", Assert.Single(sent).TextBody);
        }

        [Fact]
        public async Task The_owner_cancelling_with_a_refund_and_no_amount_gives_back_everything_the_security_deposit_included()
        {
            WithDeposit();
            await BookAndPay();

            var cancelled = await Cancel(await OnlyId(), refund: true);

            Assert.Equal(((long?)(Total + Deposit), 0L), (cancelled.RefundedCents, cancelled.RefundableCents));
            Assert.Equal(Total + Deposit, Assert.Single(gateway.PartRefunds).Cents);
            // A cancelled stay has no security deposit left for the job to return
            Assert.Equal("0 reminded, 0 found overdue", await ReturnDue(ReturnOn));
            Assert.Single(gateway.PartRefunds);
        }

        // ---- What the owner sets

        [Fact]
        public async Task An_owner_sets_the_cancellation_policy_and_when_the_deposit_goes_back_and_a_save_that_leaves_them_out_keeps_them()
        {
            var cache = new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions());
            SaveStaySettingsCommandHandler Handler() => new(host.Context, cache, host.TenantAccessor, new FixedTenantSettings<StaySettings>(new StaySettings()), Payments(host.Context));

            var before = await new GetStaySettingsQueryHandler(new FixedTenantSettings<StaySettings>(new StaySettings()), Payments(host.Context)).Handle(new GetStaySettingsQuery(), default);
            Assert.Equal((StayCancelPolicies.Moderate, 7, 1, 30), (before.CancelPolicy, before.DepositReturnDays, before.MinDepositReturnDays, before.MaxDepositReturnDays));
            Assert.Equal(StayCancelPolicies.All, before.CancelPolicies!.Select(p => p.Name));
            Assert.Equal(["This booking can't be refunded if you cancel."], before.CancelPolicies!.Single(p => p.Name == StayCancelPolicies.None).Terms);

            var saved = await Handler().Handle(new SaveStaySettingsCommand(StayConfirmModes.Instant, StayPaySchedules.Full, 30, 30, StayCancelPolicies.Strict, 3), default);
            Assert.Equal((StayCancelPolicies.Strict, 3), (saved.CancelPolicy, saved.DepositReturnDays));

            var validator = new SaveStaySettingsCommandValidator();
            Assert.True(validator.Validate(new SaveStaySettingsCommand(StayConfirmModes.Instant, StayPaySchedules.Full, 30, 30)).IsValid);
            Assert.False(validator.Validate(new SaveStaySettingsCommand(StayConfirmModes.Instant, StayPaySchedules.Full, 30, 30, "generous")).IsValid);
            Assert.False(validator.Validate(new SaveStaySettingsCommand(StayConfirmModes.Instant, StayPaySchedules.Full, 30, 30, null, 0)).IsValid);
            Assert.False(validator.Validate(new SaveStaySettingsCommand(StayConfirmModes.Instant, StayPaySchedules.Full, 30, 30, null, 31)).IsValid);
        }

        [Fact]
        public async Task A_site_set_to_return_deposits_after_three_days_and_refund_strictly_books_stays_that_say_so()
        {
            WithDeposit();
            stays.DepositReturnDays = 3;
            stays.CancelPolicy = StayCancelPolicies.Strict;

            var booked = await BookAndPay();

            var status = await Status(booked.Token);
            Assert.Equal(((DateOnly?)Jan(11), true, 43750 + Deposit), (status.DepositReturnOn, status.CanCancel, status.CancelRefundCents));
            Assert.Equal(StayCancelPolicies.Strict, (await Booking(await OnlyId())).CancelPolicy);
        }

        // ---- Helpers

        private void WithDeposit(long cents = Deposit)
        {
            host.Context.StayProperties.Single(p => p.StayPropertyId == propertyId).SecurityDepositCents = cents;
            host.Context.SaveChanges();
        }

        /// <summary>Books and pays whatever is due first, and forgets the emails that sent</summary>
        private async Task<StayBookingStartModel> BookAndPay()
        {
            var booked = await Book();
            Pay();
            await Status(booked.Token);
            sent.Clear();
            return booked;
        }

        /// <summary>Runs the hourly job at ten in the morning in New York on a day</summary>
        private Task<string> ReturnDue(DateOnly day)
        {
            clock.Now = new DateTimeOffset(day.Year, day.Month, day.Day, 15, 0, 0, TimeSpan.Zero);
            return Remind();
        }

        private static string BookingLinkTokensNew() => Elysian.Application.Features.Payments.BookingLinkTokens.New();

        private Task<StayBookingModel> Booking(Guid id) => new GetStayBookingQueryHandler(host.OtherContext(), clock).Handle(new GetStayBookingQuery(id), default);

        private Task<StayBookingModel> Keep(Guid id, long cents, string? note = null) =>
            new KeepStayDepositCommandHandler(host.Context).Handle(new KeepStayDepositCommand(id, cents, note), default);

        private Task<StayBookingModel> ReturnDeposit(Guid id) =>
            new ReturnStayDepositCommandHandler(host.Context, Payments(host.Context)).Handle(new ReturnStayDepositCommand(id), default);

        private Task<StayGuestBookingModel> CancelOwn(string? token) =>
            new CancelOwnStayBookingCommandHandler(host.Context, Payments(host.Context), Requests(host.Context), clock, NullLogger<CancelOwnStayBookingCommandHandler>.Instance)
                .Handle(new CancelOwnStayBookingCommand(token), default);

        private Task<StayBookingModel> CancelWith(Guid id, long? cents) =>
            new CancelStayBookingCommandHandler(host.Context, clock, Payments(host.Context)).Handle(new CancelStayBookingCommand(id, null, true, cents), default);
    }
}
