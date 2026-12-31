using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Business;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Shop;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Payments;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Shop
{
    /// <summary>
    /// A shop's orders against a real SQL Server, where two requests really are at the same moment: the last
    /// one of something is sold once, a time takes only as many orders as it was given, an order is made real
    /// once however many things settle it, and the database's own policy keeps one shop's customers, orders
    /// and payments from another. Without ELYSIAN_TEST_SQL these pass without doing anything.
    ///
    /// It is 10 in the morning on Thursday 24 December 2026 in New York, as in <see cref="ShopOrderTests"/>.
    /// </summary>
    public sealed partial class ShopOrderSqlTests : IDisposable
    {
        private static readonly ElysianTenantInfo TenantA = new()
        {
            Id = "tenant-a", Identifier = "a", Name = "Petal", Platform = PlatformNames.Shop, Runtime = RuntimeNames.Cloud, PaymentsMode = PaymentsModes.Live,
        };
        private static readonly ElysianTenantInfo TenantB = TenantA with { Id = "tenant-b", Identifier = "b", Name = "Crumb" };

        /// <summary>Every table an order writes to</summary>
        private static readonly string[] Tables =
        [
            "ShopSetting", "ShopLocation", "ShopDeliveryZone", "ShopStock", "ShopStockMove", "ShopSlot", "ShopDiscount", "ShopSequence", "ShopOrder", "ShopOrderLine",
            "ShopOrderEvent", "ShopOrderLink", "ShopPayment", "ShopRefund", "ShopDispute", "ShopAppointmentSlot",
        ];

        private static readonly DateTimeOffset Now = new(2026, 12, 24, 15, 0, 0, TimeSpan.Zero);
        private static readonly DateTimeOffset First = Now.AddMinutes(30);

        private readonly FixedClock clock = new(Now);
        private readonly SqlTestDatabase sql;
        private readonly FakePaymentGateway gateway = new() { Status = new PaymentAccountStatus(true, false) };
        private readonly System.Collections.Concurrent.ConcurrentBag<OutgoingEmail> sent = [];
        private readonly Mock<IEmailService> email = new();
        private readonly Mock<IHumanVerificationService> human = new();
        private readonly StripeSettings stripe = new() { SecretKey = "sk_test_placeholder", AdminAppUrl = "https://manage.example.com", Tenants = "a,b" };

        public ShopOrderSqlTests()
        {
            sql = new SqlTestDatabase("ShopOrderTest", clock);
            email.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Callback<OutgoingEmail, CancellationToken>((message, _) => sent.Add(message))
                .ReturnsAsync((string?)null);
            human.Setup(h => h.VerifyAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        }

        public void Dispose() => sql.Dispose();

        private sealed record Shop(ElysianTenantInfo Tenant, Guid Location, Guid Item, Guid Variant);

        /// <summary>A shop with one location open 9 to 5, selling one thing at $40 with 7% tax</summary>
        /// <param name="stock">How many there are; left out, they aren't counted</param>
        /// <param name="perSlot">How many orders each half hour takes</param>
        private async Task<Shop> Open(ElysianTenantInfo tenant, int? stock = 3, int perSlot = 0)
        {
            var context = sql.Context(tenant);
            var shop = new Shop(tenant, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            context.BusinessLocations.Add(Place(shop.Location, "mill-street", "Mill Street"));
            context.ShopLocations.Add(Ordering(shop.Location, perSlot));
            context.ShopItems.Add(new ShopItem
            {
                ShopItemId = shop.Item, Slug = "garden-bouquet", Name = "Garden bouquet", Status = ShopItemStatuses.Active, PriceCents = 4000, TracksStock = stock != null,
                Variants = [new ShopVariant { ShopVariantId = shop.Variant, ShopItemId = shop.Item }],
            });
            if (stock != null)
            {
                context.ShopStock.Add(new ShopStock { ShopStockId = Guid.NewGuid(), ShopVariantId = shop.Variant, BusinessLocationId = shop.Location, Available = stock });
            }
            context.PaymentAccounts.Add(new PaymentAccount { StripeAccountId = $"acct_{tenant.Identifier}", CanTakePayments = true, ReadyAt = Now });
            context.TenantDomains.Add(new TenantDomain
            {
                Host = $"{tenant.Identifier}.example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true,
            });
            await context.SaveChangesAsync();
            return shop;
        }

        private static BusinessLocation Place(Guid id, string slug, string name) => new()
        {
            BusinessLocationId = id, Slug = slug, Name = name, AddressLine1 = "12 Mill Street", City = "Hudson", Region = "NY", PostalCode = "12534", Country = "US",
            TimeZone = "America/New_York", HoursJson = BusinessHours.WeekJson([.. Enumerable.Range(1, 6).Select(day => new HoursWindow(day, "09:00", "17:00"))]),
        };

        private static ShopLocation Ordering(Guid location, int perSlot) => new()
        {
            ShopLocationId = Guid.NewGuid(), BusinessLocationId = location, PickupEnabled = true, PickupPrepMinutes = 30, PickupSlotMinutes = 30, PickupPerSlot = perSlot,
            PickupDaysAhead = 1, TaxRate = 7m,
        };

        private ShopPayments Payments(ElysianContext context, ElysianTenantInfo tenant)
        {
            var accessor = SqlTestDatabase.Accessor(tenant);
            var connections = new PaymentConnections(context, gateway, Options.Create(stripe), accessor, clock, new FakePaymentGateways(gateway, null));
            var mailer = new BookingMailer(context, email.Object, new FixedTenantSettings<BookingSettings>(new BookingSettings()),
                new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = $"owner@{tenant.Identifier}.example.com" }), NullLogger<BookingMailer>.Instance);
            return new ShopPayments(context, gateway, connections, mailer, new ShopHolds(context, clock), clock, NullLogger<ShopPayments>.Instance);
        }

        /// <summary>One customer's request, on a connection of its own</summary>
        private async Task<ShopOrderStartModel> Order(Shop shop, int buyer, int quantity = 1, DateTimeOffset? window = null, string? code = null, long? expected = null,
            Guid? location = null)
        {
            var context = sql.Context(shop.Tenant);
            var payments = Payments(context, shop.Tenant);
            var carts = new ShopCarts(context, payments, Options.Create(new ShopPlatformSettings()), clock);
            return await new CreateShopOrderCommandHandler(context, carts, payments, new ShopHolds(context, clock), human.Object, clock, NullLogger<CreateShopOrderCommandHandler>.Instance)
                .Handle(new CreateShopOrderCommand([new ShopCartLineInput(shop.Item, shop.Variant, null, quantity, null)], ShopMethods.Pickup, location ?? shop.Location, null, null, code,
                    null, null, window ?? First, $"Buyer {buyer}", $"buyer{buyer}@example.com", null, null, null, null, null, null, null, false, null,
                    expected ?? 4280L * quantity, $"buyer-{buyer:D4}-request-0001", "turnstile-token", null), default);
        }

        /// <summary>Runs them all at once, each on a thread of its own, released together</summary>
        private static async Task<T[]> AtOnce<T>(int count, Func<int, Task<T>> each)
        {
            using var gate = new ManualResetEventSlim(false);
            var tasks = Enumerable.Range(1, count).Select(i => Task.Run(async () =>
            {
                gate.Wait();
                return await each(i);
            })).ToArray();
            gate.Set();
            return await Task.WhenAll(tasks);
        }

        private async Task<ShopOrder> Paid(Shop shop, int buyer = 1, int quantity = 1)
        {
            var placed = await Order(shop, buyer, quantity);
            Assert.Equal(ShopOrderOutcomes.Pay, placed.Outcome);
            gateway.CheckoutStates[placed.PayUrl!.Split('/')[^1]] = CheckoutStatus.Paid;
            var context = sql.Context(shop.Tenant);
            var order = await context.ShopOrders.Include(o => o.Lines).SingleAsync(o => o.CustomerEmail == $"buyer{buyer}@example.com");
            await Payments(context, shop.Tenant).SettleAsync(order, default);
            Assert.Equal(ShopOrderStatuses.New, order.Status);
            return order;
        }

        // ---- Selling past nought

        private async Task<ElysianContext> Past(Shop shop, string whenOut, int? lead, int? most)
        {
            var context = sql.Context(shop.Tenant);
            var item = await context.ShopItems.SingleAsync();
            (item.WhenOut, item.LeadDays, item.MostPastZero) = (whenOut, lead, most);
            await context.SaveChangesAsync();
            return context;
        }

        [Fact]
        public async Task Of_many_buyers_at_once_only_the_most_to_take_get_one_past_nought()
        {
            if (!SqlTestDatabase.Available) return;

            var shop = await Open(TenantA, stock: 0);
            await Past(shop, ShopWhenOut.Continue, null, 3);
            var placed = await AtOnce(8, n => Order(shop, n));

            Assert.Equal(3, placed.Count(p => p.Outcome == ShopOrderOutcomes.Pay));
            Assert.Equal(-3, (await sql.Context(TenantA).ShopStock.AsNoTracking().SingleAsync()).Available);
        }

        [Fact]
        public async Task Two_after_the_last_one_on_the_shelf_the_second_is_shown_the_day_and_never_moved_to_it_unasked()
        {
            if (!SqlTestDatabase.Available) return;

            var shop = await Open(TenantA, stock: 1);
            await Past(shop, ShopWhenOut.Continue, 5, null);
            var placed = await AtOnce(2, n => Order(shop, n));

            Assert.Single(placed, p => p.Outcome == ShopOrderOutcomes.Pay);
            var other = Assert.Single(placed, p => p.Outcome != ShopOrderOutcomes.Pay);
            Assert.Equal(new DateOnly(2026, 12, 29), other.Quote!.ReadyFrom);
            Assert.Equal(0, (await sql.Context(TenantA).ShopStock.AsNoTracking().SingleAsync()).Available);
        }

        [Fact]
        public async Task What_is_running_low_and_who_is_waiting_can_be_asked_of_the_database()
        {
            if (!SqlTestDatabase.Available) return;

            var shop = await Open(TenantA, stock: 2);
            await Open(TenantB, stock: 1);
            var context = sql.Context(TenantA);
            Assert.Equal(0, await context.LowCountAsync(default));
            context.ShopSettings.Add(new ShopSetting { ShopSettingId = Guid.NewGuid(), LowStockAt = 2, ShowFewLeft = true });
            await context.SaveChangesAsync();
            Assert.Equal(1, await context.LowCountAsync(default));
            Assert.Equal([shop.Item], await context.LowItemsAsync(default));
            Assert.Equal(2, Assert.Single((await new GetShopItemNowQueryHandler(sql.Context(TenantA), clock).Handle(new GetShopItemNowQuery(shop.Item), default)).Variants).Left);
            Assert.Equal(0, await context.WaitingFor(shop.Item).CountAsync());
            Assert.Equal(0, await context.PromisedAnotherDay(shop.Item, new DateOnly(2027, 1, 5)).CountAsync());

            var payments = Payments(context, TenantA);
            var mailer = new BookingMailer(context, email.Object, new FixedTenantSettings<BookingSettings>(new BookingSettings()),
                new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@a.example.com" }), NullLogger<BookingMailer>.Instance);
            var handler = new TellShopLowStockCommandHandler(context, mailer, payments, clock, NullLogger<TellShopLowStockCommandHandler>.Instance);
            await handler.Handle(new TellShopLowStockCommand(), default);
            await handler.Handle(new TellShopLowStockCommand(), default);
            Assert.Single(sent);
            Assert.Equal("nothing to change", await new RunShopDatesCommandHandler(context, null!, clock).Handle(new RunShopDatesCommand(), default));
        }

        // ---- Counting while the shop is selling

        private Task<ShopStockModel> Change(Shop shop, string key, params ShopStockChange[] changes) =>
            new ChangeShopStockCommandHandler(sql.Context(shop.Tenant), new ClaimsPrincipalAccessor(), clock).Handle(new ChangeShopStockCommand(shop.Location, key, changes), default);

        [Fact]
        public async Task A_sale_made_while_the_stock_page_is_open_is_not_put_back_on_the_shelf_by_saving_a_count()
        {
            if (!SqlTestDatabase.Available) return;

            var shop = await Open(TenantA, stock: 10);
            var page = (await sql.Context(TenantA).ShopStockAsync(shop.Location, default)).Rows.Single();
            Assert.Equal((10, 0, 10), (page.Available, page.Promised, page.OnHand));
            await Paid(shop, quantity: 4);

            // Two more came in: whoever has the page open types 12 over the 10 they see
            var after = (await Change(shop, "count-key-0001", new ShopStockChange(shop.Variant, ShopStockChanges.Count, 12, Shown: 10))).Rows.Single();

            // 12 on the shelf, 4 of them promised
            Assert.Equal((8, 4, 12), (after.Available, after.Promised, after.OnHand));
            // A page from before, which sends a number to put in place of another, is told to reload
            Assert.Contains(new SaveShopStockCommandValidator().Validate(new SaveShopStockCommand(shop.Location, [new ShopStockInput(shop.Variant, 12, false, false)])).Errors,
                e => e.ErrorMessage == ShopStocks.OldPage);
        }

        [Fact]
        public async Task Changes_and_sales_at_the_same_moment_all_count_and_one_press_sent_many_times_counts_once()
        {
            if (!SqlTestDatabase.Available) return;

            var shop = await Open(TenantA, stock: 20);
            var tasks = new List<Task>();
            // The same press, five times at once
            tasks.AddRange(Enumerable.Range(0, 5).Select(_ => (Task)Task.Run(() => Change(shop, "delivery-key-0001",
                new ShopStockChange(shop.Variant, ShopStockChanges.Add, 24, Reason: ShopStockReasons.Received)))));
            // Different presses, and customers buying
            tasks.AddRange(Enumerable.Range(0, 5).Select(n => (Task)Task.Run(() => Change(shop, $"broken-key-000{n}",
                new ShopStockChange(shop.Variant, ShopStockChanges.Take, 1, Reason: ShopStockReasons.Damaged)))));
            tasks.AddRange(Enumerable.Range(1, 3).Select(n => (Task)Task.Run(() => Order(shop, buyer: n, quantity: 2))));
            await Task.WhenAll(tasks);

            var row = (await sql.Context(TenantA).ShopStockAsync(shop.Location, default)).Rows.Single();
            Assert.Equal((20 + 24 - 5 - 6, 6, 20 + 24 - 5), (row.Available, row.Promised, row.OnHand));
            var moves = await sql.Context(TenantA).ShopStockMoves.AsNoTracking().ToListAsync();
            Assert.Single(moves, m => m.Reason == ShopStockReasons.Received);
            Assert.Equal(5, moves.Count(m => m.Reason == ShopStockReasons.Damaged));
            // The history adds up to the change
            Assert.Equal(row.Available - 20, moves.Where(m => m.Bucket == ShopStockBuckets.Sell).Sum(m => m.Quantity));
        }

        [Fact]
        public async Task A_first_count_made_twice_at_once_starts_counting_once()
        {
            if (!SqlTestDatabase.Available) return;

            var shop = await Open(TenantA, stock: 1);
            await Change(shop, "stop-key-00001", new ShopStockChange(shop.Variant, ShopStockChanges.Stop, 0));
            Assert.Null((await sql.Context(TenantA).ShopStock.AsNoTracking().SingleAsync()).Available);

            var results = await Task.WhenAll(Enumerable.Range(0, 2).Select(n => Task.Run(async () =>
            {
                try { await Change(shop, $"first-key-0000{n}", new ShopStockChange(shop.Variant, ShopStockChanges.Count, 7)); return true; }
                catch (CustomValidationException) { return false; }
            })));

            Assert.Single(results, r => r);
            Assert.Equal(7, (await sql.Context(TenantA).ShopStock.AsNoTracking().SingleAsync()).Available);
        }

        // ---- One shop never sees another's

        [Fact]
        public async Task One_shops_orders_customers_and_payments_are_invisible_to_another_and_to_a_connection_that_names_no_site()
        {
            if (!SqlTestDatabase.Available) return;

            // Shop A has a row in every table an order can write to; shop B has an order of its own
            var a = await Open(TenantA);
            var setup = sql.Context(TenantA);
            setup.ShopSettings.Add(new ShopSetting { ShopSettingId = Guid.NewGuid(), AcceptByHand = true });
            setup.ShopDeliveryZones.Add(new ShopDeliveryZone { ShopDeliveryZoneId = Guid.NewGuid(), BusinessLocationId = a.Location, Zip = "12534", FeeCents = 500 });
            setup.ShopDiscounts.Add(new ShopDiscount { ShopDiscountId = Guid.NewGuid(), Code = "HELLO", Kind = ShopDiscountKinds.Amount, Value = 100 });
            setup.ShopAppointmentSlots.Add(new ShopAppointmentSlot { ShopAppointmentSlotId = Guid.NewGuid(), BusinessLocationId = a.Location, Start = First, ShopOrderId = Guid.NewGuid() });
            await setup.SaveChangesAsync();
            var mine = await Paid(a);
            var context = sql.Context(TenantA);
            var tracked = await context.ShopOrders.Include(o => o.Lines).SingleAsync();
            await Payments(context, TenantA).RefundAsync(tracked, 500, null, false, "Bruised", "refund-request-0001", "Sam", tell: false, default);
            gateway.Disputes.Add(new PaymentDispute("dp_1", (await context.ShopPayments.SingleAsync()).StripePaymentId, 4280, "general", "needs_response", null, Now));
            await Payments(sql.Context(TenantA), TenantA).CheckDisputesAsync(default);

            var b = await Open(TenantB);
            var theirs = await Paid(b, buyer: 2);

            // Each shop numbers its own orders from the start, and the same ZIP code or discount code can be both shops'
            Assert.Equal((ShopSequence.FirstOrderNumber, ShopSequence.FirstOrderNumber), (mine.Number, theirs.Number));
            var other = sql.Context(TenantB);
            other.ShopDeliveryZones.Add(new ShopDeliveryZone { ShopDeliveryZoneId = Guid.NewGuid(), BusinessLocationId = b.Location, Zip = "12534", FeeCents = 900 });
            other.ShopDiscounts.Add(new ShopDiscount { ShopDiscountId = Guid.NewGuid(), Code = "HELLO", Kind = ShopDiscountKinds.Percent, Value = 5 });
            await other.SaveChangesAsync();

            // Below the application's filter, the database says the same for every table
            foreach (var table in Tables)
            {
                var all = sql.Scalar($"SELECT COUNT(*) FROM [{table}]", "tenant-a");
                Assert.True(all > 0, $"{table} has nothing of shop A's to hide");
                Assert.Equal(0, sql.Scalar($"SELECT COUNT(*) FROM [{table}] WHERE [TenantId] <> N'tenant-a'", "tenant-a"));
                Assert.Equal(0, sql.Scalar($"SELECT COUNT(*) FROM [{table}] WHERE [TenantId] <> N'tenant-b'", "tenant-b"));
                // Strict: with no site declared there is nothing to see
                Assert.Equal(0, sql.Scalar($"SELECT COUNT(*) FROM [{table}]", null));
            }
            Assert.Equal(1, await sql.Context(TenantA).ShopOrders.IgnoreQueryFilters().CountAsync());
            Assert.Equal(1, await sql.Context(TenantB).ShopOrders.IgnoreQueryFilters().CountAsync());
            Assert.Equal(0, await sql.Context(new ElysianTenantInfo()).ShopOrders.IgnoreQueryFilters().CountAsync());

            // Through the application: B's desk has B's order, and A's order isn't there by its id or by a customer's key
            var deskB = await new GetShopOrdersQueryHandler(sql.Context(TenantB), clock).Handle(new GetShopOrdersQuery(), default);
            Assert.Equal("Buyer 2", Assert.Single(deskB.Orders).CustomerName);
            await Assert.ThrowsAsync<NotFoundException>(() => new GetShopOrderDetailQueryHandler(sql.Context(TenantB)).Handle(new GetShopOrderDetailQuery(mine.ShopOrderId), default));
            var key = BookingLinkTokens.New();
            var links = sql.Context(TenantA);
            links.ShopOrderLinks.Add(ShopOrders.NewLink(mine, key, clock));
            await links.SaveChangesAsync();
            var asB = sql.Context(TenantB);
            await Assert.ThrowsAsync<NotFoundException>(() =>
                new GetShopOrderQueryHandler(asB, Payments(asB, TenantB), NullLogger<GetShopOrderQueryHandler>.Instance).Handle(new GetShopOrderQuery(key), default));
            var asA = sql.Context(TenantA);
            Assert.Equal("Buyer 1", (await new GetShopOrderQueryHandler(asA, Payments(asA, TenantA), NullLogger<GetShopOrderQueryHandler>.Instance)
                .Handle(new GetShopOrderQuery(key), default)).CustomerName);

            // One shop cannot change or remove another's rows by their ids, in plain SQL, as itself
            Assert.Equal(0, sql.Scalar($"UPDATE [ShopOrder] SET [Status] = N'cancelled' WHERE [ShopOrderId] = '{mine.ShopOrderId}'; SELECT @@ROWCOUNT", "tenant-b"));
            Assert.Equal(0, sql.Scalar($"UPDATE [ShopStock] SET [Available] = 0 WHERE [ShopVariantId] = '{a.Variant}'; SELECT @@ROWCOUNT", "tenant-b"));
            Assert.Equal(0, sql.Scalar($"UPDATE [ShopPayment] SET [RefundedCents] = 0 WHERE [ShopOrderId] = '{mine.ShopOrderId}'; SELECT @@ROWCOUNT", "tenant-b"));
            Assert.Equal(0, sql.Scalar($"DELETE FROM [ShopOrderLine] WHERE [ShopOrderId] = '{mine.ShopOrderId}'; SELECT @@ROWCOUNT", "tenant-b"));
            Assert.Equal(0, sql.Scalar($"DELETE FROM [ShopOrderLink] WHERE [ShopOrderId] = '{mine.ShopOrderId}'; SELECT @@ROWCOUNT", "tenant-b"));
            // Nor free a time another shop has booked
            Assert.Equal(0, sql.Scalar($"DELETE FROM [ShopAppointmentSlot] WHERE [BusinessLocationId] = '{a.Location}'; SELECT @@ROWCOUNT", "tenant-b"));
            Assert.Equal(1, sql.Scalar("SELECT COUNT(*) FROM [ShopAppointmentSlot]", "tenant-a"));
            // Nor write a row that claims to be the other's (a line, which no index of its own would refuse first)
            var refused = Assert.Throws<SqlException>(() => sql.Scalar(
                $"UPDATE [ShopOrderLine] SET [TenantId] = N'tenant-a' WHERE [ShopOrderId] = '{theirs.ShopOrderId}'; SELECT @@ROWCOUNT", "tenant-b"));
            Assert.Contains("block predicate", refused.Message, StringComparison.OrdinalIgnoreCase);
            refused = Assert.Throws<SqlException>(() => sql.Scalar(
                $"INSERT INTO [ShopOrderEvent] ([ShopOrderEventId], [TenantId], [ShopOrderId], [At], [Kind], [By]) VALUES (NEWID(), N'tenant-a', '{mine.ShopOrderId}', SYSDATETIMEOFFSET(), N'note', N'shop'); SELECT @@ROWCOUNT",
                "tenant-b"));
            Assert.Contains("block predicate", refused.Message, StringComparison.OrdinalIgnoreCase);

            var still = await sql.Context(TenantA).ShopOrders.Include(o => o.Lines).SingleAsync();
            Assert.Equal((ShopOrderStatuses.New, 4280L, 500L, 1), (still.Status, still.PaidCents, still.RefundedCents, still.Lines.Count));
            Assert.Equal(2, (await sql.Context(TenantA).ShopStock.SingleAsync()).Available);
        }

        // ---- The last one, and the last place

        [Fact]
        public async Task Twelve_customers_buying_the_last_one_at_the_same_moment_make_one_order()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA, stock: 1);

            var results = await AtOnce(12, buyer => Order(shop, buyer));

            Assert.Single(results, r => r.Outcome == ShopOrderOutcomes.Pay);
            var lost = results.Where(r => r.Outcome != ShopOrderOutcomes.Pay).ToList();
            Assert.Equal(11, lost.Count);
            Assert.All(lost, r => Assert.Equal(ShopOrderOutcomes.Problem, r.Outcome));
            // Each of the others is shown their cart as it now is: sold out
            Assert.All(lost, r => Assert.False(r.Quote!.Ok));

            var context = sql.Context(TenantA);
            Assert.Equal(1, await context.ShopOrders.CountAsync());
            Assert.Equal(1, await context.ShopOrderLines.CountAsync());
            Assert.Equal(0, (await context.ShopStock.SingleAsync()).Available);
            var move = await context.ShopStockMoves.SingleAsync();
            Assert.Equal((-1, ShopStockReasons.Held), (move.Quantity, move.Reason));
            Assert.Single(gateway.Checkouts);
            Assert.Equal(1, (await context.ShopSlots.SingleAsync()).Taken);
        }

        [Fact]
        public async Task Fifteen_customers_choosing_a_time_that_takes_ten_orders_make_ten()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA, stock: null, perSlot: 10);

            var results = await AtOnce(15, buyer => Order(shop, buyer));

            Assert.Equal(10, results.Count(r => r.Outcome == ShopOrderOutcomes.Pay));
            var late = results.Where(r => r.Outcome != ShopOrderOutcomes.Pay).ToList();
            Assert.All(late, r => Assert.Equal((ShopOrderOutcomes.Problem, ShopCarts.TimeGone), (r.Outcome, r.Message)));
            // And they are shown that time as full, with the next one open
            Assert.All(late, r => Assert.True(r.Quote!.Windows.Single(w => w.Start == First).Full));
            Assert.All(late, r => Assert.False(r.Quote!.Windows.Single(w => w.Start == First.AddMinutes(30)).Full));

            var context = sql.Context(TenantA);
            Assert.Equal(10, await context.ShopOrders.CountAsync());
            Assert.Equal(10, (await context.ShopSlots.SingleAsync()).Taken);
            // Ten orders, ten numbers, none twice and none skipped
            Assert.Equal(Enumerable.Range(ShopSequence.FirstOrderNumber, 10), (await context.ShopOrders.Select(o => o.Number).ToListAsync()).Order());
        }

        [Fact]
        public async Task A_code_that_can_be_used_once_is_used_once_however_many_try_it_together()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA, stock: null);
            var setup = sql.Context(TenantA);
            setup.ShopDiscounts.Add(new ShopDiscount { ShopDiscountId = Guid.NewGuid(), Code = "ONCE", Kind = ShopDiscountKinds.Amount, Value = 1000, MaxUses = 1 });
            await setup.SaveChangesAsync();

            // $40 less $10, and 7% of the $30 that is left
            var results = await AtOnce(6, buyer => Order(shop, buyer, code: "ONCE", expected: 3210));

            Assert.Single(results, r => r.Outcome == ShopOrderOutcomes.Pay);
            var context = sql.Context(TenantA);
            Assert.Equal(1, await context.ShopOrders.CountAsync());
            Assert.Equal(1, (await context.ShopDiscounts.SingleAsync()).Uses);
            // An order that lost holds no time either: nothing of it was written
            Assert.Equal(1, (await context.ShopSlots.SingleAsync()).Taken);
        }

        [Fact]
        public async Task Two_locations_keep_their_own_stock_and_their_own_times_and_pausing_one_leaves_the_other_open()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA, stock: 1, perSlot: 1);
            var quay = Guid.NewGuid();
            var setup = sql.Context(TenantA);
            setup.BusinessLocations.Add(Place(quay, "quay-road", "Quay Road"));
            setup.ShopLocations.Add(Ordering(quay, perSlot: 1));
            setup.ShopStock.Add(new ShopStock { ShopStockId = Guid.NewGuid(), ShopVariantId = shop.Variant, BusinessLocationId = quay, Available = 5 });
            await setup.SaveChangesAsync();

            // The last one at Mill Street, at half past ten
            Assert.Equal(ShopOrderOutcomes.Pay, (await Order(shop, 1)).Outcome);
            // Mill Street has none left and that time is taken there; Quay Road has both
            var gone = await Order(shop, 2);
            Assert.Equal((ShopOrderOutcomes.Problem, "Sold out."), (gone.Outcome, gone.Quote!.Lines[0].Problem));
            Assert.Equal(ShopOrderOutcomes.Pay, (await Order(shop, 3, location: quay)).Outcome);

            var context = sql.Context(TenantA);
            var stock = await context.ShopStock.ToDictionaryAsync(s => s.BusinessLocationId, s => s.Available);
            Assert.Equal(((int?)0, (int?)4), (stock[shop.Location], stock[quay]));
            Assert.Equal([(shop.Location, 1), (quay, 1)], (await context.ShopSlots.ToListAsync()).Select(s => (s.BusinessLocationId, s.Taken)).OrderBy(s => s.Item1 == quay));
            // Each order remembers where it is for
            Assert.Equal(["Mill Street", "Quay Road"], (await context.ShopOrders.OrderBy(o => o.Number).Select(o => o.LocationName).ToListAsync()));

            // Mill Street stops taking orders for the afternoon: Quay Road carries on
            var pause = sql.Context(TenantA);
            (await pause.ShopLocations.SingleAsync(l => l.BusinessLocationId == shop.Location)).IsPaused = true;
            await pause.SaveChangesAsync();
            Assert.Equal(ShopQuoteProblems.Paused, (await Order(shop, 4)).Quote!.ProblemCode);
            Assert.Equal(ShopOrderOutcomes.Pay, (await Order(shop, 5, location: quay, window: First.AddMinutes(30))).Outcome);
        }

        // ---- Paid once, whatever says so and however often

        [Fact]
        public async Task Stripe_saying_an_order_was_paid_five_times_at_once_makes_one_paid_order_and_tells_everyone_once()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA);
            var placed = await Order(shop, 1, quantity: 2);
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Paid;

            // Stripe's event delivered twice, the customer's page, the sweep and a reload, all in the same moment
            await AtOnce(5, async _ =>
            {
                var context = sql.Context(TenantA);
                var order = await context.ShopOrders.Include(o => o.Lines).SingleAsync();
                return await Payments(context, TenantA).SettleAsync(order, default);
            });

            var after = sql.Context(TenantA);
            var saved = await after.ShopOrders.SingleAsync();
            Assert.Equal((ShopOrderStatuses.New, 8560L), (saved.Status, saved.PaidCents));
            Assert.Equal(ShopPaymentStatuses.Paid, (await after.ShopPayments.SingleAsync()).Status);
            // Its history says "paid" once, its stock was taken once, and each person has one email
            Assert.Equal(1, await after.ShopOrderEvents.CountAsync(e => e.Kind == ShopOrderEventKinds.Paid));
            Assert.Equal(1, await after.ShopStockMoves.CountAsync());
            Assert.Equal(1, (await after.ShopStock.SingleAsync()).Available);
            Assert.Equal(["buyer1@example.com", "owner@a.example.com"], sent.Select(m => m.To).Order());
            Assert.NotNull(placed.Token);
        }

        [Fact]
        public async Task An_order_paid_in_the_moment_it_is_let_go_keeps_what_it_held()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA);
            await Order(shop, 1, quantity: 2);

            // The sweep has read the order as unpaid and is about to let it go
            var sweeping = sql.Context(TenantA);
            var stale = await sweeping.ShopOrders.Include(o => o.Lines).SingleAsync();
            // In that moment the customer pays and their page says so
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Paid;
            var paying = sql.Context(TenantA);
            await Payments(paying, TenantA).SettleAsync(await paying.ShopOrders.Include(o => o.Lines).SingleAsync(), default);

            // The sweep's release loses: the order's status is checked as it saves, and nothing goes back on the shelf
            Assert.False(await Payments(sweeping, TenantA).ReleaseAsync(stale, cancelled: false, null, default));

            var after = sql.Context(TenantA);
            Assert.Equal(ShopOrderStatuses.New, (await after.ShopOrders.SingleAsync()).Status);
            Assert.Equal(1, (await after.ShopStock.SingleAsync()).Available);
            Assert.Equal(1, (await after.ShopSlots.SingleAsync()).Taken);
            Assert.Equal(1, await after.ShopStockMoves.CountAsync());
            Assert.True((await after.ShopOrderLines.SingleAsync()).StockHeld);
        }

        [Fact]
        public async Task An_order_let_go_twice_at_once_gives_its_stock_back_once()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA);
            await Order(shop, 1, quantity: 2);
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Expired;

            // The sweep and the customer's own "cancel" arrive together
            await AtOnce(4, async _ =>
            {
                var context = sql.Context(TenantA);
                var order = await context.ShopOrders.Include(o => o.Lines).SingleAsync();
                return await Payments(context, TenantA).ReleaseAsync(order, cancelled: false, null, default);
            });

            var after = sql.Context(TenantA);
            Assert.Equal(ShopOrderStatuses.Expired, (await after.ShopOrders.SingleAsync()).Status);
            Assert.Equal(3, (await after.ShopStock.SingleAsync()).Available);
            Assert.Equal(0, (await after.ShopSlots.SingleAsync()).Taken);
            Assert.Equal([-2, 2], (await after.ShopStockMoves.Select(m => m.Quantity).ToListAsync()).Order());
        }

        // ---- Money back

        [Fact]
        public async Task The_same_refund_asked_for_five_times_at_once_is_one_refund()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA);
            await Paid(shop, quantity: 2);

            await AtOnce(5, async _ =>
            {
                var context = sql.Context(TenantA);
                var order = await context.ShopOrders.Include(o => o.Lines).SingleAsync();
                return await Payments(context, TenantA).RefundAsync(order, 3000, null, false, "Short", "refund-request-0001", "Sam", tell: true, default);
            });

            Assert.Equal(3000, Assert.Single(gateway.OrderRefunds).Cents);
            var after = sql.Context(TenantA);
            Assert.Equal(1, await after.ShopRefunds.CountAsync());
            Assert.Equal(3000, (await after.ShopOrders.SingleAsync()).RefundedCents);
            Assert.Equal(3000, (await after.ShopPayments.SingleAsync()).RefundedCents);
        }

        [Fact]
        public async Task Two_different_refunds_at_the_same_moment_never_give_back_more_than_was_paid_and_the_record_is_what_Stripe_says()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA);
            await Paid(shop, quantity: 2);

            // Two people at the desk each give back $30 of the $85.60; both have read the order before either saves
            var first = sql.Context(TenantA);
            var second = sql.Context(TenantA);
            var mine = await first.ShopOrders.Include(o => o.Lines).SingleAsync();
            var theirs = await second.ShopOrders.Include(o => o.Lines).SingleAsync();
            await second.ShopPayments.SingleAsync();
            await Payments(first, TenantA).RefundAsync(mine, 3000, null, false, null, "refund-request-0001", "Sam", tell: false, default);
            await Payments(second, TenantA).RefundAsync(theirs, 3000, null, false, null, "refund-request-0002", "Kit", tell: false, default);

            var after = sql.Context(TenantA);
            Assert.Equal(6000, gateway.OrderRefunds.Sum(r => r.Cents));
            // The second save didn't write its stale sum over the first: both are counted
            Assert.Equal(6000, (await after.ShopPayments.SingleAsync()).RefundedCents);
            Assert.Equal(6000, (await after.ShopOrders.SingleAsync()).RefundedCents);
            Assert.All(await after.ShopRefunds.ToListAsync(), r => Assert.Equal(ShopRefundStatuses.Done, r.Status));

            // And a third, read before those and asking for more than is now left, is refused by Stripe and changes nothing
            var third = sql.Context(TenantA);
            var stale = await third.ShopOrders.Include(o => o.Lines).SingleAsync();
            await third.ShopPayments.SingleAsync();
            var late = sql.Context(TenantA);
            await Payments(late, TenantA).RefundAsync(await late.ShopOrders.Include(o => o.Lines).SingleAsync(), 2000, null, false, null, "refund-request-0003", "Sam", tell: false, default);
            await Assert.ThrowsAsync<ConflictException>(() =>
                Payments(third, TenantA).RefundAsync(stale, 2000, null, false, null, "refund-request-0004", "Kit", tell: false, default));

            Assert.Equal(8000, gateway.OrderRefunds.Sum(r => r.Cents));
            Assert.Equal(8000, (await sql.Context(TenantA).ShopOrders.SingleAsync()).RefundedCents);
            Assert.True((await sql.Context(TenantA).ShopOrders.SingleAsync()).RefundedCents <= 8560);
        }

        // ---- What the indexes hold

        [Fact]
        public async Task The_indexes_hold_what_the_handlers_check()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA);
            var order = await Paid(shop);

            // One press of the button is one order
            var context = sql.Context(TenantA);
            var copy = new ShopOrder
            {
                ShopOrderId = Guid.NewGuid(), Number = 5000, BusinessLocationId = shop.Location, LocationName = "Mill Street", TimeZone = "America/New_York",
                Status = ShopOrderStatuses.Pending, Method = ShopMethods.Pickup, CustomerName = "Copy", CustomerEmail = "copy@example.com", Currency = "usd",
                ClientRequestId = order.ClientRequestId,
            };
            context.ShopOrders.Add(copy);
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

            // Two orders of one shop never share a number
            context = sql.Context(TenantA);
            context.ShopOrders.Add(new ShopOrder
            {
                ShopOrderId = Guid.NewGuid(), Number = order.Number, BusinessLocationId = shop.Location, LocationName = "Mill Street", TimeZone = "America/New_York",
                Status = ShopOrderStatuses.Pending, Method = ShopMethods.Pickup, CustomerName = "Copy", CustomerEmail = "copy@example.com", Currency = "usd",
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

            // A time is one row, a thing's stock at a location is one row, and a page at Stripe is one payment
            context = sql.Context(TenantA);
            context.ShopSlots.Add(new ShopSlot { ShopSlotId = Guid.NewGuid(), BusinessLocationId = shop.Location, Method = ShopMethods.Pickup, Start = First });
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            context = sql.Context(TenantA);
            context.ShopStock.Add(new ShopStock { ShopStockId = Guid.NewGuid(), ShopVariantId = shop.Variant, BusinessLocationId = shop.Location, Available = 9 });
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            context = sql.Context(TenantA);
            context.ShopPayments.Add(new ShopPayment
            {
                ShopPaymentId = Guid.NewGuid(), ShopOrderId = order.ShopOrderId, AmountCents = 1, StripeAccountId = "acct_a", CheckoutSessionId = "cs_test_1",
                Status = ShopPaymentStatuses.Open, Attempt = 7,
            });
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
        }

        // ---- A time that is booked

        private sealed record Service(Guid Item, Guid Variant);

        /// <summary>The shop books an hour's consultation at $50, untaxed, every half hour with no notice</summary>
        private async Task<Service> Serve(Shop shop, int capacity = 1)
        {
            var context = sql.Context(shop.Tenant);
            var service = new Service(Guid.NewGuid(), Guid.NewGuid());
            context.ShopItems.Add(new ShopItem
            {
                ShopItemId = service.Item, Slug = "consultation", Name = "Consultation", Status = ShopItemStatuses.Active, Kind = ShopItemKinds.Service, PriceCents = 5000,
                Taxable = false, DurationMinutes = 60, ServicePlace = ShopServicePlaces.Shop, Pickup = false, Delivery = false,
                Variants = [new ShopVariant { ShopVariantId = service.Variant, ShopItemId = service.Item }],
            });
            var row = await context.ShopLocations.SingleAsync(l => l.BusinessLocationId == shop.Location);
            (row.ServicesEnabled, row.ServiceCapacity, row.ServiceStepMinutes, row.ServiceLeadMinutes, row.ServiceDaysAhead) = (true, capacity, 30, 0, 7);
            await context.SaveChangesAsync();
            return service;
        }

        /// <summary>One customer booking, on a connection of its own</summary>
        private async Task<ShopOrderStartModel> Book(Shop shop, Service service, int buyer, DateTimeOffset at)
        {
            var context = sql.Context(shop.Tenant);
            var payments = Payments(context, shop.Tenant);
            var carts = new ShopCarts(context, payments, Options.Create(new ShopPlatformSettings()), clock);
            return await new CreateShopOrderCommandHandler(context, carts, payments, new ShopHolds(context, clock), human.Object, clock, NullLogger<CreateShopOrderCommandHandler>.Instance)
                .Handle(new CreateShopOrderCommand([new ShopCartLineInput(service.Item, service.Variant, null, 1, null)], null, null, null, null, null, null, null, at,
                    $"Buyer {buyer}", $"buyer{buyer}@example.com", null, null, null, null, null, null, null, false, null, 5000, $"buyer-{buyer:D4}-booking-0001",
                    "turnstile-token", null), default);
        }

        /// <summary>Two in the afternoon, New York</summary>
        private static readonly DateTimeOffset Two = Now.AddHours(4);

        [Fact]
        public async Task Twelve_customers_booking_the_same_time_at_the_same_moment_make_one_appointment()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA, stock: null);
            var service = await Serve(shop);

            var results = await AtOnce(12, buyer => Book(shop, service, buyer, Two));

            Assert.Single(results, r => r.Outcome == ShopOrderOutcomes.Pay);
            var late = results.Where(r => r.Outcome != ShopOrderOutcomes.Pay).ToList();
            Assert.All(late, r => Assert.Equal((ShopOrderOutcomes.Problem, ShopCarts.TimeGone), (r.Outcome, r.Message)));
            // Each of the others is shown the time as taken, with the next hour open
            Assert.All(late, r => Assert.True(r.Quote!.Windows.Single(w => w.Start == Two).Full));
            Assert.All(late, r => Assert.False(r.Quote!.Windows.Single(w => w.Start == Two.AddHours(1)).Full));

            var context = sql.Context(TenantA);
            var order = await context.ShopOrders.SingleAsync();
            Assert.Equal((ShopMethods.Service, Two, Two.AddHours(1)), (order.Method, order.WindowStart, order.WindowEnd));
            var marks = await context.ShopAppointmentSlots.ToListAsync();
            Assert.Equal(4, marks.Count);
            Assert.All(marks, m => Assert.Equal((0, order.ShopOrderId), (m.Lane, m.ShopOrderId)));
            Assert.Single(gateway.Checkouts);
            // Eleven numbers were never used up by the ones that lost
            Assert.Equal(ShopSequence.FirstOrderNumber, order.Number);
        }

        [Fact]
        public async Task A_place_that_sees_three_at_once_takes_three_of_twelve_each_on_a_lane_of_its_own()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA, stock: null);
            var service = await Serve(shop, capacity: 3);

            var results = await AtOnce(12, buyer => Book(shop, service, buyer, Two));

            Assert.Equal(3, results.Count(r => r.Outcome == ShopOrderOutcomes.Pay));
            var context = sql.Context(TenantA);
            Assert.Equal(3, await context.ShopOrders.CountAsync());
            var marks = await context.ShopAppointmentSlots.ToListAsync();
            Assert.Equal(12, marks.Count);
            // Three orders, three lanes, four quarter hours on each and no quarter hour of a lane twice
            Assert.Equal([4, 4, 4], marks.GroupBy(m => m.Lane).OrderBy(g => g.Key).Select(g => g.Count()));
            Assert.Equal(3, marks.Select(m => (m.Lane, m.ShopOrderId)).Distinct().Count());
            Assert.Equal(12, marks.Select(m => (m.Start, m.Lane)).Distinct().Count());
        }

        [Fact]
        public async Task Appointments_that_would_overlap_booked_at_the_same_moment_never_do()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA, stock: null);
            var service = await Serve(shop);

            // Six ask for two o'clock and six for half past: an hour each, with one person to do them
            var results = await AtOnce(12, buyer => Book(shop, service, buyer, buyer % 2 == 0 ? Two : Two.AddMinutes(30)));

            Assert.Single(results, r => r.Outcome == ShopOrderOutcomes.Pay);
            var context = sql.Context(TenantA);
            var order = await context.ShopOrders.SingleAsync();
            var marks = await context.ShopAppointmentSlots.OrderBy(m => m.Start).ToListAsync();
            Assert.Equal(ShopAppointments.MarksOf(order.WindowStart!.Value, 60), marks.Select(m => m.Start.ToUniversalTime()));
        }

        [Fact]
        public async Task A_booking_let_go_gives_its_time_back_once_and_another_shop_books_the_same_hour_untouched()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA, stock: null);
            var service = await Serve(shop);
            var other = await Open(TenantB, stock: null);
            var theirs = await Serve(other);
            Assert.Equal(ShopOrderOutcomes.Pay, (await Book(shop, service, 1, Two)).Outcome);
            Assert.Equal(ShopOrderOutcomes.Pay, (await Book(other, theirs, 2, Two)).Outcome);

            // Let go five times at once: by the sweep, and by Stripe saying its page closed
            await AtOnce(5, async _ =>
            {
                var context = sql.Context(TenantA);
                var order = await context.ShopOrders.Include(o => o.Lines).SingleAsync();
                try
                {
                    await Payments(context, TenantA).ReleaseAsync(order, cancelled: false, null, default);
                }
                catch (Exception ex) when (ex is ConflictException or DbUpdateException)
                {
                    // Someone else let it go first
                }
                return 0;
            });

            Assert.Equal(ShopOrderStatuses.Expired, (await sql.Context(TenantA).ShopOrders.SingleAsync()).Status);
            Assert.Equal(0, await sql.Context(TenantA).ShopAppointmentSlots.CountAsync());
            Assert.Equal(4, await sql.Context(TenantB).ShopAppointmentSlots.CountAsync());
            // And the hour can be booked again
            Assert.Equal(ShopOrderOutcomes.Pay, (await Book(shop, service, 3, Two)).Outcome);
            Assert.Equal(4, await sql.Context(TenantA).ShopAppointmentSlots.CountAsync());
        }

        [Fact]
        public async Task The_database_itself_refuses_a_quarter_hour_of_a_lane_twice()
        {
            if (!SqlTestDatabase.Available) return;
            var shop = await Open(TenantA, stock: null);
            var context = sql.Context(TenantA);
            context.ShopAppointmentSlots.Add(new ShopAppointmentSlot { ShopAppointmentSlotId = Guid.NewGuid(), BusinessLocationId = shop.Location, Start = Two, Lane = 0, ShopOrderId = Guid.NewGuid() });
            await context.SaveChangesAsync();

            context = sql.Context(TenantA);
            context.ShopAppointmentSlots.Add(new ShopAppointmentSlot { ShopAppointmentSlotId = Guid.NewGuid(), BusinessLocationId = shop.Location, Start = Two, Lane = 0, ShopOrderId = Guid.NewGuid() });
            var refused = await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());

            // This is the failure the holds read as "that time has gone", and no other is
            Assert.True(ShopHolds.IsTimeTaken(refused));
            Assert.False(ShopHolds.IsTimeTaken(new DbUpdateException("something else")));
            // The next lane, the next quarter hour and another shop's are all free
            context = sql.Context(TenantA);
            context.ShopAppointmentSlots.Add(new ShopAppointmentSlot { ShopAppointmentSlotId = Guid.NewGuid(), BusinessLocationId = shop.Location, Start = Two, Lane = 1, ShopOrderId = Guid.NewGuid() });
            context.ShopAppointmentSlots.Add(new ShopAppointmentSlot { ShopAppointmentSlotId = Guid.NewGuid(), BusinessLocationId = shop.Location, Start = Two.AddMinutes(15), Lane = 0, ShopOrderId = Guid.NewGuid() });
            await context.SaveChangesAsync();
            var b = sql.Context(TenantB);
            b.ShopAppointmentSlots.Add(new ShopAppointmentSlot { ShopAppointmentSlotId = Guid.NewGuid(), BusinessLocationId = shop.Location, Start = Two, Lane = 0, ShopOrderId = Guid.NewGuid() });
            await b.SaveChangesAsync();
        }

        private sealed class FixedClock(DateTimeOffset now) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => now;
        }
    }
}
