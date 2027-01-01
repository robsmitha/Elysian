using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Stays;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Elysian.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Stays
{
    /// <summary>What happens to a stay after it is booked: changing it, more money and less, messages, how to get in, cleaning and reviews</summary>
    public partial class StayPaymentTests
    {
        private const string DoorCode = "4417#", Wifi = "pine-needles-22";

        // ---- Changing a stay

        [Fact]
        public async Task A_change_that_costs_more_holds_its_nights_and_is_made_the_moment_the_guest_has_paid()
        {
            var booked = await BookAndPay();
            var id = await OnlyId();

            var preview = await Preview(id, Jan(4), Jan(10));
            Assert.Equal(((string?)null, 40000L, Total + 40000), (preview.Problem, preview.DifferenceCents, preview.TotalCents));
            Assert.Equal([StayChangeWays.PayFirst, StayChangeWays.Now, StayChangeWays.Free], preview.Ways);

            var model = await Change(id, Jan(4), Jan(10), 40000, StayChangeWays.PayFirst);

            // Nothing about the stay is different yet, and nobody else can have the two nights
            Assert.Equal((Jan(8), Total, StayChangeStatuses.Waiting), (model.CheckOut, model.TotalCents, model.ChangeStatus));
            Assert.Equal(6, await host.OtherContext().StayNights.CountAsync());
            var ask = Assert.Single(sent);
            Assert.Equal("ana@example.com", ask.To);
            Assert.Contains("$400.00", ask.TextBody);

            var paying = await StartPayment(booked.Token);
            Assert.NotNull(paying.PayUrl);
            Assert.Equal(40000, gateway.Checkouts[^1].AmountCents);
            sent.Clear();
            Pay();
            var status = await Status(booked.Token);

            Assert.Equal((Jan(10), Total + 40000, Total + 40000, 0L), (status.CheckOut, status.TotalCents, status.PaidCents, status.OwedCents));
            Assert.Null(status.Change);
            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(m => m.To));
            Assert.All(await host.OtherContext().StayNights.ToListAsync(), n => Assert.Null(n.StayChangeId));
            // Asked about again, nothing happens twice
            await Status(booked.Token);
            await Sweep();
            Assert.Equal(2, sent.Count);
            await AddsUp();
        }

        [Fact]
        public async Task A_change_nobody_pays_for_is_let_go_after_a_day_and_its_nights_open_again()
        {
            var booked = await BookAndPay();
            var id = await OnlyId();
            await Change(id, Jan(4), Jan(10), 40000, StayChangeWays.PayFirst);
            // One change at a time
            await Assert.ThrowsAsync<ConflictException>(() => Change(id, Jan(4), Jan(9), 20000, StayChangeWays.Now));
            sent.Clear();

            clock.Now = clock.Now.AddHours(StayChanges.HoldHours).AddMinutes(1);
            Assert.Equal(1, await Changes().ExpireAsync(default));

            Assert.Equal([Jan(4), Jan(5), Jan(6), Jan(7)], (await host.OtherContext().StayNights.OrderBy(n => n.Night).ToListAsync()).Select(n => n.Night));
            Assert.Equal("ana@example.com", Assert.Single(sent).To);
            Assert.Null((await Status(booked.Token)).Change);
            await AddsUp();
        }

        [Fact]
        public async Task What_was_paid_for_a_change_that_can_no_longer_be_made_goes_back_and_the_stay_is_as_it_was()
        {
            var booked = await BookAndPay();
            await Change(await OnlyId(), Jan(4), Jan(10), 40000, StayChangeWays.PayFirst);
            await StartPayment(booked.Token);
            sent.Clear();
            // Called off in the moment the guest was paying
            using (var other = host.OtherContext())
            {
                var change = await other.StayChanges.SingleAsync();
                await other.DropChangeAsync(change, clock.Now, default);
                await other.SaveChangesAsync();
            }
            host.Context.ChangeTracker.Clear();
            Pay();

            var status = await Status(booked.Token);

            Assert.Equal((Jan(8), Total, 0L), (status.CheckOut, status.TotalCents, status.OwedCents));
            Assert.Equal(40000, Assert.Single(gateway.PartRefunds).Cents);
            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(m => m.To));
            Assert.Equal(0, await Payments(host.Context).ReturnLateChangesAsync(default));
            Assert.Single(gateway.PartRefunds);
            await AddsUp();
        }

        [Fact]
        public async Task A_change_that_costs_less_gives_the_difference_back_and_never_out_of_the_security_deposit()
        {
            WithDeposit();
            var booked = await BookAndPay();
            var id = await OnlyId();

            var preview = await Preview(id, Jan(4), Jan(6));
            Assert.Equal((-40000L, 40000L), (preview.DifferenceCents, preview.BackCents));
            Assert.Equal([StayChangeWays.Refund, StayChangeWays.Keep, StayChangeWays.ByHand], preview.Ways);
            await Change(id, Jan(4), Jan(6), -40000, StayChangeWays.Refund);

            var status = await Status(booked.Token);
            Assert.Equal((Total - 40000, 40000L, 0L), (status.TotalCents, status.ReturnedCents, status.OwedCents));
            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((Deposit, (DateTimeOffset?)null, ReturnOn.AddDays(-2)), (record.DepositPaidCents, record.DepositReturnedAt, record.DepositReturnOn));
            Assert.Equal(2, await host.OtherContext().StayNights.CountAsync());
            await AddsUp();
        }

        [Theory]
        [InlineData(StayChangeWays.Now, 40000, 40000)]
        [InlineData(StayChangeWays.Free, 0, 0)]
        public async Task An_owner_can_change_it_at_once_and_be_owed_the_rest_or_charge_nothing(string way, long more, long owed)
        {
            var booked = await BookAndPay();
            await Change(await OnlyId(), Jan(4), Jan(10), 40000, way);

            var status = await Status(booked.Token);
            Assert.Equal((Jan(10), Total + more, owed), (status.CheckOut, status.TotalCents, status.OwedCents));
            Assert.Equal(6, await host.OtherContext().StayNights.CountAsync());
            await AddsUp();
        }

        [Fact]
        public async Task A_change_is_refused_where_the_nights_are_somebody_elses_or_the_price_has_moved_since_it_was_shown()
        {
            await BookAndPay();
            var id = await OnlyId();
            await new CreateStayBlockCommandHandler(host.Context).Handle(new CreateStayBlockCommand(propertyId, Jan(9), Jan(11), null), default);

            Assert.Equal(StayNights.NotFree, (await Preview(id, Jan(4), Jan(10))).Problem);
            Assert.Equal(StayChanges.SameThing, (await Preview(id, Jan(4), Jan(8))).Problem);
            Assert.Equal(StayChanges.PriceMoved, (await Assert.ThrowsAsync<ConflictException>(() => Change(id, Jan(4), Jan(9), 100, StayChangeWays.Now))).Message);
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync(n => n.StayBookingId != null));
        }

        [Fact]
        public async Task A_guest_asks_for_other_dates_the_owner_answers_and_asking_holds_nothing()
        {
            var booked = await BookAndPay();
            var id = await OnlyId();

            var asked = await new AskStayChangeCommandHandler(host.Context, Payments(host.Context), clock).Handle(new AskStayChangeCommand(booked.Token, Jan(5), Jan(9), 3, 1, 0, "Our flight moved"), default);

            Assert.Equal((StayChangeStatuses.Asked, Jan(5), Jan(9), 3), (asked.Change!.Status, asked.Change.CheckIn, asked.Change.CheckOut, asked.Change.Guests));
            Assert.Equal("owner@example.com", Assert.Single(sent).To);
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync());
            Assert.Equal(StayChangeStatuses.Asked, Assert.Single((await Bookings()).Items).ChangeStatus);

            sent.Clear();
            await new DropStayChangeCommandHandler(host.Context, Changes(), Payments(host.Context), clock).Handle(new DropStayChangeCommand(id, "Sorry, we're away."), default);
            Assert.Contains("Sorry, we're away.", Assert.Single(sent).TextBody);
            Assert.Null((await Status(booked.Token)).Change);
        }

        [Fact]
        public async Task Cancelling_a_stay_ends_its_waiting_change_and_opens_every_night()
        {
            await BookAndPay();
            var id = await OnlyId();
            await Change(id, Jan(4), Jan(10), 40000, StayChangeWays.PayFirst);

            await Cancel(id, refund: true);

            Assert.Empty(await host.OtherContext().StayNights.ToListAsync());
            Assert.Equal(StayChangeStatuses.Gone, (await host.OtherContext().StayChanges.SingleAsync()).Status);
        }

        // ---- More money, and less

        [Fact]
        public async Task An_extra_payment_is_a_line_the_guest_pays_by_link_and_it_never_hides_the_door_code()
        {
            WithDoor();
            var booked = await BookAndPay();
            var id = await OnlyId();

            var model = await new AskStayPaymentCommandHandler(host.Context, Payments(host.Context), Reservations()).Handle(new AskStayPaymentCommand(id, "Late check-out", 5000), default);
            Assert.Equal((Total + 5000, 5000L), (model.Booking.TotalCents, model.Booking.OwedCents));
            Assert.Contains("Late check-out", Assert.Single(sent).TextBody);

            clock.Now = new DateTimeOffset(2027, 1, 2, 20, 1, 0, TimeSpan.Zero);
            Assert.Equal(DoorCode, (await Status(booked.Token)).Place!.DoorCode);

            await StartPayment(booked.Token);
            Assert.Equal(5000, gateway.Checkouts[^1].AmountCents);
            Pay();
            Assert.Equal((0L, Total + 5000), ((await Status(booked.Token)).OwedCents, (await Status(booked.Token)).PaidCents));
            // Paid for, it can be given back but not taken away
            var line = (await host.OtherContext().StayCharges.SingleAsync()).StayChargeId;
            await Assert.ThrowsAsync<ConflictException>(() => new RemoveStayChargeCommandHandler(host.Context, Payments(host.Context), Reservations()).Handle(new RemoveStayChargeCommand(id, line), default));
            await AddsUp();
        }

        [Fact]
        public async Task An_extra_payment_not_yet_paid_can_be_taken_back()
        {
            await BookAndPay();
            var id = await OnlyId();
            await new AskStayPaymentCommandHandler(host.Context, Payments(host.Context), Reservations()).Handle(new AskStayPaymentCommand(id, "Firewood", 3000, false), default);
            Assert.Empty(sent);
            var line = (await host.OtherContext().StayCharges.SingleAsync()).StayChargeId;

            var model = await new RemoveStayChargeCommandHandler(host.Context, Payments(host.Context), Reservations()).Handle(new RemoveStayChargeCommand(id, line), default);

            Assert.Equal((Total, 0L, 0L), (model.Booking.TotalCents, model.Booking.OwedCents, (await host.OtherContext().StayBookings.SingleAsync()).LaterCents));
        }

        [Fact]
        public async Task Some_money_given_back_makes_the_stay_cost_less_and_leaves_the_security_deposit_alone()
        {
            WithDeposit();
            var booked = await BookAndPay();
            var id = await OnlyId();
            GiveBackStayCommandHandler Handler() => new(host.Context, Payments(host.Context), Reservations());

            await Assert.ThrowsAsync<CustomValidationException>(() => Handler().Handle(new GiveBackStayCommand(id, "Too much", Total + 1), default));
            var model = await Handler().Handle(new GiveBackStayCommand(id, "No hot water", 10000), default);

            Assert.Equal((Total - 10000, 10000L, 0L, Total - 10000), (model.Booking.TotalCents, model.Booking.ReturnedCents, model.Booking.OwedCents, model.GiveBackCents));
            Assert.Contains("No hot water", Assert.Single(sent).TextBody);
            Assert.Equal(0, (await Status(booked.Token)).OwedCents);
            await AddsUp();

            // Cancelled after that, only what is left can go back
            await Cancel(id, refund: true);
            Assert.Equal(Total + Deposit, gateway.PartRefunds.Sum(r => r.Cents));
        }

        [Fact]
        public async Task An_owner_offers_dates_at_a_price_of_their_own_and_they_are_the_guests_once_paid()
        {
            var command = new CreateOwnerStayBookingCommand(propertyId, Jan(4), Jan(8), 2, "Ana Reyes", "ana@example.com", null, null, 60000, HoldDays: 3, Message: "As we said on the phone");
            var handler = new CreateOwnerStayBookingCommandHandler(host.Context, clock, null, Payments(host.Context), new FixedTenantSettings<StaySettings>(stays));

            var offered = await handler.Handle(command, default);

            Assert.Equal((StayBookingStatuses.Approved, 60000L, (DateTimeOffset?)clock.Now.AddDays(3)), (offered.Status, offered.TotalCents, offered.HoldEndsAt));
            var mail = Assert.Single(sent);
            Assert.Contains("As we said on the phone", mail.TextBody);
            var token = Key(mail);
            await StartPayment(token);
            Assert.Equal(60000, Assert.Single(gateway.Checkouts).AmountCents);
            Pay();
            Assert.Equal(StayBookingStatuses.Confirmed, (await Status(token)).Status);

            Status0(false);
            await Assert.ThrowsAsync<ConflictException>(() => new CreateOwnerStayBookingCommandHandler(host.Context, clock).Handle(command with { CheckIn = Jan(20), CheckOut = Jan(22) }, default));
        }

        // ---- Money and places that change under it

        [Fact]
        public async Task A_price_of_the_owners_own_that_isnt_charged_for_leaves_no_old_sum_and_no_line_behind()
        {
            await BookAndPay();
            var id = await OnlyId();
            await new ChangeStayCommandHandler(host.Context, Changes(), clock)
                .Handle(new ChangeStayCommand(id, propertyId, Jan(4), Jan(10), 2, TotalCents: Total + 15000, DifferenceCents: 15000, Way: StayChangeWays.Free), default);

            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((Total, (string?)null, Jan(10)), (record.TotalCents, record.QuoteJson, record.CheckOut));
            Assert.Empty(await host.OtherContext().StayCharges.ToListAsync());
        }

        [Fact]
        public async Task A_change_of_only_who_is_a_child_is_a_change()
        {
            await BookAndPay();
            var id = await OnlyId();
            Assert.Equal(StayChanges.SameThing, (await Preview(id, Jan(4), Jan(8))).Problem);
            var with = await new PreviewStayChangeQueryHandler(host.Context, Changes()).Handle(new PreviewStayChangeQuery(id, propertyId, Jan(4), Jan(8), 2, Children: 1), default);
            Assert.Null(with.Problem);
            await new ChangeStayCommandHandler(host.Context, Changes(), clock).Handle(new ChangeStayCommand(id, propertyId, Jan(4), Jan(8), 2, 1), default);
            Assert.Equal(1, (await host.OtherContext().StayBookings.SingleAsync()).Children);
        }

        [Fact]
        public async Task What_wasnt_paid_by_card_is_said_to_be_the_owners_to_return()
        {
            await BookAndPay();
            var record = await host.Context.StayBookings.SingleAsync();
            // Half of it was cash
            var payment = await host.Context.StayPayments.SingleAsync();
            (payment.AmountCents, record.OtherPaidCents) = (10000, record.PaidCents - 10000);
            await host.Context.SaveChangesAsync();
            sent.Clear();

            var preview = await Preview(record.StayBookingId, Jan(4), Jan(6));
            Assert.Equal((-40000L, 10000L, 30000L), (preview.DifferenceCents, preview.BackCents, preview.RestCents));
            await Change(record.StayBookingId, Jan(4), Jan(6), -40000, StayChangeWays.Refund);

            Assert.Equal(10000, Assert.Single(gateway.PartRefunds).Cents);
            Assert.Contains("Your host returns the other $300", Assert.Single(sent).TextBody);
            Assert.Equal(0, (await host.OtherContext().StayBookings.SingleAsync()).OwedCents());
        }

        [Fact]
        public async Task The_same_refund_pressed_again_from_a_page_that_hasnt_seen_it_sends_nothing()
        {
            await BookAndPay();
            var id = await OnlyId();
            GiveBackStayCommandHandler Handler() => new(host.Context, Payments(host.Context), Reservations());
            await Handler().Handle(new GiveBackStayCommand(id, "No hot water", 10000, 0), default);
            Assert.Equal(StayMoney.BackSince, (await Assert.ThrowsAsync<ConflictException>(() => Handler().Handle(new GiveBackStayCommand(id, "No hot water", 10000, 0), default))).Message);
            await Handler().Handle(new GiveBackStayCommand(id, "Nor the next day", 5000, 10000), default);
            Assert.Equal([10000L, 5000L], gateway.PartRefunds.Select(r => r.Cents));
        }

        [Fact]
        public async Task A_late_payment_the_owner_returned_themselves_stops_counting_towards_the_stay()
        {
            var booked = await BookAndPay();
            await Change(await OnlyId(), Jan(4), Jan(10), 40000, StayChangeWays.PayFirst);
            await StartPayment(booked.Token);
            var change = await host.Context.StayChanges.SingleAsync();
            await host.Context.DropChangeAsync(change, clock.Now, default);
            var payment = await host.Context.StayPayments.SingleAsync(p => p.Kind == StayPaymentKinds.Change);
            (payment.Status, payment.StripePaymentId, payment.PaidAt, payment.RefundedCents) = (StayPaymentStatuses.Paid, "pi_late", clock.Now, 40000);
            var record = await host.Context.StayBookings.SingleAsync();
            (record.PaidCents, record.RefundedCents) = (record.PaidCents + 40000, 40000);
            await host.Context.SaveChangesAsync();

            Assert.Equal(1, await Payments(host.Context).ReturnLateChangesAsync(default));
            Assert.Equal(0, await Payments(host.Context).ReturnLateChangesAsync(default));

            Assert.Empty(gateway.PartRefunds);
            var after = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((Total, 40000L, 40000L), (after.NetPaidCents(), after.ReturnedCents, after.RefundedCents));
        }

        [Fact]
        public async Task A_stay_moved_to_another_place_leaves_its_door_code_and_its_clean_behind_and_can_come_back()
        {
            await BookAndPay();
            var id = await OnlyId();
            var other = new StayProperty
            {
                StayPropertyId = Guid.NewGuid(), Slug = "barn", Name = "The Barn", MaxGuests = 4, Bedrooms = 1, Beds = 1, Bathrooms = 1, TimeZone = "America/New_York",
                CheckInTime = StayProperties.DefaultCheckIn, CheckOutTime = StayProperties.DefaultCheckOut, Status = StayPropertyStatuses.Listed, NightlyRateCents = 20000,
            };
            host.Context.StayProperties.Add(other);
            var record = await host.Context.StayBookings.SingleAsync();
            (record.DoorCode, record.ArrivalToldAt) = ("4711", clock.Now);
            await host.Context.SaveChangesAsync();
            await Cleans().SyncAsync(default);

            async Task MoveTo(Guid where)
            {
                await new ChangeStayCommandHandler(host.Context, Changes(), clock).Handle(new ChangeStayCommand(id, where, Jan(4), Jan(8), 2, TotalCents: Total), default);
                await Cleans().SyncAsync(default);
                await Cleans().SyncAsync(default);
                // One it still needs, where it is now
                var clean = Assert.Single(await host.OtherContext().StayCleans.Where(c => c.Status != StayCleanStatuses.Cancelled).ToListAsync());
                Assert.Equal((where, (Guid?)id, Jan(8)), (clean.StayPropertyId, clean.StayBookingId, clean.Day));
            }
            await MoveTo(other.StayPropertyId);
            var moved = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal(((string?)null, (DateTimeOffset?)null), (moved.DoorCode, moved.ArrivalToldAt));
            await MoveTo(propertyId);
        }

        [Fact]
        public async Task Other_sites_are_told_of_the_nights_held_for_a_change_and_never_of_the_days_between()
        {
            await BookAndPay();
            await Change(await OnlyId(), Jan(4), Jan(10), 40000, StayChangeWays.PayFirst);
            var key = BookingLinkTokens.New();
            (await host.Context.StayProperties.SingleAsync(p => p.StayPropertyId == propertyId)).FeedKey = key;
            // And some a long way off
            host.Context.StayNights.Add(new StayNight { StayPropertyId = propertyId, Night = Jan(25), StayBookingId = await OnlyId(), IsGap = true });
            await host.Context.SaveChangesAsync();

            var file = await new GetStayCalendarFileQueryHandler(host.OtherContext(), clock).Handle(new GetStayCalendarFileQuery(key), default);

            var read = StayCalendarReader.Read(file.Text, TimeZoneInfo.FindSystemTimeZoneById("America/New_York"));
            Assert.Equal([(Jan(4), Jan(8)), (Jan(8), Jan(10)), (Jan(25), Jan(26))], read.Events.Select(e => (e.Start, e.End)));
            Assert.Equal(3, read.Events.Select(e => e.Uid).Distinct().Count());
        }

        // ---- What a guest pays

        [Fact]
        public async Task Pets_extras_and_a_code_are_priced_when_booking_and_a_total_that_moved_books_nothing()
        {
            var property = host.Context.StayProperties.Single(p => p.StayPropertyId == propertyId);
            (property.RulesJson, property.PetFeeCents, property.PetFeePer) = (StayDetails.Write(new StayRules(StayRules.Yes, 2)), 4000, StayPer.Stay);
            var extra = new StayExtra { StayExtraId = Guid.NewGuid(), Name = "Firewood", Cents = 2500, Per = StayPer.Stay };
            host.Context.StayExtras.Add(extra);
            host.Context.StayCodes.Add(new StayCode { StayCodeId = Guid.NewGuid(), Code = "WINTER", Percent = 10 });
            await host.Context.SaveChangesAsync();
            var expected = 80000 - 8000 + 7500 + 4000 + 2500;

            var moved = await BookWith(pets: 1, extras: [extra.StayExtraId], code: "winter", shown: expected - 1, requestId: "request-moved-00001");
            Assert.Equal((StayBookingOutcomes.Problem, StayQuoteProblems.Price), (moved.Outcome, moved.Problem));
            Assert.Equal(StayQuoteProblems.Code, (await BookWith(code: "SUMMER", requestId: "request-badcode-001")).Problem);
            Assert.Empty(await host.OtherContext().StayBookings.ToListAsync());

            var booked = await BookWith(pets: 1, extras: [extra.StayExtraId], code: "winter", shown: expected);

            Assert.Equal((StayBookingOutcomes.Pay, (long)expected), (booked.Outcome, booked.Booking!.TotalCents));
            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal(1, record.Pets);
            Assert.NotNull(record.StayCodeId);
        }

        [Fact]
        public async Task A_pet_where_the_owner_wants_to_be_asked_makes_it_a_request_and_nothing_is_charged()
        {
            host.Context.StayProperties.Single(p => p.StayPropertyId == propertyId).RulesJson = StayDetails.Write(new StayRules(StayRules.Ask));
            await host.Context.SaveChangesAsync();

            Assert.Equal(StayBookingOutcomes.Requested, (await BookWith(pets: 1)).Outcome);
            Assert.Empty(gateway.Checkouts);
        }

        [Fact]
        public async Task Nights_kept_free_after_a_stay_cant_be_booked_by_a_guest_and_can_be_by_the_owner()
        {
            host.Context.StayProperties.Single(p => p.StayPropertyId == propertyId).GapNights = 1;
            await host.Context.SaveChangesAsync();
            await BookAndPay();

            // The night before it too: a stay ending that day would leave none free between the two
            Assert.Equal([Jan(3), Jan(4), Jan(5), Jan(6), Jan(7), Jan(8)], (await Availability()).Taken);
            Assert.NotEqual(StayBookingOutcomes.Pay, (await Book(Jan(8), Jan(11), requestId: "second-request-00001")).Outcome);
            await new CreateOwnerStayBookingCommandHandler(host.Context, clock).Handle(new CreateOwnerStayBookingCommand(propertyId, Jan(8), Jan(10), 2, "My sister", null, null, null, 0), default);
            Assert.Equal(1, await host.OtherContext().StayNights.CountAsync(n => n.IsGap));
        }

        // ---- Messages and arriving

        [Fact]
        public async Task The_host_and_the_guest_write_to_each_other_and_unread_ones_are_counted_until_opened()
        {
            var booked = await BookAndPay();
            var id = await OnlyId();
            WriteToStayHostCommandHandler Guest() => new(host.Context, Payments(host.Context), Requests(host.Context), clock);

            var model = await new SendStayMessageCommandHandler(host.Context, Payments(host.Context), Reservations(), clock).Handle(new SendStayMessageCommand(id, "The road is <icy>."), default);
            Assert.True(Assert.Single(model.Messages).Emailed);
            Assert.Contains("The road is &lt;icy&gt;.", Assert.Single(sent).HtmlBody);
            sent.Clear();

            var page = await Guest().Handle(new WriteToStayHostCommand(booked.Token, "Thank you!"), default);
            Assert.Equal([false, true], page.Messages!.Select(m => m.FromGuest));
            Assert.Equal("owner@example.com", Assert.Single(sent).To);
            Assert.Equal(1, Assert.Single((await Bookings()).Items).Unread);
            await new ReadStayMessagesCommandHandler(host.Context, clock).Handle(new ReadStayMessagesCommand(id), default);
            Assert.Equal(0, Assert.Single((await Bookings()).Items).Unread);

            for (var i = 1; i < StayMessages.MostADay; i++)
            {
                await Guest().Handle(new WriteToStayHostCommand(booked.Token, "And"), default);
            }
            await Assert.ThrowsAsync<ConflictException>(() => Guest().Handle(new WriteToStayHostCommand(booked.Token, "One too many"), default));
            await Assert.ThrowsAsync<NotFoundException>(() => Guest().Handle(new WriteToStayHostCommand(BookingLinkTokensNew(), "Hello"), default));
        }

        [Fact]
        public async Task The_door_code_shows_two_days_before_on_the_propertys_own_clock_and_never_in_an_email()
        {
            WithDoor();
            var booked = await BookAndPay();

            // One minute before 3 PM on January 2 in New York
            clock.Now = new DateTimeOffset(2027, 1, 2, 19, 59, 0, TimeSpan.Zero);
            var before = (await Status(booked.Token)).Place!;
            Assert.Equal(((string?)null, (string?)null, "Saturday, January 2 at 3 PM"), (before.DoorCode, before.WifiPassword, before.CodesFrom));
            Assert.Equal(0, await Sweeps().TellArrivingAsync(default));

            clock.Now = clock.Now.AddMinutes(1);
            var after = (await Status(booked.Token)).Place!;
            Assert.Equal((DoorCode, Wifi, (string?)null), (after.DoorCode, after.WifiPassword, after.CodesFrom));
            Assert.Equal(1, await Sweeps().TellArrivingAsync(default));
            Assert.Equal(0, await Sweeps().TellArrivingAsync(default));
            var mail = Assert.Single(sent);
            Assert.DoesNotContain(DoorCode, mail.TextBody + mail.HtmlBody);
            Assert.DoesNotContain(Wifi, mail.TextBody + mail.HtmlBody);

            // A code for this stay alone, and nothing once they have gone
            await new SetStayDoorCodeCommandHandler(host.Context, Reservations()).Handle(new SetStayDoorCodeCommand(await OnlyId(), "9000"), default);
            Assert.Equal("9000", (await Status(booked.Token)).Place!.DoorCode);
            clock.Now = new DateTimeOffset(2027, 1, 9, 15, 0, 0, TimeSpan.Zero);
            Assert.Null((await Status(booked.Token)).Place);
        }

        [Fact]
        public async Task A_guest_who_still_owes_for_the_stay_is_told_to_pay_and_not_shown_how_to_get_in()
        {
            WithDoor();
            Split();
            var booked = await BookAndPay();
            clock.Now = new DateTimeOffset(2027, 1, 3, 20, 0, 0, TimeSpan.Zero);

            var place = (await Status(booked.Token)).Place!;

            Assert.True(place.WaitsForPayment);
            Assert.Null(place.DoorCode);
            Assert.Null(place.WifiPassword);
            Assert.Equal(0, await Sweeps().TellArrivingAsync(default));
            Assert.Equal("16:30", (await new SetStayArrivingCommandHandler(host.Context, Payments(host.Context), Requests(host.Context)).Handle(new SetStayArrivingCommand(booked.Token, "16:30"), default)).Place!.ArrivingAt);
        }

        // ---- Cleaning

        [Fact]
        public async Task A_clean_follows_each_stay_and_its_cleaner_is_asked_once_with_nothing_about_the_guest()
        {
            WithDoor();
            await new SaveStayCleanerCommandHandler(host.Context, clock).Handle(new SaveStayCleanerCommand(null, "Rosa", "rosa@example.com", null), default);
            var property = host.Context.StayProperties.Single(p => p.StayPropertyId == propertyId);
            property.StayCleanerId = (await host.OtherContext().StayCleaners.SingleAsync()).StayCleanerId;
            property.CleaningJson = StayDetails.WriteList(new List<string> { "Change the beds", "Bins out" });
            await host.Context.SaveChangesAsync();
            await BookAndPay();

            await Cleans().SyncAsync(default);
            Assert.Equal((Jan(8), StayCleanStatuses.Open), await OnlyClean());
            Assert.Empty(sent);

            clock.Now = new DateTimeOffset(2026, 12, 26, 15, 0, 0, TimeSpan.Zero);
            await Cleans().SyncAsync(default);
            await Cleans().SyncAsync(default);
            Assert.Equal((Jan(8), StayCleanStatuses.Asked), await OnlyClean());
            var mail = Assert.Single(sent);
            Assert.Equal("rosa@example.com", mail.To);
            foreach (var secret in new[] { "Ana", "Reyes", "850 555", DoorCode, "$" })
            {
                Assert.DoesNotContain(secret, mail.TextBody);
            }

            var token = System.Text.RegularExpressions.Regex.Match(mail.TextBody, "/cleaning#c=([A-Za-z0-9_-]{43})").Groups[1].Value;
            var page = await CleanAction(token, "yes");
            Assert.Equal((StayCleanStatuses.Accepted, (string?)null, true, 2), (page.Status, page.DoorCode, page.CodeOnTheDay, page.Checklist.Count));

            // The stay moves: so does the clean, and she is asked again with a new link
            sent.Clear();
            await Change(await OnlyId(), Jan(4), Jan(9), 20000, StayChangeWays.Now, tell: false);
            await Cleans().SyncAsync(default);
            Assert.Equal((Jan(9), StayCleanStatuses.Asked), await OnlyClean());
            var moved = System.Text.RegularExpressions.Regex.Match(Assert.Single(sent).TextBody, "/cleaning#c=([A-Za-z0-9_-]{43})").Groups[1].Value;
            await Assert.ThrowsAsync<NotFoundException>(() => CleanAction(token, null));
            await CleanAction(moved, "yes");

            clock.Now = new DateTimeOffset(2027, 1, 9, 15, 0, 0, TimeSpan.Zero);
            Assert.Equal(DoorCode, (await CleanAction(moved, "start")).DoorCode);
            await new AddStayCleanPhotoCommandHandler(host.Context, clock).Handle(new AddStayCleanPhotoCommand(moved, Convert.ToBase64String([0xFF, 0xD8, 0xFF, .. new byte[40]])), default);
            await Assert.ThrowsAsync<ConflictException>(() => new AddStayCleanPhotoCommandHandler(host.Context, clock).Handle(new AddStayCleanPhotoCommand(moved, Convert.ToBase64String(new byte[40])), default));
            sent.Clear();
            var done = await new UpdateStayCleanCommandHandler(host.Context, Cleans(), clock).Handle(new UpdateStayCleanCommand(moved, "done", [true, true], "A lamp is broken"), default);
            Assert.Equal((StayCleanStatuses.Done, 1), (done.Status, done.Photos));
            Assert.Contains("A lamp is broken", Assert.Single(sent, m => m.To == "owner@example.com").TextBody);

            clock.Now = clock.Now.AddDays(StayCleaning.LinkDays + 1);
            await Assert.ThrowsAsync<NotFoundException>(() => CleanAction(moved, null));
        }

        [Fact]
        public async Task A_usual_cleaner_and_list_chosen_later_reach_the_cleans_already_waiting_but_not_one_already_asked()
        {
            await new SaveStayCleanerCommandHandler(host.Context, clock).Handle(new SaveStayCleanerCommand(null, "Rosa", "rosa@example.com", null), default);
            var rosa = (await host.OtherContext().StayCleaners.SingleAsync()).StayCleanerId;
            await BookAndPay();
            await Cleans().SyncAsync(default);
            Assert.Null((await host.OtherContext().StayCleans.SingleAsync()).StayCleanerId);

            async Task Save(Guid? cleaner, params string[] tasks) => await new SaveStayPropertyPagesCommandHandler(host.Context, Reader(), clock)
                .Handle(new SaveStayPropertyPagesCommand(propertyId, Cleaning: new StayCleaningPart(tasks, cleaner)), default);
            await Save(rosa, "Change the beds");
            var waiting = await host.OtherContext().StayCleans.SingleAsync();
            Assert.Equal((rosa, StayCleanStatuses.Open, (DateTimeOffset?)null), (waiting.StayCleanerId, waiting.Status, waiting.AskedAt));
            Assert.Contains("Change the beds", waiting.ChecklistJson);
            Assert.Empty(sent);

            clock.Now = new DateTimeOffset(2026, 12, 26, 15, 0, 0, TimeSpan.Zero);
            await Cleans().SyncAsync(default);
            Assert.Single(sent);
            await Save(null, "Something else");
            var asked = await host.OtherContext().StayCleans.SingleAsync();
            Assert.Equal((rosa, StayCleanStatuses.Asked), (asked.StayCleanerId, asked.Status));
            Assert.Contains("Change the beds", asked.ChecklistJson);
        }

        [Fact]
        public async Task A_clean_is_called_off_with_its_stay_and_its_cleaner_is_told()
        {
            await new SaveStayCleanerCommandHandler(host.Context, clock).Handle(new SaveStayCleanerCommand(null, "Rosa", "rosa@example.com", null), default);
            host.Context.StayProperties.Single(p => p.StayPropertyId == propertyId).StayCleanerId = (await host.OtherContext().StayCleaners.SingleAsync()).StayCleanerId;
            await host.Context.SaveChangesAsync();
            await BookAndPay();
            clock.Now = new DateTimeOffset(2026, 12, 27, 15, 0, 0, TimeSpan.Zero);
            await Cleans().SyncAsync(default);
            await Cancel(await OnlyId());
            sent.Clear();

            await Cleans().SyncAsync(default);
            await Cleans().SyncAsync(default);

            Assert.Equal(StayCleanStatuses.Cancelled, (await OnlyClean()).Status);
            Assert.Equal("rosa@example.com", Assert.Single(sent).To);
        }

        // ---- Reviews

        [Fact]
        public async Task A_guest_is_asked_once_two_days_after_leaving_and_their_review_shows_after_a_week_unless_left_off()
        {
            var booked = await BookAndPay();
            LeaveStayReviewCommandHandler Leave() => new(host.Context, Payments(host.Context), Requests(host.Context));
            await Assert.ThrowsAsync<ConflictException>(() => Leave().Handle(new LeaveStayReviewCommand(booked.Token, 5, "Lovely"), default));

            clock.Now = new DateTimeOffset(2027, 1, 9, 15, 0, 0, TimeSpan.Zero);
            Assert.Equal(0, await Reviews().AskAsync(default));
            clock.Now = clock.Now.AddDays(1);
            Assert.Equal(1, await Reviews().AskAsync(default));
            Assert.Equal(0, await Reviews().AskAsync(default));
            Assert.Equal("ana@example.com", Assert.Single(sent).To);
            Assert.True((await Status(booked.Token)).CanReview);

            Assert.False((await Leave().Handle(new LeaveStayReviewCommand(booked.Token, 4, "Lovely, but <cold>"), default)).CanReview);
            await Assert.ThrowsAsync<ConflictException>(() => Leave().Handle(new LeaveStayReviewCommand(booked.Token, 5, "Again"), default));
            var waiting = Assert.Single((await host.OtherContext().StayReviewsAsync(default)).Items);
            Assert.Equal(("Ana", StayReviewStatuses.Waiting, StayReviewSources.Guest), (waiting.Name, waiting.Status, waiting.Source));
            Assert.Null((await Published()).Reviews);

            var review = await host.Context.StayReviews.SingleAsync();
            review.CreatedAt = clock.Now;
            await host.Context.SaveChangesAsync();
            Assert.Equal(0, await Reviews().ShowAsync(default));
            clock.Now = clock.Now.AddDays(StayReviews.WaitDays);
            Assert.Equal(1, await Reviews().ShowAsync(default));
            var shown = (await Published()).Reviews!;
            Assert.Equal((4m, 1, (bool?)null, "2027-01"), (shown.Average, shown.Count, shown.Chosen, Assert.Single(shown.Items).On));
        }

        [Fact]
        public async Task There_is_no_average_once_a_guests_review_is_left_off_and_brought_in_ones_never_count()
        {
            host.Context.StayReviews.AddRange(Review(5, StayReviewStatuses.Shown), Review(2, StayReviewStatuses.Shown), Review(1, StayReviewStatuses.Shown, StayReviewSources.Airbnb));
            await host.Context.SaveChangesAsync();
            var shown = (await Published()).Reviews!;
            Assert.Equal((3.5m, 2, 3, (bool?)null), (shown.Average, shown.Count, shown.Items.Count, shown.Chosen));

            (await host.Context.StayReviews.FirstAsync(r => r.Stars == 2)).Status = StayReviewStatuses.Off;
            await host.Context.SaveChangesAsync();
            shown = (await Published()).Reviews!;
            Assert.Equal(((decimal?)null, 1, 2, (bool?)true), (shown.Average, shown.Count, shown.Items.Count, shown.Chosen));

            var guests = await host.OtherContext().StayReviews.FirstAsync(r => r.Source == StayReviewSources.Guest);
            await Assert.ThrowsAsync<ConflictException>(() => new DeleteStayReviewCommandHandler(host.Context, Reviews()).Handle(new DeleteStayReviewCommand(guests.StayReviewId), default));
        }

        // ---- Reports and the calendar across properties

        [Fact]
        public async Task A_report_counts_nights_in_the_month_they_are_slept_and_its_sums_add_up_to_the_stays()
        {
            host.Context.StayProperties.Single(p => p.StayPropertyId == propertyId).TaxesJson = StayPricingRead.TaxesJson([new StayTax("Lodging", 10, false)]);
            await host.Context.SaveChangesAsync();
            await Book(new DateOnly(2026, 12, 30), Jan(2));
            Pay();
            await Sweep();
            var total = (await host.OtherContext().StayBookings.SingleAsync()).TotalCents;
            await new CreateStayBlockCommandHandler(host.Context).Handle(new CreateStayBlockCommand(propertyId, Jan(10), Jan(20), null), default);

            var december = await new GetStayReportQueryHandler(host.OtherContext()).Handle(new GetStayReportQuery(new(2026, 12, 1), new(2026, 12, 31), null), default);
            var january = await new GetStayReportQueryHandler(host.OtherContext()).Handle(new GetStayReportQuery(Jan(1), Jan(31), propertyId), default);

            Assert.Equal((2, 1, 1, 0), (december.All.Nights, december.All.Stays, january.All.Nights, january.All.Stays));
            Assert.Equal((21, 4.8m), (january.All.Open, january.All.FullPercent));
            Assert.Equal(total, december.All.EarnedCents + december.All.TaxCents + january.All.EarnedCents + january.All.TaxCents);
            Assert.Equal((20000L, 7500L), (december.All.NightCents, december.All.FeesCents));
            Assert.StartsWith("Arrives,Leaves", (await new DownloadStayReportQueryHandler(host.OtherContext()).Handle(new DownloadStayReportQuery(new(2026, 12, 1), Jan(31)), default)).Text);
        }

        [Fact]
        public async Task Nights_can_be_repriced_closed_and_opened_across_properties_and_booked_ones_are_left_alone()
        {
            await BookAndPay();
            Task<int> Set(DateOnly from, DateOnly to, string action, long? cents = null, int[]? days = null) =>
                new SetStayNightsCommandHandler(host.Context, Reader()).Handle(new SetStayNightsCommand([propertyId], from, to, action, cents, "Painting", days), default);

            Assert.Equal(2, await Set(Jan(8), Jan(15), StayNightActions.Price, 33300, [5, 6]));
            // Free on the 3rd and from the 8th: two sets of closed dates around the stay
            Assert.Equal(5, await Set(Jan(3), Jan(12), StayNightActions.Close));
            Assert.Equal([(Jan(3), Jan(4)), (Jan(8), Jan(12))], (await host.OtherContext().StayBlocks.OrderBy(b => b.Start).ToListAsync()).Select(b => (b.Start, b.End)));
            Assert.Equal(1, await Set(Jan(9), Jan(10), StayNightActions.Open));
            Assert.Equal([(Jan(3), Jan(4)), (Jan(8), Jan(9)), (Jan(10), Jan(12))], (await host.OtherContext().StayBlocks.OrderBy(b => b.Start).ToListAsync()).Select(b => (b.Start, b.End)));

            var row = Assert.Single((await new GetStayScheduleQueryHandler(host.OtherContext(), clock).Handle(new GetStayScheduleQuery(Jan(1), 14), default)).Properties);
            Assert.Equal([(Jan(1), 20000L, false), (Jan(2), 20000L, false), (Jan(9), 33300L, true), (Jan(12), 20000L, false), (Jan(13), 20000L, false), (Jan(14), 20000L, false)],
                row.Free.Select(f => (f.Night, f.Cents!.Value, f.Own)));
            Assert.Equal(2, await Set(Jan(1), Jan(20), StayNightActions.Usual));
            await Assert.ThrowsAsync<ConflictException>(() => Set(Jan(4), Jan(8), StayNightActions.Close));
        }

        // ---- Helpers

        private void Status0(bool can)
        {
            host.Context.PaymentAccounts.Single().CanTakePayments = can;
            host.Context.SaveChanges();
            gateway.Status = new PaymentAccountStatus(can, false);
        }

        private void WithDoor()
        {
            var property = host.Context.StayProperties.Single(p => p.StayPropertyId == propertyId);
            (property.DoorCode, property.WifiName, property.WifiPassword, property.CheckInInstructions) = (DoorCode, "Cabin", Wifi, "Left at the red barn.");
            host.Context.SaveChanges();
        }

        /// <summary>The rule every screen and email relies on: a stay's price is its quote and the lines after it</summary>
        private async Task AddsUp()
        {
            var other = host.OtherContext();
            var record = await other.StayBookings.SingleAsync();
            Assert.Equal(record.TotalCents, StayPricingRead.Quote(record.QuoteJson)!.TotalCents + await other.StayCharges.SumAsync(c => c.Cents));
        }

        private StayReview Review(int stars, string status, string source = StayReviewSources.Guest) => new()
        {
            StayReviewId = Guid.NewGuid(), StayPropertyId = propertyId, Name = "Sam", Stars = stars, Text = "Good", StayedOn = Jan(1), Source = source, Status = status,
        };

        private async Task<PublishedStayProperty> Published() => Assert.Single((await host.OtherContext().PublishedStaysAsync(clock, default)).Properties);

        private async Task<(DateOnly Day, string Status)> OnlyClean()
        {
            var clean = await host.OtherContext().StayCleans.SingleAsync();
            return (clean.Day, clean.Status);
        }

        private Task<StayCleanPageModel> CleanAction(string token, string? action) =>
            new UpdateStayCleanCommandHandler(host.Context, Cleans(), clock).Handle(new UpdateStayCleanCommand(token, action), default);

        private Task<StayBookingStartModel> BookWith(int pets = 0, IReadOnlyList<Guid>? extras = null, string? code = null, long? shown = null, string requestId = "first-request-00001") =>
            new CreateStayBookingCommandHandler(host.Context, Payments(host.Context), human.Object, new FixedTenantSettings<StaySettings>(stays), clock, NullLogger<CreateStayBookingCommandHandler>.Instance)
                .Handle(new CreateStayBookingCommand(Jan(4), Jan(8), 2, "Ana Reyes", "ana@example.com", null, null, requestId, "turnstile-token", null, 0, pets, extras, code, shown) { Slug = Slug, RemoteIp = "203.0.113.7" }, default);

        private Task<StayChangePreviewModel> Preview(Guid id, DateOnly checkIn, DateOnly checkOut) =>
            new PreviewStayChangeQueryHandler(host.Context, Changes()).Handle(new PreviewStayChangeQuery(id, propertyId, checkIn, checkOut, 2), default);

        private Task<StayBookingModel> Change(Guid id, DateOnly checkIn, DateOnly checkOut, long difference, string way, bool tell = true) =>
            new ChangeStayCommandHandler(host.Context, Changes(), clock).Handle(new ChangeStayCommand(id, propertyId, checkIn, checkOut, 2, DifferenceCents: difference, Way: way, Tell: tell), default);

        private StayChanges Changes() => new(host.Context, Payments(host.Context), clock, NullLogger<StayChanges>.Instance);

        private StayPropertyReader Reader() => new(host.Context, Mock.Of<IPhotoStorage>(), SiteNow);

        private StayReservations Reservations() => new(host.Context, Payments(host.Context), Mock.Of<IPhotoStorage>(), SiteNow, new FixedTenantSettings<StaySettings>(stays), clock);

        private StayReviewWork Reviews() => new(host.Context, Payments(host.Context), Reader(), clock);

        private StayCleans Cleans() => new(host.Context, new BookingMailer(host.Context, email.Object, new FixedTenantSettings<BookingSettings>(bookingSettings),
            new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@example.com" }), NullLogger<BookingMailer>.Instance), SiteNow, clock);

        private StaySweeps Sweeps() => new(host.Context, Payments(host.Context), Changes(), Cleans(), Reviews(), clock);
    }
}
