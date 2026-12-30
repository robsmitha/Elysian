using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Business;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Shop;
using Elysian.Application.Features.Studio;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Shop
{
    /// <summary>
    /// A customer ordering from a shop and paying for it, end to end against a fake Stripe. It is 10 in the
    /// morning on Thursday 24 December 2026 in New York. The shop is a florist with one location, Mill Street,
    /// open 9 to 5 Monday to Saturday, charging 7% sales tax. A bouquet is $40 and there are three; a card
    /// is $5, isn't taxed and isn't counted.
    /// </summary>
    public partial class ShopOrderTests : IDisposable
    {
        private const string Site = "https://petal.example.com";

        /// <summary>Two bouquets for pickup: $80 and $5.60 of tax</summary>
        private const long Total = 8560;

        private readonly TestHost host = new();
        private readonly FakePaymentGateway gateway = new() { Status = new PaymentAccountStatus(true, false) };
        private readonly FakePaymentGateway sandbox = FakePaymentGateway.Sandbox();
        private readonly List<OutgoingEmail> sent = [];
        private readonly Mock<IEmailService> email = new();
        private readonly Mock<IHumanVerificationService> human = new();
        private readonly MutableClock clock = new(new DateTimeOffset(2026, 12, 24, 15, 0, 0, TimeSpan.Zero));
        private readonly StripeSettings stripe = new() { SecretKey = "sk_test_placeholder", AdminAppUrl = "https://manage.example.com", Tenants = "test", SandboxAccountId = FakePaymentGateway.PracticeAccount };
        private readonly BookingSettings bookingSettings = new();
        private readonly ShopPlatformSettings platformShare = new();
        private bool isHuman = true;

        private Finbuckle.MultiTenant.Abstractions.IMultiTenantContextAccessor<ElysianTenantInfo>? asSite;
        private Finbuckle.MultiTenant.Abstractions.IMultiTenantContextAccessor<ElysianTenantInfo> SiteNow => asSite ?? host.TenantAccessor;

        /// <summary>Puts the site's payments in sandbox, as a new site's are</summary>
        private void InSandbox() => asSite = TestHost.InSandbox(Elysian.Domain.Platforms.PlatformNames.Shop);

        private readonly Guid mill = Guid.NewGuid();
        private readonly Guid bouquet = Guid.NewGuid();
        private readonly Guid bouquetVariant = Guid.NewGuid();
        private readonly Guid card = Guid.NewGuid();
        private readonly Guid cardVariant = Guid.NewGuid();
        private readonly Guid stockRow = Guid.NewGuid();

        public ShopOrderTests()
        {
            email.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Callback<OutgoingEmail, CancellationToken>((message, _) => sent.Add(message))
                .ReturnsAsync((string?)null);
            human.Setup(h => h.VerifyAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => isHuman);

            var context = host.Context;
            context.BusinessLocations.Add(new BusinessLocation
            {
                BusinessLocationId = mill, Slug = "mill-street", Name = "Mill Street", AddressLine1 = "12 Mill Street", City = "Hudson", Region = "NY", PostalCode = "12534",
                Country = "US", Phone = "518 555 0199", TimeZone = "America/New_York",
                HoursJson = BusinessHours.WeekJson([.. Enumerable.Range(1, 6).Select(day => new HoursWindow(day, "09:00", "17:00"))]),
            });
            context.ShopLocations.Add(new ShopLocation
            {
                ShopLocationId = Guid.NewGuid(), BusinessLocationId = mill, PickupEnabled = true, PickupPrepMinutes = 30, PickupSlotMinutes = 30, PickupPerSlot = 2,
                PickupDaysAhead = 1, DeliveryEnabled = true, DeliveryPrepMinutes = 60, DeliverySlotMinutes = 120, DeliveryPerSlot = 5, DeliveryDaysAhead = 1,
                DeliveryFreeOverCents = 10000, TaxRate = 7m,
            });
            context.ShopDeliveryZones.AddRange(
                new ShopDeliveryZone { ShopDeliveryZoneId = Guid.NewGuid(), BusinessLocationId = mill, Zip = "12534", FeeCents = 500, MinimumCents = 3000 },
                new ShopDeliveryZone { ShopDeliveryZoneId = Guid.NewGuid(), BusinessLocationId = mill, Zip = "12075", FeeCents = 800, TaxRate = 8m });
            context.ShopItems.AddRange(
                new ShopItem
                {
                    ShopItemId = bouquet, Slug = "garden-bouquet", Name = "Garden bouquet", Status = ShopItemStatuses.Active, PriceCents = 4000, TracksStock = true,
                    Shipping = true, Variants = [new ShopVariant { ShopVariantId = bouquetVariant, ShopItemId = bouquet }],
                },
                new ShopItem
                {
                    ShopItemId = card, Slug = "card", Name = "Greeting card", Status = ShopItemStatuses.Active, PriceCents = 500, Taxable = false, Shipping = true,
                    NoteLabel = "What should it say?", Variants = [new ShopVariant { ShopVariantId = cardVariant, ShopItemId = card }],
                });
            context.ShopStock.Add(new ShopStock { ShopStockId = stockRow, ShopVariantId = bouquetVariant, BusinessLocationId = mill, Available = 3 });
            context.PaymentAccounts.Add(new PaymentAccount { StripeAccountId = "acct_1", CanTakePayments = true, ReadyAt = clock.Now });
            context.TenantDomains.Add(new TenantDomain { Host = "petal.example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
            context.SaveChanges();
        }

        public void Dispose() => host.Dispose();

        /// <summary>A moment on Mill Street's clock that December (five hours behind UTC)</summary>
        private static DateTimeOffset At(int day, int hour, int minute = 0) => new DateTimeOffset(2026, 12, day, hour, minute, 0, TimeSpan.FromHours(-5)).ToUniversalTime();

        /// <summary>The first time on offer for pickup: half past ten, half an hour from now</summary>
        private static readonly DateTimeOffset First = At(24, 10, 30);

        // ---- What a cart comes to

        [Fact]
        public async Task A_cart_for_pickup_is_priced_from_the_catalogue_with_the_locations_tax_and_its_times()
        {
            var quote = await Quote(Cart());

            Assert.True(quote.Ok);
            Assert.Equal((ShopMethods.Pickup, mill, "Mill Street", "America/New_York"), (quote.Method, quote.LocationId, quote.LocationName, quote.TimeZone));
            Assert.Equal([ShopMethods.Pickup, ShopMethods.Delivery], quote.Methods);
            Assert.Equal((8000L, 0L, 0L, 560L, 0L, Total), (quote.SubtotalCents, quote.DiscountCents, quote.FeeCents, quote.TaxCents, quote.TipCents, quote.TotalCents));
            var line = Assert.Single(quote.Lines);
            Assert.Equal(("Garden bouquet", 4000L, 2, 8000L, (string?)null), (line.Name, line.UnitCents, line.Quantity, line.TotalCents, line.Problem));

            // Ready at half past ten at the soonest, every half hour to half past four, today and tomorrow
            Assert.Equal((First, At(24, 11)), (quote.Windows[0].Start, quote.Windows[0].End));
            Assert.Equal(At(25, 16, 30), quote.Windows[^1].Start);
            Assert.Equal(13 + 16, quote.Windows.Count);
            Assert.DoesNotContain(quote.Windows, w => w.Full);
            Assert.Null(quote.WindowStart);
            Assert.False(quote.Test);
        }

        [Fact]
        public async Task Nothing_a_browser_says_about_a_price_is_used()
        {
            // The command has no price in it at all: only what, which and how many
            var quote = await Quote(Cart(lines: [new ShopCartLineInput(card, cardVariant, null, 3, "Happy birthday, Mum")]));

            var line = Assert.Single(quote.Lines);
            Assert.Equal((500L, 1500L, "Happy birthday, Mum"), (line.UnitCents, line.TotalCents, line.Note));
            // A card isn't taxed
            Assert.Equal((0L, 1500L), (quote.TaxCents, quote.TotalCents));
        }

        [Fact]
        public async Task Delivery_goes_by_the_ZIP_code_with_its_fee_its_minimum_and_its_own_tax()
        {
            var near = await Quote(Cart(ShopMethods.Delivery, zip: "12534"));
            Assert.True(near.Ok);
            Assert.Equal((8000L, 500L, 560L, 9060L, (long?)3000L, (long?)10000L),
                (near.SubtotalCents, near.FeeCents, near.TaxCents, near.TotalCents, near.MinimumCents, near.FreeOverCents));
            // An hour to get it ready, in two-hour times: eleven is the first
            Assert.Equal((At(24, 11), At(24, 13)), (near.Windows[0].Start, near.Windows[0].End));

            // The next town charges 8%, and more to get there
            var far = await Quote(Cart(ShopMethods.Delivery, zip: "12075-1234"));
            Assert.Equal((800L, 640L, 9440L), (far.FeeCents, far.TaxCents, far.TotalCents));

            // Three bouquets come to more than $100: delivery is free
            Assert.Equal(0, (await Quote(Cart(ShopMethods.Delivery, zip: "12534", quantity: 3))).FeeCents);

            var small = await Quote(Cart(ShopMethods.Delivery, zip: "12534", lines: [new ShopCartLineInput(card, cardVariant, null, 1, "Hi")]));
            Assert.Equal((false, ShopQuoteProblems.Minimum, "Delivery to 12534 needs an order of $30 or more."), (small.Ok, small.ProblemCode, small.Problem));

            var nowhere = await Quote(Cart(ShopMethods.Delivery, zip: "90210"));
            Assert.Equal((false, ShopQuoteProblems.Zip, "Sorry, we don't deliver to 90210."), (nowhere.Ok, nowhere.ProblemCode, nowhere.Problem));
            Assert.Equal(ShopQuoteProblems.Zip, (await Quote(Cart(ShopMethods.Delivery))).ProblemCode);
        }

        [Fact]
        public async Task A_discount_code_comes_off_the_goods_and_one_that_cant_be_used_says_why_and_costs_nothing()
        {
            host.Context.ShopDiscounts.AddRange(
                new ShopDiscount { ShopDiscountId = Guid.NewGuid(), Code = "SPRING10", Kind = ShopDiscountKinds.Percent, Value = 10 },
                new ShopDiscount { ShopDiscountId = Guid.NewGuid(), Code = "BIG", Kind = ShopDiscountKinds.Amount, Value = 500, MinimumCents = 20000 },
                new ShopDiscount { ShopDiscountId = Guid.NewGuid(), Code = "OVER", Kind = ShopDiscountKinds.Percent, Value = 50, EndsOn = new DateOnly(2026, 12, 23) });
            await host.Context.SaveChangesAsync();

            var quote = await Quote(Cart(code: " spring10 "));
            Assert.Equal((800L, "SPRING10", (string?)null, 504L, 7704L), (quote.DiscountCents, quote.DiscountCode, quote.DiscountProblem, quote.TaxCents, quote.TotalCents));

            var small = await Quote(Cart(code: "BIG"));
            Assert.Equal((true, 0L, (string?)null, "That code is for orders of $200 or more.", Total), (small.Ok, small.DiscountCents, small.DiscountCode, small.DiscountProblem, small.TotalCents));
            Assert.Equal("That code has ended.", (await Quote(Cart(code: "OVER"))).DiscountProblem);
            Assert.Equal("That code isn't one we know.", (await Quote(Cart(code: "NOPE"))).DiscountProblem);
        }

        [Fact]
        public async Task A_tip_is_asked_for_only_where_the_shop_asks_and_is_ignored_where_it_doesnt()
        {
            Assert.False((await Quote(Cart(tip: 20))).AsksTip);
            Assert.Equal(Total, (await Quote(Cart(tip: 20))).TotalCents);

            host.Context.ShopSettings.Add(new ShopSetting { ShopSettingId = Guid.NewGuid(), TipsOnPickup = true });
            await host.Context.SaveChangesAsync();

            var quote = await Quote(Cart(tip: 20));
            Assert.Equal((true, 1600L, Total + 1600), (quote.AsksTip, quote.TipCents, quote.TotalCents));
            Assert.False((await Quote(Cart(ShopMethods.Delivery, zip: "12534", tip: 20))).AsksTip);
        }

        [Fact]
        public async Task A_cart_that_cant_be_ordered_says_which_thing_and_why()
        {
            var tooMany = await Quote(Cart(quantity: 4));
            Assert.Equal((false, ShopQuoteProblems.Lines, "Only 3 left."), (tooMany.Ok, tooMany.ProblemCode, tooMany.Lines[0].Problem));

            // The same thing on two lines is counted together
            var split = await Quote(Cart(lines: [new ShopCartLineInput(bouquet, bouquetVariant, null, 2, null), new ShopCartLineInput(bouquet, bouquetVariant, null, 2, null)]));
            Assert.All(split.Lines, l => Assert.Equal("Only 3 left.", l.Problem));

            var gone = await Quote(Cart(lines: [new ShopCartLineInput(Guid.NewGuid(), Guid.NewGuid(), null, 1, null)]));
            Assert.Equal((ShopQuoteProblems.Lines, ShopCarts.GoneLine), (gone.ProblemCode, gone.Lines[0].Problem));

            Assert.Equal((false, ShopQuoteProblems.Empty), ((await Quote(Cart(lines: []))).Ok, (await Quote(Cart(lines: []))).ProblemCode));

            (await host.Context.ShopStock.SingleAsync()).Available = 0;
            await host.Context.SaveChangesAsync();
            Assert.Equal("Sold out.", (await Quote(Cart())).Lines[0].Problem);
        }

        [Fact]
        public async Task A_paused_location_takes_no_orders_and_a_shop_with_no_Stripe_account_is_closed()
        {
            (await host.Context.ShopLocations.SingleAsync()).IsPaused = true;
            await host.Context.SaveChangesAsync();
            var paused = await Quote(Cart());
            Assert.Equal((false, ShopQuoteProblems.Paused, "Mill Street isn't taking orders right now. Please try again a little later."), (paused.Ok, paused.ProblemCode, paused.Problem));
            Assert.Equal((ShopOrderOutcomes.Problem, 0), ((await Place(Cart())).Outcome, await host.Context.ShopOrders.CountAsync()));

            (await host.Context.ShopLocations.SingleAsync()).IsPaused = false;
            (await host.Context.PaymentAccounts.SingleAsync()).CanTakePayments = false;
            await host.Context.SaveChangesAsync();
            var closed = await Quote(Cart());
            Assert.Equal((false, ShopQuoteProblems.Closed, ShopCarts.NotOpen), (closed.Ok, closed.ProblemCode, closed.Problem));
            Assert.Equal(ShopOrderOutcomes.Unavailable, (await Place(Cart())).Outcome);
        }

        // ---- Ordering: what it needs is held and the customer is sent to pay

        [Fact]
        public async Task An_order_holds_its_stock_and_its_time_and_sends_the_customer_to_Stripe_and_nobody_is_emailed_yet()
        {
            var result = await Place(Cart());

            Assert.Equal((ShopOrderOutcomes.Pay, FakePaymentGateway.Url("cs_test_1")), (result.Outcome, result.PayUrl));
            Assert.True(BookingLinkTokens.IsWellFormed(result.Token));
            Assert.Empty(sent);

            var order = await host.OtherContext().ShopOrders.Include(o => o.Lines).SingleAsync();
            Assert.Equal((ShopSequence.FirstOrderNumber, ShopOrderStatuses.Pending, ShopMethods.Pickup, mill, "Mill Street", "America/New_York"),
                (order.Number, order.Status, order.Method, order.BusinessLocationId, order.LocationName, order.TimeZone));
            Assert.Equal(("Ana Reyes", "ana@example.com", "518 555 0100"), (order.CustomerName, order.CustomerEmail, order.CustomerPhone));
            Assert.Equal((First, At(24, 11)), (order.WindowStart, order.WindowEnd));
            Assert.Equal((8000L, 560L, 7m, Total, 0L, 0L, "usd"), (order.SubtotalCents, order.TaxCents, order.TaxRate, order.TotalCents, order.PaidCents, order.PlatformFeeCents, order.Currency));
            Assert.Equal(clock.Now.AddMinutes(ShopPayments.HoldMinutes), order.HoldEndsAt);
            // No address is kept for an order that is collected
            Assert.Equal(((string?)null, (string?)null, (string?)null), (order.AddressLine1, order.City, order.PostalCode));
            var line = Assert.Single(order.Lines);
            Assert.Equal((bouquet, bouquetVariant, "Garden bouquet", 4000L, 2, 8000L, true, true),
                (line.ShopItemId, line.ShopVariantId, line.Name, line.UnitCents, line.Quantity, line.TotalCents, line.Taxable, line.StockHeld));

            // Two of the three are held, and so is a place at half past ten
            Assert.Equal(1, (await host.OtherContext().ShopStock.SingleAsync()).Available);
            var move = await host.OtherContext().ShopStockMoves.SingleAsync();
            Assert.Equal((bouquetVariant, mill, -2, ShopStockReasons.Held, (Guid?)order.ShopOrderId), (move.ShopVariantId, move.BusinessLocationId, move.Quantity, move.Reason, move.ShopOrderId));
            var slot = await host.OtherContext().ShopSlots.SingleAsync();
            Assert.Equal((mill, ShopMethods.Pickup, First, 1, (Guid?)slot.ShopSlotId), (slot.BusinessLocationId, slot.Method, slot.Start, slot.Taken, order.ShopSlotId));

            var checkout = Assert.Single(gateway.Checkouts);
            Assert.Equal(("acct_1", order.ShopOrderId, "test", (int)Total, "ana@example.com", NewCheckout.OrderPurpose, 0, false, 0L),
                (checkout.AccountId, checkout.BookingId, checkout.TenantIdentifier, checkout.AmountCents, checkout.CustomerEmail, checkout.Purpose, checkout.Attempt, checkout.Test,
                    checkout.ApplicationFeeCents));
            Assert.Equal("Order 1001 from Test App", checkout.Title);
            Assert.StartsWith("2 items for pickup at Mill Street, ", checkout.Description);
            // Stripe stops taking payment at the very moment what is held would be let go
            Assert.Equal(order.HoldEndsAt, checkout.ExpiresAt);
            // The customer's key is in neither address Stripe is given
            Assert.Equal(($"{Site}/order?paid=1", $"{Site}/order?cancelled=1"), (checkout.SuccessUrl, checkout.CancelUrl));

            var payment = await host.OtherContext().ShopPayments.SingleAsync();
            Assert.Equal((order.ShopOrderId, Total, 0L, false, "acct_1", "cs_test_1", ShopPaymentStatuses.Open, 0),
                (payment.ShopOrderId, payment.AmountCents, payment.ApplicationFeeCents, payment.IsTest, payment.StripeAccountId, payment.CheckoutSessionId, payment.Status, payment.Attempt));
            // Only the key's hash is kept
            var key = await host.OtherContext().ShopOrderLinks.SingleAsync();
            Assert.Equal((order.ShopOrderId, BookingLinkTokens.Hash(result.Token!)), (key.ShopOrderId, key.TokenHash));

            // The customer's page shows it waiting, with where to pay; the shop's desk doesn't show it at all
            var mine = await Mine(result.Token);
            Assert.Equal((1001, ShopOrderStatuses.Pending, FakePaymentGateway.Url("cs_test_1"), order.HoldEndsAt, true), (mine.Number, mine.Status, mine.PayUrl, mine.HoldEndsAt, mine.CanCancel));
            Assert.Empty((await Desk()).Orders);
        }

        [Fact]
        public async Task Paying_makes_the_order_real_and_tells_the_customer_and_the_shop_once_however_often_it_is_asked_about()
        {
            var placed = await Place(Cart());
            Pay();

            var mine = await Mine(placed.Token);

            Assert.Equal((ShopOrderStatuses.New, (string?)null, (DateTimeOffset?)null, false, true), (mine.Status, mine.PayUrl, mine.HoldEndsAt, mine.Waits, mine.CanCancel));
            var order = await host.OtherContext().ShopOrders.SingleAsync();
            Assert.Equal((ShopOrderStatuses.New, Total, (DateTimeOffset?)clock.Now, (DateTimeOffset?)clock.Now, (DateTimeOffset?)null),
                (order.Status, order.PaidCents, order.PaidAt, order.AcceptedAt, order.HoldEndsAt));
            var payment = await host.OtherContext().ShopPayments.SingleAsync();
            Assert.Equal((ShopPaymentStatuses.Paid, "pi_cs_test_1", (DateTimeOffset?)clock.Now), (payment.Status, payment.StripePaymentId, payment.PaidAt));
            // What it held is still held: it is the order's now
            Assert.Equal(1, (await host.OtherContext().ShopStock.SingleAsync()).Available);
            Assert.Equal(1, (await host.OtherContext().ShopSlots.SingleAsync()).Taken);

            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(m => m.To));
            Assert.Equal("Your order #1001 from Test App", sent[0].Subject);
            Assert.Contains("Garden bouquet", sent[0].TextBody);
            Assert.Contains("$85.60", sent[0].TextBody);
            Assert.StartsWith("New order #1001: ", sent[1].Subject);
            Assert.Equal("ana@example.com", sent[1].ReplyTo);

            // The link in the email has a key of its own, which works, and so does the one the browser holds
            var mailed = Regex.Match(sent[0].TextBody, @"https://petal\.example\.com/order#o=([A-Za-z0-9_-]{43})").Groups[1].Value;
            Assert.NotEqual(placed.Token, mailed);
            Assert.Equal(ShopOrderStatuses.New, (await Mine(mailed)).Status);

            // Asked again by the page, by Stripe's event and by the sweep: nothing more happens
            await Mine(placed.Token);
            await Sweep();
            await Mine(placed.Token);
            Assert.Equal(2, sent.Count);
            Assert.Equal(Total, (await host.OtherContext().ShopOrders.SingleAsync()).PaidCents);
            Assert.Equal(1, await host.OtherContext().ShopStockMoves.CountAsync());
            Assert.Empty(gateway.Expired);

            var onDesk = Assert.Single((await Desk()).Orders);
            Assert.Equal((1001, ShopOrderStatuses.New, "Ana Reyes", 2, Total, false, false), (onDesk.Number, onDesk.Status, onDesk.CustomerName, onDesk.Items, onDesk.TotalCents,
                onDesk.NeedsAccepting, onDesk.NeedsALook));
        }

        [Fact]
        public async Task Stripes_event_arriving_before_the_customers_page_makes_the_order_real_and_the_page_finds_it_done()
        {
            var placed = await Place(Cart());
            Pay();

            Assert.Equal("1 settled, 0 to ask about again, 0 reminders", await Sweep());
            Assert.Equal(2, sent.Count);

            Assert.Equal(ShopOrderStatuses.New, (await Mine(placed.Token)).Status);
            Assert.Equal(2, sent.Count);
        }

        [Fact]
        public async Task Two_things_settling_a_payment_in_the_same_moment_make_the_order_real_once()
        {
            var placed = await Place(Cart());
            Pay();
            var other = host.OtherContext();
            var theirs = await other.ShopOrders.Include(o => o.Lines).SingleAsync();
            // While this request is asking Stripe, Stripe's own event settles the same order
            var first = true;
            gateway.BeforeAnswer = async () =>
            {
                if (first)
                {
                    first = false;
                    await Payments(other).SettleAsync(theirs, default);
                }
            };

            var mine = await Mine(placed.Token);

            Assert.Equal(ShopOrderStatuses.New, mine.Status);
            Assert.Equal(Total, (await host.OtherContext().ShopOrders.SingleAsync()).PaidCents);
            // One receipt and one "new order", not two of each
            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(m => m.To));
            // (That its history says "paid" once is proved on a real database, where a save that loses writes nothing at all)
        }

        [Fact]
        public async Task A_total_that_isnt_what_the_customer_was_shown_is_shown_again_and_never_charged()
        {
            // They were looking at a price from before the shop changed it
            var result = await Place(Cart(expected: 8000));

            Assert.Equal((ShopOrderOutcomes.Changed, ShopOrders.TotalChanged, (long?)Total), (result.Outcome, result.Message, result.Quote?.TotalCents));
            Assert.Null(result.PayUrl);
            Assert.Equal(0, await host.OtherContext().ShopOrders.CountAsync());
            Assert.Equal(3, (await host.OtherContext().ShopStock.SingleAsync()).Available);
            Assert.Empty(gateway.Checkouts);
        }

        [Fact]
        public async Task The_same_press_of_the_button_arriving_twice_is_one_order_and_one_page_to_pay_on()
        {
            var first = await Place(Cart());
            // The second arrival's human check was spent by the first, and isn't asked for again
            isHuman = false;
            var second = await Place(Cart());

            Assert.Equal((ShopOrderOutcomes.Pay, first.PayUrl), (second.Outcome, second.PayUrl));
            Assert.Equal(1, await host.OtherContext().ShopOrders.CountAsync());
            Assert.Equal(1, (await host.OtherContext().ShopStock.SingleAsync()).Available);
            Assert.Single(gateway.Checkouts);
            // Each answer carries a key that works
            Assert.Equal(1001, (await Mine(second.Token)).Number);

            Pay();
            Assert.Equal(ShopOrderOutcomes.Paid, (await Place(Cart())).Outcome);
        }

        [Fact]
        public async Task A_time_must_be_chosen_and_must_be_one_on_offer()
        {
            var none = await Place(Cart(window: DateTimeOffset.MinValue));
            Assert.Equal((ShopOrderOutcomes.Problem, ShopCarts.ChooseTime), (none.Outcome, none.Message));

            // Ten o'clock has gone; and nobody collects at ten past
            Assert.Equal(ShopCarts.TimeGone, (await Place(Cart(window: At(24, 10), requestId: "second-request-0001"))).Message);
            Assert.Equal(ShopCarts.TimeGone, (await Place(Cart(window: At(24, 11, 10), requestId: "third-request-00001"))).Message);
            Assert.Equal(0, await host.OtherContext().ShopOrders.CountAsync());
        }

        [Fact]
        public async Task A_time_takes_only_as_many_orders_as_the_shop_set_and_then_shows_as_full()
        {
            var one = new[] { new ShopCartLineInput(card, cardVariant, null, 1, "A") };
            Assert.Equal(ShopOrderOutcomes.Pay, (await Place(Cart(lines: one, expected: 500, requestId: "request-number-00001"))).Outcome);
            Assert.Equal(ShopOrderOutcomes.Pay, (await Place(Cart(lines: one, expected: 500, requestId: "request-number-00002"))).Outcome);

            var third = await Place(Cart(lines: one, expected: 500, requestId: "request-number-00003"));

            Assert.Equal((ShopOrderOutcomes.Problem, ShopCarts.TimeGone), (third.Outcome, third.Message));
            Assert.True(third.Quote!.Windows.Single(w => w.Start == First).Full);
            Assert.False(third.Quote.Windows.Single(w => w.Start == At(24, 11)).Full);
            Assert.Equal(2, (await host.OtherContext().ShopSlots.SingleAsync()).Taken);
            Assert.Equal(2, await host.OtherContext().ShopOrders.CountAsync());
        }

        [Fact]
        public async Task A_bot_is_told_all_is_well_and_nothing_is_made_and_someone_who_fails_the_check_is_asked_again()
        {
            var bot = await Place(Cart(website: "https://spam.example"));
            Assert.Equal(ShopOrderOutcomes.Received, bot.Outcome);
            Assert.True(new CreateShopOrderCommandValidator().Validate(Cart(website: "x") with { Name = null, Email = null }).IsValid);

            isHuman = false;
            var failure = await Assert.ThrowsAsync<CustomValidationException>(() => Place(Cart()));
            Assert.Equal(ShopOrders.NotHuman, Assert.Single(failure.Errors).Value.Single());

            Assert.Equal(0, await host.OtherContext().ShopOrders.CountAsync());
            Assert.Empty(gateway.Checkouts);
            human.Verify(h => h.VerifyAsync("turnstile-token", "203.0.113.7", It.IsAny<CancellationToken>()), Times.Once);
        }

        [Fact]
        public void An_order_needs_a_name_an_email_address_and_for_delivery_somewhere_to_go()
        {
            var validator = new CreateShopOrderCommandValidator();

            Assert.True(validator.Validate(Cart()).IsValid);
            Assert.Contains("Please tell us your name.", validator.Validate(Cart() with { Name = "  " }).Errors.Select(e => e.ErrorMessage));
            Assert.Contains("That email address doesn't look right.", validator.Validate(Cart() with { Email = "ana" }).Errors.Select(e => e.ErrorMessage));
            Assert.Contains("Please complete the verification.", validator.Validate(Cart() with { TurnstileToken = "" }).Errors.Select(e => e.ErrorMessage));
            Assert.False(validator.Validate(Cart() with { ClientRequestId = "short" }).IsValid);

            Assert.True(validator.Validate(Cart(ShopMethods.Delivery, zip: "12534")).IsValid);
            var bare = validator.Validate(Cart(ShopMethods.Delivery, zip: "1253") with { AddressLine1 = null, City = null, Phone = null }).Errors.Select(e => e.ErrorMessage).ToList();
            Assert.Contains("Please give the street address.", bare);
            Assert.Contains("Please give the town or city.", bare);
            Assert.Contains("Please give a five-digit ZIP code.", bare);
            Assert.Contains("Please give a phone number, in case there's a question at the door.", bare);
        }

        [Fact]
        public async Task A_delivery_keeps_where_it_is_going_who_it_is_for_and_what_the_card_says()
        {
            var result = await Place(Cart(ShopMethods.Delivery, zip: "12534", expected: 9060, window: At(24, 11)) with
            {
                RecipientName = "Mum", RecipientPhone = "518 555 0111", CardMessage = "Happy birthday!\nLove, Ana", HidePrices = true, Instructions = "Side door, please.",
            });

            Assert.Equal(ShopOrderOutcomes.Pay, result.Outcome);
            var order = await host.OtherContext().ShopOrders.SingleAsync();
            Assert.Equal((ShopMethods.Delivery, "4 Warren Street", "Hudson", "NY", "12534", "US", "Mum", "518 555 0111", "Happy birthday!\nLove, Ana", true, "Side door, please.", 500L, 9060L),
                (order.Method, order.AddressLine1, order.City, order.Region, order.PostalCode, order.Country, order.RecipientName, order.RecipientPhone, order.CardMessage,
                    order.HidePrices, order.Instructions, order.FeeCents, order.TotalCents));
            Assert.Equal((At(24, 11), At(24, 13)), (order.WindowStart, order.WindowEnd));
            Assert.StartsWith("2 items for delivery, ", gateway.Checkouts[0].Description);

            Pay();
            await Sweep();
            // The shop is told everything it needs at the door; the card's words are the customer's, and are never markup
            Assert.Contains("4 Warren Street", sent[1].TextBody);
            Assert.Contains("Side door, please.", sent[1].TextBody);
            Assert.Contains("Happy birthday!", sent[1].TextBody);
        }

        [Fact]
        public async Task What_a_customer_types_is_never_markup_in_an_email()
        {
            var placed = await Place(Cart(lines: [new ShopCartLineInput(card, cardVariant, null, 1, "<script>alert(1)</script>")], expected: 500) with
            {
                Name = "<b>Ana</b>", Instructions = "<img src=x onerror=alert(1)>",
            });
            Pay();
            await Mine(placed.Token);

            Assert.Equal(2, sent.Count);
            Assert.All(sent, message =>
            {
                Assert.DoesNotContain("<script>", message.HtmlBody);
                Assert.DoesNotContain("<b>Ana</b>", message.HtmlBody);
                Assert.DoesNotContain("<img src=x", message.HtmlBody);
            });
            Assert.Contains("&lt;script&gt;", sent[1].HtmlBody);
        }

        // ---- An order nobody pays for

        [Fact]
        public async Task An_order_whose_time_to_pay_runs_out_has_its_page_closed_and_gives_back_everything_it_held()
        {
            host.Context.ShopDiscounts.Add(new ShopDiscount { ShopDiscountId = Guid.NewGuid(), Code = "ONCE", Kind = ShopDiscountKinds.Amount, Value = 1000, MaxUses = 1 });
            await host.Context.SaveChangesAsync();
            var placed = await Place(Cart(code: "ONCE", expected: 7490));
            Assert.Equal(ShopOrderOutcomes.Pay, placed.Outcome);
            Assert.Equal(1, (await host.OtherContext().ShopDiscounts.SingleAsync()).Uses);
            // The code is spoken for while they pay
            Assert.Equal("That code has been used as many times as it can be.", (await Quote(Cart(code: "ONCE", quantity: 1))).DiscountProblem);

            // Still inside the half hour: it is asked about and left alone
            clock.Now = clock.Now.AddMinutes(30);
            await Sweep();
            Assert.Equal(ShopOrderStatuses.Pending, (await host.OtherContext().ShopOrders.SingleAsync()).Status);
            Assert.Empty(gateway.Expired);

            clock.Now = clock.Now.AddMinutes(2);
            await Sweep();

            var order = await host.OtherContext().ShopOrders.Include(o => o.Lines).SingleAsync();
            Assert.Equal((ShopOrderStatuses.Expired, (DateTimeOffset?)null, (Guid?)null, (Guid?)null, 0L), (order.Status, order.HoldEndsAt, order.ShopSlotId, order.ShopDiscountId, order.PaidCents));
            Assert.False(order.Lines.Single().StockHeld);
            Assert.Equal(["cs_test_1"], gateway.Expired);
            Assert.Equal(ShopPaymentStatuses.Expired, (await host.OtherContext().ShopPayments.SingleAsync()).Status);
            Assert.Equal(3, (await host.OtherContext().ShopStock.SingleAsync()).Available);
            Assert.Equal([(-2, ShopStockReasons.Held), (2, ShopStockReasons.Released)],
                (await host.OtherContext().ShopStockMoves.OrderBy(m => m.Quantity).ToListAsync()).Select(m => (m.Quantity, m.Reason)));
            Assert.Equal(0, (await host.OtherContext().ShopSlots.SingleAsync()).Taken);
            Assert.Equal(0, (await host.OtherContext().ShopDiscounts.SingleAsync()).Uses);
            Assert.Empty(sent);

            // The customer's page says so, the desk never showed it, and running the sweep again does nothing
            Assert.Equal((ShopOrderStatuses.Expired, false), ((await Mine(placed.Token)).Status, (await Mine(placed.Token)).CanCancel));
            Assert.Empty((await Desk()).Orders);
            Assert.Empty((await Desk(ShopOrderViews.Done)).Orders);
            await Sweep();
            Assert.Equal(3, (await host.OtherContext().ShopStock.SingleAsync()).Available);
            Assert.Equal(ShopOrders.RanOut, (await Place(Cart(code: "ONCE", expected: 7490))).Message);
        }

        [Fact]
        public async Task An_order_paid_in_the_moment_its_time_runs_out_is_real_and_keeps_what_it_held()
        {
            var placed = await Place(Cart());
            clock.Now = clock.Now.AddMinutes(32);
            // Closing the page finds it was paid a moment before
            gateway.PayOnExpire = true;

            await Sweep();

            var order = await host.OtherContext().ShopOrders.SingleAsync();
            Assert.Equal((ShopOrderStatuses.New, Total), (order.Status, order.PaidCents));
            Assert.Equal(1, (await host.OtherContext().ShopStock.SingleAsync()).Available);
            Assert.Equal(1, (await host.OtherContext().ShopSlots.SingleAsync()).Taken);
            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(m => m.To));
            Assert.Equal(ShopOrderStatuses.New, (await Mine(placed.Token)).Status);
        }

        [Fact]
        public async Task When_Stripe_cant_be_asked_nothing_is_let_go()
        {
            await Place(Cart());
            clock.Now = clock.Now.AddMinutes(32);
            gateway.FailCheckoutReads = true;

            Assert.Equal("0 settled, 1 to ask about again, 0 reminders", await Sweep());

            // A page that may still be payable is never left behind stock that has gone back on sale
            Assert.Equal(ShopOrderStatuses.Pending, (await host.OtherContext().ShopOrders.SingleAsync()).Status);
            Assert.Equal(1, (await host.OtherContext().ShopStock.SingleAsync()).Available);

            gateway.FailCheckoutReads = false;
            await Sweep();
            Assert.Equal(3, (await host.OtherContext().ShopStock.SingleAsync()).Available);
        }

        [Fact]
        public async Task When_Stripe_wont_make_a_page_the_order_lets_go_at_once_and_the_customer_can_try_again()
        {
            gateway.FailCheckouts = true;

            var result = await Place(Cart());

            Assert.Equal((ShopOrderOutcomes.Problem, ShopOrders.PaymentNotStarted), (result.Outcome, result.Message));
            Assert.DoesNotContain("secret", result.Message);
            Assert.Equal(ShopOrderStatuses.Expired, (await host.OtherContext().ShopOrders.SingleAsync()).Status);
            Assert.Equal(3, (await host.OtherContext().ShopStock.SingleAsync()).Available);
            Assert.Equal(0, (await host.OtherContext().ShopSlots.SingleAsync()).Taken);

            gateway.FailCheckouts = false;
            Assert.Equal(ShopOrderOutcomes.Pay, (await Place(Cart(requestId: "second-request-0001"))).Outcome);
            Assert.Equal(1002, (await host.OtherContext().ShopOrders.OrderBy(o => o.Number).LastAsync()).Number);
        }

        // ---- The customer calls it off

        [Fact]
        public async Task A_customer_who_comes_back_without_paying_can_let_the_order_go_at_once()
        {
            var placed = await Place(Cart());

            var mine = await CancelMine(placed.Token);

            Assert.Equal((ShopOrderStatuses.Cancelled, false, (string?)null), (mine.Status, mine.CanCancel, mine.PayUrl));
            Assert.Equal(["cs_test_1"], gateway.Expired);
            Assert.Equal(3, (await host.OtherContext().ShopStock.SingleAsync()).Available);
            Assert.Equal(0, (await host.OtherContext().ShopSlots.SingleAsync()).Taken);
            Assert.Equal(ShopActors.Customer, (await host.OtherContext().ShopOrders.SingleAsync()).CancelledBy);
            // Nothing was paid and nothing happened: nobody needs an email
            Assert.Empty(sent);
        }

        [Fact]
        public async Task A_customer_can_cancel_a_paid_order_until_the_shop_starts_on_it_and_gets_all_their_money_back()
        {
            var placed = await Place(Cart());
            Pay();
            await Mine(placed.Token);
            sent.Clear();

            var mine = await CancelMine(placed.Token);

            Assert.Equal((ShopOrderStatuses.Cancelled, Total, false), (mine.Status, mine.RefundedCents, mine.CanCancel));
            var refund = Assert.Single(gateway.OrderRefunds);
            Assert.Equal(("pi_cs_test_1", Total, false), (refund.PaymentId, refund.Cents, refund.WithPlatformFee));
            var order = await host.OtherContext().ShopOrders.SingleAsync();
            Assert.Equal((ShopOrderStatuses.Cancelled, Total, Total, ShopActors.Customer), (order.Status, order.PaidCents, order.RefundedCents, order.CancelledBy));
            Assert.Equal(3, (await host.OtherContext().ShopStock.SingleAsync()).Available);
            Assert.Equal(0, (await host.OtherContext().ShopSlots.SingleAsync()).Taken);

            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(m => m.To));
            Assert.Equal("Your order #1001 is cancelled", sent[0].Subject);
            Assert.Contains("$85.60 is going back to the card you paid with", sent[0].TextBody);
            Assert.Equal("Order #1001 was cancelled by the customer", sent[1].Subject);

            // Cancelled and refunded in full: it is done, and needs nobody's attention
            Assert.Empty((await Desk()).Orders);
            Assert.Equal(ShopOrderStatuses.Cancelled, Assert.Single((await Desk(ShopOrderViews.Done)).Orders).Status);
        }

        [Fact]
        public async Task Once_the_shop_has_started_on_an_order_the_customer_is_asked_to_get_in_touch()
        {
            var placed = await Place(Cart());
            Pay();
            await Mine(placed.Token);
            await Move(ShopOrderStatuses.Preparing);

            Assert.False((await Mine(placed.Token)).CanCancel);
            var refused = await Assert.ThrowsAsync<ConflictException>(() => CancelMine(placed.Token));

            Assert.Equal(ShopOrders.Started, refused.Message);
            Assert.Empty(gateway.OrderRefunds);
            Assert.Equal(ShopOrderStatuses.Preparing, (await host.OtherContext().ShopOrders.SingleAsync()).Status);
        }

        [Fact]
        public async Task A_key_that_isnt_an_orders_finds_nothing()
        {
            await Place(Cart());

            await Assert.ThrowsAsync<NotFoundException>(() => Mine(BookingLinkTokens.New()));
            await Assert.ThrowsAsync<NotFoundException>(() => Mine("not-a-key"));
            await Assert.ThrowsAsync<NotFoundException>(() => Mine(null));
            await Assert.ThrowsAsync<NotFoundException>(() => CancelMine(BookingLinkTokens.New()));
        }

        // ---- In sandbox

        [Fact]
        public async Task In_sandbox_the_public_cant_order_and_the_test_key_orders_and_pays_in_the_sandbox_marked_as_a_test()
        {
            InSandbox();
            platformShare.OrderFeeBps = 250;
            var key = BookingLinkTokens.New();
            bookingSettings.PaymentsPreviewKeyHash = BookingLinkTokens.Hash(key);
            // The link the owner is given leads to the cart, the page that keeps its key
            Assert.Matches(@"^https://petal\.example\.com/cart\?paypreview=[A-Za-z0-9_-]{43}$", (await TestLink()).Url);

            Assert.Equal(ShopQuoteProblems.Closed, (await Quote(Cart())).ProblemCode);
            Assert.Equal(ShopOrderOutcomes.Unavailable, (await Place(Cart())).Outcome);

            var quote = await Quote(Cart(testKey: key));
            Assert.Equal((true, true, Total), (quote.Ok, quote.Test, quote.TotalCents));
            var placed = await Place(Cart(testKey: key, requestId: "second-request-0001"));

            Assert.Equal((ShopOrderOutcomes.Pay, FakePaymentGateway.Url("cs_sandbox_1")), (placed.Outcome, placed.PayUrl));
            Assert.Empty(gateway.Checkouts);
            var checkout = Assert.Single(sandbox.Checkouts);
            // A test order is the platform's own sandbox account's, and nothing is taken from it for the platform
            Assert.Equal((FakePaymentGateway.PracticeAccount, true, 0L), (checkout.AccountId, checkout.Test, checkout.ApplicationFeeCents));
            var order = await host.OtherContext().ShopOrders.SingleAsync();
            Assert.Equal((true, 0L), (order.IsTest, order.PlatformFeeCents));

            sandbox.CheckoutStates["cs_sandbox_1"] = CheckoutStatus.Paid;
            var mine = await Mine(placed.Token);
            Assert.Equal((ShopOrderStatuses.New, true), (mine.Status, mine.Test));
            Assert.Equal(2, sent.Count);
            Assert.All(sent, m => Assert.Contains(TestMarks.OrderLine, m.TextBody));
            Assert.True(Assert.Single((await Desk()).Orders).Test);

            // Going live removes it, and what it held is back on sale
            var removed = await new TestCleanup(host.Context, Connections(host.Context), NullLogger<TestCleanup>.Instance).RemoveOrdersAsync(default);
            Assert.Equal(1, removed);
            Assert.Equal((0, 0, 0, 0), (await host.OtherContext().ShopOrders.CountAsync(), await host.OtherContext().ShopOrderLines.CountAsync(),
                await host.OtherContext().ShopPayments.CountAsync(), await host.OtherContext().ShopOrderLinks.CountAsync()));
            Assert.Equal(3, (await host.OtherContext().ShopStock.SingleAsync()).Available);
            Assert.Equal(0, (await host.OtherContext().ShopSlots.SingleAsync()).Taken);
        }

        // ---- The platform's share

        [Fact]
        public async Task The_platforms_share_is_of_the_goods_and_goes_back_in_proportion_when_money_does()
        {
            platformShare.OrderFeeBps = 250;
            var placed = await Place(Cart());

            // 2.5% of the $80 of goods; nothing of the tax
            Assert.Equal(200, gateway.Checkouts[0].ApplicationFeeCents);
            Assert.Equal(200, (await host.OtherContext().ShopOrders.SingleAsync()).PlatformFeeCents);

            Pay();
            await Mine(placed.Token);
            var order = await Refund(amount: 4280);

            Assert.Equal(4280, order.Summary.RefundedCents);
            Assert.True(Assert.Single(gateway.OrderRefunds).WithPlatformFee);
            Assert.Equal(100, (await host.OtherContext().ShopRefunds.SingleAsync()).PlatformFeeCents);
        }

        [Fact]
        public async Task A_customer_joins_the_people_once_their_order_is_paid_for()
        {
            var placed = await Place(Cart());
            Assert.Empty(await host.OtherContext().StudioContacts.ToListAsync());
            Pay();
            await Mine(placed.Token);
            await Mine(placed.Token);

            var person = await host.OtherContext().StudioContacts.SingleAsync();
            Assert.Equal(("Ana Reyes", "ana@example.com", StudioContactSources.Order, StudioContactStatuses.Client), (person.Name, person.Email, person.Source, person.Status));
        }

        [Fact]
        public async Task A_test_order_is_nobody()
        {
            await host.Context.TrySeeCustomerAsync(new ShopOrder { IsTest = true, CustomerName = "T", CustomerEmail = "t@example.com", Status = ShopOrderStatuses.New, Method = ShopMethods.Pickup },
                clock.Now, NullLogger.Instance);
            await host.Context.TrySeeCustomerAsync(new ShopOrder { CustomerName = "T", CustomerEmail = "t@example.com", Status = ShopOrderStatuses.Pending, Method = ShopMethods.Pickup },
                clock.Now, NullLogger.Instance);
            Assert.Empty(await host.OtherContext().StudioContacts.ToListAsync());
        }

        // ---- Helpers

        private CreateShopOrderCommand Cart(string method = ShopMethods.Pickup, long expected = Total, int quantity = 2, string requestId = "first-request-00001",
            DateTimeOffset? window = null, string? zip = null, string? code = null, int? tip = null, string? website = null, string? testKey = null,
            IReadOnlyList<ShopCartLineInput>? lines = null)
        {
            var away = method != ShopMethods.Pickup;
            return new CreateShopOrderCommand(lines ?? [new ShopCartLineInput(bouquet, bouquetVariant, null, quantity, null)], method, null, zip, null, code, tip, null,
                window == DateTimeOffset.MinValue ? null : window ?? (method == ShopMethods.Pickup ? First : null), "Ana Reyes", " ANA@example.com ", "518  555 0100",
                away ? "4 Warren Street" : null, null, away ? "Hudson" : null, null, null, null, false, null, expected, requestId, "turnstile-token", website)
            {
                RemoteIp = "203.0.113.7", TestKey = testKey,
            };
        }

        private PaymentConnections Connections(ElysianContext context) =>
            new(context, gateway, Options.Create(stripe), SiteNow, clock, new FakePaymentGateways(gateway, sandbox));

        private ShopHolds Holds(ElysianContext context) => new(context, clock);

        private ShopPayments Payments(ElysianContext context)
        {
            var settings = new FixedTenantSettings<BookingSettings>(bookingSettings);
            var mailer = new BookingMailer(context, email.Object, settings,
                new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@example.com" }), NullLogger<BookingMailer>.Instance);
            return new ShopPayments(context, gateway, Connections(context), mailer, Holds(context), clock, NullLogger<ShopPayments>.Instance,
                calendar == null ? null : new ShopCalendarSync(context, clock, NullLogger<ShopCalendarSync>.Instance, calendar));
        }

        private ShopCarts Carts(ElysianContext context) => new(context, Payments(context), Options.Create(platformShare), clock, modules?.Object, calendar);

        private ShopOrderActions Actions(ElysianContext context) => new(context, Payments(context), Holds(context), clock);

        private Task<ShopQuoteModel> Quote(CreateShopOrderCommand cart) =>
            new GetShopQuoteQueryHandler(Carts(host.Context)).Handle(
                new GetShopQuoteQuery(cart.Lines, cart.Method, cart.LocationId, cart.PostalCode, cart.Region, cart.DiscountCode, cart.TipPercent, cart.TipCents, null)
                {
                    TestKey = cart.TestKey,
                }, default);

        private Task<ShopOrderStartModel> Place(CreateShopOrderCommand cart, ElysianContext? context = null) =>
            new CreateShopOrderCommandHandler(context ?? host.Context, Carts(context ?? host.Context), Payments(context ?? host.Context), Holds(context ?? host.Context),
                human.Object, clock, NullLogger<CreateShopOrderCommandHandler>.Instance).Handle(cart, default);

        private void Pay() => gateway.CheckoutStates[$"cs_test_{gateway.Checkouts.Count}"] = CheckoutStatus.Paid;

        private Task<ShopCustomerOrderModel> Mine(string? token) =>
            new GetShopOrderQueryHandler(host.Context, Payments(host.Context), NullLogger<GetShopOrderQueryHandler>.Instance, clock).Handle(new GetShopOrderQuery(token), default);

        private Task<ShopCustomerOrderModel> CancelMine(string? token) =>
            new CancelShopOrderCommandHandler(host.Context, Payments(host.Context), Actions(host.Context)).Handle(new CancelShopOrderCommand(token), default);

        private Task<string> Sweep() =>
            new SettleShopOrdersCommandHandler(host.Context, Payments(host.Context), clock, NullLogger<SettleShopOrdersCommandHandler>.Instance)
                .Handle(new SettleShopOrdersCommand(), default);

        private Task<ShopOrderListModel> Desk(string? view = null, string? search = null) =>
            new GetShopOrdersQueryHandler(host.OtherContext(), clock).Handle(new GetShopOrdersQuery(view, Search: search), default);

        private async Task<Guid> OrderId() => (await host.OtherContext().ShopOrders.OrderBy(o => o.Number).Select(o => o.ShopOrderId).ToListAsync())[^1];

        private async Task<ShopOrderModel> Move(string status) =>
            await new MoveShopOrderCommandHandler(host.Context, Actions(host.Context), host.ClaimsPrincipalAccessor).Handle(new MoveShopOrderCommand(await OrderId(), status), default);

        private async Task<ShopOrderModel> Refund(long? amount = null, IReadOnlyList<ShopRefundLine>? lines = null, bool restock = false, string? reason = null,
            string requestId = "refund-request-0001") =>
            await new RefundShopOrderCommandHandler(host.Context, Payments(host.Context), host.ClaimsPrincipalAccessor)
                .Handle(new RefundShopOrderCommand(await OrderId(), amount, lines, restock, reason, requestId), default);

        [Fact]
        public async Task A_shop_that_takes_no_orders_yet_has_no_cart_for_a_test_link_to_lead_to()
        {
            InSandbox();
            host.Context.ShopLocations.RemoveRange(await host.Context.ShopLocations.ToListAsync());
            await host.Context.SaveChangesAsync();

            var refused = await Assert.ThrowsAsync<CustomValidationException>(TestLink);

            Assert.Equal(ShopLinks.NoCart, Assert.Single(refused.Errors).Value.Single());
            Assert.Null(bookingSettings.PaymentsPreviewKeyHash);
        }

        private Task<PaymentsPreviewLinkModel> TestLink() =>
            new CreatePaymentsPreviewLinkCommandHandler(host.Context, new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
                Connections(host.Context), SiteNow).Handle(new CreatePaymentsPreviewLinkCommand(), default);

        private sealed class MutableClock(DateTimeOffset now) : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = now;

            public override DateTimeOffset GetUtcNow() => Now;
        }

        private sealed class RecordingQueue : ITenantJobQueue
        {
            public List<Elysian.Application.Features.Platform.TenantJobMessage> Messages { get; } = [];

            public Task EnqueueAsync(Elysian.Application.Features.Platform.TenantJobMessage message, CancellationToken cancellationToken = default)
            {
                Messages.Add(message);
                return Task.CompletedTask;
            }
        }
    }
}
