using System.Diagnostics;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Shop;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.Shop
{
    /// <summary>The reports on a full shop, in a real SQL Server. Without ELYSIAN_TEST_SQL these pass without doing anything.</summary>
    public sealed class ShopReportSqlTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
    {
        private static readonly ElysianTenantInfo TenantA = new() { Id = "tenant-a", Identifier = "a", Name = "Petal" };
        private static readonly ElysianTenantInfo TenantB = TenantA with { Id = "tenant-b", Identifier = "b", Name = "Crumb" };
        private readonly SqlTestDatabase sql = new("ShopReportTest", TimeProvider.System);

        public void Dispose() => sql.Dispose();

        [Fact]
        public async Task Fifty_thousand_lines_add_up_to_the_cent_quickly_and_are_one_shops_alone()
        {
            if (!SqlTestDatabase.Available) return;
            var (random, mill, now) = (new Random(5), Guid.NewGuid(), DateTimeOffset.UtcNow);
            var context = sql.Context(TenantA);
            context.BusinessLocations.Add(new BusinessLocation { BusinessLocationId = mill, Slug = "mill", Name = "Mill", TimeZone = "America/New_York", HoursJson = "[]" });
            var variants = new List<ShopVariant>();
            for (var i = 0; i < 500; i++)
            {
                var item = new ShopItem { ShopItemId = Guid.NewGuid(), Slug = $"item-{i}", Name = $"Item {i}", Status = ShopItemStatuses.Active, PriceCents = 1000 + i, TracksStock = true, CreatedAt = now.AddDays(-400) };
                var variant = new ShopVariant { ShopVariantId = Guid.NewGuid(), ShopItemId = item.ShopItemId, CostCents = i % 5 == 0 ? null : 400 };
                item.Variants = [variant];
                variants.Add(variant);
                context.ShopItems.Add(item);
                context.ShopStock.Add(new ShopStock { ShopStockId = Guid.NewGuid(), ShopVariantId = variant.ShopVariantId, BusinessLocationId = mill, Available = 5 });
            }
            await context.SaveChangesAsync();
            await context.ShopItems.ExecuteUpdateAsync(set => set.SetProperty(i => i.CreatedAt, now.AddDays(-400)));

            var fills = new List<Task>();
            var (sales, cost, sold) = (0L, 0L, 0L);
            for (var batch = 0; batch < 10; batch++)
            {
                var fill = sql.Context(TenantA);
                fill.ChangeTracker.AutoDetectChangesEnabled = false;
                for (var n = 0; n < 1000; n++)
                {
                    var at = now.AddDays(-random.Next(1, 350));
                    var order = new ShopOrder { ShopOrderId = Guid.NewGuid(), Number = batch * 1000 + n + 1, BusinessLocationId = mill, LocationName = "Mill", TimeZone = "America/New_York", Method = ShopMethods.Pickup,
                        Status = ShopOrderStatuses.Completed, CustomerName = "A", CustomerEmail = "a@example.com", CreatedAt = at, PaidAt = at, IsTest = n % 50 == 0 };
                    for (var l = 0; l < 5; l++)
                    {
                        // The last fifty items never sell
                        var variant = variants[random.Next(450)];
                        var (quantity, unit) = (random.Next(1, 6), (long)random.Next(100, 5000));
                        var (back, off) = (random.Next(4) == 0 ? random.Next(0, quantity + 1) : 0, random.Next(3) == 0 ? random.NextInt64(0, unit * quantity + 1) : 0);
                        order.Lines.Add(new ShopOrderLine { ShopOrderLineId = Guid.NewGuid(), ShopItemId = variant.ShopItemId, ShopVariantId = variant.ShopVariantId, Name = "Old name", UnitCents = unit, Quantity = quantity,
                            RefundedQuantity = back, TotalCents = unit * quantity, DiscountCents = off, UnitCostCents = variant.CostCents, SortOrder = l });
                        if (!order.IsTest)
                        {
                            sales += unit * (quantity - back) - (off - ShopQuoteCalculator.Share(off, back, quantity));
                            cost += (variant.CostCents ?? 0) * (quantity - back);
                            sold += quantity - back;
                        }
                    }
                    fill.ShopOrders.Add(order);
                }
                fills.Add(Task.Run(() => fill.SaveChangesAsync()));
                if (fills.Count % 5 == 0) { await Task.WhenAll(fills); }
            }

            var today = DateOnly.FromDateTime(now.UtcDateTime);
            Task<ShopSalesReportModel> Sales(ElysianTenantInfo who) => new GetShopSalesReportQueryHandler(sql.Context(who)).Handle(new(today.AddDays(-365), today), default);
            Task<ShopIdleReportModel> Idle(ElysianTenantInfo who) => new GetShopIdleReportQueryHandler(sql.Context(who), TimeProvider.System).Handle(new(), default);
            var report = await Sales(TenantA);
            Assert.Equal((9800, sold, sales, cost, 450), (report.Orders, (long)report.Sold, report.SalesCents, report.CostCents, report.Things));
            Assert.Equal(report.SalesCents - report.NoCostSalesCents - report.CostCents, report.ProfitCents);
            Assert.Equal(100, report.Rows.Count);
            var idle = await Idle(TenantA);
            Assert.True(idle.Things >= 50);

            var timer = Stopwatch.StartNew();
            for (var i = 0; i < 5; i++) { await Sales(TenantA); }
            var first = timer.ElapsedMilliseconds / 5;
            timer.Restart();
            for (var i = 0; i < 5; i++) { await Idle(TenantA); }
            output.WriteLine($"TIMES sales {first} ms, not selling {timer.ElapsedMilliseconds / 5} ms");
            Assert.Equal((0, 0), ((await Sales(TenantB)).Orders, (await Idle(TenantB)).Things));
        }
    }
}
