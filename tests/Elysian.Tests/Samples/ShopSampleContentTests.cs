using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Business;
using Elysian.Application.Features.Placements;
using Elysian.Application.Features.Samples;
using Elysian.Application.Features.Shop;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Samples
{
    /// <summary>
    /// A local business's samples: wording, photos in its reserved spots, a made-up location, and (for a site
    /// that takes orders) made-up things for sale. The edge draws the made-up location and items for as long
    /// as the site shows none of its owner's; nothing is stored for either.
    /// </summary>
    public sealed class ShopSampleContentTests : IDisposable
    {
        private const string Schema = """
            {
              "key": "counter", "version": 1, "platform": "shop", "name": "Counter", "allowCustomAccent": true,
              "palettes": [ { "key": "paper", "name": "Paper", "background": "#ffffff", "surface": "#f3f5f7", "text": "#16181d", "muted": "#4a5160", "accent": "#1f5f4f", "onAccent": "#ffffff" } ],
              "fonts": [ { "key": "sans", "name": "Modern sans" } ],
              "fields": [
                { "key": "site.name", "label": "Name", "group": "Site", "maxLength": 60 },
                { "key": "site.location", "label": "Where", "group": "Home", "maxLength": 60 },
                { "key": "home.heading", "label": "Heading", "group": "Home", "maxLength": 90, "required": true, "default": "Welcome" },
                { "key": "about.heading", "label": "Heading", "group": "About", "maxLength": 60, "default": "About us" }
              ],
              "links": [ "instagram" ],
              "categories": [ { "slug": "products", "name": "Products" } ]
            }
            """;

        private const string Manifest = """
            {
              "version": 1,
              "site": { "name": "", "publicUrl": "" },
              "categories": [ { "slug": "products", "name": "Products", "hasGallery": false, "hasStories": false } ],
              "pages": [ { "key": "home", "name": "Home", "path": "/" }, { "key": "site", "name": "Whole site", "path": "/" } ],
              "spots": [ { "key": "home-hero", "label": "Hero", "page": "home" }, { "key": "site-default", "label": "Fallback", "page": "site" } ],
              "placements": {
                "recipeVersion": 1, "siteDefaultKey": "site-default",
                "slots": [ { "key": "home-hero", "name": "ct-home-hero", "ratio": 1.5, "widths": [640], "alt": "Our shop" } ]
              }
            }
            """;

        // As templates/shop/shared/samples/content.json in the host is shaped: what a location or an item has besides its name is the edge's to read
        private const string Content = """
            {
              "text": { "home.heading": [ "Fresh bread in {city}", "Fresh bread, baked every morning" ], "about.heading": [ "Hi, I'm {firstName}", "Hello, and welcome" ] },
              "locations": [ { "slug": "main-street", "name": "Main Street", "line1": "12 Main St", "hours": [ { "day": 1, "open": "07:00", "close": "15:00" } ] } ],
              "items": [
                { "slug": "sourdough-loaf", "name": "Sourdough loaf", "priceCents": 800, "category": "bread" },
                { "slug": "lemon-cake", "name": "Lemon cake", "priceCents": 3200, "category": "cakes" }
              ]
            }
            """;

        private const string Specialties = """
            { "default": "shop", "specialties": { "shop": { "name": "A local shop", "categories": [], "heroWide": "shop-hero" } }, "templates": {} }
            """;

        private const string Photos = """
            { "photos": { "shop-hero": { "version": 1, "width": 3200, "height": 2133, "alt": "A bakery counter", "shapes": { "1500": [ 640 ] } } } }
            """;

        private static readonly SiteTemplateCatalog Templates = SiteTemplateCatalog.FromFiles([(Schema, Manifest)]);
        private static readonly SampleContentCatalog Shop = SampleContentCatalog.FromShopJson(Content, Specialties, Photos);
        private static readonly SampleContentCatalog Catalog = StaySampleContentTests.Catalog.With(PlatformNames.Shop, Shop);
        private static readonly SampleAsk Ask = new(null, "Maya", "Pine Lake");

        private readonly TestHost host = new();
        private readonly PlatformContext platform;
        private readonly ElysianTenantInfo tenant = TestHost.Tenant with { Name = "Pine Lake Bakery", Platform = PlatformNames.Shop, Runtime = RuntimeNames.Cloud, TemplateKey = "counter", TemplateVersion = 1 };
        private readonly Store store = new();

        public ShopSampleContentTests()
        {
            platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            platform.Tenants.Add(tenant with { });
            platform.TenantDomains.Add(PlatformContext.Stamp(new TenantDomain { TenantId = tenant.Id!, Host = "bakery.example.com", Kind = TenantDomainKinds.Subdomain, Status = TenantDomainStatuses.Active, IsPrimary = true }, "t", DateTimeOffset.UtcNow));
            platform.SaveChanges();
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        private void TakeOrders()
        {
            platform.TenantModules.Add(PlatformContext.Stamp(new TenantModule { TenantId = tenant.Id!, ModuleKey = ModuleNames.Shop, Status = TenantModuleStatus.Active }, "seed", DateTimeOffset.UtcNow));
            platform.SaveChanges();
        }

        [Fact]
        public void A_shop_set_is_wording_a_location_and_things_for_sale()
        {
            Assert.True(Shop.HasContent);
            Assert.Equal(["main-street"], Shop.Places.Select(p => p.Slug));
            Assert.Equal(["sourdough-loaf", "lemon-cake"], Shop.Items.Select(p => p.Slug));
            Assert.Equal("shop", Shop.DefaultSpecialty);
            Assert.Equal("Fresh bread in Pine Lake", Shop.WordsFor("shop", new SamplePerson(City: "Pine Lake"))["home.heading"]);
            Assert.Same(Shop, Catalog.Of(PlatformNames.Shop));
            // Nobody else's set has things for sale
            Assert.Empty(Catalog.Items);
            Assert.Empty(Catalog.Of(PlatformNames.Stays).Items);
        }

        [Theory]
        [InlineData("\"slug\": \"main-street\"", "\"slug\": \"Main Street\"")]
        [InlineData("\"slug\": \"lemon-cake\"", "\"slug\": \"sourdough-loaf\"")]
        [InlineData("\"name\": \"Lemon cake\"", "\"name\": \" \"")]
        [InlineData("\"locations\": [", "\"elsewhere\": [")]
        public void A_shop_set_that_could_not_be_drawn_is_refused_when_the_host_starts(string find, string replace)
        {
            Assert.Contains(find, Content);
            Assert.Throws<InvalidOperationException>(() => SampleContentCatalog.FromShopJson(Content.Replace(find, replace), Specialties, Photos));
        }

        [Fact]
        public async Task A_site_that_is_only_a_website_shows_the_made_up_location_and_nothing_for_sale()
        {
            Assert.True(await Service().AddAsync(Ask, default));

            var samples = Entry().GetProperty("samples");
            Assert.True(samples.GetProperty("places").GetBoolean());
            Assert.False(samples.TryGetProperty("items", out _));
            var summary = await Service().SummaryAsync(default);
            Assert.Equal([("main-street", "Main Street")], summary.Items.Where(i => i.Kind == SampleKinds.Place).Select(i => (i.Id, i.Name)));
            Assert.DoesNotContain(summary.Items, i => i.Kind == SampleKinds.Item);
            // Nothing is stored for a made-up location
            Assert.Empty(await host.Context.BusinessLocations.ToListAsync());
        }

        [Fact]
        public async Task A_shop_that_takes_orders_shows_the_made_up_items_until_it_puts_one_of_its_own_on_sale()
        {
            TakeOrders();
            await Service().AddAsync(Ask, default);

            Assert.True(Entry().GetProperty("samples").GetProperty("items").GetBoolean());
            Assert.Equal([("sourdough-loaf", "Sourdough loaf"), ("lemon-cake", "Lemon cake")],
                (await Service().SummaryAsync(default)).Items.Where(i => i.Kind == SampleKinds.Item).Select(i => (i.Id, i.Name)));
            Assert.Empty(await host.Context.ShopItems.ToListAsync());

            // The owner puts an item on sale before publishing. Like their wording it waits for the publish:
            // the address goes on showing the made-up ones, and nothing says there is a list it has no copy of.
            var item = await Items().ModelAsync(await AddItemAsync("Rye loaf", ShopItemStatuses.Active), null, default);
            Assert.False(await Items().PublishAsync(shown: true, default));
            Assert.True(Entry().GetProperty("samples").GetProperty("items").GetBoolean());
            Assert.False(Json(store.Values[$"content:test:starter-{Starter()}"]).GetProperty("content").TryGetProperty("catalog", out _));
            Assert.DoesNotContain(store.Values.Keys, key => key.StartsWith("catalog:", StringComparison.Ordinal) || key.StartsWith("item:", StringComparison.Ordinal));
            // And what is left to replace no longer counts them: they go by themselves with the first publish
            Assert.DoesNotContain((await Service().SummaryAsync(default)).Items, i => i.Kind == SampleKinds.Item);

            // Published, the site shows the owner's item and none of the made-up ones; its made-up location stays until it has one of its own
            await PublishAsync(PublishSiteContentCommand.KeepSamples);
            Assert.False(Entry().GetProperty("samples").TryGetProperty("items", out _));
            Assert.True(Entry().GetProperty("samples").GetProperty("places").GetBoolean());
            Assert.Equal(1, Json(store.Values["content:test:1"]).GetProperty("content").GetProperty("catalog").GetProperty("items").GetInt32());
            var card = Json(store.Values["catalog:test:1"]).GetProperty("items")[0];
            Assert.Equal("rye-loaf", card.GetProperty("slug").GetString());
            Assert.Equal("Rye loaf", Json(store.Values[$"item:test:{item.Id:N}:{card.GetProperty("rev").GetString()}"]).GetProperty("name").GetString());

            // Taken off sale again, the made-up ones are back: a shop with samples is never one with empty shelves
            (await host.Context.ShopItems.SingleAsync()).Status = ShopItemStatuses.Hidden;
            await host.Context.SaveChangesAsync();
            Assert.True(await Items().PublishAsync(shown: true, default));
            Assert.True(Entry().GetProperty("samples").GetProperty("items").GetBoolean());
            Assert.False(Json(store.Values["content:test:2"]).GetProperty("content").TryGetProperty("catalog", out _));
        }

        [Fact]
        public async Task Published_with_them_the_made_up_items_show_until_the_owner_has_one_on_sale()
        {
            TakeOrders();
            await Service().AddAsync(Ask, default);
            await PublishAsync(PublishSiteContentCommand.KeepSamples);
            Assert.True(Entry().GetProperty("samples").GetProperty("items").GetBoolean());

            // A hidden item of their own changes nothing a visitor sees
            await AddItemAsync("Rye loaf", ShopItemStatuses.Hidden);
            Assert.Null(await Items().PublishAsync(shown: false, default));
            Assert.True(Entry().GetProperty("samples").GetProperty("items").GetBoolean());

            (await host.Context.ShopItems.SingleAsync()).Status = ShopItemStatuses.Active;
            await host.Context.SaveChangesAsync();
            Assert.True(await Items().PublishAsync(shown: true, default));
            Assert.False(Entry().GetProperty("samples").TryGetProperty("items", out _));
            Assert.Equal("rye-loaf", Json(store.Values["catalog:test:2"]).GetProperty("items")[0].GetProperty("slug").GetString());
        }

        [Fact]
        public async Task Removing_the_samples_takes_the_made_up_items_away_too()
        {
            TakeOrders();
            await Service().AddAsync(Ask, default);
            await PublishAsync(PublishSiteContentCommand.KeepSamples);

            await Service().RemoveAsync(null, republish: true, default);

            Assert.False(Entry().TryGetProperty("samples", out _));
            Assert.Empty((await Service().SummaryAsync(default)).Items);
        }

        [Fact]
        public void Every_other_sites_entry_never_mentions_items()
        {
            var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
            Assert.Equal("""{"specialty":"weddings","slots":["home-hero"],"categories":["weddings"],"sessions":true,"starter":"abc"}""",
                JsonSerializer.Serialize(new EdgeSamples("weddings", ["home-hero"], ["weddings"], true, "abc"), options));
            Assert.Equal("""{"specialty":"shop","slots":[],"categories":[],"sessions":false,"places":true,"items":true}""",
                JsonSerializer.Serialize(new EdgeSamples("shop", [], [], false, Places: true, Items: true), options));
        }

        // ---- Helpers

        private async Task<ShopItem> AddItemAsync(string name, string status)
        {
            var item = new ShopItem { ShopItemId = Guid.NewGuid(), Slug = ShopCatalogs.SlugFrom(name, "item"), Name = name, PriceCents = 700, Status = status };
            item.Reconcile([]);
            host.Context.ShopItems.Add(item);
            await host.Context.SaveChangesAsync();
            return item;
        }

        private IMultiTenantContextAccessor<ElysianTenantInfo> Accessor()
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(tenant));
            return accessor.Object;
        }

        private EdgeSites Edges() => new(store, platform, NullLogger<EdgeSites>.Instance);
        private PlacementResolver Resolver() => new(host.Context, Options.Create(new PhotoStorageSettings()));
        private SampleEdge Edge() => new(host.Context, platform, Templates, Accessor(), NullLogger<SampleEdge>.Instance, Resolver(), Edges(), Edges(), Catalog);
        private SiteContentReader Reader() => new(host.Context, Templates, Accessor());
        /// <summary>What putting an item on sale, hiding or changing it goes through to reach the site</summary>
        private ShopCatalogReader Items() => new(host.Context, new Mock<IPhotoStorage>().Object, Accessor(), Publisher(), Edge());
        private SiteExtrasPublisher Publisher() => new(host.Context, platform, Edges(), Accessor(), NullLogger<SiteExtrasPublisher>.Instance, Templates, Edge());

        private static ITenantModuleService Modules()
        {
            var service = new Mock<ITenantModuleService>();
            service.Setup(m => m.GetActiveModulesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ModuleNames.Photos, ModuleNames.Business, ModuleNames.Shop });
            return service.Object;
        }

        private SampleContentService Service() =>
            new(host.Context, platform, Catalog, Reader(), Modules(), TimeProvider.System, Edge(), Publisher(), NullLogger<SampleContentService>.Instance);

        private Task<SiteContentPublishedModel> PublishAsync(string? samples) =>
            new PublishSiteContentCommandHandler(host.Context, platform, Reader(), Edges(), NullLogger<PublishSiteContentCommandHandler>.Instance, Service())
                .Handle(new PublishSiteContentCommand(samples), default);

        private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;
        private JsonElement Entry() => Json(store.Values["host:bakery.example.com"]);
        private string Starter() => Entry().GetProperty("samples").GetProperty("starter").GetString()!;

        private sealed class Store : IEdgeConfigStore
        {
            public Dictionary<string, string> Values { get; } = [];
            public bool IsConfigured => true;

            public Task PutAsync(string key, string json, CancellationToken cancellationToken)
            {
                Values[key] = json;
                return Task.CompletedTask;
            }

            public Task DeleteAsync(string key, CancellationToken cancellationToken)
            {
                Values.Remove(key);
                return Task.CompletedTask;
            }
        }
    }
}
