using Elysian.Application.Exceptions;
using Elysian.Application.Features.Shop;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.Shop
{
    /// <summary>One thing done to many items at once, and undone; and the items as a file</summary>
    public partial class ShopCatalogTests
    {
        private Task<ShopBulkResult> BulkAsync(BulkShopItemsCommand command) => new BulkShopItemsCommandHandler(host.Context, Reader()).Handle(command, CancellationToken.None);

        private Task<ShopBulkResult> UndoAsync(ShopBulkResult done) => new UndoShopItemsCommandHandler(host.Context, Reader()).Handle(new UndoShopItemsCommand(done.Undo), CancellationToken.None);

        private Task<ShopItemsFile> FileAsync(params Guid[] ids) => new DownloadShopItemsQueryHandler(host.Context, Reader()).Handle(new DownloadShopItemsQuery(ids), CancellationToken.None);

        [Fact]
        public async Task Many_items_go_on_the_site_with_one_publish_and_those_that_cant_are_named_with_why()
        {
            var (loaf, roll, card) = (await CreateAsync("Loaf", priceCents: 800), await CreateAsync("Roll", priceCents: 100), await CreateAsync("Gift card"));

            var done = await BulkAsync(new([loaf.Id, roll.Id, card.Id, Guid.NewGuid()], ShopBulkActions.Show));

            Assert.Equal(2, done.Changed);
            Assert.Equal((card.Id, "Gift card", ShopCatalogs.NeedsPrice), done.Skipped.Select(s => (s.Id, s.Name, s.Reason)).Single());
            Assert.Equal([ShopItemStatuses.Active, ShopItemStatuses.Active, ShopItemStatuses.Hidden], done.Catalog!.Items.Select(i => i.Status));
            Assert.True(done.Catalog.OnSite);
            Assert.Single(edge.Calls, c => c.StartsWith("point:"));

            // Doing it again changes nothing, publishes nothing and has nothing to undo
            var again = await BulkAsync(new([loaf.Id, roll.Id], ShopBulkActions.Show));
            Assert.Equal((0, 0, 0), (again.Changed, again.Skipped.Count, again.Undo.Count));
            Assert.Single(edge.Calls, c => c.StartsWith("point:"));

            var undone = await UndoAsync(done);
            Assert.Equal(2, undone.Changed);
            Assert.All(undone.Catalog!.Items, i => Assert.Equal(ShopItemStatuses.Hidden, i.Status));
        }

        [Fact]
        public async Task Prices_change_together_with_each_combinations_own_after_being_shown_first()
        {
            var cake = await CreateAsync("Cake", priceCents: 3000);
            var sized = await OptionsAsync(cake.Id, [new(null, "Size", [new(null, "Small"), new(null, "Large")])]);
            await VariantsAsync(cake.Id, [new(sized.Variants[1].Id, 4555, null)]);
            var (loaf, card) = (await CreateAsync("Loaf", priceCents: 800), await CreateAsync("Gift card"));
            Guid[] all = [cake.Id, loaf.Id, card.Id];

            var ahead = await BulkAsync(new(all, ShopBulkActions.Price, PriceHow: ShopPriceChanges.Percent, PriceBy: 1000, Preview: true));
            Assert.Equal([("Cake", "", 3000L, 3300L), ("Cake", "Large", 4555, 5011), ("Loaf", "", 800, 880)], ahead.Prices.Select(p => (p.Name, p.Label, p.FromCents, p.ToCents)));
            Assert.Equal((2, 3, ShopBulk.NoPriceYet), (ahead.Changed, ahead.PricesTotal, ahead.Skipped.Single().Reason));
            Assert.Null(ahead.Catalog);
            Assert.Empty(ahead.Undo);
            await host.Context.SaveChangesAsync();
            Assert.Equal(3000, (await GetAsync(cake.Id)).PriceCents);

            var done = await BulkAsync(new(all, ShopBulkActions.Price, PriceHow: ShopPriceChanges.Percent, PriceBy: 1000));
            Assert.Equal((3300L, 5011L), ((await GetAsync(cake.Id)).PriceCents, (await GetAsync(cake.Id)).Variants[1].PriceCents!.Value));
            await UndoAsync(done);
            Assert.Equal((3000L, 4555L, 800L), ((await GetAsync(cake.Id)).PriceCents, (await GetAsync(cake.Id)).Variants[1].PriceCents!.Value, (await GetAsync(loaf.Id)).PriceCents));

            // One that would cost less than nothing is left alone, and so is all of it
            var less = await BulkAsync(new(all, ShopBulkActions.Price, PriceHow: ShopPriceChanges.Amount, PriceBy: -1000));
            Assert.Equal([("Loaf", ShopBulk.BelowNothing), ("Gift card", ShopBulk.NoPriceYet)], less.Skipped.Select(s => (s.Name, s.Reason)));
            Assert.Equal(2000, (await GetAsync(cake.Id)).PriceCents);

            // Set to one price, a combination has none of its own any more
            await BulkAsync(new(all, ShopBulkActions.Price, PriceHow: ShopPriceChanges.Set, PriceBy: 500));
            Assert.All((await CatalogAsync()).Items, i => Assert.Equal((500L, false), (i.FromCents, i.Varies)));
        }

        [Fact]
        public async Task An_item_on_the_site_keeps_a_price_and_every_thing_sold_keeps_a_way_to_get_it()
        {
            var loaf = await CreateAsync("Loaf", priceCents: 800);
            await StatusAsync(loaf.Id, ShopItemStatuses.Active);
            Assert.Equal(ShopCatalogs.NeedsPrice, (await BulkAsync(new([loaf.Id], ShopBulkActions.Price, PriceHow: ShopPriceChanges.Set, PriceBy: 0))).Skipped.Single().Reason);

            Assert.Equal(1, (await BulkAsync(new([loaf.Id], ShopBulkActions.Pickup))).Changed);
            var none = await BulkAsync(new([loaf.Id], ShopBulkActions.Delivery));
            Assert.Equal((0, ShopCatalogs.NeedsWay), (none.Changed, none.Skipped.Single().Reason));
            Assert.Equal((false, true), ((await GetAsync(loaf.Id)).Pickup, (await GetAsync(loaf.Id)).Delivery));
        }

        [Fact]
        public async Task The_other_actions_change_what_they_say_and_are_undone()
        {
            var bread = (await SaveCategoryAsync(new(null, "Bread", null, null))).Categories.Single();
            var loaf = await CreateAsync("Loaf", priceCents: 800);
            var before = await GetAsync(loaf.Id);
            foreach (var (command, changed) in new (BulkShopItemsCommand, Func<ShopItemModel, bool>)[]
            {
                (new([loaf.Id], ShopBulkActions.SoldOut), i => i.Variants[0].SoldOut),
                (new([loaf.Id], ShopBulkActions.Category, CategoryId: bread.Id), i => i.CategoryId == bread.Id),
                (new([loaf.Id], ShopBulkActions.Shipping, On: true), i => i.Shipping),
                (new([loaf.Id], ShopBulkActions.Tax, On: false), i => !i.Taxable),
            })
            {
                var done = await BulkAsync(command);
                Assert.Equal(1, done.Changed);
                Assert.True(changed(await GetAsync(loaf.Id)), command.Action);
                Assert.Equal(1, (await UndoAsync(done)).Changed);
                Assert.False(changed(await GetAsync(loaf.Id)), command.Action);
            }
            var after = await GetAsync(loaf.Id);
            Assert.Equal((before.Status, before.CategoryId, before.PriceCents, before.Shipping), (after.Status, after.CategoryId, after.PriceCents, after.Shipping));
            await Assert.ThrowsAsync<ConflictException>(() => BulkAsync(new([loaf.Id], ShopBulkActions.Category, CategoryId: Guid.NewGuid())));
        }

        [Fact]
        public async Task Deleted_items_come_back_whole_unless_something_was_changed_since()
        {
            var cake = await CreateAsync("Cake", priceCents: 3000);
            await OptionsAsync(cake.Id, [new(null, "Size", [new(null, "Small"), new(null, "Large")])]);
            // A size taken away before stays away
            var sized = await GetAsync(cake.Id);
            await OptionsAsync(cake.Id, [new(sized.Options[0].Id, "Size", [new(sized.Options[0].Values[0].Id, "Small")])]);
            await PhotosAsync(cake.Id, [secondPhotoId, photoId]);
            await StatusAsync(cake.Id, ShopItemStatuses.Active);

            var done = await BulkAsync(new([cake.Id], ShopBulkActions.Delete));
            Assert.Empty(done.Catalog!.Items);
            var other = await CreateAsync("Cake", priceCents: 100);
            Assert.Equal("cake", other.Slug);

            var undone = await UndoAsync(done);
            Assert.Equal((1, 2), (undone.Changed, undone.Catalog!.Items.Count));
            var back = await GetAsync(cake.Id);
            Assert.Equal(("cake-2", ShopItemStatuses.Active, 3000L), (back.Slug, back.Status, back.PriceCents));
            Assert.Equal(["Small"], back.Variants.Select(v => v.Label));
            Assert.Equal([secondPhotoId, photoId], back.Photos.Select(p => p.Id));

            // Undone once, it isn't undone twice; and what somebody changed meanwhile is theirs
            Assert.Equal(ShopBulk.ChangedSince, (await UndoAsync(done)).Skipped.Single().Reason);
            var hidden = await BulkAsync(new([cake.Id, other.Id], ShopBulkActions.Price, PriceHow: ShopPriceChanges.Amount, PriceBy: 100));
            await UpdateAsync(cake.Id, new(cake.Id, "Wedding cake", null, null, null, null, 9900));
            var partly = await UndoAsync(hidden);
            Assert.Equal((1, "Wedding cake", ShopBulk.ChangedSince), (partly.Changed, partly.Skipped.Single().Name, partly.Skipped.Single().Reason));
            Assert.Equal((9900L, 100L), ((await GetAsync(cake.Id)).PriceCents, (await GetAsync(other.Id)).PriceCents));
        }

        [Fact]
        public void A_bulk_change_and_its_undo_are_checked_before_anything_is_touched()
        {
            var rules = new BulkShopItemsCommandValidator();
            Guid[] one = [Guid.NewGuid()];
            Assert.True(rules.Validate(new BulkShopItemsCommand(one, ShopBulkActions.Hide)).IsValid);
            Assert.False(rules.Validate(new BulkShopItemsCommand([], ShopBulkActions.Hide)).IsValid);
            Assert.False(rules.Validate(new BulkShopItemsCommand([.. Enumerable.Range(0, 501).Select(_ => Guid.NewGuid())], ShopBulkActions.Hide)).IsValid);
            Assert.False(rules.Validate(new BulkShopItemsCommand(one, "burn")).IsValid);
            Assert.False(rules.Validate(new BulkShopItemsCommand(one, ShopBulkActions.Price)).IsValid);
            Assert.False(rules.Validate(new BulkShopItemsCommand(one, ShopBulkActions.Price, PriceHow: ShopPriceChanges.Set, PriceBy: -1)).IsValid);
            Assert.False(rules.Validate(new BulkShopItemsCommand(one, ShopBulkActions.Price, PriceHow: ShopPriceChanges.Percent, PriceBy: -10_001)).IsValid);

            var undo = new UndoShopItemsCommandValidator();
            var was = new ShopItemWas(one[0], DateTimeOffset.UtcNow, ShopItemStatuses.Active, null, 800, true, true, true, false, []);
            Assert.True(undo.Validate(new UndoShopItemsCommand([was])).IsValid);
            Assert.False(undo.Validate(new UndoShopItemsCommand([was with { PriceCents = -1 }])).IsValid);
            Assert.False(undo.Validate(new UndoShopItemsCommand([was with { Status = "gone" }])).IsValid);
            Assert.False(undo.Validate(new UndoShopItemsCommand([was, was])).IsValid);
        }

        [Fact]
        public async Task Who_items_are_bought_from_is_said_for_many_at_once_put_back_and_brought_in_by_a_file()
        {
            var tea = await CreateAsync("Tea", priceCents: 500);
            await StatusAsync(tea.Id, ShopItemStatuses.Active);
            var supplier = Assert.Single(await new SaveShopSupplierCommandHandler(host.Context).Handle(new(null, "Leaf Ltd", null, null, 3, null, null), default));
            var published = edge.Calls.Count;

            var done = await new BulkShopItemsCommandHandler(host.Context, Reader()).Handle(new([tea.Id], ShopBulkActions.Supplier, SupplierId: supplier.Id), default);
            Assert.Equal((1, published), (done.Changed, edge.Calls.Count));
            var item = await new SaveShopItemSupplierCommandHandler(host.Context, Reader()).Handle(new(tea.Id, supplier.Id, [new(tea.Variants[0].Id, " L-7 ")]), default);
            Assert.Equal((supplier.Id, "L-7"), (item.SupplierId, item.Variants[0].SupplierCode));
            Assert.Contains(",Leaf Ltd,L-7,", (await FileAsync()).Text);
            await Assert.ThrowsAsync<ConflictException>(() => new BulkShopItemsCommandHandler(host.Context, Reader()).Handle(new([tea.Id], ShopBulkActions.Supplier, SupplierId: Guid.NewGuid()), default));

            var off = await new BulkShopItemsCommandHandler(host.Context, Reader()).Handle(new([tea.Id], ShopBulkActions.Supplier), default);
            Assert.Null((await host.Context.ShopItems.AsNoTracking().SingleAsync()).ShopSupplierId);
            await new UndoShopItemsCommandHandler(host.Context, Reader()).Handle(new(off.Undo), default);
            Assert.Equal(supplier.Id, (await host.Context.ShopItems.AsNoTracking().SingleAsync()).ShopSupplierId);

            // A file names one the shop has and one it doesn't
            await StartAsync(await ReadFileAsync("Item,Price,Vendor,Vendor code\nJam,4,leaf ltd,J1\nHoney,6,Bee & Co,H1\nWax,6,Bee & Co,\n"));
            await RunAsync();
            Assert.Equal([("Bee & Co", 2), ("Leaf Ltd", 2)], (await host.OtherContext().ShopSuppliersAsync(default)).Select(s => (s.Name, s.Items)));
            Assert.Equal("H1", (await host.OtherContext().ShopVariants.Include(v => v.Item).SingleAsync(v => v.Item.Name == "Honey")).SupplierCode);
        }

        [Fact]
        public async Task Items_are_downloaded_in_our_own_layout_with_nothing_a_spreadsheet_would_run()
        {
            var place = await LocationAsync();
            await AddWholeAsync(new("=Loaf, large", null, 800, Description: "Flour.\n\nWater.", PhotoIds: [photoId], Counts: [new(place, 12)], Barcode: "036000291452", Sku: "LOAF"));
            var cake = await CreateAsync("Cake", (await SaveCategoryAsync(new(null, "Cakes", null, null))).Categories.Single().Id, 3000);
            var sized = await OptionsAsync(cake.Id, [new(null, "Size", [new(null, "Small"), new(null, "Large")])]);
            await VariantsAsync(cake.Id, [new(sized.Variants[1].Id, 4500, null, CostCents: 1250)]);

            var file = await FileAsync();
            Assert.Matches(@"^items-\d{4}-\d\d-\d\d\.csv$", file.FileName);
            Assert.StartsWith("Item,Category,Price,Sale price,Description,Line under its name,Choice 1,Option 1,Choice 2,Option 2,Choice 3,Option 3,SKU,Barcode,Cost,Supplier,Supplier's code,How many,Photo addresses,", file.Text);
            Assert.Contains("\"'=Loaf, large\",,8.00,,\"Flour.\n\nWater.\",,,,,,,,LOAF,036000291452,,,,12,https://img.example.com/", file.Text);
            Assert.Contains("\r\nCake,Cakes,30.00,,,,Size,Small,", file.Text);
            // The item's own words are on the first of its rows only
            Assert.Contains("\r\nCake,,45.00,,,,Size,Large,,,,,,,12.50,,,,,,,,,,cake\r\n", file.Text);

            Assert.DoesNotContain("Cake", (await FileAsync((await CatalogAsync()).Items[0].Id)).Text);
            Assert.Contains("How many at Mill Street,How many at Quay Road", ShopItemFiles.Row(ShopItemFiles.Columns(["Mill Street", "Quay Road"])));
        }
    }
}
