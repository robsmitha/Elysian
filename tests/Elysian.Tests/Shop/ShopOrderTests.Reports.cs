using Elysian.Application.Interfaces;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Shop;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Shop
{
    /// <summary>"Tell me when it's back", and the reports</summary>
    public partial class ShopOrderTests
    {
        private Task<ShopStockWatchModel> Watch(string address, Guid? variant = null, string? website = null) =>
            new WatchShopStockCommandHandler(host.Context, human.Object, clock, NullLogger<WatchShopStockCommandHandler>.Instance)
                .Handle(new(variant == cardVariant ? card : bouquet, variant ?? bouquetVariant, address, "token", website), default);

        private Task<string> TellBack(int perDay = 100) => new TellShopBackInStockCommandHandler(host.Context, Mail(), Payments(host.Context),
            Options.Create(new PlatformEmailSettings { DailyListEmailsPerTenant = perDay }), clock) { Pause = TimeSpan.Zero }.Handle(new(), default);

        private async Task Shelve(int count)
        {
            (await host.Context.ShopStock.SingleAsync(s => s.ShopStockId == stockRow)).Available = count;
            await host.Context.SaveChangesAsync();
        }

        [Fact]
        public async Task Someone_who_asked_is_told_once_when_it_is_still_back_a_quarter_of_an_hour_later_and_their_address_goes()
        {
            await Shelve(0);
            await Watch(" Ana@Example.com ");
            await Watch("ana@example.com");
            await Watch("bot@example.com", website: "http://spam.example");
            Assert.Equal("ana@example.com", (await host.Context.ShopStockWatches.SingleAsync()).Email);
            Assert.Equal("0 told", await TellBack());

            // Back, and put right before the next run: nobody hears of it
            await Shelve(3);
            await TellBack();
            await Shelve(0);
            clock.Now = clock.Now.AddMinutes(15);
            await TellBack();
            Assert.Empty(sent);

            await Shelve(3);
            clock.Now = clock.Now.AddMinutes(15);
            await TellBack();
            Assert.Empty(sent);
            clock.Now = clock.Now.AddMinutes(15);
            Assert.Equal("1 told", await TellBack());
            var told = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "Garden bouquet is back"), (told.To, told.Subject));
            Assert.Contains("https://petal.example.com/item/garden-bouquet", told.TextBody);
            Assert.DoesNotContain("#stop=", told.TextBody);
            Assert.DoesNotContain("ana", (await host.Context.ShopStockWatches.SingleAsync()).Email);

            clock.Now = clock.Now.AddMinutes(15);
            Assert.Equal("nobody is waiting", await TellBack());
            Assert.Single(sent);
            clock.Now = clock.Now.AddDays(3);
            await TellBack();
            Assert.Empty(host.Context.ShopStockWatches);
        }

        [Fact]
        public async Task The_days_limit_leaves_the_rest_for_tomorrow_and_one_link_stops_the_others()
        {
            (await host.Context.ShopVariants.SingleAsync(v => v.ShopVariantId == cardVariant)).IsSoldOut = true;
            await host.Context.SaveChangesAsync();
            await Watch("ana@example.com", cardVariant);
            foreach (var who in new[] { "ana", "ben", "cy" }) { clock.Now = clock.Now.AddSeconds(1); await Watch($"{who}@example.com"); }
            await TellBack();
            clock.Now = clock.Now.AddMinutes(15);
            Assert.Equal("2 told", await TellBack(perDay: 2));
            Assert.Equal("0 told", await TellBack(perDay: 2));

            var stop = sent.Single(e => e.To == "ana@example.com").TextBody.Split("#stop=")[1][..32];
            await new StopShopStockWatchCommandHandler(host.Context).Handle(new(Guid.Parse(stop)), default);
            Assert.Equal("cy@example.com", (await host.Context.ShopStockWatches.SingleAsync(w => w.ToldAt == null)).Email);
            clock.Now = clock.Now.AddDays(1);
            Assert.Equal("1 told", await TellBack(perDay: 2));

            // Nobody is asked for more than twenty a day, and a shop that switched it off isn't asked at all
            host.Context.ShopStockWatches.AddRange(Enumerable.Range(0, 20).Select(_ => new ShopStockWatch { ShopStockWatchId = Guid.NewGuid(), ShopVariantId = Guid.NewGuid(), Email = "many@example.com", CreatedAt = clock.Now }));
            host.Context.ShopSettings.Add(new ShopSetting { ShopSettingId = Guid.NewGuid() });
            await host.Context.SaveChangesAsync();
            await Watch("many@example.com");
            Assert.Equal(20, await host.Context.ShopStockWatches.CountAsync(w => w.Email == "many@example.com"));
            (await host.Context.ShopSettings.SingleAsync()).TellWhenBack = false;
            await host.Context.SaveChangesAsync();
            await Assert.ThrowsAsync<NotFoundException>(() => Watch("dee@example.com"));
            Assert.True((await host.OtherContext().PublishedShopAsync(default)).Items.All(i => i.Json.Contains("\"noTell\":true")));
        }

        [Fact]
        public async Task An_address_that_cant_be_reached_goes_behind_everyone_else_and_is_tried_again()
        {
            await Watch("bad@example.com");
            clock.Now = clock.Now.AddSeconds(1);
            await Watch("good@example.com");
            email.Setup(e => e.SendAsync(It.Is<OutgoingEmail>(m => m.To == "bad@example.com"), It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("refused"));
            await TellBack();
            clock.Now = clock.Now.AddMinutes(15);
            Assert.Equal("1 told", await TellBack());
            Assert.Equal("good@example.com", Assert.Single(sent).To);
            Assert.Equal("bad@example.com", (await host.Context.ShopStockWatches.SingleAsync(w => w.ToldAt == null)).Email);
        }

        private Task<ShopSalesReportModel> Sales(int from = 24, int to = 24) =>
            new GetShopSalesReportQueryHandler(host.OtherContext()).Handle(new(new DateOnly(2026, 12, from), new DateOnly(2026, 12, to)), default);

        [Fact]
        public async Task Sales_are_what_was_kept_less_discounts_at_the_cost_of_the_day_and_what_has_no_cost_is_said_apart()
        {
            (await host.Context.ShopVariants.SingleAsync(v => v.ShopVariantId == bouquetVariant)).CostCents = 1500;
            host.Context.ShopDiscounts.Add(new ShopDiscount { ShopDiscountId = Guid.NewGuid(), Code = "TEN", Value = 10 });
            await host.Context.SaveChangesAsync();
            // Two bouquets and three cards, $95 less 10%
            var lines = new[] { new ShopCartLineInput(bouquet, bouquetVariant, null, 2, null), new ShopCartLineInput(card, cardVariant, null, 3, null) };
            var placed = await Place(Cart(lines: lines, code: "TEN", expected: (await Quote(Cart(lines: lines, code: "TEN"))).TotalCents));
            Assert.Equal(0, (await Sales()).Orders);
            Pay();
            await Mine(placed.Token);
            // Its cost afterwards is no matter
            (await host.Context.ShopVariants.SingleAsync(v => v.ShopVariantId == bouquetVariant)).CostCents = 9999;
            await host.Context.SaveChangesAsync();

            var report = await Sales();
            Assert.Equal((1, 5, 8550L, 3000L, 4200L, 1350L), (report.Orders, report.Sold, report.SalesCents, report.CostCents, report.ProfitCents, report.NoCostSalesCents));
            Assert.Equal([("Garden bouquet", 2, 7200L, 3000L, 4200L), ("Greeting card", 3, 1350L, null, null)], report.Rows.Select(r => (r.Name, r.Sold, r.SalesCents, r.CostCents, r.ProfitCents)));

            await Refund(lines: await Out(1));
            await Refund(500, requestId: "refund-request-0002");
            report = await Sales();
            Assert.Equal((4, 4950L, 500L), (report.Sold, report.SalesCents, report.OtherRefundsCents));
            Assert.Equal(0, (await Sales(25, 26)).Sold);
            var file = await new DownloadShopSalesReportQueryHandler(host.OtherContext()).Handle(new(new(2026, 12, 1), new(2026, 12, 31)), default);
            Assert.Equal(("sales-2026-12-01-to-2026-12-31.csv", "Garden bouquet,,,1,36.00,15.00,21.00,"), (file.FileName, file.Text.Split("\r\n")[1]));
        }

        [Fact]
        public async Task What_is_not_selling_is_what_has_had_sixty_days_and_is_still_there()
        {
            Task<ShopIdleReportModel> Idle() => new GetShopIdleReportQueryHandler(host.OtherContext(), clock).Handle(new(), default);
            var item = await host.Context.ShopItems.Include(i => i.Variants).SingleAsync(i => i.ShopItemId == bouquet);
            (item.CreatedAt, item.Variants.Single().CostCents) = (clock.Now.AddDays(-59), 1500);
            await host.Context.SaveChangesAsync();
            Assert.Empty((await Idle()).Rows);
            item.CreatedAt = clock.Now.AddDays(-61);
            await host.Context.SaveChangesAsync();
            var report = await Idle();
            Assert.Equal((1, 4500L), (report.Things, report.TiedUpCents));
            Assert.Equal((3, null, 4500L), (report.Rows[0].Available, report.Rows[0].LastSold, report.Rows[0].TiedUpCents));
            await PaidOrder();
            Assert.Empty((await Idle()).Rows);
        }

        [Theory]
        [InlineData("America/New_York", 2026, 3, 8, 5)]
        [InlineData("America/New_York", 2026, 3, 9, 4)]
        [InlineData("America/New_York", 2026, 11, 1, 4)]
        [InlineData("America/New_York", 2026, 11, 2, 5)]
        public void A_day_begins_when_it_does_there(string zone, int year, int month, int day, int utcHour) =>
            Assert.Equal(new DateTimeOffset(year, month, day, utcHour, 0, 0, TimeSpan.Zero), ShopReports.Start(new(year, month, day), TimeZoneInfo.FindSystemTimeZoneById(zone)));
    }
}
