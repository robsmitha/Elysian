using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Shop;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.Shop
{
    /// <summary>Sale prices, what an item does when it runs out, and what of either is published</summary>
    public partial class ShopCatalogTests
    {
        private static DateOnly Today() => DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("America/New_York")).DateTime);

        private async Task<ShopItemModel> SaleAsync(SaveShopItemSaleCommand command)
        {
            Assert.Empty(new SaveShopItemSaleCommandValidator().Validate(command).Errors);
            return await new SaveShopItemSaleCommandHandler(host.Context, Reader(), TimeProvider.System).Handle(command, CancellationToken.None);
        }

        private async Task<ShopItemModel> WhenOutAsync(SaveShopItemWhenOutCommand command)
        {
            Assert.Empty(new SaveShopItemWhenOutCommandValidator().Validate(command).Errors);
            return await new SaveShopItemWhenOutCommandHandler(host.Context, Reader(), TimeProvider.System).Handle(command, CancellationToken.None);
        }

        private Task<string> DatesAsync() => new RunShopDatesCommandHandler(host.Context, Reader(), TimeProvider.System).Handle(new RunShopDatesCommand(), CancellationToken.None);

        private JsonElement CardNow() => JsonDocument.Parse(edge.Catalogs[edge.Catalogs.Keys.Max()]).RootElement.GetProperty("items")[0];

        private JsonElement PageNow(Guid id) => JsonDocument.Parse(edge.Items[(id, CardNow().GetProperty("rev").GetString()!)]).RootElement;

        [Fact]
        public async Task An_item_with_no_sale_no_barcode_and_nothing_to_say_when_it_runs_out_publishes_only_what_it_always_did()
        {
            await LocationAsync();
            var item = await CreateAsync("Sourdough loaf", priceCents: 800);
            await UpdateAsync(item.Id, new(item.Id, "Sourdough loaf", null, null, null, null, 800, TracksStock: true));
            await StatusAsync(item.Id, ShopItemStatuses.Active);

            // Held to the names: a new one here means every item of every shop is written to the edge again
            Assert.Equal(["id", "slug", "name", "fromCents", "rev"], CardNow().EnumerateObject().Select(p => p.Name));
            Assert.Equal(["id", "slug", "name", "kind", "priceCents", "currency", "photos", "options", "variants", "addOns", "pickup", "delivery", "shipping", "tracksStock"],
                PageNow(item.Id).EnumerateObject().Select(p => p.Name));
            Assert.Equal(["id", "key", "priceCents"], PageNow(item.Id).GetProperty("variants")[0].EnumerateObject().Select(p => p.Name));
        }

        [Fact]
        public async Task A_sale_shows_the_old_price_and_the_new_and_a_combinations_own_price_has_its_own()
        {
            await LocationAsync();
            var item = await CreateAsync("T-shirt", priceCents: 2000);
            await StatusAsync(item.Id, ShopItemStatuses.Active);
            await SaleAsync(new(item.Id, 1500));

            Assert.Equal((1500L, 2000L, true), (CardNow().GetProperty("fromCents").GetInt64(), CardNow().GetProperty("wasCents").GetInt64(), CardNow().GetProperty("onSale").GetBoolean()));
            var variant = PageNow(item.Id).GetProperty("variants")[0];
            Assert.Equal((1500L, 2000L), (variant.GetProperty("priceCents").GetInt64(), variant.GetProperty("wasCents").GetInt64()));
            Assert.Equal(1500, (await CatalogAsync()).Items.Single().SaleFromCents);

            var sized = await OptionsAsync(item.Id, [new(null, "Size", [new(null, "Small"), new(null, "Large")])]);
            var (small, large) = (sized.Variants[0].Id, sized.Variants[1].Id);
            await VariantsAsync(item.Id, [new(small, null, null), new(large, 2400, null)]);
            // Large has its own price, so it is at that until it is given a sale price of its own
            Assert.False(PageNow(item.Id).GetProperty("variants")[1].TryGetProperty("wasCents", out _));
            Assert.False(CardNow().TryGetProperty("wasCents", out _));
            Assert.True(CardNow().GetProperty("onSale").GetBoolean());
            var both = await SaleAsync(new(item.Id, 1500, Variants: [new(large, 1800)]));
            Assert.Equal(1800, both.Variants[1].SalePriceCents);
            Assert.Equal((1800L, 2400L), (PageNow(item.Id).GetProperty("variants")[1].GetProperty("priceCents").GetInt64(), PageNow(item.Id).GetProperty("variants")[1].GetProperty("wasCents").GetInt64()));

            var over = await SaleAsync(new(item.Id, null, Variants: [new(large, null)]));
            Assert.Null(over.Sale);
            Assert.False(CardNow().TryGetProperty("onSale", out _));
        }

        [Fact]
        public async Task A_sale_price_has_to_be_less_and_its_days_have_to_make_sense()
        {
            await LocationAsync();
            var item = await CreateAsync("T-shirt", priceCents: 2000);
            await Refused(SaveShopItemSaleCommandHandler.NotLess, () => SaleAsync(new(item.Id, 2000)));
            await Refused(SaveShopItemSaleCommandHandler.Ended, () => SaleAsync(new(item.Id, 1000, EndsOn: Today().AddDays(-1))));
            Assert.NotEmpty(new SaveShopItemSaleCommandValidator().Validate(new SaveShopItemSaleCommand(item.Id, 1000, Today().AddDays(3), Today().AddDays(2))).Errors);
            Assert.NotEmpty(new SaveShopItemSaleCommandValidator().Validate(new SaveShopItemSaleCommand(item.Id, 0)).Errors);
            await Assert.ThrowsAsync<ConflictException>(() => SaleAsync(new(item.Id, 1000, Variants: [new(Guid.NewGuid(), 5)])));
        }

        [Fact]
        public async Task A_sale_begins_and_ends_on_its_days_on_the_page_and_in_the_cart_together()
        {
            await LocationAsync();
            var item = await CreateAsync("T-shirt", priceCents: 2000);
            await StatusAsync(item.Id, ShopItemStatuses.Active);
            var set = await SaleAsync(new(item.Id, 1500, Today().AddDays(2), Today().AddDays(4)));
            Assert.False(set.Sale!.On);
            Assert.Equal(2000, CardNow().GetProperty("fromCents").GetInt64());
            Assert.Equal("nothing to change", await DatesAsync());

            // Its first day comes
            var row = await host.Context.ShopItems.SingleAsync();
            row.SaleStartsOn = Today();
            await host.Context.SaveChangesAsync();
            await DatesAsync();
            Assert.True(row.SaleOn);
            Assert.Equal(1500, CardNow().GetProperty("fromCents").GetInt64());

            // And its last goes by
            (row.SaleStartsOn, row.SaleEndsOn) = (Today().AddDays(-5), Today().AddDays(-1));
            await host.Context.SaveChangesAsync();
            await DatesAsync();
            Assert.False(row.SaleOn);
            Assert.Equal(2000, CardNow().GetProperty("fromCents").GetInt64());
        }

        [Fact]
        public async Task When_the_site_cant_be_published_the_old_price_stays_and_the_next_run_puts_it_right()
        {
            await LocationAsync();
            var item = await CreateAsync("T-shirt", priceCents: 2000);
            await StatusAsync(item.Id, ShopItemStatuses.Active);
            await SaleAsync(new(item.Id, 1500, Today().AddDays(2)));
            var row = await host.Context.ShopItems.SingleAsync();
            row.SaleStartsOn = Today();
            await host.Context.SaveChangesAsync();
            var pointed = edge.Calls.Last(c => c.StartsWith("point"));

            edge.Down = true;
            await Assert.ThrowsAsync<InvalidOperationException>(DatesAsync);
            Assert.False((await host.OtherContext().ShopItems.SingleAsync()).SaleOn);
            Assert.Equal(pointed, edge.Calls.Last(c => c.StartsWith("point")));

            edge.Down = false;
            await DatesAsync();
            Assert.True((await host.OtherContext().ShopItems.SingleAsync()).SaleOn);
            Assert.NotEqual(pointed, edge.Calls.Last(c => c.StartsWith("point")));
            Assert.Equal(1500, CardNow().GetProperty("fromCents").GetInt64());
        }

        [Fact]
        public async Task What_an_item_does_when_it_runs_out_is_one_thing_and_its_page_says_it_once_none_are_left()
        {
            var mill = await LocationAsync();
            var item = await CreateAsync("Print", priceCents: 5000);
            await UpdateAsync(item.Id, new(item.Id, "Print", null, null, null, null, 5000, TracksStock: true));
            await StatusAsync(item.Id, ShopItemStatuses.Active);
            await ChangeStock(mill, new ShopStockChange(item.Variants[0].Id, ShopStockChanges.Count, 1));
            var day = Today().AddDays(30);

            var saved = await WhenOutAsync(new(item.Id, ShopWhenOut.Preorder, LeadDays: 4, AvailableOn: day, MostPastZero: 20, LowStockAt: 5));
            // The days of the other choice aren't kept
            Assert.Equal(new ShopItemWhenOutModel(ShopWhenOut.Preorder, null, day, 20, 5, null, null), saved.RunningOut);
            Assert.True((await CatalogAsync()).Items.Single().Low);
            // One is there: the page asks, and claims nothing
            Assert.True(PageNow(item.Id).GetProperty("asks").GetBoolean());
            Assert.False(PageNow(item.Id).TryGetProperty("preorderFrom", out _));

            await ChangeStock(mill, new ShopStockChange(item.Variants[0].Id, ShopStockChanges.Take, 1, Reason: ShopStockReasons.Damaged));
            await WhenOutAsync(new(item.Id, ShopWhenOut.Preorder, AvailableOn: day));
            Assert.Equal(day.ToString("yyyy-MM-dd"), PageNow(item.Id).GetProperty("preorderFrom").GetString());
            Assert.Equal(day.ToString("yyyy-MM-dd"), CardNow().GetProperty("preorderFrom").GetString());

            await WhenOutAsync(new(item.Id, ShopWhenOut.Continue, LeadDays: 5));
            Assert.True(PageNow(item.Id).GetProperty("backorder").GetBoolean());

            await Refused(SaveShopItemWhenOutCommandHandler.DayPassed, () => WhenOutAsync(new(item.Id, ShopWhenOut.Preorder, AvailableOn: Today())));
            Assert.NotEmpty(new SaveShopItemWhenOutCommandValidator().Validate(new SaveShopItemWhenOutCommand(item.Id, ShopWhenOut.Continue)).Errors);
            Assert.NotEmpty(new SaveShopItemWhenOutCommandValidator().Validate(new SaveShopItemWhenOutCommand(item.Id, ShopWhenOut.Preorder)).Errors);
            Assert.NotEmpty(new SaveShopItemWhenOutCommandValidator().Validate(new SaveShopItemWhenOutCommand(item.Id, "bogus")).Errors);
        }

        [Fact]
        public async Task A_preorder_whose_day_has_come_goes_back_to_stopping_at_nought()
        {
            await LocationAsync();
            var item = await CreateAsync("Print", priceCents: 5000);
            await StatusAsync(item.Id, ShopItemStatuses.Active);
            await WhenOutAsync(new(item.Id, ShopWhenOut.Preorder, AvailableOn: Today().AddDays(1)));
            Assert.Equal("nothing to change", await DatesAsync());
            var row = await host.Context.ShopItems.SingleAsync();
            row.AvailableOn = Today();
            await host.Context.SaveChangesAsync();
            await DatesAsync();
            Assert.Equal(ShopWhenOut.Stop, row.WhenOut);
        }

        [Fact]
        public async Task Saying_how_few_are_left_is_the_shops_choice_and_puts_its_counted_items_on_the_site_again()
        {
            await LocationAsync();
            var item = await CreateAsync("Print", priceCents: 5000);
            await UpdateAsync(item.Id, new(item.Id, "Print", null, null, null, null, 5000, TracksStock: true));
            await StatusAsync(item.Id, ShopItemStatuses.Active);
            Task<ShopOrderingModel> Save(int? at, bool few) => new SaveShopStockSettingsCommandHandler(host.Context, Ordering()).Handle(new SaveShopStockSettingsCommand(at, few), CancellationToken.None);

            edge.Calls.Clear();
            var saved = await Save(4, false);
            Assert.Equal((4, false), (saved.Site.LowStockAt, saved.Site.ShowFewLeft));
            Assert.Empty(edge.Calls);
            await Save(4, true);
            Assert.True(PageNow(item.Id).GetProperty("asks").GetBoolean());
            // The other settings of the page leave these alone
            var site = await SaveSiteAsync(new SaveShopSiteSettingsCommand(true, false, false, false, false, false, 0, null, null, 0));
            Assert.Equal((4, true), (site.Site.LowStockAt, site.Site.ShowFewLeft));
        }
    }
}
