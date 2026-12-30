using Elysian.Application.Exceptions;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Shop;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Tests.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Shop
{
    /// <summary>
    /// A service booked for a time. The florist also sells a wedding consultation: an hour at Mill Street for
    /// $50, with no tax on it. Mill Street takes bookings every half hour with no notice, one customer at a
    /// time unless a test says otherwise.
    /// </summary>
    public partial class ShopOrderTests
    {
        private readonly Guid consult = Guid.NewGuid();
        private readonly Guid consultVariant = Guid.NewGuid();
        private FakeShopCalendar? calendar;
        private Mock<ITenantModuleService>? modules;

        /// <summary>Two in the afternoon today</summary>
        private static readonly DateTimeOffset Two = At(24, 14);

        private sealed class FakeShopCalendar : IShopCalendar
        {
            public List<ShopBusy> Busy { get; } = [];
            public Dictionary<string, (string Title, string? Description, DateTimeOffset Start)> Events { get; } = [];
            public bool Down { get; set; }

            public Task<IReadOnlyList<ShopBusy>> BusyAsync(DateTimeOffset from, DateTimeOffset to, TimeZoneInfo zone, CancellationToken cancellationToken) =>
                Task.FromResult<IReadOnlyList<ShopBusy>>(Down ? [] : [.. Busy]);

            public Task<string?> PutAsync(ShopOrder order, string title, string? description, CancellationToken cancellationToken)
            {
                if (Down) return Task.FromResult<string?>(null);
                var id = GoogleShopCalendar.EventId(order.ShopOrderId);
                Events[id] = (title, description, order.WindowStart!.Value);
                return Task.FromResult<string?>(id);
            }

            public Task<bool> RemoveAsync(string eventId, CancellationToken cancellationToken)
            {
                if (Down) return Task.FromResult(false);
                Events.Remove(eventId);
                return Task.FromResult(true);
            }
        }

        /// <summary>Puts the consultation in the catalogue and lets Mill Street take bookings</summary>
        private async Task Serve(int capacity = 1, int lead = 0, string place = ShopServicePlaces.Shop, long? deposit = null, int minutes = 60, bool followCalendar = false,
            int cancelHours = 24, bool tips = false)
        {
            var context = host.Context;
            context.ShopItems.Add(new ShopItem
            {
                ShopItemId = consult, Slug = "wedding-consultation", Name = "Wedding consultation", Status = ShopItemStatuses.Active, Kind = ShopItemKinds.Service,
                PriceCents = 5000, Taxable = false, DurationMinutes = minutes, ServicePlace = place, DepositCents = deposit, Pickup = false, Delivery = false,
                Variants = [new ShopVariant { ShopVariantId = consultVariant, ShopItemId = consult }],
            });
            var row = await context.ShopLocations.SingleAsync();
            (row.ServicesEnabled, row.ServiceCapacity, row.ServiceStepMinutes, row.ServiceLeadMinutes, row.ServiceDaysAhead) = (true, capacity, 30, lead, 7);
            context.ShopSettings.Add(new ShopSetting
            {
                ShopSettingId = Guid.NewGuid(), ServicesFollowCalendar = followCalendar, ServiceCancelHours = cancelHours, TipsOnServices = tips,
            });
            await context.SaveChangesAsync();
            if (followCalendar)
            {
                calendar = new FakeShopCalendar();
            }
        }

        private CreateShopOrderCommand Booking(DateTimeOffset? at = null, long expected = 5000, string requestId = "booking-request-0001", string? place = null,
            bool address = false, string who = "ana", IReadOnlyList<ShopCartLineInput>? lines = null, DateOnly? day = null, string? phone = "518 555 0100",
            int? tipPercent = null)
        {
            return new CreateShopOrderCommand(lines ?? [new ShopCartLineInput(consult, consultVariant, null, 1, null)], null, null, address ? "12534" : null, null, null,
                tipPercent, null, at == DateTimeOffset.MinValue ? null : at ?? Two, "Ana Reyes", $"{who}@example.com", phone, address ? "4 Warren Street" : null, null,
                address ? "Hudson" : null, null, null, null, false, null, expected, requestId, "turnstile-token", null)
            {
                RemoteIp = "203.0.113.7", ServiceAt = place, Day = day,
            };
        }

        /// <summary>What the page asks while a time is being chosen</summary>
        private Task<ShopQuoteModel> Ask(CreateShopOrderCommand cart) =>
            new GetShopQuoteQueryHandler(Carts(host.Context)).Handle(
                new GetShopQuoteQuery(cart.Lines, cart.Method, cart.LocationId, cart.PostalCode, cart.Region, cart.DiscountCode, cart.TipPercent, cart.TipCents, cart.WindowStart)
                {
                    ServiceAt = cart.ServiceAt, Day = cart.Day,
                }, default);

        private async Task<string> Booked(DateTimeOffset? at = null, long expected = 5000, string requestId = "booking-request-0001", string who = "ana")
        {
            var placed = await Place(Booking(at, expected, requestId, who: who));
            Assert.Equal(ShopOrderOutcomes.Pay, placed.Outcome);
            Pay();
            await Mine(placed.Token);
            return placed.Token!;
        }

        private Task<int> Marks() => host.OtherContext().ShopAppointmentSlots.CountAsync();

        // ---- Choosing a time

        [Fact]
        public async Task A_service_is_quoted_with_the_days_it_can_be_booked_and_one_days_times()
        {
            await Serve();

            var quote = await Ask(Booking(at: DateTimeOffset.MinValue));

            Assert.Equal((ShopMethods.Service, mill, 5000L, 0L), (quote.Method, quote.LocationId, quote.TotalCents, quote.TaxCents));
            Assert.Contains(ShopMethods.Service, quote.Methods);
            Assert.True(Assert.Single(quote.Locations).Service);
            Assert.Equal((60, ShopServicePlaces.Shop, (long?)null, 24), (quote.DurationMinutes, quote.ServiceAt, quote.DepositCents, quote.CancelHours));
            Assert.Null(quote.ServicePlaces);
            // Today, Saturday, and Monday to Thursday: Christmas Day is an ordinary Friday here, and Sunday is never open
            Assert.Equal(new DateOnly(2026, 12, 24), quote.Day);
            Assert.Equal([24, 25, 26, 28, 29, 30, 31], quote.Days!.Select(d => d.Day));
            // Today's times and no other day's: ten until four, every half hour
            Assert.Equal(13, quote.Windows.Count);
            Assert.Equal((At(24, 10), At(24, 11)), (quote.Windows[0].Start, quote.Windows[0].End));
            Assert.Equal(At(24, 16), quote.Windows[^1].Start);
            // A tip isn't asked for unless the owner says so
            Assert.False(quote.AsksTip);

            var monday = await Ask(Booking(at: DateTimeOffset.MinValue, day: new DateOnly(2026, 12, 28)));
            Assert.Equal(new DateOnly(2026, 12, 28), monday.Day);
            Assert.Equal(15, monday.Windows.Count);
            Assert.Equal(At(28, 9), monday.Windows[0].Start);

            // A day nothing can be booked on is answered with the first that can
            Assert.Equal(new DateOnly(2026, 12, 24), (await Ask(Booking(at: DateTimeOffset.MinValue, day: new DateOnly(2026, 12, 27)))).Day);
        }

        [Fact]
        public async Task A_site_that_books_nothing_is_quoted_and_drawn_exactly_as_before()
        {
            var quote = await Quote(Cart());

            Assert.Equal([ShopMethods.Pickup, ShopMethods.Delivery], quote.Methods);
            Assert.Equal((null, null, null, null, null), (quote.DurationMinutes, quote.ServiceAt, quote.DepositCents, quote.Days, quote.Day));
            var json = System.Text.Json.JsonSerializer.Serialize(quote, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            Assert.DoesNotContain("deposit", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\"days\"", json);
            Assert.DoesNotContain("serviceAt", json);
        }

        [Fact]
        public async Task A_site_without_the_services_module_books_nothing_and_still_sells()
        {
            await Serve();
            modules = new Mock<ITenantModuleService>();
            modules.Setup(m => m.IsEnabledAsync(ModuleNames.Shop, It.IsAny<CancellationToken>())).ReturnsAsync(true);
            modules.Setup(m => m.IsEnabledAsync(ModuleNames.Services, It.IsAny<CancellationToken>())).ReturnsAsync(false);

            var quote = await Ask(Booking());
            Assert.Equal((false, ShopQuoteProblems.Closed, ShopCarts.BookingNotOpen), (quote.Ok, quote.ProblemCode, quote.Problem));
            Assert.DoesNotContain(ShopMethods.Service, quote.Methods);
            Assert.Equal(ShopOrderOutcomes.Unavailable, (await Place(Booking())).Outcome);
            Assert.Equal(0, await host.OtherContext().ShopOrders.CountAsync());

            Assert.True((await Quote(Cart())).Ok);
        }

        [Fact]
        public async Task A_service_is_booked_alone_one_at_a_time()
        {
            await Serve();
            var withGoods = Booking(lines: [new ShopCartLineInput(consult, consultVariant, null, 1, null), new ShopCartLineInput(bouquet, bouquetVariant, null, 1, null)])
                with { Method = ShopMethods.Pickup };
            var twice = Booking(lines: [new ShopCartLineInput(consult, consultVariant, null, 2, null)], expected: 10000);

            var mixed = await Ask(withGoods);
            Assert.Equal((false, ShopQuoteProblems.Lines), (mixed.Ok, mixed.ProblemCode));
            Assert.Contains(mixed.Lines, l => l.Problem == ShopCarts.ServiceAlone);
            var two = await Ask(twice);
            Assert.Equal((false, ShopQuoteProblems.Lines), (two.Ok, two.ProblemCode));
            Assert.Contains(two.Lines, l => l.Problem == ShopCarts.OneAtATime);

            Assert.Equal(ShopOrderOutcomes.Problem, (await Place(withGoods)).Outcome);
            Assert.Equal(ShopOrderOutcomes.Problem, (await Place(twice)).Outcome);
            Assert.Equal(0, await Marks());
        }

        // ---- Booking and paying

        [Fact]
        public async Task A_booking_holds_its_time_while_it_is_paid_for_and_is_the_customers_once_it_is()
        {
            await Serve();
            // A shop that accepts orders by hand still has nothing to accept about an appointment
            var settings = await host.Context.ShopSettings.SingleAsync();
            settings.AcceptByHand = true;
            await host.Context.SaveChangesAsync();

            var placed = await Place(Booking());

            Assert.Equal((ShopOrderOutcomes.Pay, FakePaymentGateway.Url("cs_test_1")), (placed.Outcome, placed.PayUrl));
            var checkout = Assert.Single(gateway.Checkouts);
            Assert.Equal((5000, "Booking 1001 with Test App"), (checkout.AmountCents, checkout.Title));
            Assert.Contains("Wedding consultation, Thursday, December 24, 2:00 PM to 3:00 PM", checkout.Description);
            var order = await host.OtherContext().ShopOrders.Include(o => o.Lines).SingleAsync();
            Assert.Equal((ShopMethods.Service, ShopOrderStatuses.Pending, Two, At(24, 15), ShopServicePlaces.Shop, (long?)null, (Guid?)null),
                (order.Method, order.Status, order.WindowStart, order.WindowEnd, order.ServiceAt, order.DepositCents, order.ShopSlotId));
            Assert.Null(order.AddressLine1);
            // An hour is four quarter hours, all on the one lane there is
            var marks = await host.OtherContext().ShopAppointmentSlots.OrderBy(s => s.Start).ToListAsync();
            Assert.Equal([Two, At(24, 14, 15), At(24, 14, 30), At(24, 14, 45)], marks.Select(m => m.Start.ToUniversalTime()));
            Assert.All(marks, m => Assert.Equal((0, order.ShopOrderId, mill), (m.Lane, m.ShopOrderId, m.BusinessLocationId)));

            // While it is being paid for, nobody else is offered the hour or any time that runs into it
            var meanwhile = await Ask(Booking(at: DateTimeOffset.MinValue, who: "ben"));
            Assert.Equal([At(24, 13, 30), Two, At(24, 14, 30)], meanwhile.Windows.Where(w => w.Full).Select(w => w.Start));

            Pay();
            var mine = await Mine(placed.Token);

            // Four hours before it, with a day's notice asked for: it is too late to cancel it from the page
            Assert.Equal((ShopOrderStatuses.New, false, false, ShopServicePlaces.Shop), (mine.Status, mine.Waits, mine.CanCancel, mine.ServiceAt));
            Assert.Equal(("12 Mill Street, Hudson, NY 12534", (long?)null), (mine.LocationAddress, mine.DepositCents));
            Assert.NotNull((await host.OtherContext().ShopOrders.SingleAsync()).AcceptedAt);
            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(m => m.To));
            Assert.Equal("Your booking #1001 with Test App", sent[0].Subject);
            Assert.Contains("Your appointment is booked. It is paid for in full.", sent[0].TextBody);
            Assert.Contains("Where: At Mill Street", sent[0].TextBody);
            Assert.Contains("When: Thursday, December 24, 2:00 PM to 3:00 PM", sent[0].TextBody);
            Assert.Contains("See your booking", sent[0].TextBody);
            Assert.Equal("New booking #1001: At Mill Street, Thursday, December 24, 2:00 PM to 3:00 PM", sent[1].Subject);
            Assert.Contains("New booking #1001, paid by card", sent[1].TextBody);
            Assert.DoesNotContain("waiting for you to accept", sent[1].TextBody);
            Assert.Equal(4, await Marks());
        }

        [Fact]
        public async Task The_same_time_cant_be_booked_twice_and_the_second_customer_is_shown_what_is_left()
        {
            await Serve();
            await Booked();

            var second = await Place(Booking(requestId: "booking-request-0002", who: "ben"));

            Assert.Equal((ShopOrderOutcomes.Problem, ShopCarts.TimeGone), (second.Outcome, second.Message));
            Assert.True(second.Quote!.Windows.Single(w => w.Start == Two).Full);
            Assert.False(second.Quote.Windows.Single(w => w.Start == At(24, 15)).Full);
            Assert.Equal(1, await host.OtherContext().ShopOrders.CountAsync());
            Assert.Equal(4, await Marks());
            // Nor one that starts while it is going on
            Assert.Equal(ShopOrderOutcomes.Problem, (await Place(Booking(at: At(24, 14, 30), requestId: "booking-request-0003", who: "ben"))).Outcome);
            // The hour straight after it is free
            Assert.Equal(ShopOrderOutcomes.Pay, (await Place(Booking(at: At(24, 15), requestId: "booking-request-0004", who: "ben"))).Outcome);
            Assert.Equal(8, await Marks());
        }

        [Fact]
        public async Task A_place_that_sees_two_at_once_takes_two_bookings_for_a_time_and_no_more()
        {
            await Serve(capacity: 2);

            Assert.Equal(ShopOrderOutcomes.Pay, (await Place(Booking(who: "ana"))).Outcome);
            Assert.Equal(ShopOrderOutcomes.Pay, (await Place(Booking(requestId: "booking-request-0002", who: "ben"))).Outcome);
            var third = await Place(Booking(requestId: "booking-request-0003", who: "cal"));

            Assert.Equal((ShopOrderOutcomes.Problem, ShopCarts.TimeGone), (third.Outcome, third.Message));
            var marks = await host.OtherContext().ShopAppointmentSlots.ToListAsync();
            Assert.Equal((8, 4, 4), (marks.Count, marks.Count(m => m.Lane == 0), marks.Count(m => m.Lane == 1)));
            Assert.Equal(2, marks.Select(m => m.ShopOrderId).Distinct().Count());
        }

        [Fact]
        public async Task A_time_that_isnt_one_of_those_on_offer_is_refused()
        {
            await Serve();

            // Ten past two; an hour that would run past closing; a day the place is shut
            foreach (var at in new[] { At(24, 14, 10), At(24, 16, 30), At(27, 11) })
            {
                var placed = await Place(Booking(at: at));
                Assert.Equal(ShopOrderOutcomes.Problem, placed.Outcome);
            }
            Assert.Equal((0, 0), (await host.OtherContext().ShopOrders.CountAsync(), await Marks()));

            // And a booking needs a time
            var none = await Place(Booking(at: DateTimeOffset.MinValue));
            Assert.Equal(ShopOrderOutcomes.Problem, none.Outcome);
            Assert.Equal(0, await Marks());
        }

        [Fact]
        public async Task A_booking_nobody_pays_for_gives_its_time_back()
        {
            await Serve();
            var placed = await Place(Booking());
            Assert.Equal(4, await Marks());

            clock.Now = clock.Now.AddMinutes(ShopPayments.HoldMinutes + 1);
            await Sweep();

            Assert.Equal(ShopOrderStatuses.Expired, (await host.OtherContext().ShopOrders.SingleAsync()).Status);
            Assert.Equal(0, await Marks());
            Assert.Empty(sent);
            Assert.DoesNotContain((await Ask(Booking(at: DateTimeOffset.MinValue, who: "ben"))).Windows, w => w.Full);
            Assert.NotNull(placed.Token);
        }

        [Fact]
        public async Task A_customer_who_goes_back_from_paying_frees_the_time_at_once()
        {
            await Serve();
            var placed = await Place(Booking());

            var mine = await CancelMine(placed.Token);

            Assert.Equal(ShopOrderStatuses.Cancelled, mine.Status);
            Assert.Equal(0, await Marks());
            Assert.Equal(ShopOrderOutcomes.Pay, (await Place(Booking(requestId: "booking-request-0002", who: "ben"))).Outcome);
        }

        // ---- Calling it off

        [Fact]
        public async Task A_customer_can_cancel_a_booking_until_the_hours_before_it_the_business_asks_for()
        {
            await Serve(cancelHours: 24);
            // Monday at eleven: four days off
            var token = await Booked(at: At(28, 11));
            sent.Clear();
            Assert.True((await Mine(token)).CanCancel);

            // Sunday at noon it is 23 hours away
            clock.Now = At(27, 12);
            Assert.False((await Mine(token)).CanCancel);
            var refused = await Assert.ThrowsAsync<ConflictException>(() => CancelMine(token));
            Assert.Equal(ShopOrders.TooClose, refused.Message);
            Assert.Empty(gateway.OrderRefunds);
            Assert.Equal(4, await Marks());

            // Sunday at half past ten it is still more than a day away
            clock.Now = At(27, 10, 30);
            var mine = await CancelMine(token);

            Assert.Equal((ShopOrderStatuses.Cancelled, 5000L), (mine.Status, mine.RefundedCents));
            Assert.Equal(5000, Assert.Single(gateway.OrderRefunds).Cents);
            Assert.Equal(0, await Marks());
            Assert.Equal("Your booking #1001 is cancelled", sent[0].Subject);
            Assert.Contains("Your booking #1001 is cancelled, as you asked.", sent[0].TextBody);
            Assert.Equal("Booking #1001 was cancelled by the customer", sent[1].Subject);
            Assert.Contains("the time is free again", sent[1].TextBody);
        }

        [Fact]
        public async Task The_business_can_cancel_a_booking_at_any_time_and_the_time_is_free_again()
        {
            await Serve(cancelHours: 24);
            await Booked();
            sent.Clear();

            var order = await new CancelShopOrderByShopCommandHandler(host.Context, Actions(host.Context), host.ClaimsPrincipalAccessor)
                .Handle(new CancelShopOrderByShopCommand(await OrderId(), "The florist is unwell.", true), default);

            Assert.Equal((ShopOrderStatuses.Cancelled, 5000L), (order.Summary.Status, order.Summary.RefundedCents));
            Assert.Equal(0, await Marks());
            Assert.Contains("We're sorry: your booking #1001 has been cancelled.", Assert.Single(sent).TextBody);
        }

        // ---- A deposit

        [Fact]
        public async Task A_deposit_is_what_is_paid_online_and_the_rest_is_said_to_be_due_in_person()
        {
            await Serve(deposit: 2000, tips: true);
            platformShare.OrderFeeBps = 250;

            var quote = await Ask(Booking());
            Assert.Equal((true, 5000L, (long?)2000L), (quote.Ok, quote.TotalCents, quote.DepositCents));
            // A deposit is part of the price: no tip is asked with it, and one that is sent is left out
            Assert.False(quote.AsksTip);
            Assert.Equal(5000, (await Ask(Booking(tipPercent: 20))).TotalCents);

            var placed = await Place(Booking());
            var checkout = Assert.Single(gateway.Checkouts);
            // 2.5% of $50 is $1.25; of the $20 that passes through, 50 cents
            Assert.Equal((2000, 50L), (checkout.AmountCents, checkout.ApplicationFeeCents));
            Assert.Contains("A deposit: $30.00 more is paid at your appointment.", checkout.Description);

            Pay();
            var mine = await Mine(placed.Token);

            Assert.Equal((ShopOrderStatuses.New, 5000L, (long?)2000L), (mine.Status, mine.TotalCents, mine.DepositCents));
            var order = await host.OtherContext().ShopOrders.SingleAsync();
            Assert.Equal((2000L, 5000L, (long?)2000L, 50L), (order.PaidCents, order.TotalCents, order.DepositCents, order.PlatformFeeCents));
            Assert.Equal(2000, (await host.OtherContext().ShopPayments.SingleAsync()).AmountCents);
            Assert.Contains("Your deposit of $20.00 is paid, and the rest ($30.00) is paid at your appointment.", sent[0].TextBody);
            Assert.Contains("Deposit paid: $20.00", sent[0].TextBody);
            Assert.Contains("To pay at the appointment: $30.00", sent[0].TextBody);
            Assert.Contains("New booking #1001, deposit paid by card", sent[1].TextBody);
            Assert.Equal(3000, (await host.Context.ToModelAsync(await host.Context.ShopOrderAsync(order.ShopOrderId, default), default)).DueLaterCents);

            // Cancelled, what was paid goes back: the deposit, and no more
            clock.Now = clock.Now.AddMinutes(5);
            var cancelled = await new CancelShopOrderByShopCommandHandler(host.Context, Actions(host.Context), host.ClaimsPrincipalAccessor)
                .Handle(new CancelShopOrderByShopCommand(order.ShopOrderId, null, true), default);
            Assert.Equal(2000, cancelled.Summary.RefundedCents);
            Assert.Equal(2000, Assert.Single(gateway.OrderRefunds).Cents);
        }

        [Fact]
        public async Task A_deposit_as_much_as_the_price_is_the_price_and_tips_are_asked_when_the_owner_says_so()
        {
            await Serve(deposit: 5000, tips: true);

            var quote = await Ask(Booking(tipPercent: 20, expected: 6000));

            Assert.Equal((true, (long?)null, 1000L, 6000L, true), (quote.Ok, quote.DepositCents, quote.TipCents, quote.TotalCents, quote.AsksTip));
            await Place(Booking(tipPercent: 20, expected: 6000));
            Assert.Equal(6000, Assert.Single(gateway.Checkouts).AmountCents);
            Assert.Null((await host.OtherContext().ShopOrders.SingleAsync()).DepositCents);
        }

        // ---- At the customer's own address

        [Fact]
        public async Task A_service_done_at_the_customers_address_asks_for_it()
        {
            await Serve(place: ShopServicePlaces.Customer);

            Assert.Equal(ShopServicePlaces.Customer, (await Ask(Booking())).ServiceAt);
            var missing = await Assert.ThrowsAsync<CustomValidationException>(() => Place(Booking()));
            Assert.Contains(nameof(CreateShopOrderCommand.AddressLine1), missing.Errors.Keys);
            Assert.Contains(nameof(CreateShopOrderCommand.PostalCode), missing.Errors.Keys);
            var noPhone = await Assert.ThrowsAsync<CustomValidationException>(() => Place(Booking(address: true, phone: null)));
            Assert.Equal([nameof(CreateShopOrderCommand.Phone)], noPhone.Errors.Keys);
            Assert.Equal((0, 0), (await host.OtherContext().ShopOrders.CountAsync(), await Marks()));

            var placed = await Place(Booking(address: true));
            Pay();
            var mine = await Mine(placed.Token);

            var order = await host.OtherContext().ShopOrders.SingleAsync();
            Assert.Equal((ShopServicePlaces.Customer, "4 Warren Street", "Hudson", "NY", "12534"), (order.ServiceAt, order.AddressLine1, order.City, order.Region, order.PostalCode));
            // Their own address is shown back to them; the shop's isn't where they are going
            Assert.Equal((ShopServicePlaces.Customer, (string?)null), (mine.ServiceAt, mine.LocationAddress));
            Assert.Contains("4 Warren Street", mine.Address);
            Assert.Contains("Where: At your address", sent[0].TextBody);
            Assert.Contains("Address: 4 Warren Street", sent[0].TextBody);
            Assert.Equal("New booking #1001: At the customer's address, Thursday, December 24, 2:00 PM to 3:00 PM", sent[1].Subject);
        }

        [Fact]
        public async Task A_service_done_in_either_place_asks_which()
        {
            await Serve(place: ShopServicePlaces.Either);

            var quote = await Ask(Booking());
            Assert.Equal((false, ShopQuoteProblems.Place), (quote.Ok, quote.ProblemCode));
            Assert.Equal([ShopServicePlaces.Shop, ShopServicePlaces.Customer], quote.ServicePlaces);
            Assert.Equal(ShopOrderOutcomes.Problem, (await Place(Booking())).Outcome);
            // A place that isn't one of the two is no choice
            Assert.Equal(ShopQuoteProblems.Place, (await Ask(Booking(place: "moon"))).ProblemCode);

            Assert.True((await Ask(Booking(place: ShopServicePlaces.Shop))).Ok);
            Assert.Equal(ShopOrderOutcomes.Pay, (await Place(Booking(place: ShopServicePlaces.Shop))).Outcome);
            var order = await host.OtherContext().ShopOrders.SingleAsync();
            Assert.Equal((ShopServicePlaces.Shop, (string?)null), (order.ServiceAt, order.AddressLine1));
        }

        // ---- The business's own calendar

        [Fact]
        public async Task A_business_that_follows_its_calendar_isnt_booked_over_what_is_on_it_and_is_given_a_copy_of_each_booking()
        {
            await Serve(followCalendar: true);
            calendar!.Busy.Add(new ShopBusy(At(24, 12), At(24, 13)));

            var quote = await Ask(Booking(at: DateTimeOffset.MinValue));
            Assert.Equal([At(24, 11, 30), At(24, 12), At(24, 12, 30)], quote.Windows.Where(w => w.Full).Select(w => w.Start));
            Assert.Equal(ShopOrderOutcomes.Problem, (await Place(Booking(at: At(24, 12)))).Outcome);

            var token = await Booked();

            var order = await host.OtherContext().ShopOrders.SingleAsync();
            var copy = Assert.Single(calendar.Events);
            Assert.Equal((GoogleShopCalendar.EventId(order.ShopOrderId), "Wedding consultation: Ana Reyes", Two), (copy.Key, copy.Value.Title, copy.Value.Start));
            Assert.Contains("Booking #1001", copy.Value.Description);
            Assert.Equal(copy.Key, order.CalendarEventId);

            // Cancelled, the copy goes with it
            clock.Now = clock.Now.AddMinutes(1);
            var settings = await host.Context.ShopSettings.SingleAsync();
            settings.ServiceCancelHours = 0;
            await host.Context.SaveChangesAsync();
            await CancelMine(token);

            Assert.Empty(calendar.Events);
            Assert.Null((await host.OtherContext().ShopOrders.SingleAsync()).CalendarEventId);
        }

        [Fact]
        public async Task A_calendar_that_cant_be_reached_stops_nothing_and_its_copy_is_written_the_next_time()
        {
            await Serve(followCalendar: true);
            calendar!.Down = true;

            var token = await Booked();

            Assert.Equal(ShopOrderStatuses.New, (await Mine(token)).Status);
            Assert.Equal(2, sent.Count);
            Assert.Null((await host.OtherContext().ShopOrders.SingleAsync()).CalendarEventId);

            calendar.Down = false;
            await Sweep();

            Assert.Single(calendar.Events);
            Assert.NotNull((await host.OtherContext().ShopOrders.SingleAsync()).CalendarEventId);
            // And once is enough
            await Sweep();
            Assert.Single(calendar.Events);
        }

        [Fact]
        public async Task A_business_that_follows_no_calendar_is_never_asked_about_one_and_a_test_booking_is_never_copied()
        {
            await Serve();
            calendar = new FakeShopCalendar();
            calendar.Busy.Add(new ShopBusy(At(24, 9), At(24, 17)));

            Assert.DoesNotContain((await Ask(Booking(at: DateTimeOffset.MinValue))).Windows, w => w.Full);
            await Booked();
            await Sweep();
            Assert.Empty(calendar.Events);

            // Following it, a booking made with the owner's test link still isn't put on their real calendar
            var settings = await host.Context.ShopSettings.SingleAsync();
            settings.ServicesFollowCalendar = true;
            await host.Context.SaveChangesAsync();
            calendar.Busy.Clear();
            var order = await host.Context.ShopOrders.SingleAsync();
            order.IsTest = true;
            await host.Context.SaveChangesAsync();
            await Sweep();
            Assert.Empty(calendar.Events);
        }

        [Fact]
        public async Task A_booking_called_off_after_the_business_stopped_following_its_calendar_is_still_taken_off_it()
        {
            await Serve(followCalendar: true, cancelHours: 0);
            var token = await Booked();
            Assert.Single(calendar!.Events);

            var settings = await host.Context.ShopSettings.SingleAsync();
            settings.ServicesFollowCalendar = false;
            await host.Context.SaveChangesAsync();
            clock.Now = clock.Now.AddMinutes(1);
            await CancelMine(token);

            Assert.Empty(calendar.Events);
            Assert.Null((await host.OtherContext().ShopOrders.SingleAsync()).CalendarEventId);

            // And the next booking gets no copy
            await Booked(at: At(24, 16), requestId: "booking-request-0002");
            await Sweep();
            Assert.Empty(calendar.Events);
        }

        // ---- The day before

        [Fact]
        public async Task A_customer_is_reminded_once_the_day_before_their_appointment()
        {
            await Serve(deposit: 2000);
            // Monday at eleven
            await Booked(at: At(28, 11));
            sent.Clear();

            await Sweep();
            Assert.Empty(sent);

            // Sunday at noon: 23 hours to go
            clock.Now = At(27, 12);
            Assert.EndsWith("1 reminders", await Sweep());

            var reminder = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "A reminder of your appointment with Test App"), (reminder.To, reminder.Subject));
            Assert.Contains("Wedding consultation, Monday, December 28, 11:00 AM to 12:00 PM, at Mill Street.", reminder.TextBody);
            Assert.Contains("$30.00 is still to pay at your appointment.", reminder.TextBody);
            Assert.NotNull((await host.OtherContext().ShopOrders.SingleAsync()).RemindedAt);

            await Sweep();
            Assert.Single(sent);
        }

        [Fact]
        public async Task Nobody_is_reminded_of_what_they_booked_a_moment_ago_or_of_a_booking_that_was_cancelled()
        {
            await Serve(cancelHours: 0);
            // Booked at ten for two o'clock today
            var token = await Booked();
            sent.Clear();

            clock.Now = clock.Now.AddMinutes(30);
            await Sweep();
            Assert.Empty(sent);

            await CancelMine(token);
            sent.Clear();
            clock.Now = At(24, 13);
            await Sweep();
            Assert.Empty(sent);
        }

        // ---- On the desk

        [Fact]
        public async Task A_booking_on_the_desk_is_named_for_its_service_and_is_booked_and_then_done()
        {
            await Serve();
            await Booked();

            var row = Assert.Single((await Desk()).Orders);
            Assert.Equal((ShopMethods.Service, "Wedding consultation", ShopServicePlaces.Shop, false), (row.Method, row.What, row.ServiceAt, row.NeedsAccepting));
            var order = await host.Context.ToModelAsync(await host.Context.ShopOrderAsync(await OrderId(), default), default);
            Assert.Equal([ShopOrderStatuses.Completed], order.MoveTo);
            await Assert.ThrowsAsync<ConflictException>(() => Move(ShopOrderStatuses.Preparing));

            sent.Clear();
            var done = await Move(ShopOrderStatuses.Completed);

            Assert.Equal(ShopOrderStatuses.Completed, done.Summary.Status);
            Assert.Equal("Done.", done.Events[^1].Detail);
            // Nothing is "ready": the customer was there
            Assert.Empty(sent);
            // What is done still holds its place in the day's record, and can be put back
            Assert.Equal([ShopOrderStatuses.New], done.MoveTo);
        }

        [Fact]
        public async Task The_calendar_lists_the_appointments_in_a_range_soonest_first_with_what_is_being_paid_for_marked()
        {
            await Serve(capacity: 2, deposit: 2000);
            await Booked(at: At(28, 11));
            await Booked(at: Two, requestId: "booking-request-0002", who: "ben");
            await Place(Booking(at: Two, requestId: "booking-request-0003", who: "cal"));
            // And an order of goods, which is no appointment
            await Place(Cart());

            var all = await new GetShopCalendarQueryHandler(host.OtherContext(), clock).Handle(new GetShopCalendarQuery(At(24, 0), At(31, 0)), default);

            Assert.Equal([(1002, false), (1003, true), (1001, false)], all.Appointments.Select(a => (a.Number, a.Held)));
            var first = all.Appointments[0];
            Assert.Equal((Two, At(24, 15), "Wedding consultation", "Ana Reyes", (long?)3000L, "Mill Street"),
                (first.Start, first.End, first.What, first.CustomerName, first.DueLaterCents, first.LocationName));
            Assert.Null(all.Appointments[1].DueLaterCents);
            Assert.Equal("Mill Street", Assert.Single(all.Locations).Name);
            Assert.False(all.FollowsCalendar);

            var today = await new GetShopCalendarQueryHandler(host.OtherContext(), clock).Handle(new GetShopCalendarQuery(At(24, 0), At(25, 0)), default);
            Assert.Equal(2, today.Appointments.Count);
            Assert.Empty((await new GetShopCalendarQueryHandler(host.OtherContext(), clock).Handle(new GetShopCalendarQuery(At(24, 0), At(25, 0), Guid.NewGuid()), default)).Appointments);

            var validator = new GetShopCalendarQueryValidator();
            Assert.False(validator.Validate(new GetShopCalendarQuery(At(24, 0), At(24, 0))).IsValid);
            Assert.False(validator.Validate(new GetShopCalendarQuery(At(1, 0), At(1, 0).AddDays(63))).IsValid);
            Assert.True(validator.Validate(new GetShopCalendarQuery(At(1, 0), At(1, 0).AddDays(62))).IsValid);
        }

        [Fact]
        public async Task Removing_test_bookings_frees_their_times()
        {
            await Serve();
            InSandbox();
            var key = BookingLinkTokens.New();
            bookingSettings.PaymentsPreviewKeyHash = BookingLinkTokens.Hash(key);
            var placed = await Place(Booking() with { TestKey = key });
            Assert.Equal(ShopOrderOutcomes.Pay, placed.Outcome);
            Assert.Equal(4, await Marks());

            var removed = await new TestCleanup(host.Context, Connections(host.Context), NullLogger<TestCleanup>.Instance).RemoveOrdersAsync(default);

            Assert.Equal((1, 0), (removed, await Marks()));
        }
    }
}
