using System.Reflection;
using System.Text.Json;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Photos.Commands;
using Elysian.Application.Features.Shop;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Shop
{
    /// <summary>
    /// A shop's catalogue: headings, items, what a customer chooses between and what that makes buyable, and
    /// the documents the edge draws its pages from. Each site's own and nobody else's.
    /// </summary>
    public partial class ShopCatalogTests : IDisposable
    {
        private static readonly ElysianTenantInfo Site = TestHost.Tenant with { Platform = PlatformNames.Shop, Runtime = RuntimeNames.Cloud, TemplateKey = "counter", TemplateVersion = 1 };
        private const string LiveContent = """{"theme":{"palette":"paper","accent":null,"font":"sans"},"text":{"home.heading":"Hello"},"links":{},"categories":[]}""";

        private readonly TestHost host = new();
        private readonly PlatformContext platform;
        private readonly Edge edge = new();
        private readonly Guid photoId = Guid.NewGuid();
        private readonly Guid secondPhotoId = Guid.NewGuid();
        private readonly Guid unreadyPhotoId = Guid.NewGuid();

        public ShopCatalogTests()
        {
            platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            platform.Tenants.Add(Site with { });
            platform.SaveChanges();
            host.Context.SiteContentVersions.Add(new SiteContentVersion { Version = 1, Json = LiveContent, TemplateKey = "counter", TemplateVersion = 1 });
            host.Context.Photos.AddRange(ReadyPhoto(photoId, "A sourdough loaf"), ReadyPhoto(secondPhotoId, "The loaf, sliced"),
                new Photo { PhotoId = unreadyPhotoId, Category = ShopCatalogs.PhotoCategory, Status = PhotoStatus.Processing, OriginalBlobName = "o", OriginalFileName = "c.jpg" });
            host.Context.SaveChanges();
        }

        public void Dispose()
        {
            host.Dispose();
            platform.Dispose();
        }

        private static Photo ReadyPhoto(Guid id, string alt) => new()
        {
            PhotoId = id, Category = ShopCatalogs.PhotoCategory, Status = PhotoStatus.Ready, Version = 2, Width = 2400, Height = 1600, VariantWidths = [1600, 480, 960],
            AltText = alt, OriginalBlobName = "o", OriginalFileName = "a.jpg",
        };

        [Fact]
        public void Every_request_needs_the_shop_module_and_a_policy()
        {
            var requests = typeof(GetShopCatalogQuery).Assembly.GetTypes()
                .Where(t => t.Namespace == "Elysian.Application.Features.Shop"
                    && t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(MediatR.IRequest<>)))
                .ToList();

            Assert.NotEmpty(requests);
            // How a site books services is the services module's; everything else is the shop's
            Type[] services = [typeof(SaveShopLocationServicesCommand), typeof(SaveShopServiceSettingsCommand)];
            Assert.All(requests, r => Assert.Equal(services.Contains(r) ? ModuleNames.Services : ModuleNames.Shop, RequestModules.For(r)));
            // What a visitor to the shop's site asks with no account at all, and what the platform's own jobs run: named here, so a
            // new request that forgets its policy is not one of them by accident
            Type[] open =
            [
                typeof(GetShopQuoteQuery), typeof(CreateShopOrderCommand), typeof(GetShopOrderQuery), typeof(CancelShopOrderCommand),
                typeof(SettleShopOrdersCommand), typeof(CheckShopRefundsCommand), typeof(CheckShopDisputesCommand),
                typeof(RunShopImportCommand), typeof(TidyShopImportsCommand),
                typeof(GetShopItemNowQuery), typeof(RunShopDatesCommand), typeof(TellShopLowStockCommand),
                typeof(WatchShopStockCommand), typeof(StopShopStockWatchCommand), typeof(TellShopBackInStockCommand),
            ];
            Assert.All(open, r => Assert.Null(r.GetCustomAttribute<AuthorizeAttribute>()));
            Assert.All(requests.Except(open), r => Assert.NotNull(r.GetCustomAttribute<AuthorizeAttribute>()?.Policy));
        }

        [Fact]
        public async Task A_site_that_sells_nothing_publishes_what_it_always_did()
        {
            Assert.Same(LiveContent, PublishedCatalogs.WithCatalog(LiveContent, PublishedCatalog.None));
            Assert.Same(LiveContent, await host.Context.WithExtrasAsync(LiveContent, CancellationToken.None));

            // An item that is kept and not on the site changes nothing there either
            await CreateAsync("Sourdough loaf", priceCents: 800);
            Assert.Same(LiveContent, await host.Context.WithExtrasAsync(LiveContent, CancellationToken.None));
            Assert.Empty(edge.Calls);
        }

        [Fact]
        public async Task A_new_item_starts_hidden_with_one_way_to_buy_it_and_goes_on_the_site_when_shown()
        {
            var item = await CreateAsync("  Sourdough   loaf ", priceCents: 800);

            Assert.Equal(("Sourdough loaf", "sourdough-loaf", ShopItemStatuses.Hidden, 800L), (item.Name, item.Slug, item.Status, item.PriceCents));
            Assert.Equal((true, true, false, true), (item.Pickup, item.Delivery, item.Shipping, item.Taxable));
            var only = Assert.Single(item.Variants);
            Assert.Equal((string.Empty, string.Empty, (long?)null, false, false), (only.Key, only.Label, only.PriceCents, only.Hidden, only.SoldOut));
            Assert.Empty(edge.Calls);
            Assert.Equal("sourdough-loaf-2", (await CreateAsync("Sourdough Loaf")).Slug);

            var shown = await StatusAsync(item.Id, ShopItemStatuses.Active);
            Assert.True(shown.OnSite);
            // Its page first, then the list that names it, then the content that says there is a list
            Assert.Equal([$"item:{item.Id:N}", "catalog:2", "write:2", "point:2"], edge.Calls);

            var content = JsonDocument.Parse(edge.Written[2]).RootElement.GetProperty("catalog");
            Assert.Equal(1, content.GetProperty("items").GetInt32());
            var card = JsonDocument.Parse(edge.Catalogs[2]).RootElement.GetProperty("items")[0];
            Assert.Equal(("sourdough-loaf", 800L), (card.GetProperty("slug").GetString(), card.GetProperty("fromCents").GetInt64()));
            // What is not so is not written: one price, nothing sold out, goods, no photo
            Assert.False(card.TryGetProperty("varies", out _));
            Assert.False(card.TryGetProperty("soldOut", out _));
            Assert.False(card.TryGetProperty("kind", out _));
            Assert.False(card.TryGetProperty("photo", out _));
            var page = JsonDocument.Parse(edge.Items[(item.Id, card.GetProperty("rev").GetString()!)]).RootElement;
            Assert.Equal(only.Id, page.GetProperty("variants")[0].GetProperty("id").GetGuid());
            Assert.Equal("usd", page.GetProperty("currency").GetString());
        }

        [Fact]
        public async Task An_item_needs_a_price_before_it_goes_on_the_site()
        {
            var item = await CreateAsync("Sourdough loaf");

            Assert.Equal(ShopCatalogs.NeedsPrice, (await Assert.ThrowsAsync<ConflictException>(() => StatusAsync(item.Id, ShopItemStatuses.Active))).Message);

            await UpdateAsync(item.Id, new UpdateShopItemCommand(item.Id, "Sourdough loaf", null, null, null, null, 800));
            await StatusAsync(item.Id, ShopItemStatuses.Active);
            // And can't lose it while it is there
            Assert.Equal(ShopCatalogs.NeedsPrice, (await Assert.ThrowsAsync<ConflictException>(() =>
                UpdateAsync(item.Id, new UpdateShopItemCommand(item.Id, "Sourdough loaf", null, null, null, null, 0)))).Message);
        }

        [Fact]
        public async Task Saving_an_items_details_cleans_them_and_puts_them_on_its_page()
        {
            var bread = (await SaveCategoryAsync(new SaveShopCategoryCommand(null, " Bread ", null, "Baked  each\r\n\r\n\r\nmorning."))).Categories.Single();
            Assert.Equal(("Bread", "bread", "Baked  each\n\nmorning."), (bread.Name, bread.Slug, bread.Description));
            var item = await CreateAsync("Sourdough loaf", bread.Id, 800);
            await StatusAsync(item.Id, ShopItemStatuses.Active);
            edge.Calls.Clear();

            var saved = await UpdateAsync(item.Id, new UpdateShopItemCommand(item.Id, "Country  sourdough", "country-loaf", " A two-day loaf ",
                "Flour, water, salt.\r\n\r\n\r\nNothing else.", bread.Id, 900, Taxable: false, TracksStock: true, NoteLabel: " Sliced? ", NoteRequired: true,
                Pickup: true, Delivery: false, Shipping: false, PrepMinutes: 120));

            Assert.Equal(("Country sourdough", "country-loaf", "A two-day loaf", "Flour, water, salt.\n\nNothing else.", 900L),
                (saved.Name, saved.Slug, saved.Summary, saved.Description, saved.PriceCents));
            Assert.Equal((false, true, "Sliced?", true, false, 120), (saved.Taxable, saved.TracksStock, saved.NoteLabel, saved.NoteRequired, saved.Delivery, saved.PrepMinutes));

            var card = JsonDocument.Parse(edge.Catalogs[3]).RootElement.GetProperty("items")[0];
            Assert.Equal(("country-loaf", "bread", 900L), (card.GetProperty("slug").GetString(), card.GetProperty("category").GetString(), card.GetProperty("fromCents").GetInt64()));
            var page = JsonDocument.Parse(edge.Items[(item.Id, card.GetProperty("rev").GetString()!)]).RootElement;
            Assert.Equal(("Bread", "Sliced?", true), (page.GetProperty("categoryName").GetString(), page.GetProperty("note").GetProperty("label").GetString(), page.GetProperty("tracksStock").GetBoolean()));
            Assert.Equal((true, false, false), (page.GetProperty("pickup").GetBoolean(), page.GetProperty("delivery").GetBoolean(), page.GetProperty("shipping").GetBoolean()));
            Assert.Equal("bread", JsonDocument.Parse(edge.Catalogs[3]).RootElement.GetProperty("categories")[0].GetProperty("slug").GetString());
        }

        [Fact]
        public void An_items_details_are_checked_before_anything_is_saved()
        {
            var validator = new UpdateShopItemCommandValidator();
            UpdateShopItemCommand With(string? name = "Loaf", string? slug = null, long price = 800, bool pickup = true, bool delivery = true, bool shipping = false,
                string? note = null, bool required = false, int? prep = null) =>
                new(Guid.NewGuid(), name, slug, null, null, null, price, NoteLabel: note, NoteRequired: required, Pickup: pickup, Delivery: delivery, Shipping: shipping, PrepMinutes: prep);

            Assert.True(validator.Validate(With()).IsValid);
            Assert.False(validator.Validate(With(name: " ")).IsValid);
            Assert.False(validator.Validate(With(name: new string('a', ShopItem.MaxNameLength + 1))).IsValid);
            Assert.False(validator.Validate(With(slug: "Country Loaf")).IsValid);
            Assert.False(validator.Validate(With(price: -1)).IsValid);
            Assert.False(validator.Validate(With(price: ShopItem.MaxPriceCents + 1)).IsValid);
            Assert.False(validator.Validate(With(prep: -5)).IsValid);
            // Something nobody could get is not for sale: that is checked when it is saved, where it is known whether it is a service
            Assert.True(validator.Validate(With(pickup: false, delivery: false, shipping: true)).IsValid);
            // A required answer needs a question
            Assert.False(validator.Validate(With(required: true)).IsValid);
            Assert.True(validator.Validate(With(note: "Message on the cake", required: true)).IsValid);
        }

        [Fact]
        public async Task Choices_make_combinations_and_a_combination_keeps_its_price_while_it_can_still_be_made()
        {
            var item = await CreateAsync("Celebration cake", priceCents: 3000);
            var plain = item.Variants.Single().Id;

            var sized = await OptionsAsync(item.Id, [new("ignored-id", " Size ", [new(null, "6 inch"), new(null, "8 inch")])]);

            var size = Assert.Single(sized.Options);
            Assert.Equal("Size", size.Name);
            // An id is ours, never one a browser chose
            Assert.NotEqual("ignored-id", size.Id);
            Assert.Equal(["6 inch", "8 inch"], sized.Variants.Select(v => v.Label));
            Assert.DoesNotContain(sized.Variants, v => v.Id == plain);

            // The larger one costs more
            var large = sized.Variants[1];
            var priced = await VariantsAsync(item.Id, [new(large.Id, 4500, " CAKE-8 ")]);
            Assert.Equal(((long?)4500, "CAKE-8"), (priced.Variants[1].PriceCents, priced.Variants[1].Sku));

            // A second choice: every size in every flavour. None of the old combinations can still be made.
            var flavoured = await OptionsAsync(item.Id,
            [
                new(size.Id, "Size", [new(size.Values[0].Id, "6 inch"), new(size.Values[1].Id, "8 inch")]),
                new(null, "Flavour", [new(null, "Vanilla"), new(null, "Chocolate"), new(null, "Lemon")]),
            ]);
            Assert.Equal(6, flavoured.Variants.Count);
            Assert.Equal("6 inch, Vanilla", flavoured.Variants[0].Label);
            Assert.Equal("8 inch, Lemon", flavoured.Variants[5].Label);
            Assert.All(flavoured.Variants, v => Assert.Null(v.PriceCents));

            // Adding an option to a choice keeps every combination there was, prices and all
            var chocolate = flavoured.Variants.Single(v => v.Label == "8 inch, Chocolate");
            await VariantsAsync(item.Id, [new(chocolate.Id, 4800, null)]);
            var more = await OptionsAsync(item.Id,
            [
                new(size.Id, "Size", [new(size.Values[0].Id, "6 inch"), new(size.Values[1].Id, "8 inch"), new(null, "10 inch")]),
                new(flavoured.Options[1].Id, "Flavour", [.. flavoured.Options[1].Values.Select(v => new ShopOptionValueInput(v.Id, v.Name))]),
            ]);
            Assert.Equal(9, more.Variants.Count);
            var kept = more.Variants.Single(v => v.Label == "8 inch, Chocolate");
            Assert.Equal((chocolate.Id, (long?)4800), (kept.Id, kept.PriceCents));

            // Taking the choices away leaves one way to buy it again, and the rows that were are kept, marked gone, for orders that name them
            var back = await OptionsAsync(item.Id, []);
            Assert.Equal(string.Empty, Assert.Single(back.Variants).Key);
            Assert.Equal(1 + 2 + 6 + 3 + 1, await host.Context.ShopVariants.IgnoreQueryFilters().CountAsync(v => v.ShopItemId == item.Id));
        }

        [Theory]
        [InlineData(4, 1, "An item can have up to 3 choices, such as size and colour.")]
        [InlineData(1, 21, "Choice 1 can have up to 20 options.")]
        [InlineData(3, 5, "That makes 125 combinations, and an item can have up to 100. Remove an option or a choice.")]
        public void Choices_are_kept_to_what_a_page_and_a_person_can_hold(int groups, int values, string problem)
        {
            var typed = Enumerable.Range(1, groups).Select(g => new ShopOptionGroupInput(null, $"Choice {g}",
                [.. Enumerable.Range(1, values).Select(v => new ShopOptionValueInput(null, $"Option {v}"))])).ToList();

            Assert.Equal(problem, ShopOptions.Problem(typed));
            Assert.False(new SaveShopItemOptionsCommandValidator().Validate(new SaveShopItemOptionsCommand(Guid.NewGuid(), typed)).IsValid);
        }

        [Fact]
        public void Choices_and_extras_say_what_is_wrong_with_them()
        {
            Assert.Null(ShopOptions.Problem((IReadOnlyList<ShopOptionGroupInput>?)null));
            Assert.Equal("Give each choice a name, such as Size.", ShopOptions.Problem([new ShopOptionGroupInput(null, " ", [new(null, "S")])]));
            Assert.Equal("Add at least one option to Size, or remove it.", ShopOptions.Problem([new ShopOptionGroupInput(null, "Size", [])]));
            Assert.Equal("Give each option of Size a name.", ShopOptions.Problem([new ShopOptionGroupInput(null, "Size", [new(null, "")])]));
            Assert.Equal("Size has the same option twice.", ShopOptions.Problem([new ShopOptionGroupInput(null, "Size", [new(null, "Small"), new(null, "small")])]));
            Assert.Equal("Two choices have the same name.", ShopOptions.Problem([new ShopOptionGroupInput(null, "Size", [new(null, "S")]), new(null, "size", [new(null, "M")])]));

            Assert.Null(ShopOptions.Problem((IReadOnlyList<ShopAddOnGroupInput>?)null));
            Assert.Null(ShopOptions.Problem([new ShopAddOnGroupInput(null, "Add a card", 0, 1, [new(null, "Birthday card", 350), new(null, "No card", 0)])]));
            Assert.Equal("Give each set of extras a name, such as Add a card.", ShopOptions.Problem([new ShopAddOnGroupInput(null, null, 0, 1, [new(null, "Card", 350)])]));
            Assert.Equal("Add at least one extra to Cards, or remove it.", ShopOptions.Problem([new ShopAddOnGroupInput(null, "Cards", 0, 1, [])]));
            Assert.Equal("Cards has the same extra twice.", ShopOptions.Problem([new ShopAddOnGroupInput(null, "Cards", 0, 1, [new(null, "Card", 1), new(null, "card", 2)])]));
            Assert.Equal("An extra costs between nothing and $100,000.", ShopOptions.Problem([new ShopAddOnGroupInput(null, "Cards", 0, 1, [new(null, "Card", -1)])]));
            Assert.Equal("Cards: say how many a customer may choose, from none up to all 1.", ShopOptions.Problem([new ShopAddOnGroupInput(null, "Cards", 0, 2, [new(null, "Card", 1)])]));
            Assert.Equal("Cards: say how many a customer may choose, from none up to all 1.", ShopOptions.Problem([new ShopAddOnGroupInput(null, "Cards", 2, 1, [new(null, "Card", 1)])]));
        }

        [Fact]
        public async Task Extras_keep_their_ids_and_a_hidden_or_sold_out_combination_is_published_as_such()
        {
            var item = await CreateAsync("Bouquet", priceCents: 4000);
            var sized = await OptionsAsync(item.Id, [new(null, "Size", [new(null, "Standard"), new(null, "Grand"), new(null, "Tiny")])]);
            await VariantsAsync(item.Id,
            [
                new(sized.Variants[1].Id, 6500, null, SoldOut: true),
                new(sized.Variants[2].Id, 100, null, Hidden: true),
            ]);
            var extras = await AddOnsAsync(item.Id, [new(null, " Add a vase ", 0, 1, [new(null, "Glass vase", 1200), new(null, "Ceramic vase", 1800, SoldOut: true)])]);
            var vase = Assert.Single(extras.AddOns);
            var again = await AddOnsAsync(item.Id, [new(vase.Id, "Add a vase", 0, 1, [new(vase.Items[0].Id, "Glass vase", 1500), new(null, "Tin vase", 900)])]);
            Assert.Equal(vase.Id, again.AddOns[0].Id);
            Assert.Equal(vase.Items[0].Id, again.AddOns[0].Items[0].Id);
            Assert.NotEqual(vase.Items[1].Id, again.AddOns[0].Items[1].Id);

            await StatusAsync(item.Id, ShopItemStatuses.Active);
            var card = JsonDocument.Parse(edge.Catalogs[2]).RootElement.GetProperty("items")[0];
            // From the cheapest on offer: the hidden one at $1 is not on offer
            Assert.Equal((4000L, true), (card.GetProperty("fromCents").GetInt64(), card.GetProperty("varies").GetBoolean()));
            Assert.False(card.TryGetProperty("soldOut", out _));
            var page = JsonDocument.Parse(edge.Items[(item.Id, card.GetProperty("rev").GetString()!)]).RootElement;
            var variants = page.GetProperty("variants").EnumerateArray().ToList();
            Assert.Equal(2, variants.Count);
            Assert.False(variants[0].TryGetProperty("soldOut", out _));
            Assert.True(variants[1].GetProperty("soldOut").GetBoolean());
            Assert.Equal(1500, page.GetProperty("addOns")[0].GetProperty("items")[0].GetProperty("priceCents").GetInt64());

            // Hiding every combination of an item on the site is refused: hide the item
            Assert.Equal(ShopCatalogs.AllHidden, (await Assert.ThrowsAsync<ConflictException>(() =>
                VariantsAsync(item.Id, [.. again.Variants.Select(v => new ShopVariantInput(v.Id, null, null, Hidden: true))]))).Message);

            // The quick switch marks all of it sold out, and back
            var out_ = await SoldOutAsync(item.Id, true);
            Assert.True(out_.Items.Single().SoldOut);
            Assert.True(JsonDocument.Parse(edge.Catalogs[3]).RootElement.GetProperty("items")[0].GetProperty("soldOut").GetBoolean());
            Assert.False((await SoldOutAsync(item.Id, false)).Items.Single().SoldOut);
        }

        [Fact]
        public async Task An_items_page_is_written_only_when_it_changes()
        {
            var loaf = await CreateAsync("Sourdough loaf", priceCents: 800);
            var roll = await CreateAsync("Bread roll", priceCents: 150);
            await StatusAsync(loaf.Id, ShopItemStatuses.Active);
            await StatusAsync(roll.Id, ShopItemStatuses.Active);
            edge.Calls.Clear();

            // Changing one of two writes one page, and the list
            await UpdateAsync(roll.Id, new UpdateShopItemCommand(roll.Id, "Bread roll", null, null, null, null, 175));
            Assert.Equal([$"item:{roll.Id:N}", "catalog:4", "write:4", "point:4"], edge.Calls);

            // Saving the same again is no new version at all
            edge.Calls.Clear();
            await UpdateAsync(roll.Id, new UpdateShopItemCommand(roll.Id, "Bread roll", null, null, null, null, 175));
            Assert.Empty(edge.Calls);

            // The order of the list is the list's, not a page's
            await ReorderAsync([roll.Id, loaf.Id]);
            Assert.Equal(["catalog:5", "write:5", "point:5"], edge.Calls);
            Assert.Equal(["bread-roll", "sourdough-loaf"], JsonDocument.Parse(edge.Catalogs[5]).RootElement.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("slug").GetString()));
        }

        [Fact]
        public async Task A_hidden_heading_takes_its_items_off_the_site_and_a_deleted_one_leaves_them_under_none()
        {
            var bread = (await SaveCategoryAsync(new SaveShopCategoryCommand(null, "Bread", null, null))).Categories.Single();
            var cakes = (await SaveCategoryAsync(new SaveShopCategoryCommand(null, "Cakes", null, null))).Categories.Single(c => c.Name == "Cakes");
            var loaf = await CreateAsync("Sourdough loaf", bread.Id, 800);
            var cake = await CreateAsync("Lemon cake", cakes.Id, 3000);
            await StatusAsync(loaf.Id, ShopItemStatuses.Active);
            await StatusAsync(cake.Id, ShopItemStatuses.Active);

            var last = edge.Catalogs.Keys.Max();
            Assert.Equal(["bread", "cakes"], JsonDocument.Parse(edge.Catalogs[last]).RootElement.GetProperty("categories").EnumerateArray().Select(c => c.GetProperty("slug").GetString()));

            var catalog = await SaveCategoryAsync(new SaveShopCategoryCommand(cakes.Id, "Cakes", null, null, Hidden: true));
            Assert.Equal([1, 1], catalog.Categories.Select(c => c.Items));
            last = edge.Catalogs.Keys.Max();
            var published = JsonDocument.Parse(edge.Catalogs[last]).RootElement;
            Assert.Equal(["sourdough-loaf"], published.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("slug").GetString()));
            Assert.Equal(["bread"], published.GetProperty("categories").EnumerateArray().Select(c => c.GetProperty("slug").GetString()));

            // Deleted, its item is still for sale, under no heading
            await DeleteCategoryAsync(cakes.Id);
            last = edge.Catalogs.Keys.Max();
            var after = JsonDocument.Parse(edge.Catalogs[last]).RootElement.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("slug").GetString() == "lemon-cake");
            Assert.False(after.TryGetProperty("category", out _));
            Assert.Null((await GetAsync(cake.Id)).CategoryId);

            // A heading with nothing on the site under it has no page
            await StatusAsync(loaf.Id, ShopItemStatuses.Hidden);
            last = edge.Catalogs.Keys.Max();
            Assert.Empty(JsonDocument.Parse(edge.Catalogs[last]).RootElement.GetProperty("categories").EnumerateArray());

            // And when the last item leaves the site, the content stops saying there is a catalogue
            await StatusAsync(cake.Id, ShopItemStatuses.Hidden);
            Assert.False(JsonDocument.Parse(edge.Written[edge.Written.Keys.Max()]).RootElement.TryGetProperty("catalog", out _));
        }

        [Fact]
        public async Task An_item_shows_the_sites_own_photos_and_a_deleted_photo_leaves_its_page()
        {
            var item = await CreateAsync("Sourdough loaf", priceCents: 800);
            var withPhotos = await PhotosAsync(item.Id, [secondPhotoId, photoId, unreadyPhotoId]);
            Assert.Equal([secondPhotoId, photoId, unreadyPhotoId], withPhotos.Photos.Select(p => p.Id));
            await StatusAsync(item.Id, ShopItemStatuses.Active);

            var card = JsonDocument.Parse(edge.Catalogs[2]).RootElement.GetProperty("items")[0];
            Assert.Equal(secondPhotoId, card.GetProperty("photo").GetProperty("id").GetGuid());
            Assert.Equal([480, 960, 1600], card.GetProperty("photo").GetProperty("widths").EnumerateArray().Select(w => w.GetInt32()));
            // The one still being made is not on the page: a page never asks for a file that isn't there
            var page = JsonDocument.Parse(edge.Items[(item.Id, card.GetProperty("rev").GetString()!)]).RootElement;
            Assert.Equal([secondPhotoId, photoId], page.GetProperty("photos").EnumerateArray().Select(p => p.GetProperty("id").GetGuid()));

            // A photo that isn't this site's, or isn't there, is refused
            Assert.Equal(ShopCatalogs.NoSuchPhoto, (await Assert.ThrowsAsync<ConflictException>(() => PhotosAsync(item.Id, [Guid.NewGuid()]))).Message);
            Assert.False(new SetShopItemPhotosCommandValidator().Validate(new SetShopItemPhotosCommand(item.Id, [photoId, photoId])).IsValid);
            Assert.False(new SetShopItemPhotosCommandValidator().Validate(new SetShopItemPhotosCommand(item.Id, [.. Enumerable.Range(0, ShopItem.MaxPhotos + 1).Select(_ => Guid.NewGuid())])).IsValid);

            // Deleting a photo from the library takes it off the item, and the site is told before the file goes
            Assert.True(await host.Context.OnListedStayAsync([secondPhotoId], CancellationToken.None));
            var photo = await host.Context.Photos.SingleAsync(p => p.PhotoId == secondPhotoId);
            await host.Context.SoftDeletePhotosAsync([photo], CancellationToken.None);
            await host.Context.SaveChangesAsync();
            Assert.Equal([photoId, unreadyPhotoId], (await GetAsync(item.Id)).Photos.Select(p => p.Id));
        }

        [Fact]
        public async Task A_shop_holds_only_so_many_items_and_headings()
        {
            for (var i = 0; i < ShopItem.MaxPerSite; i++)
            {
                host.Context.ShopItems.Add(new ShopItem { ShopItemId = Guid.NewGuid(), Slug = $"i-{i}", Name = $"Item {i}", SortOrder = i });
            }
            for (var i = 0; i < ShopCategory.MaxPerSite; i++)
            {
                host.Context.ShopCategories.Add(new ShopCategory { ShopCategoryId = Guid.NewGuid(), Slug = $"c-{i}", Name = $"Heading {i}", SortOrder = i });
            }
            await host.Context.SaveChangesAsync();

            Assert.Equal(ShopCatalogs.TooManyItems, (await Assert.ThrowsAsync<ConflictException>(() => CreateAsync("One more"))).Message);
            Assert.Equal(ShopCatalogs.TooManyCategories, (await Assert.ThrowsAsync<ConflictException>(() => SaveCategoryAsync(new SaveShopCategoryCommand(null, "One more", null, null)))).Message);
        }

        [Fact]
        public async Task Two_things_cannot_share_an_address_and_a_deleted_item_gives_its_back()
        {
            var loaf = await CreateAsync("Sourdough loaf", priceCents: 800);
            var roll = await CreateAsync("Bread roll", priceCents: 150);

            Assert.Equal(ShopCatalogs.SlugTaken, (await Assert.ThrowsAsync<ConflictException>(() =>
                UpdateAsync(roll.Id, new UpdateShopItemCommand(roll.Id, "Bread roll", "sourdough-loaf", null, null, null, 150)))).Message);
            await SaveCategoryAsync(new SaveShopCategoryCommand(null, "Bread", "bread", null));
            Assert.Equal(ShopCatalogs.SlugTaken, (await Assert.ThrowsAsync<ConflictException>(() => SaveCategoryAsync(new SaveShopCategoryCommand(null, "More bread", "bread", null)))).Message);

            await StatusAsync(loaf.Id, ShopItemStatuses.Active);
            var left = await DeleteAsync(loaf.Id);
            Assert.Equal(["Bread roll"], left.Items.Select(i => i.Name));
            // Off the site with it
            Assert.False(JsonDocument.Parse(edge.Written[edge.Written.Keys.Max()]).RootElement.TryGetProperty("catalog", out _));
            Assert.Equal("sourdough-loaf", (await CreateAsync("Sourdough loaf")).Slug);
            await Assert.ThrowsAsync<NotFoundException>(() => GetAsync(loaf.Id));
        }

        [Fact]
        public async Task One_site_never_sees_changes_or_borrows_from_anothers_catalogue()
        {
            var bread = (await SaveCategoryAsync(new SaveShopCategoryCommand(null, "Bread", null, null))).Categories.Single();
            var mine = await CreateAsync("Sourdough loaf", bread.Id, 800);
            await PhotosAsync(mine.Id, [photoId]);
            await StatusAsync(mine.Id, ShopItemStatuses.Active);

            var (theirs, accessor) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Other", Platform = PlatformNames.Shop });
            var reader = new ShopCatalogReader(theirs, Storage(), accessor);

            var catalog = await reader.CatalogAsync(null, CancellationToken.None);
            Assert.Empty(catalog.Items);
            Assert.Empty(catalog.Categories);
            Assert.Empty((await theirs.PublishedShopAsync(CancellationToken.None)).Catalog.Items);
            Assert.Same(LiveContent, await theirs.WithExtrasAsync(LiveContent, CancellationToken.None));

            await Assert.ThrowsAsync<NotFoundException>(() => new GetShopItemQueryHandler(theirs, reader).Handle(new GetShopItemQuery(mine.Id), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new UpdateShopItemCommandHandler(theirs, reader)
                .Handle(new UpdateShopItemCommand(mine.Id, "Theirs now", null, null, null, null, 1), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new SaveShopItemOptionsCommandHandler(theirs, reader).Handle(new SaveShopItemOptionsCommand(mine.Id, []), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new SaveShopVariantsCommandHandler(theirs, reader)
                .Handle(new SaveShopVariantsCommand(mine.Id, [new(mine.Variants[0].Id, 1, null)]), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new SaveShopItemAddOnsCommandHandler(theirs, reader).Handle(new SaveShopItemAddOnsCommand(mine.Id, []), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new SetShopItemPhotosCommandHandler(theirs, reader).Handle(new SetShopItemPhotosCommand(mine.Id, []), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new SetShopItemStatusCommandHandler(theirs, reader)
                .Handle(new SetShopItemStatusCommand(mine.Id, ShopItemStatuses.Hidden), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new SetShopItemSoldOutCommandHandler(theirs, reader).Handle(new SetShopItemSoldOutCommand(mine.Id, true), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new DeleteShopItemCommandHandler(theirs, reader).Handle(new DeleteShopItemCommand(mine.Id), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new SaveShopCategoryCommandHandler(theirs, reader)
                .Handle(new SaveShopCategoryCommand(bread.Id, "Theirs now", null, null), CancellationToken.None));
            await Assert.ThrowsAsync<NotFoundException>(() => new DeleteShopCategoryCommandHandler(theirs, reader).Handle(new DeleteShopCategoryCommand(bread.Id), CancellationToken.None));

            // Their own item can't be filed under my heading, show my photo, or be priced through my combination
            await Assert.ThrowsAsync<ConflictException>(() => new CreateShopItemCommandHandler(theirs, reader).Handle(new CreateShopItemCommand("Loaf", bread.Id), CancellationToken.None));
            var own = await new CreateShopItemCommandHandler(theirs, reader).Handle(new CreateShopItemCommand("Sourdough loaf", null, 700), CancellationToken.None);
            Assert.Equal("sourdough-loaf", own.Slug);
            await Assert.ThrowsAsync<ConflictException>(() => new UpdateShopItemCommandHandler(theirs, reader)
                .Handle(new UpdateShopItemCommand(own.Id, "Loaf", null, null, null, bread.Id, 700), CancellationToken.None));
            await Assert.ThrowsAsync<ConflictException>(() => new SetShopItemPhotosCommandHandler(theirs, reader).Handle(new SetShopItemPhotosCommand(own.Id, [photoId]), CancellationToken.None));
            await Assert.ThrowsAsync<ConflictException>(() => new SaveShopVariantsCommandHandler(theirs, reader)
                .Handle(new SaveShopVariantsCommand(own.Id, [new(mine.Variants[0].Id, 1, null)]), CancellationToken.None));
            // Naming mine in a reorder of theirs moves nothing of mine
            await new ReorderShopItemsCommandHandler(theirs, reader).Handle(new ReorderShopItemsCommand([mine.Id, own.Id]), CancellationToken.None);

            var still = await GetAsync(mine.Id);
            Assert.Equal(("Sourdough loaf", 800L, ShopItemStatuses.Active, bread.Id), (still.Name, still.PriceCents, still.Status, still.CategoryId!.Value));
            Assert.Equal((long?)null, still.Variants.Single().PriceCents);
            Assert.Single((await CatalogAsync()).Items);
        }

        private static IPhotoStorage Storage()
        {
            var storage = new Mock<IPhotoStorage>();
            storage.Setup(s => s.GetPublicUrl(It.IsAny<string>())).Returns<string>(path => "https://img.example.com/" + path);
            return storage.Object;
        }

        private SiteExtrasPublisher Publisher()
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(Site));
            return new SiteExtrasPublisher(host.Context, platform, edge, accessor.Object, NullLogger<SiteExtrasPublisher>.Instance);
        }

        private ShopCatalogReader Reader() => new(host.Context, Storage(), host.TenantAccessor, Publisher());

        private Task<ShopCatalogModel> CatalogAsync() => new GetShopCatalogQueryHandler(Reader()).Handle(new GetShopCatalogQuery(), CancellationToken.None);

        private Task<ShopItemModel> GetAsync(Guid id) => new GetShopItemQueryHandler(host.Context, Reader()).Handle(new GetShopItemQuery(id), CancellationToken.None);

        private Task<ShopItemModel> CreateAsync(string name, Guid? categoryId = null, long priceCents = 0) =>
            new CreateShopItemCommandHandler(host.Context, Reader()).Handle(new CreateShopItemCommand(name, categoryId, priceCents), CancellationToken.None);

        private Task<ShopItemModel> UpdateAsync(Guid id, UpdateShopItemCommand command) =>
            new UpdateShopItemCommandHandler(host.Context, Reader()).Handle(command with { Id = id }, CancellationToken.None);

        private Task<ShopItemModel> OptionsAsync(Guid id, IReadOnlyList<ShopOptionGroupInput> groups) =>
            new SaveShopItemOptionsCommandHandler(host.Context, Reader()).Handle(new SaveShopItemOptionsCommand(id, groups), CancellationToken.None);

        private Task<ShopItemModel> VariantsAsync(Guid id, IReadOnlyList<ShopVariantInput> variants) =>
            new SaveShopVariantsCommandHandler(host.Context, Reader()).Handle(new SaveShopVariantsCommand(id, variants), CancellationToken.None);

        private Task<ShopItemModel> AddOnsAsync(Guid id, IReadOnlyList<ShopAddOnGroupInput> groups) =>
            new SaveShopItemAddOnsCommandHandler(host.Context, Reader()).Handle(new SaveShopItemAddOnsCommand(id, groups), CancellationToken.None);

        private Task<ShopItemModel> PhotosAsync(Guid id, IReadOnlyList<Guid> photoIds) =>
            new SetShopItemPhotosCommandHandler(host.Context, Reader()).Handle(new SetShopItemPhotosCommand(id, photoIds), CancellationToken.None);

        private Task<ShopItemModel> StatusAsync(Guid id, string status) =>
            new SetShopItemStatusCommandHandler(host.Context, Reader()).Handle(new SetShopItemStatusCommand(id, status), CancellationToken.None);

        private Task<ShopCatalogModel> SoldOutAsync(Guid id, bool soldOut) =>
            new SetShopItemSoldOutCommandHandler(host.Context, Reader()).Handle(new SetShopItemSoldOutCommand(id, soldOut), CancellationToken.None);

        private Task<ShopCatalogModel> ReorderAsync(IReadOnlyList<Guid> ids) =>
            new ReorderShopItemsCommandHandler(host.Context, Reader()).Handle(new ReorderShopItemsCommand(ids), CancellationToken.None);

        private Task<ShopCatalogModel> DeleteAsync(Guid id) =>
            new DeleteShopItemCommandHandler(host.Context, Reader()).Handle(new DeleteShopItemCommand(id), CancellationToken.None);

        private Task<ShopCatalogModel> SaveCategoryAsync(SaveShopCategoryCommand command) =>
            new SaveShopCategoryCommandHandler(host.Context, Reader()).Handle(command, CancellationToken.None);

        private Task<ShopCatalogModel> DeleteCategoryAsync(Guid id) =>
            new DeleteShopCategoryCommandHandler(host.Context, Reader()).Handle(new DeleteShopCategoryCommand(id), CancellationToken.None);

        private sealed class Edge : ISiteContentEdge
        {
            public List<string> Calls { get; } = [];
            public Dictionary<int, string> Written { get; } = [];
            public Dictionary<int, string> Catalogs { get; } = [];
            public Dictionary<(Guid Id, string Rev), string> Items { get; } = [];

            /// <summary>Nothing can be written</summary>
            public bool Down { get; set; }

            public Task WriteVersionAsync(string tenantIdentifier, int version, string templateKey, int templateVersion, string json, CancellationToken cancellationToken)
            {
                if (Down)
                {
                    throw new HttpRequestException("The edge is down");
                }
                Calls.Add($"write:{version}");
                Written[version] = json;
                return Task.CompletedTask;
            }

            public Task WriteCatalogAsync(string tenantIdentifier, int version, string json, CancellationToken cancellationToken)
            {
                Calls.Add($"catalog:{version}");
                Catalogs[version] = json;
                return Task.CompletedTask;
            }

            public Task WriteShopItemAsync(string tenantIdentifier, Guid itemId, string rev, string json, CancellationToken cancellationToken)
            {
                Calls.Add($"item:{itemId:N}");
                Items[(itemId, rev)] = json;
                return Task.CompletedTask;
            }

            public Task PointToVersionAsync(string tenantIdentifier, int version, CancellationToken cancellationToken)
            {
                Calls.Add($"point:{version}");
                return Task.CompletedTask;
            }
        }
    }
}
