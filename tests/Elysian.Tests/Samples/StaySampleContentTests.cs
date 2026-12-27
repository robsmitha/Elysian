using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Placements;
using Elysian.Application.Features.Samples;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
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
    /// A stays site's samples: wording, photos in its reserved spots, and made-up places to stay that the edge
    /// draws for as long as the site lists none of its owner's. Nothing is stored for a made-up place.
    /// </summary>
    public sealed class StaySampleContentTests : IDisposable
    {
        private const string Schema = """
            {
              "key": "haven", "version": 1, "platform": "stays", "name": "Haven", "allowCustomAccent": true,
              "palettes": [ { "key": "paper", "name": "Paper", "background": "#ffffff", "surface": "#f3f5f7", "text": "#16181d", "muted": "#4a5160", "accent": "#1f5f4f", "onAccent": "#ffffff" } ],
              "fonts": [ { "key": "sans", "name": "Modern sans" } ],
              "fields": [
                { "key": "site.name", "label": "Name", "group": "Site", "maxLength": 60 },
                { "key": "site.location", "label": "Where", "group": "Home", "maxLength": 60 },
                { "key": "home.heading", "label": "Heading", "group": "Home", "maxLength": 90, "required": true, "default": "Stay with us" },
                { "key": "about.heading", "label": "Heading", "group": "About", "maxLength": 60, "default": "About us" }
              ],
              "links": [ "instagram" ],
              "categories": [ { "slug": "properties", "name": "Properties" } ]
            }
            """;

        private const string Manifest = """
            {
              "version": 1,
              "site": { "name": "", "publicUrl": "" },
              "categories": [ { "slug": "properties", "name": "Properties", "hasGallery": false, "hasStories": false } ],
              "pages": [ { "key": "home", "name": "Home", "path": "/" }, { "key": "site", "name": "Whole site", "path": "/" } ],
              "spots": [ { "key": "home-hero", "label": "Hero", "page": "home" }, { "key": "home-about", "label": "About photo", "page": "home" }, { "key": "site-default", "label": "Fallback", "page": "site" } ],
              "placements": {
                "recipeVersion": 1, "siteDefaultKey": "site-default",
                "slots": [
                  { "key": "home-hero", "name": "hv-home-hero", "ratio": 1.5, "widths": [640], "alt": "One of our places", "fallbackCategory": "properties" },
                  { "key": "home-about", "name": "hv-home-about", "ratio": 0.8, "widths": [400], "alt": "Your hosts" }
                ]
              }
            }
            """;

        // As templates/stays/shared/samples/content.json in the host is shaped: what a place has besides its name is the edge's to read
        private const string Content = """
            {
              "text": { "home.heading": [ "Quiet places to stay near {city}", "Quiet places to stay" ], "about.heading": [ "Hi, I'm {firstName}", "Hello, and welcome" ], "nowhere.field": "No template has this" },
              "types": { "cabin": "Cabin" },
              "amenities": [ { "key": "wifi", "name": "Wifi", "group": "Essentials" } ],
              "properties": [
                { "slug": "the-lake-cabin", "name": "The Lake Cabin", "type": "cabin", "guests": 6, "nightly": 220, "photos": [ "cabin-1" ] },
                { "slug": "garden-cottage", "name": "Garden Cottage", "type": "cabin", "guests": 2, "nightly": 130, "photos": [ "cottage-1" ] }
              ]
            }
            """;

        private const string Specialties = """
            { "default": "stays", "specialties": { "stays": { "name": "Places to stay", "categories": [], "heroWide": "stay-hero" } }, "templates": {} }
            """;

        private const string Photos = """
            { "photos": { "stay-hero": { "version": 1, "width": 3200, "height": 2133, "alt": "A lodge", "shapes": { "1500": [ 640 ] } }, "cabin-1": { "version": 1, "width": 3200, "height": 2133, "alt": "A cabin", "full": [ 800 ] } } }
            """;

        private static readonly SiteTemplateCatalog Templates = SiteTemplateCatalog.FromFiles([(Schema, Manifest)]);
        private static readonly SampleContentCatalog Places = SampleContentCatalog.FromPlacesJson(Content, Specialties, Photos);
        /// <summary>What a host with both kinds of site hands over: a photographer's set, and the stays set beside it</summary>
        internal static readonly SampleContentCatalog Catalog = SampleContentTests.Catalog.With(PlatformNames.Stays, Places);
        private static readonly SampleAsk Ask = new(null, "Maya", "Pine Lake");

        private readonly TestHost host = new();
        private readonly PlatformContext platform;
        private readonly ElysianTenantInfo tenant = TestHost.Tenant with { Name = "Three Pines Stays", Platform = PlatformNames.Stays, Runtime = RuntimeNames.Cloud, TemplateKey = "haven", TemplateVersion = 1 };
        private readonly Store store = new();

        public StaySampleContentTests()
        {
            platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            platform.Tenants.Add(tenant with { });
            platform.TenantDomains.Add(PlatformContext.Stamp(new TenantDomain { TenantId = tenant.Id!, Host = "pines.example.com", Kind = TenantDomainKinds.Subdomain, Status = TenantDomainStatuses.Active, IsPrimary = true }, "t", DateTimeOffset.UtcNow));
            platform.SaveChanges();
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        // ---- The files, and whose they are

        [Fact]
        public void A_stays_set_is_wording_and_places_and_nothing_a_photographer_has()
        {
            Assert.True(Places.HasContent);
            Assert.Equal(["the-lake-cabin", "garden-cottage"], Places.Places.Select(p => p.Slug));
            Assert.Equal(("stays", "Places to stay"), (Places.DefaultSpecialty, Places.Specialties.Single().Value.Name));
            Assert.Empty(Places.For("stays").Sessions);
            Assert.Empty(Places.For("stays").Testimonials);
            Assert.Empty(Places.PostsFor("stays"));
            Assert.Equal("Quiet places to stay near Pine Lake", Places.WordsFor("stays", new SamplePerson(City: "Pine Lake"))["home.heading"]);
            Assert.Equal("Hello, and welcome", Places.WordsFor("stays", new SamplePerson())["about.heading"]);
        }

        [Theory]
        [InlineData("\"slug\": \"garden-cottage\"", "\"slug\": \"the-lake-cabin\"")]
        [InlineData("\"slug\": \"garden-cottage\"", "\"slug\": \"Garden Cottage\"")]
        [InlineData("\"name\": \"Garden Cottage\"", "\"name\": \" \"")]
        [InlineData("\"properties\": [", "\"others\": [")]
        [InlineData("\"text\": {", "\"words\": {")]
        public void A_stays_set_that_doesnt_hold_together_stops_the_host(string find, string replace)
        {
            Assert.Contains(find, Content);
            Assert.Throws<InvalidOperationException>(() => SampleContentCatalog.FromPlacesJson(Content.Replace(find, replace), Specialties, Photos));
        }

        [Fact]
        public void A_stays_set_has_one_kind_of_site_to_choose()
        {
            var two = Specialties.Replace("\"templates\": {}", "\"x\": 1").Replace("\"heroWide\": \"stay-hero\" }", "\"heroWide\": \"stay-hero\" }, \"villas\": { \"name\": \"Villas\", \"categories\": [] }");
            Assert.Throws<InvalidOperationException>(() => SampleContentCatalog.FromPlacesJson(Content, two, Photos));
            Assert.Throws<InvalidOperationException>(() => SampleContentCatalog.FromPlacesJson(Content, Specialties.Replace("\"default\": \"stays\"", "\"default\": \"villas\""), Photos));
        }

        [Fact]
        public void Each_kind_of_site_is_filled_from_its_own_set_and_a_kind_with_none_from_nothing()
        {
            Assert.Same(Catalog, Catalog.Of(null));
            Assert.Same(Catalog, Catalog.Of(PlatformNames.Photography));
            Assert.Same(Places, Catalog.Of(PlatformNames.Stays));
            Assert.Same(Places, Catalog.Of("Stays"));
            Assert.False(Catalog.Of(PlatformNames.Personal).HasContent);
            // A host that was given no stays set fills no stays site, and never with a photographer's
            Assert.False(SampleContentTests.Catalog.Of(PlatformNames.Stays).HasContent);
            // A photographer's set is what it was
            Assert.Empty(Catalog.Places);
            Assert.Equal(SampleContentTests.Catalog.Specialties.Keys, Catalog.Specialties.Keys);
        }

        [Fact]
        public async Task A_host_with_no_stays_set_gives_a_stays_site_nothing()
        {
            var service = Service(SampleContentTests.Catalog);

            await Assert.ThrowsAsync<ConflictException>(() => service.AddAsync(new SampleAsk("weddings", "Maya", "Pine Lake"), default));
            Assert.False((await service.SummaryAsync(default)).CanAdd);
            Assert.Empty(await host.Context.SiteContentDrafts.ToListAsync());
            Assert.Empty(await host.Context.Testimonials.ToListAsync());
        }

        [Fact]
        public void Nothing_has_to_be_chosen_for_a_stays_site_and_a_photographers_still_has_to_say()
        {
            var stays = new AddSampleContentCommandValidator(Catalog, Accessor());
            Assert.True(stays.Validate(new AddSampleContentCommand(null, "Maya", "Pine Lake")).IsValid);
            Assert.True(stays.Validate(new AddSampleContentCommand("stays")).IsValid);
            Assert.False(stays.Validate(new AddSampleContentCommand("weddings")).IsValid);

            var photography = new AddSampleContentCommandValidator(Catalog);
            Assert.False(photography.Validate(new AddSampleContentCommand(null)).IsValid);
            Assert.False(photography.Validate(new AddSampleContentCommand("stays")).IsValid);
            Assert.True(photography.Validate(new AddSampleContentCommand("weddings")).IsValid);
        }

        // ---- Filling a site

        [Fact]
        public async Task A_new_stays_site_is_filled_with_wording_and_shows_the_made_up_places()
        {
            Assert.True(await Service().AddAsync(Ask, default));

            // Wording, in the fields the template has; their own name and town are theirs
            var draft = SiteContentDocument.FromJson((await host.Context.SiteContentDrafts.AsNoTracking().SingleAsync()).Json);
            Assert.Equal("Quiet places to stay near Pine Lake", draft.Text["home.heading"]);
            Assert.Equal("Hi, I'm Maya", draft.Text["about.heading"]);
            Assert.Equal(("Three Pines Stays", "Pine Lake"), (draft.Text["site.name"], draft.Text["site.location"]));
            Assert.DoesNotContain("nowhere.field", draft.Text.Keys);

            // Nothing a photographer's site gets, and no place is stored: a made-up place is the edge's to draw
            Assert.Empty(await host.Context.ProductSessions.ToListAsync());
            Assert.Empty(await host.Context.Testimonials.ToListAsync());
            Assert.Empty(await host.Context.Posts.ToListAsync());
            Assert.Empty(await host.Context.StayProperties.ToListAsync());

            var summary = await Service().SummaryAsync(default);
            Assert.Equal(["About", "Home"], summary.Items.Where(i => i.Kind == SampleKinds.Wording).Select(i => i.Id).Order());
            Assert.Equal(["home-hero", "home-about"], summary.Items.Where(i => i.Kind == SampleKinds.Photo).Select(i => i.Id));
            Assert.Equal([("the-lake-cabin", "The Lake Cabin"), ("garden-cottage", "Garden Cottage")], summary.Items.Where(i => i.Kind == SampleKinds.Place).Select(i => (i.Id, i.Name)));
            // Its one category is where its places' photos go, not a gallery to fill
            Assert.DoesNotContain(summary.Items, i => i.Kind == SampleKinds.Gallery);
            Assert.True(summary.Visible && summary.AskToPublish && !summary.CanAdd);
            Assert.Equal("stays", summary.Specialty);

            Assert.False(await Service().AddAsync(Ask, default));
        }

        [Fact]
        public async Task Before_the_first_publish_the_address_shows_the_samples_and_nothing_of_the_owners()
        {
            await Service().AddAsync(Ask, default);

            var samples = Entry().GetProperty("samples");
            Assert.Equal("stays", samples.GetProperty("specialty").GetString());
            Assert.Equal(["home-hero", "home-about"], samples.GetProperty("slots").EnumerateArray().Select(s => s.GetString()));
            Assert.Empty(samples.GetProperty("categories").EnumerateArray());
            Assert.False(samples.GetProperty("sessions").GetBoolean());
            Assert.True(samples.GetProperty("places").GetBoolean());
            Assert.Equal("stays", Entry().GetProperty("platform").GetString());

            var content = Json(store.Values[$"content:test:starter-{Starter()}"]).GetProperty("content");
            Assert.Equal("Quiet places to stay near Pine Lake", content.GetProperty("text").GetProperty("home.heading").GetString());
            Assert.Equal(["about.heading", "home.heading"], content.GetProperty("sampleFields").EnumerateArray().Select(f => f.GetString()));
            Assert.False(content.TryGetProperty("stays", out _));

            // The owner lists a place before publishing. Like their wording it waits for the publish: the
            // address goes on showing the made-up ones, and nothing says there are places it has no list of.
            await ListAsync("our-cabin");
            Assert.False(await Properties().PublishAsync(shown: true, default));

            Assert.True(Entry().GetProperty("samples").GetProperty("places").GetBoolean());
            Assert.False(Json(store.Values[$"content:test:starter-{Starter()}"]).GetProperty("content").TryGetProperty("stays", out _));
            Assert.DoesNotContain(store.Values.Keys, key => key.StartsWith("stays:", StringComparison.Ordinal));
            // And what is left to replace no longer counts them: they go by themselves with the first publish
            Assert.DoesNotContain((await Service().SummaryAsync(default)).Items, i => i.Kind == SampleKinds.Place);
        }

        [Fact]
        public async Task Published_with_them_the_made_up_places_show_until_the_owner_lists_one()
        {
            await Service().AddAsync(Ask, default);
            await Assert.ThrowsAsync<ConflictException>(() => PublishAsync(null));

            await PublishAsync(PublishSiteContentCommand.KeepSamples);
            Assert.Equal(1, Entry().GetProperty("contentVersion").GetInt32());
            Assert.True(Entry().GetProperty("samples").GetProperty("places").GetBoolean());
            Assert.False(Entry().GetProperty("samples").TryGetProperty("starter", out _));
            Assert.False(Json(store.Values["content:test:1"]).GetProperty("content").TryGetProperty("stays", out _));

            // Their first listed place goes on the site, and every made-up one goes with it
            await ListAsync("our-cabin");
            Assert.True(await Properties().PublishAsync(shown: true, default));

            Assert.Equal(2, Entry().GetProperty("contentVersion").GetInt32());
            Assert.Equal(1, Json(store.Values["content:test:2"]).GetProperty("content").GetProperty("stays").GetProperty("properties").GetInt32());
            Assert.Equal("our-cabin", Json(store.Values["stays:test:2"]).GetProperty("properties")[0].GetProperty("slug").GetString());
            Assert.False(Entry().GetProperty("samples").TryGetProperty("places", out _));
            Assert.DoesNotContain((await Service().SummaryAsync(default)).Items, i => i.Kind == SampleKinds.Place);

            // Taken off the site again, the made-up ones are back: a stays site with samples is never one with no place to look at
            (await host.Context.StayProperties.SingleAsync()).Status = StayPropertyStatuses.Hidden;
            await host.Context.SaveChangesAsync();
            Assert.True(await Properties().PublishAsync(shown: true, default));
            Assert.True(Entry().GetProperty("samples").GetProperty("places").GetBoolean());
            Assert.False(Json(store.Values["content:test:3"]).GetProperty("content").TryGetProperty("stays", out _));
        }

        [Fact]
        public async Task Published_with_a_place_of_the_owners_no_made_up_place_is_shown()
        {
            await Service().AddAsync(Ask, default);
            await ListAsync("our-cabin");

            await PublishAsync(PublishSiteContentCommand.KeepSamples);

            Assert.False(Entry().GetProperty("samples").TryGetProperty("places", out _));
            Assert.Equal(["home-hero", "home-about"], Entry().GetProperty("samples").GetProperty("slots").EnumerateArray().Select(s => s.GetString()));
            Assert.Equal("our-cabin", Json(store.Values["stays:test:1"]).GetProperty("properties")[0].GetProperty("slug").GetString());
        }

        [Fact]
        public async Task Removing_the_samples_takes_the_made_up_places_away_too()
        {
            await Service().AddAsync(Ask, default);
            await PublishAsync(PublishSiteContentCommand.KeepSamples);
            Assert.True(Entry().TryGetProperty("samples", out _));

            await Service().RemoveAsync(null, republish: true, default);

            Assert.False(Entry().TryGetProperty("samples", out _));
            var summary = await Service().SummaryAsync(default);
            Assert.Empty(summary.Items);
            Assert.True(summary.CanAdd);
        }

        [Fact]
        public async Task An_owners_preview_is_told_of_the_made_up_places_while_they_list_none()
        {
            await Service().AddAsync(Ask, default);
            Assert.True((await PreviewAsync()).Samples!.Places);

            await ListAsync("our-cabin");
            await PublishAsync(PublishSiteContentCommand.KeepSamples);
            Assert.False((await PreviewAsync()).Samples!.Places);
        }

        [Fact]
        public void A_photographers_entry_never_mentions_places()
        {
            var json = JsonSerializer.Serialize(new EdgeSamples("weddings", ["home-hero"], ["weddings"], true, "abc"), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            Assert.Equal("""{"specialty":"weddings","slots":["home-hero"],"categories":["weddings"],"sessions":true,"starter":"abc"}""", json);
            Assert.Contains("\"places\":true", JsonSerializer.Serialize(new EdgeSamples("stays", [], [], false, Places: true), new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }

        // ---- Helpers

        private async Task ListAsync(string slug)
        {
            host.Context.StayProperties.Add(new StayProperty
            {
                StayPropertyId = Guid.NewGuid(), Slug = slug, Name = "Our cabin", MaxGuests = 4, Bedrooms = 2, Beds = 2, Bathrooms = 1, TimeZone = "America/New_York",
                CheckInTime = new TimeOnly(15, 0), CheckOutTime = new TimeOnly(11, 0), Status = StayPropertyStatuses.Listed, NightlyRateCents = 20000,
            });
            await host.Context.SaveChangesAsync();
        }

        private IMultiTenantContextAccessor<ElysianTenantInfo> Accessor()
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(tenant));
            return accessor.Object;
        }

        private EdgeSites Edges() => new(store, platform, NullLogger<EdgeSites>.Instance);
        private PlacementResolver Resolver() => new(host.Context, Options.Create(new PhotoStorageSettings()));
        private SampleEdge Edge(SampleContentCatalog? catalog = null) =>
            new(host.Context, platform, Templates, Accessor(), NullLogger<SampleEdge>.Instance, Resolver(), Edges(), Edges(), catalog ?? Catalog);
        private SiteContentReader Reader() => new(host.Context, Templates, Accessor());
        /// <summary>What listing, hiding or changing a place goes through to reach the site</summary>
        private Elysian.Application.Features.Stays.StayPropertyReader Properties() => new(host.Context, new Mock<IPhotoStorage>().Object, Accessor(), Publisher(), Edge());
        private SiteExtrasPublisher Publisher() => new(host.Context, platform, Edges(), Accessor(), NullLogger<SiteExtrasPublisher>.Instance, Templates, Edge());

        private static ITenantModuleService Modules()
        {
            var service = new Mock<ITenantModuleService>();
            service.Setup(m => m.GetActiveModulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { ModuleNames.Photos, ModuleNames.Stays });
            return service.Object;
        }

        private SampleContentService Service(SampleContentCatalog? catalog = null) =>
            new(host.Context, platform, catalog ?? Catalog, Reader(), Modules(), TimeProvider.System, Edge(catalog), Publisher(), NullLogger<SampleContentService>.Instance);

        private Task<SiteContentPublishedModel> PublishAsync(string? samples) =>
            new PublishSiteContentCommandHandler(host.Context, platform, Reader(), Edges(), NullLogger<PublishSiteContentCommandHandler>.Instance, Service())
                .Handle(new PublishSiteContentCommand(samples), default);

        private Task<SiteContentPreviewModel> PreviewAsync()
        {
            var tokens = new Mock<ISitePreviewTokens>();
            tokens.Setup(t => t.IsValid("test", "token")).Returns(true);
            return new GetSiteContentPreviewQueryHandler(Reader(), tokens.Object, Edge()).Handle(new GetSiteContentPreviewQuery("token"), default);
        }

        private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;
        private JsonElement Entry() => Json(store.Values["host:pines.example.com"]);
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
