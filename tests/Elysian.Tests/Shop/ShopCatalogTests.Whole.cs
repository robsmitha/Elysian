using Elysian.Application.Exceptions;
using Elysian.Application.Features.Shop;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.Shop
{
    /// <summary>An item added whole, from the page that asks for everything at once; and its codes and costs</summary>
    public partial class ShopCatalogTests
    {
        private Task<ShopItemModel> AddWholeAsync(CreateShopItemCommand command) =>
            new CreateShopItemCommandHandler(host.Context, Reader()).Handle(command, CancellationToken.None);

        [Fact]
        public async Task An_item_is_added_whole_and_is_on_the_site_when_asked_for()
        {
            var (mill, quay) = (await LocationAsync(), await LocationAsync("Quay Road"));

            var item = await AddWholeAsync(new("Sourdough loaf", null, 800, Description: "Flour, water, salt.\n\n\n\nNothing else.", PhotoIds: [photoId],
                Counts: [new(mill, 12), new(quay, 0)], Barcode: "0 36000 29145-2", Sku: " LOAF ", OnSite: true));

            Assert.Equal((ShopItemStatuses.Active, true, true), (item.Status, item.OnSite, item.TracksStock));
            Assert.Equal([photoId], item.Photos.Select(p => p.Id));
            Assert.Equal(["Mill Street", "Quay Road"], item.Locations.Select(l => l.Name));
            var only = Assert.Single(item.Variants);
            Assert.Equal(("LOAF", "036000291452"), (only.Sku, only.Barcode));
            Assert.Equal([(mill, (int?)12), (quay, 0)], (await host.Context.ShopStock.OrderByDescending(s => s.Available).ToListAsync()).Select(s => (s.BusinessLocationId, s.Available)));
            Assert.Equal([(12, (int?)12, "counted"), (0, 0, "counted")],
                (await host.Context.ShopStockMoves.OrderByDescending(m => m.Quantity).ToListAsync()).Select(m => (m.Quantity, m.After, m.Reason)));
            Assert.Equal(["LOAF", "036000291452"], Assert.Single((await CatalogAsync()).Items).Codes);
        }

        [Fact]
        public async Task An_item_that_cant_be_added_whole_isnt_added_at_all()
        {
            var place = await LocationAsync();
            await Assert.ThrowsAsync<CustomValidationException>(() => AddWholeAsync(new("Loaf", OnSite: true)));
            await Assert.ThrowsAsync<ConflictException>(() => AddWholeAsync(new("Loaf", PhotoIds: [Guid.NewGuid()])));
            Assert.Equal(ShopCatalogs.NoSuchLocation,
                (await Assert.ThrowsAsync<ConflictException>(() => AddWholeAsync(new("Loaf", Counts: [new(place, 1), new(Guid.NewGuid(), 1)])))).Message);
            Assert.Empty(await host.Context.ShopItems.ToListAsync());
            Assert.Empty(await host.Context.ShopStock.ToListAsync());

            var rules = new CreateShopItemCommandValidator();
            Assert.True(rules.Validate(new CreateShopItemCommand("Loaf")).IsValid);
            Assert.False(rules.Validate(new CreateShopItemCommand("Loaf", Barcode: "036000291453")).IsValid);
            Assert.False(rules.Validate(new CreateShopItemCommand("Loaf", Counts: [new(place, -1)])).IsValid);
            Assert.False(rules.Validate(new CreateShopItemCommand("Loaf", Counts: [new(place, 1), new(place, 2)])).IsValid);
            Assert.False(rules.Validate(new CreateShopItemCommand("Loaf", Description: new string('a', 4001))).IsValid);
        }

        [Fact]
        public async Task A_combination_keeps_its_barcode_and_cost_and_neither_is_published()
        {
            var item = await CreateAsync("Sourdough loaf", priceCents: 800);
            var id = item.Variants[0].Id;
            var saved = (await VariantsAsync(item.Id, [new(id, null, "LOAF", Barcode: "04252614", CostCents: 212)])).Variants[0];
            // Eight digits that are only right as a short UPC are written out in full
            Assert.Equal((212L, "042100005264"), (saved.CostCents, saved.Barcode));

            await StatusAsync(item.Id, ShopItemStatuses.Active);
            Assert.All(edge.Items.Values.Concat(edge.Catalogs.Values), json => Assert.DoesNotContain("cost", json, StringComparison.OrdinalIgnoreCase));

            var rules = new SaveShopVariantsCommandValidator();
            Assert.Equal(ShopBarcodes.WrongDigit, Assert.Single(rules.Validate(new SaveShopVariantsCommand(item.Id, [new(id, null, null, Barcode: "4006381333932")])).Errors).ErrorMessage);
            Assert.False(rules.Validate(new SaveShopVariantsCommand(item.Id, [new(id, null, null, CostCents: -1)])).IsValid);
        }

        [Theory]
        [InlineData("036000291452", "036000291452")]
        [InlineData("4006381333931", "4006381333931")]
        [InlineData("96385074", "96385074")]
        [InlineData("10036000291459", "10036000291459")]
        [InlineData("04252614", "042100005264")]
        [InlineData(" 4006-3813 33931 ", "4006381333931")]
        public void A_barcode_is_kept_as_its_digits(string typed, string kept)
        {
            Assert.Null(ShopBarcodes.Problem(typed));
            Assert.Equal(kept, ShopBarcodes.Clean(typed));
        }

        [Theory]
        [InlineData("036000291453", ShopBarcodes.WrongDigit)]
        [InlineData("000000000000", ShopBarcodes.WrongDigit)]
        [InlineData("12345", ShopBarcodes.NotOne)]
        [InlineData("LOAF-01", ShopBarcodes.NotOne)]
        [InlineData("8.85E+11", ShopBarcodes.NotOne)]
        [InlineData("-", ShopBarcodes.NotOne)]
        public void What_isnt_a_barcode_is_refused_with_the_reason(string typed, string why)
        {
            Assert.Equal(why, ShopBarcodes.Problem(typed));
            Assert.Null(ShopBarcodes.Clean(typed));
        }

        [Fact]
        public void Zeros_a_spreadsheet_took_off_are_put_back_only_where_the_last_digit_proves_it()
        {
            Assert.Equal("036000291452", ShopBarcodes.WithZeros("36000291452"));
            Assert.Null(ShopBarcodes.WithZeros("36000291453"));
            Assert.Null(ShopBarcodes.WithZeros("291452"));
            Assert.Null(ShopBarcodes.Problem(""));
            Assert.Null(ShopBarcodes.Problem(null));
            Assert.Equal(ShopBarcodes.Key("036000291452"), ShopBarcodes.Key("0036000291452"));
        }
    }
}
