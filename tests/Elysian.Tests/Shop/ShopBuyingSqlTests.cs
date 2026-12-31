using Elysian.Application.Exceptions;
using Elysian.Application.Features.Shop;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Elysian.Tests.Payments;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace Elysian.Tests.Shop
{
    /// <summary>
    /// Deliveries, counts and moves against a real SQL Server, where two people really do press at the same moment.
    /// Without ELYSIAN_TEST_SQL these pass without doing anything.
    /// </summary>
    public sealed class ShopBuyingSqlTests : IDisposable
    {
        private static readonly ElysianTenantInfo TenantA = new() { Id = "tenant-a", Identifier = "a", Name = "Petal" };
        private static readonly ElysianTenantInfo TenantB = TenantA with { Id = "tenant-b", Identifier = "b", Name = "Crumb" };
        private readonly FixedClock clock = new(new DateTimeOffset(2026, 12, 24, 15, 0, 0, TimeSpan.Zero));
        private readonly SqlTestDatabase sql;
        private readonly Mock<IIdentityService> eyes = new();
        private readonly ClaimsPrincipalAccessor user = new() { Principal = TestHost.Principal("id", "sam@example.com") };
        private readonly Guid mill = Guid.NewGuid(), quay = Guid.NewGuid(), item = Guid.NewGuid();
        private readonly Guid[] variants = [Guid.NewGuid(), Guid.NewGuid()];

        public ShopBuyingSqlTests()
        {
            sql = new SqlTestDatabase("ShopBuyingTest", clock);
            eyes.Setup(i => i.AuthorizeAsync(It.IsAny<User>(), It.IsAny<string>())).ReturnsAsync(true);
        }

        public void Dispose() => sql.Dispose();

        private sealed class FixedClock(DateTimeOffset now) : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => now;
        }

        private async Task Open()
        {
            var context = sql.Context(TenantA);
            foreach (var (id, name) in new[] { (mill, "Mill Street"), (quay, "Quay Road") })
            {
                context.BusinessLocations.Add(new BusinessLocation { BusinessLocationId = id, Slug = name[..4].ToLowerInvariant(), Name = name, AddressLine1 = "1", City = "Hudson", Region = "NY", PostalCode = "12534", Country = "US", TimeZone = "America/New_York", HoursJson = "[]" });
            }
            context.ShopItems.Add(new ShopItem
            {
                ShopItemId = item, Slug = "candle", Name = "Candle", Status = ShopItemStatuses.Active, PriceCents = 2000, TracksStock = true,
                Variants = [.. variants.Select((v, i) => new ShopVariant { ShopVariantId = v, ShopItemId = item, Key = $"k{i}", SortOrder = i })],
            });
            context.ShopStock.Add(new ShopStock { ShopStockId = Guid.NewGuid(), ShopVariantId = variants[0], BusinessLocationId = mill, Available = 10 });
            context.ShopSuppliers.Add(new ShopSupplier { ShopSupplierId = Guid.NewGuid(), Name = "Wick & Co", LeadDays = 5 });
            await context.SaveChangesAsync();
        }

        private async Task<ShopPurchaseModel> Draft(string key)
        {
            var context = sql.Context(TenantA);
            var supplier = (await context.ShopSuppliers.SingleAsync()).ShopSupplierId;
            return await new SaveShopPurchaseCommandHandler(context, new ShopHolds(context, clock))
                .Handle(new(null, supplier, mill, null, null, [new(variants[0], 20, 500), new(variants[1], 20, 600)], key), default);
        }

        private Task<ShopPurchaseModel> Receive(ShopPurchaseModel order, string key, int line, int arrived) =>
            new ReceiveShopPurchaseCommandHandler(sql.Context(TenantA), user, eyes.Object, clock).Handle(new(order.Summary.Id, key, [new(order.Lines[line].Id, arrived)]), default);

        private async Task<int?> Can(Guid place, int variant = 0) =>
            (await sql.Context(TenantA).ShopStock.AsNoTracking().SingleOrDefaultAsync(s => s.BusinessLocationId == place && s.ShopVariantId == variants[variant]))?.Available;

        private static Task<T[]> AtOnce<T>(params Func<Task<T>>[] all) => Task.WhenAll(all.Select(a => Task.Run(a)));

        [Fact]
        public async Task Deliveries_at_the_same_moment_are_all_received_and_a_double_press_once()
        {
            if (!SqlTestDatabase.Available) return;
            await Open();
            // One press sent three times is one order, and orders made at once have numbers of their own
            var drafts = await AtOnce(() => Draft("draft-press-0001"), () => Draft("draft-press-0001"), () => Draft("draft-press-0001"), () => Draft("draft-press-0002"));
            Assert.Equal(2, drafts.Select(d => d.Summary.Id).Distinct().Count());
            Assert.Equal([101, 102], (await sql.Context(TenantA).ShopPurchases.Select(p => p.Number).ToListAsync()).Order());
            var order = drafts[0];
            var send = sql.Context(TenantA);
            (await send.ShopPurchases.SingleAsync(p => p.ShopPurchaseId == order.Summary.Id)).Status = ShopPurchaseStatuses.Ordered;
            await send.SaveChangesAsync();

            // Two people take in different things, one of them pressing three times
            await AtOnce(() => Receive(order, "receive-press-01", 0, 20), () => Receive(order, "receive-press-01", 0, 20), () => Receive(order, "receive-press-01", 0, 20),
                () => Receive(order, "receive-press-02", 1, 12), () => Receive(order, "receive-press-03", 1, 8));

            var purchase = await sql.Context(TenantA).ShopPurchases.Include(p => p.Lines).SingleAsync(p => p.ShopPurchaseId == order.Summary.Id);
            Assert.Equal((ShopPurchaseStatuses.Done, 40, 3), (purchase.Status, purchase.Lines.Sum(l => l.Arrived), await sql.Context(TenantA).ShopReceipts.CountAsync()));
            Assert.Equal((30, 20), (await Can(mill), await Can(mill, 1)));
            Assert.Empty(await sql.Context(TenantA).OwedAsync(null, default));
        }

        [Fact]
        public async Task A_count_approved_by_two_people_at_once_while_things_sell_changes_stock_once()
        {
            if (!SqlTestDatabase.Available) return;
            await Open();
            async Task<ShopCountModel?> Start()
            {
                try { return await new StartShopCountCommandHandler(sql.Context(TenantA), user, eyes.Object, clock).Handle(new(mill, ShopCountScopes.All), default); }
                catch (ConflictException) { return null; }
            }
            var count = Assert.Single(await AtOnce(Start, Start, Start), c => c != null)!;
            Task<ShopCountModel> Found(string key, int quantity) => new AddToShopCountCommandHandler(sql.Context(TenantA), user, eyes.Object, clock)
                .Handle(new(count.Summary.Id, key, [new(variants[0], quantity)]), default);
            await AtOnce(() => Found("count-press-0001", 3), () => Found("count-press-0001", 3), () => Found("count-press-0002", 5));

            async Task<bool> Approve()
            {
                try { await new ApproveShopCountCommandHandler(sql.Context(TenantA), user, clock).Handle(new(count.Summary.Id, [new(variants[0], ShopStockReasons.Lost)]), default); return true; }
                catch (ConflictException) { return false; }
            }
            Task<bool> Sell(int n) => new ChangeShopStockCommandHandler(sql.Context(TenantA), user, clock)
                .Handle(new(mill, $"sell-press-000{n}", [new(variants[0], ShopStockChanges.Take, 1, Reason: ShopStockReasons.SoldInPerson)]), default).ContinueWith(t => t.IsCompletedSuccessfully);
            await AtOnce(Approve, Approve, () => Sell(1), () => Sell(2), () => Sell(3));

            // Eight found of ten, less three sold meanwhile
            Assert.Equal(5, await Can(mill));
            Assert.Null(await Can(mill, 1));
            Assert.Equal(-2, (await sql.Context(TenantA).ShopStockMoves.SingleAsync(m => m.Reason == ShopStockReasons.Lost)).Quantity);
        }

        [Fact]
        public async Task Moves_both_ways_at_once_lose_nothing_and_never_wait_on_each_other_for_good()
        {
            if (!SqlTestDatabase.Available) return;
            await Open();
            Task<bool> Move(Guid from, Guid to, int n, int quantity) => new MoveShopStockCommandHandler(sql.Context(TenantA), user, clock)
                .Handle(new(from, to, $"move-press-00{n:D2}", [new(variants[0], quantity)]), default).ContinueWith(t => t.IsCompletedSuccessfully);
            Assert.True(await Move(mill, quay, 0, 5));
            var went = await AtOnce([.. Enumerable.Range(1, 12).Select(n => (Func<Task<bool>>)(() => n % 2 == 0 ? Move(mill, quay, n, 1) : Move(quay, mill, n, 1)))]);
            Assert.All(went, Assert.True);
            Assert.Equal((5, 5), (await Can(mill), await Can(quay)));
            // More than there is, asked for twice at once, goes once
            Assert.Single(await AtOnce(() => Move(mill, quay, 20, 4), () => Move(mill, quay, 21, 4)), w => w);
            Assert.Equal(10, await Can(mill) + await Can(quay));
        }

        [Fact]
        public async Task What_to_buy_next_the_lists_and_the_history_can_be_asked_of_the_database_and_are_one_shops_alone()
        {
            if (!SqlTestDatabase.Available) return;
            await Open();
            var order = await Draft("draft-press-0001");
            var a = sql.Context(TenantA);
            (await a.ShopPurchases.SingleAsync()).Status = ShopPurchaseStatuses.Ordered;
            var thing = await a.ShopItems.SingleAsync();
            (thing.CreatedAt, thing.LowStockAt, thing.ShopSupplierId) = (clock.GetUtcNow().AddDays(-60), 15, order.Summary.SupplierId);
            a.ShopStockWatches.Add(new ShopStockWatch { ShopStockWatchId = Guid.NewGuid(), ShopItemId = item, ShopVariantId = variants[0], Email = "a@example.com", CreatedAt = clock.GetUtcNow() });
            await a.SaveChangesAsync();
            await Receive(order, "receive-press-01", 0, 5);
            var count = await new StartShopCountCommandHandler(sql.Context(TenantA), user, eyes.Object, clock).Handle(new(mill, ShopCountScopes.Supplier, order.Summary.SupplierId), default);
            await new AddToShopCountCommandHandler(sql.Context(TenantA), user, eyes.Object, clock).Handle(new(count.Summary.Id, "count-press-0001", [new(variants[0], 1)]), default);

            var a2 = sql.Context(TenantA);
            Assert.Empty((await new GetShopReorderQueryHandler(a2, user, eyes.Object, clock).Handle(new(quay), default)).Groups);
            var row = Assert.Single(Assert.Single((await new GetShopReorderQueryHandler(a2, user, eyes.Object, clock).Handle(new(mill), default)).Groups).Rows);
            Assert.Equal((15, 15, 1, true), (row.Available, row.OnTheWay, row.Waiting, row.Low));
            var stock = (await a2.ShopStockAsync(mill, default)).Rows;
            Assert.Equal([(15, 1), (20, 0)], stock.Select(r => (r.Owed, r.Waiting)));
            var counted = Assert.Single(await new GetShopCountsQueryHandler(a2).Handle(new(), default));
            Assert.Equal((2, 1), (counted.Kinds, counted.Counted));
            Assert.Equal(1, (await new GetShopPurchasesQueryHandler(a2, user, eyes.Object).Handle(new(), default)).Total);
            Assert.Equal(101, (await new GetShopStockHistoryQueryHandler(a2).Handle(new(), default)).Lines[0].PurchaseNumber);

            var b = sql.Context(TenantB);
            Assert.Empty((await new GetShopPurchasesQueryHandler(b, user, eyes.Object).Handle(new(), default)).Purchases);
            await Assert.ThrowsAsync<NotFoundException>(() => new GetShopCountQueryHandler(b, user, eyes.Object).Handle(new(count.Summary.Id), default));
            foreach (var table in new[] { "ShopSupplier", "ShopPurchase", "ShopPurchaseLine", "ShopReceipt", "ShopReceiptLine", "ShopCount", "ShopCountEntry", "ShopStockWatch" })
            {
                Assert.True(sql.Scalar($"SELECT COUNT(*) FROM [{table}]", "tenant-a") > 0, table);
                Assert.Equal(0, sql.Scalar($"SELECT COUNT(*) FROM [{table}]", "tenant-b"));
            }
        }
    }
}
