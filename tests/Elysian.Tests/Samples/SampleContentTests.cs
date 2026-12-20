using System.Text.Json;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Blog;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Booking.Queries;
using Elysian.Application.Features.Merchants.Commands;
using Elysian.Application.Features.Merchants.Models;
using Elysian.Application.Features.Placements;
using Elysian.Application.Features.Samples;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Sites.Queries;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Features.Testimonials.Commands;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Samples
{
    /// <summary>Filling a site with samples, what visitors see of them, and taking them away again</summary>
    public sealed class SampleContentTests : IDisposable
    {
        private const string Schema = """
            {
              "key": "classic", "version": 1, "name": "Classic", "allowCustomAccent": true,
              "palettes": [ { "key": "paper", "name": "Paper", "background": "#ffffff", "surface": "#f3f5f7", "text": "#16181d", "muted": "#4a5160", "accent": "#1f5f4f", "onAccent": "#ffffff" } ],
              "fonts": [ { "key": "sans", "name": "Modern sans" } ],
              "fields": [
                { "key": "site.name", "label": "Name", "group": "Site", "maxLength": 60 },
                { "key": "site.location", "label": "City", "group": "Site", "maxLength": 60 },
                { "key": "home.heading", "label": "Heading", "group": "Home", "maxLength": 60, "required": true, "default": "Hello" },
                { "key": "about.body", "label": "About you", "group": "About", "type": "richtext", "maxLength": 400, "default": "Write about yourself." }
              ],
              "links": [ "instagram" ],
              "categories": [ { "slug": "weddings", "name": "Weddings" }, { "slug": "families", "name": "Families" }, { "slug": "events", "name": "Events" } ]
            }
            """;

        private const string Manifest = """
            {
              "version": 1,
              "site": { "name": "", "publicUrl": "" },
              "categories": [
                { "slug": "weddings", "name": "Weddings", "hasGallery": true, "hasStories": false }, { "slug": "families", "name": "Families", "hasGallery": true, "hasStories": false },
                { "slug": "events", "name": "Events", "hasGallery": true, "hasStories": false } ],
              "pages": [ { "key": "home", "name": "Home", "path": "/" }, { "key": "site", "name": "Whole site", "path": "/" } ],
              "spots": [ { "key": "home-hero", "label": "Main photo", "page": "home" }, { "key": "about-photo", "label": "You", "page": "home" }, { "key": "portfolio-cover-weddings", "label": "Weddings cover", "page": "home" }, { "key": "site-default", "label": "Fallback", "page": "site" } ],
              "placements": {
                "recipeVersion": 1, "siteDefaultKey": "site-default",
                "slots": [
                  { "key": "home-hero", "name": "home-hero", "ratio": 2.2, "widths": [320, 640], "alt": "Featured" },
                  { "key": "about-photo", "name": "about-photo", "ratio": 0.8, "widths": [320], "alt": "You" },
                  { "key": "portfolio-cover-weddings", "name": "portfolio-weddings", "ratio": 1.5, "widths": [320], "alt": "Weddings", "fallbackCategory": "weddings" }
                ]
              }
            }
            """;

        private const string Content = """
            {
              "text": { "home.heading": "Photos you will keep", "nowhere.field": "No template has this" },
              "testimonialDetail": "Sample review",
              "posts": [ { "slug": "what-to-wear", "title": "What to wear", "excerpt": "Short.", "cover": "coast", "body": [ { "h": "Start here" }, { "p": "Wear what you like." }, { "list": [ "One", "Two" ] }, { "quote": "Yes." } ] } ],
              "specialties": {
                "weddings": {
                  "text": { "about.body": [ "Hi, I’m {firstName}, and I work in {city}.", "Hi, I’m {firstName}.", "We are {businessName}." ] },
                  "sessions": [
                    { "slug": "engagement", "name": "Engagement", "description": "An hour outside.", "minutes": 60, "price": 350, "collection": "Couples", "features": [ "40 photos" ], "category": "weddings", "cover": "coast" },
                    { "slug": "wedding-day", "name": "Wedding day", "description": "All of it.", "minutes": 480, "price": 2800, "from": true, "collection": "Weddings", "features": [], "category": "weddings", "cover": "missing" }
                  ],
                  "testimonials": [ { "quote": "Lovely.", "name": "Ana and Luis" }, { "quote": "Calm.", "name": "Priya" } ],
                  "posts": [ { "slug": "timeline", "title": "A timeline", "excerpt": "Short.", "cover": "coast", "body": [ { "p": "Start early." } ] } ]
                },
                "families": { "text": {}, "sessions": [], "testimonials": [ { "quote": "Fun.", "name": "The Bells" } ], "posts": [] }
              }
            }
            """;

        private const string Specialties = """
            { "default": "weddings", "specialties": { "weddings": { "name": "Weddings and couples", "categories": [ "weddings", "events" ] }, "families": { "name": "Families", "categories": [ "families" ] } } }
            """;

        private const string Photos = """
            { "photos": { "coast": { "version": 3, "width": 1600, "height": 1067, "alt": "A beach", "full": [ 960, 480 ], "shapes": { "2200": [ 320, 640 ] } } } }
            """;

        internal static readonly SiteTemplateCatalog Templates = SiteTemplateCatalog.FromFiles([(Schema, Manifest)]);
        internal static readonly SampleContentCatalog Catalog = SampleContentCatalog.FromJson(Content, Specialties, Photos);
        private static readonly SampleAsk Ask = new("weddings", "Jane", "Tampa");

        private readonly FailingSave failing = new();
        private readonly TestHost host;
        private readonly PlatformContext platform;
        private readonly ElysianTenantInfo tenant = TestHost.Tenant with { Name = "Jane Doe Photo", Runtime = RuntimeNames.Cloud, TemplateKey = "classic", TemplateVersion = 1 };
        private readonly HashSet<string> modules = new(StringComparer.OrdinalIgnoreCase) { ModuleNames.Photos, ModuleNames.Booking };
        private readonly Store store = new();

        public SampleContentTests()
        {
            host = new TestHost(interceptor: failing);
            platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            platform.Tenants.Add(tenant with { });
            platform.TenantDomains.Add(PlatformContext.Stamp(new TenantDomain { TenantId = tenant.Id!, Host = "jane.example.com", Kind = TenantDomainKinds.Subdomain, Status = TenantDomainStatuses.Active, IsPrimary = true }, "t", DateTimeOffset.UtcNow));
            platform.SaveChanges();
            host.Context.Merchants.Add(new Merchant { MerchantIdentifier = tenant.Identifier!, Name = "Jane", Description = "Jane", WebsiteUrl = string.Empty, MerchantTypeId = 1 });
            host.Context.SaveChanges();
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        // ---- The files

        [Theory]
        [InlineData("\"default\": \"weddings\"", "\"default\": \"pets\"")]
        [InlineData("\"families\": { \"name\"", "\"pets\": { \"name\"")]
        public void Files_that_dont_hold_together_stop_the_host(string find, string replace)
        {
            Assert.Contains(find, Specialties);
            Assert.Throws<InvalidOperationException>(() => SampleContentCatalog.FromJson(Content, Specialties.Replace(find, replace), Photos));
        }

        [Fact]
        public void Wording_asks_only_for_what_is_known()
        {
            string? Words(SamplePerson person) => Catalog.WordsFor("weddings", person).GetValueOrDefault("about.body");

            Assert.Equal("Hi, I’m Jane, and I work in Tampa.", Words(new("Jane", "Doe Photo", "Tampa")));
            Assert.Equal("Hi, I’m Jane.", Words(new("Jane", "Doe Photo")));
            Assert.Equal("We are Doe Photo.", Words(new(null, "Doe Photo", " ")));
            Assert.Null(Words(new()));
            Assert.Equal("weddings", Catalog.SpecialtyFor("something-else"));
        }

        // ---- Adding

        [Fact]
        public async Task A_new_site_is_filled_with_everything_marked_as_a_sample()
        {
            Assert.True(await Service().AddAsync(Ask, default));

            var draft = await DraftAsync();
            Assert.Equal("Hi, I’m Jane, and I work in Tampa.", draft.Text["about.body"]);
            Assert.Equal(("Jane Doe Photo", "Tampa"), (draft.Text["site.name"], draft.Text["site.location"]));
            Assert.DoesNotContain("nowhere.field", draft.Text.Keys);
            Assert.Equal([("weddings", true), ("events", true), ("families", false)], draft.Categories.Select(c => (c.Slug, c.Enabled)));

            var sessions = await host.Context.ProductSessions.AsNoTracking().Include(s => s.Product).OrderBy(s => s.SortOrder).ToListAsync();
            Assert.Equal(["engagement", "wedding-day"], sessions.Select(s => s.Product.SerialNumber));
            Assert.All(sessions, s => Assert.True(s.IsSample && !s.IsBookable));
            Assert.Equal((2800m, (int)PriceTypes.Variable), (sessions[1].Product.Price, sessions[1].Product.PriceTypeId));
            Assert.All(await host.Context.Testimonials.ToListAsync(), t => Assert.Equal((true, "Sample review", TestimonialStatuses.Shown), (t.IsSample, t.Detail, t.Status)));
            Assert.Equal(["timeline", "what-to-wear"], (await host.Context.Posts.OrderByDescending(p => p.PublishedAt).ToListAsync()).Select(p => p.Slug));
        }

        [Fact]
        public async Task Adding_them_again_adds_nothing()
        {
            Assert.True(await Service().AddAsync(Ask, default));
            Assert.False(await Service().AddAsync(new SampleAsk("families"), default));

            Assert.Equal((2, 2, 2, 1), await CountsAsync());
        }

        [Fact]
        public async Task Two_at_once_leave_one_set()
        {
            // The other run saves just before this one, whose own save the database then refuses
            failing.Before = () =>
            {
                using var other = host.OtherContext();
                other.TenantSettings.Add(new TenantSetting
                {
                    Section = SampleState.Section, Json = new SampleState("weddings", true, false, DateTimeOffset.UtcNow, new Dictionary<string, string>()).ToJson(),
                    CreatedByUserId = "x", ModifiedByUserId = "x",
                });
                other.SaveChanges();
            };

            Assert.False(await Service().AddAsync(Ask, default));
            Assert.Equal((0, 0, 0, 1), await CountsAsync());
        }

        [Fact]
        public async Task A_save_that_fails_leaves_nothing_half_made_and_can_be_tried_again()
        {
            failing.Before = () => { };
            await Assert.ThrowsAsync<DbUpdateException>(() => Service().AddAsync(Ask, default));
            Assert.Equal((0, 0, 0, 0), await CountsAsync());

            Assert.True(await Service().AddAsync(Ask, default));
            Assert.Equal((2, 2, 2, 1), await CountsAsync());
        }

        [Fact]
        public async Task What_the_owner_already_has_is_left_alone()
        {
            host.Context.SiteContentDrafts.Add(new SiteContentDraft
            {
                TemplateKey = "classic", TemplateVersion = 1,
                Json = """{"theme":{"palette":"paper","accent":null,"font":"sans"},"text":{"home.heading":"My own words"},"links":{},"categories":[{"slug":"families","name":"My families","enabled":true}]}""",
            });
            host.Context.Testimonials.Add(new Testimonial { TestimonialId = Guid.NewGuid(), Quote = "Real.", Name = "Sam", Status = TestimonialStatuses.Hidden, Source = TestimonialSources.Owner });
            await host.Context.SaveChangesAsync();

            await Service().AddAsync(Ask, default);

            var draft = await DraftAsync();
            Assert.Equal("My own words", draft.Text["home.heading"]);
            Assert.Equal("My families", draft.Categories[0].Name);
            Assert.Equal("Real.", (await host.Context.Testimonials.SingleAsync()).Quote);
            Assert.DoesNotContain((await Service().SummaryAsync(default)).Items, i => i is { Kind: SampleKinds.Wording, Id: "Home" });
        }

        [Fact]
        public async Task A_site_without_booking_gets_no_sessions_and_one_with_its_own_code_gets_nothing()
        {
            modules.Remove(ModuleNames.Booking);
            await Service().AddAsync(Ask, default);
            Assert.Equal((0, 2, 2, 1), await CountsAsync());

            tenant.Runtime = RuntimeNames.Custom;
            await Assert.ThrowsAsync<ConflictException>(() => Service().AddAsync(Ask, default));
            Assert.False((await Service().SummaryAsync(default)).CanAdd);
        }

        [Fact]
        public async Task A_new_sites_job_uses_what_was_asked_for_and_then_forgets_it()
        {
            var row = await platform.Tenants.SingleAsync();
            row.Samples = new TenantSamples(Ask: Ask).ToJson();
            await platform.SaveChangesAsync();
            Assert.True((await Service().SummaryAsync(default)).Asked);

            Assert.Equal("Added the samples", await new SeedSampleContentCommandHandler(Service()).Handle(new(), default));
            Assert.Equal("The samples were already there", await new SeedSampleContentCommandHandler(Service()).Handle(new(), default));

            Assert.Contains("Jane", (await DraftAsync()).Text["about.body"]);
            Assert.Null(TenantSamples.Read(platform.Tenants.AsNoTracking().Single().Samples).Ask);
        }

        // ---- What the edge is told

        [Fact]
        public async Task Before_the_first_publish_the_address_shows_the_samples_and_never_the_draft()
        {
            await Service().AddAsync(Ask, default);

            var samples = Entry().GetProperty("samples");
            Assert.Equal("weddings", samples.GetProperty("specialty").GetString());
            Assert.Equal(["home-hero", "about-photo", "portfolio-cover-weddings"], samples.GetProperty("slots").EnumerateArray().Select(s => s.GetString()));
            Assert.Equal(["weddings", "families", "events"], samples.GetProperty("categories").EnumerateArray().Select(s => s.GetString()));
            Assert.True(samples.GetProperty("sessions").GetBoolean());
            Assert.Equal(JsonValueKind.Null, Entry().GetProperty("contentVersion").ValueKind);

            var starter = samples.GetProperty("starter").GetString()!;
            var content = Json(store.Values[$"content:test:starter-{starter}"]).GetProperty("content");
            Assert.Equal("Photos you will keep", content.GetProperty("text").GetProperty("home.heading").GetString());
            Assert.Equal(["about.body", "home.heading"], content.GetProperty("sampleFields").EnumerateArray().Select(f => f.GetString()));
            Assert.True(content.GetProperty("testimonials")[0].GetProperty("sample").GetBoolean());
            var post = Json(store.Values[$"blog:test:starter-{starter}"]).GetProperty("posts")[0];
            Assert.Equal((true, "coast"), (post.GetProperty("sample").GetBoolean(), post.GetProperty("sampleCover").GetString()));

            // The owner writes something: it is theirs, and stays off the site until they publish
            var draft = await host.Context.SiteContentDrafts.SingleAsync();
            draft.Json = draft.Json.Replace("Photos you will keep", "Not ready for anyone to see");
            await host.Context.SaveChangesAsync();
            await Edge().RefreshAsync(default);
            Assert.DoesNotContain(store.Values.Values, v => v.Contains("Not ready for anyone"));
        }

        [Fact]
        public async Task A_site_with_no_samples_has_the_host_entry_it_always_had()
        {
            await Edges().SyncAsync("test", default);
            Assert.Equal("""{"tenant":"test","status":"active","template":"classic","templateVersion":1,"contentVersion":null,"primaryHost":"jane.example.com","modules":[]}""",
                store.Values["host:jane.example.com"]);

            store.Log.Clear();
            await Edge().RefreshAsync(default);
            Assert.Empty(store.Log);
        }

        [Fact]
        public async Task The_owners_photo_takes_the_place_of_a_sample_and_deleting_it_brings_the_sample_back()
        {
            await Service().AddAsync(Ask, default);
            var photo = await AddPhotoAsync("weddings");
            host.Context.Placements.Add(new Placement { Key = "about-photo", PhotoId = photo.PhotoId });
            await host.Context.SaveChangesAsync();
            await Edge().RefreshAsync(default);

            // Only that slot, the gallery the photo is in, and that gallery's cover
            Assert.Equal(["home-hero"], Slots());
            Assert.Equal(["families", "events"], Categories());

            host.Context.Placements.RemoveRange(host.Context.Placements);
            host.Context.Photos.Remove(photo);
            await host.Context.SaveChangesAsync();
            await Edge().RefreshAsync(default);

            Assert.Equal(["home-hero", "about-photo", "portfolio-cover-weddings"], Slots());
            Assert.Equal(["weddings", "families", "events"], Categories());

            // Nothing has changed since, so nothing is written
            store.Log.Clear();
            await Edge().RefreshAsync(default);
            Assert.Empty(store.Log);
        }

        [Fact]
        public async Task An_edge_that_fails_is_told_the_next_time()
        {
            store.Fails = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => Service().AddAsync(Ask, default));
            store.Fails = false;

            Assert.False(await Service().AddAsync(Ask, default));
            Assert.Equal(["weddings", "families", "events"], Categories());
        }

        [Fact]
        public async Task A_starter_that_was_replaced_is_deleted_once_no_address_can_still_want_it()
        {
            await Service().AddAsync(Ask, default);
            var first = Starter();
            await ChangeATestimonialAsync("One.");
            Assert.NotEqual(first, Starter());
            Assert.Contains($"content:test:starter-{first}", store.Values.Keys);

            await ChangeATestimonialAsync("Two.");
            Assert.DoesNotContain($"content:test:starter-{first}", store.Values.Keys);
            Assert.Contains($"content:test:starter-{Starter()}", store.Values.Keys);
        }

        // ---- Publishing

        [Fact]
        public async Task Publishing_with_samples_left_asks_first()
        {
            await Service().AddAsync(Ask, default);
            var error = await Assert.ThrowsAsync<ConflictException>(() => PublishAsync(null));
            Assert.Equal(PublishSiteContentCommandHandler.SamplesLeft, error.Message);
            await Assert.ThrowsAsync<ConflictException>(() => PublishAsync("something"));
            Assert.Empty(host.Context.SiteContentVersions);
            Assert.Equal((2, 2, 2, 1), await CountsAsync());
        }

        [Fact]
        public async Task Publishing_without_them_leaves_only_what_is_the_owners()
        {
            await Service().AddAsync(Ask, default);
            await PublishAsync(PublishSiteContentCommand.RemoveSamples);

            var content = Json((await host.Context.SiteContentVersions.SingleAsync()).Json);
            Assert.False(content.TryGetProperty("testimonials", out _) || content.TryGetProperty("blog", out _) || content.TryGetProperty("sampleFields", out _));
            Assert.Equal(["site.location", "site.name"], content.GetProperty("text").EnumerateObject().Select(p => p.Name).Order());
            Assert.Equal((0, 0, 0, 1), await CountsAsync());
            Assert.False(Entry().TryGetProperty("samples", out _));
            Assert.Equal(1, Entry().GetProperty("contentVersion").GetInt32());

            // Nothing is left to ask about, and they can be added again
            await PublishAsync(null);
            Assert.True((await Service().SummaryAsync(default)) is { AskToPublish: false, CanAdd: true, Items.Count: 0 });
        }

        [Fact]
        public async Task Publishing_with_them_says_which_they_are_and_doesnt_ask_again()
        {
            await Service().AddAsync(Ask, default);
            await PublishAsync(PublishSiteContentCommand.KeepSamples);

            var content = Json((await host.Context.SiteContentVersions.SingleAsync()).Json);
            Assert.Equal(["about.body", "home.heading"], content.GetProperty("sampleFields").EnumerateArray().Select(f => f.GetString()));
            Assert.True(content.GetProperty("testimonials")[0].GetProperty("sample").GetBoolean());
            Assert.False(Entry().GetProperty("samples").TryGetProperty("starter", out _));
            Assert.True(await Service().SummaryAsync(default) is { Visible: true, AskToPublish: false });

            await PublishAsync(null);
            Assert.Equal(2, await host.Context.SiteContentVersions.CountAsync());
        }

        [Fact]
        public async Task Adding_them_to_a_published_site_changes_nothing_a_visitor_sees()
        {
            await PublishAsync(null);
            var live = (await host.Context.SiteContentVersions.SingleAsync()).Json;
            await Service().AddAsync(Ask, default);

            Assert.False(Entry().TryGetProperty("samples", out _));
            Assert.Empty(await SessionsAsync());
            await Assert.ThrowsAsync<NotFoundException>(() => new GetBookingSessionQueryHandler(host.Context, Storage(), host.TenantAccessor, Deposits(), Catalog)
                .Handle(new GetBookingSessionQuery("engagement"), default));

            // Not even when something of the owner's is put on the site meanwhile
            Assert.True(await Publisher().PublishAsync(default));
            Assert.Equal(live, (await host.Context.SiteContentVersions.SingleAsync()).Json);

            // They see all of it themselves, in their own lists and in their preview
            Assert.Equal(2, (await SessionsAsync(samples: true)).Count);
            var preview = await PreviewAsync();
            Assert.Equal((2, 2), (preview.Testimonials!.Count, preview.Blog!.Posts.Count));
            Assert.Equal(["home-hero", "about-photo", "portfolio-cover-weddings"], preview.Samples!.Slots);
            Assert.Null(preview.Samples.Starter);
            Assert.True(await Service().SummaryAsync(default) is { Visible: false, Published: true, AskToPublish: true });
        }

        [Fact]
        public async Task A_preview_of_a_site_with_no_samples_says_nothing_of_them()
        {
            var json = JsonSerializer.Serialize(await PreviewAsync(), JsonSerializerOptions.Web);
            Assert.DoesNotContain("sample", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\"blog\"", json);
        }

        // ---- Making one your own, and removing them

        [Fact]
        public async Task Editing_a_sample_makes_it_real()
        {
            await Service().AddAsync(Ask, default);
            await ChangeATestimonialAsync("What she really said.");
            var post = await host.Context.Posts.AsNoTracking().FirstAsync(p => p.Slug == "timeline");
            await new UpdatePostCommandHandler(host.Context, Publisher()).Handle(new UpdatePostCommand(post.PostId, "Mine", "timeline", null, null, RichText.Docs.Words("My words.")), default);
            await SaveSessionAsync("engagement");

            var edited = await host.Context.Posts.AsNoTracking().FirstAsync(p => p.Slug == "timeline");
            Assert.Equal((false, null), (edited.IsSample, edited.SampleCover));
            var items = (await Service().SummaryAsync(default)).Items;
            Assert.Equal((1, 1, 1), (items.Count(i => i.Kind == SampleKinds.Testimonial), items.Count(i => i.Kind == SampleKinds.Post), items.Count(i => i.Kind == SampleKinds.Session)));

            // And what is theirs is what is left when the rest go
            await Service().RemoveAsync(null, republish: true, default);
            Assert.Equal("What she really said.", (await host.Context.Testimonials.SingleAsync()).Quote);
            Assert.Equal("Mine", (await host.Context.Posts.SingleAsync()).Title);
            Assert.Equal("engagement", (await SessionsAsync()).Single().Slug);
        }

        [Fact]
        public async Task Wording_that_was_changed_or_formatted_is_the_owners()
        {
            await Service().AddAsync(Ask, default);
            var draft = await host.Context.SiteContentDrafts.SingleAsync();
            draft.Json = draft.Json.Replace("Photos you will keep", "My heading");
            await host.Context.SaveChangesAsync();
            Assert.Equal(["About"], Wording(await Service().SummaryAsync(default)));

            await Service().RemoveAsync(null, republish: true, default);
            var left = await DraftAsync();
            Assert.Equal("My heading", left.Text["home.heading"]);
            Assert.DoesNotContain("about.body", left.Text.Keys);
        }

        [Fact]
        public async Task One_pages_wording_can_go_by_itself()
        {
            await Service().AddAsync(Ask, default);
            await PublishAsync(PublishSiteContentCommand.KeepSamples);

            await Service().RemoveAsync("About", republish: true, default);

            Assert.Equal(["Home"], Wording(await Service().SummaryAsync(default)));
            Assert.Equal((2, 2, 2, 1), await CountsAsync());
            var live = Json((await host.Context.SiteContentVersions.OrderByDescending(v => v.Version).FirstAsync()).Json);
            Assert.False(live.GetProperty("text").TryGetProperty("about.body", out _));
            Assert.Equal(["home.heading"], live.GetProperty("sampleFields").EnumerateArray().Select(f => f.GetString()));
        }

        [Fact]
        public async Task Removing_them_all_takes_them_off_a_live_site_too()
        {
            await Service().AddAsync(Ask, default);
            await PublishAsync(PublishSiteContentCommand.KeepSamples);
            var draft = await host.Context.SiteContentDrafts.SingleAsync();
            draft.Json = draft.Json.Replace("Jane Doe Photo", "Unpublished name");
            await host.Context.SaveChangesAsync();

            await Service().RemoveAsync(null, republish: true, default);

            var live = (await host.Context.SiteContentVersions.OrderByDescending(v => v.Version).FirstAsync()).Json;
            Assert.DoesNotContain("sample", live, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("Unpublished name", live);
            Assert.False(Entry().TryGetProperty("samples", out _));
            Assert.Empty(await SessionsAsync(samples: true));

            // Their addresses are free again
            await Service().AddAsync(Ask, default);
            Assert.Equal((2, 2, 2, 1), await CountsAsync());
        }

        // ---- The rails

        [Fact]
        public async Task A_sample_session_is_never_bookable()
        {
            await Service().AddAsync(Ask, default);
            // Whatever its row says
            await host.Context.ProductSessions.ForEachAsync(s => s.IsBookable = true);
            await host.Context.SaveChangesAsync();

            var sessions = await SessionsAsync();
            Assert.All(sessions, s => Assert.Equal((false, true, null), (s.IsBookable, s.IsSample, s.DepositCents)));
            Assert.Equal("https://images.example.com/samples/coast/v3/full", sessions[0].CoverPhoto!.SrcBase);
            Assert.Equal([480, 960], sessions[0].CoverPhoto!.Widths);
            Assert.Null(sessions[1].CoverPhoto);

            await Assert.ThrowsAsync<NotFoundException>(() => new GetBookingAvailabilityQueryHandler(host.Context, null!, TimeProvider.System, NullLogger<GetBookingAvailabilityQueryHandler>.Instance)
                .Handle(new GetBookingAvailabilityQuery("engagement", 2027, 1), default));
        }

        [Fact]
        public async Task Samples_dont_count_towards_what_a_site_can_have()
        {
            await Service().AddAsync(Ask, default);
            for (var i = 0; i < Testimonial.MaxShown; i++)
            {
                await new CreateTestimonialCommandHandler(host.Context, TimeProvider.System, Publisher()).Handle(new CreateTestimonialCommand($"Real {i}", "Someone"), default);
            }
            var shown = await host.Context.ShownAsync(default);
            Assert.Equal(Testimonial.MaxShown, shown.Count);
            Assert.DoesNotContain(shown, t => t.Sample);
            await Assert.ThrowsAsync<ConflictException>(() => new CreateTestimonialCommandHandler(host.Context, TimeProvider.System, Publisher()).Handle(new CreateTestimonialCommand("One more", "Someone"), default));

            // Making a sample real does count
            await Assert.ThrowsAsync<ConflictException>(() => ChangeATestimonialAsync("Now mine."));

            // And no photo of theirs was ever stored
            Assert.Empty(host.Context.Photos);
        }

        [Fact]
        public async Task Sample_wording_doesnt_tick_the_about_step()
        {
            await Service().AddAsync(Ask, default);
            await PublishAsync(PublishSiteContentCommand.KeepSamples);
            Assert.False(await AboutDoneAsync());

            var draft = await host.Context.SiteContentDrafts.SingleAsync();
            draft.Json = draft.Json.Replace("and I work in Tampa", "and this is really me");
            await host.Context.SaveChangesAsync();
            await PublishAsync(null);
            Assert.True(await AboutDoneAsync());
        }

        [Fact]
        public void No_request_is_held_back_by_a_module_and_every_one_a_person_sends_needs_a_policy()
        {
            Assert.Null(RequestModules.For(typeof(AddSampleContentCommand)));
            Assert.False(new AddSampleContentCommandValidator(Catalog).Validate(new AddSampleContentCommand("pets")).IsValid);
            Assert.True(new AddSampleContentCommandValidator(Catalog).Validate(new AddSampleContentCommand("families", "Jane", "Tampa")).IsValid);
            Assert.DoesNotContain("Jane", new AddSampleContentCommand("families", "Jane", "Tampa").ToString());
        }

        // ---- Helpers

        private IMultiTenantContextAccessor<ElysianTenantInfo> Accessor()
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(tenant));
            return accessor.Object;
        }

        private EdgeSites Edges() => new(store, platform, NullLogger<EdgeSites>.Instance);
        private PlacementResolver Resolver() => new(host.Context, Options.Create(new PhotoStorageSettings()));
        private SampleEdge Edge() => new(host.Context, platform, Templates, Accessor(), NullLogger<SampleEdge>.Instance, Resolver(), Edges(), Edges());
        private SiteContentReader Reader() => new(host.Context, Templates, Accessor());
        private SiteExtrasPublisher Publisher() => new(host.Context, platform, Edges(), Accessor(), NullLogger<SiteExtrasPublisher>.Instance, Templates, Edge());

        private ITenantModuleService Modules()
        {
            var service = new Mock<ITenantModuleService>();
            service.Setup(m => m.GetActiveModulesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(modules);
            return service.Object;
        }

        private SampleContentService Service() => new(host.Context, platform, Catalog, Reader(), Modules(), TimeProvider.System, Edge(), Publisher(), NullLogger<SampleContentService>.Instance);

        private Task<SiteContentPublishedModel> PublishAsync(string? samples) =>
            new PublishSiteContentCommandHandler(host.Context, platform, Reader(), Edges(), NullLogger<PublishSiteContentCommandHandler>.Instance, Service())
                .Handle(new PublishSiteContentCommand(samples), default);

        private Task<SiteContentPreviewModel> PreviewAsync()
        {
            var tokens = new Mock<ISitePreviewTokens>();
            tokens.Setup(t => t.IsValid("test", "token")).Returns(true);
            return new GetSiteContentPreviewQueryHandler(Reader(), tokens.Object, Edge()).Handle(new GetSiteContentPreviewQuery("token"), default);
        }

        private static IPhotoStorage Storage()
        {
            var storage = new Mock<IPhotoStorage>();
            storage.Setup(s => s.GetPublicUrl(It.IsAny<string>())).Returns<string>(path => $"https://images.example.com/photos/{path}");
            return storage.Object;
        }

        private Elysian.Application.Features.Payments.Deposits Deposits() =>
            Sites.HomeSummaryTests.Deposits(host.Context, host.TenantAccessor, TimeProvider.System, "Required");

        private Task<List<Elysian.Application.Features.Booking.Models.BookingSessionModel>> SessionsAsync(bool samples = false) =>
            new GetBookingSessionsQueryHandler(host.Context, Storage(), host.TenantAccessor, Deposits(), Catalog).Handle(new GetBookingSessionsQuery(Samples: samples), default);

        private async Task ChangeATestimonialAsync(string quote)
        {
            var first = await host.Context.Testimonials.AsNoTracking().Where(t => t.IsSample || quote == "Two.").OrderBy(t => t.SortOrder).FirstAsync();
            await new UpdateTestimonialCommandHandler(host.Context, TimeProvider.System, Publisher()).Handle(new UpdateTestimonialCommand(first.TestimonialId, quote, "Ana"), default);
        }

        private async Task SaveSessionAsync(string slug)
        {
            var product = await host.Context.Products.AsNoTracking().SingleAsync(p => p.SerialNumber == slug);
            var user = new Mock<IClaimsPrincipalAccessor>();
            user.SetupGet(u => u.IsAuthenticated).Returns(true);
            user.SetupGet(u => u.UserId).Returns("owner");
            await new SaveProductCommandHandler(host.Context, user.Object, host.TenantAccessor, Edge()).Handle(new SaveProductCommand(
                new SaveProductRequest("Mine", "Mine", slug, "", [], product.ProductId, ProductTypeId: (int)ProductTypes.Session, Price: 450m,
                    Session: new SaveProductSession(60, null, "Portraits", null, null, null, 0, true, null))), default);
        }

        private async Task<bool> AboutDoneAsync()
        {
            var settings = Options.Create(new TenantSettingsOptions());
            var manifests = new Elysian.Application.Features.Sites.SiteManifestReader(host.Context, Accessor(), new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()), settings, Templates);
            var home = await new GetHomeSummaryQueryHandler(host.Context, Modules(), manifests, Accessor(), TimeProvider.System, Templates).Handle(new GetHomeSummaryQuery(), default);
            return home.Checklist.Single(c => c.Key == HomeChecklistKeys.About).Done;
        }

        private async Task<Photo> AddPhotoAsync(string category)
        {
            var photo = new Photo
            {
                PhotoId = Guid.NewGuid(), Category = category, Status = PhotoStatus.Ready, Version = 1, Width = 2400, Height = 1600, VariantWidths = [480], OriginalBlobName = "o", OriginalFileName = "a.jpg",
            };
            host.Context.Photos.Add(photo);
            await host.Context.SaveChangesAsync();
            return photo;
        }

        private async Task<(int Sessions, int Testimonials, int Posts, int Notes)> CountsAsync()
        {
            using var context = host.OtherContext();
            return (await context.LiveSessions().CountAsync(), await context.Testimonials.CountAsync(), await context.Posts.CountAsync(),
                await context.TenantSettings.CountAsync(s => s.Section == SampleState.Section));
        }

        private async Task<SiteContentDocument> DraftAsync() => SiteContentDocument.FromJson((await host.Context.SiteContentDrafts.AsNoTracking().SingleAsync()).Json);
        private static IEnumerable<string> Wording(SampleContentModel model) => model.Items.Where(i => i.Kind == SampleKinds.Wording).Select(i => i.Id);
        private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;
        private JsonElement Entry() => Json(store.Values["host:jane.example.com"]);
        private IEnumerable<string?> Slots() => Entry().GetProperty("samples").GetProperty("slots").EnumerateArray().Select(s => s.GetString());
        private IEnumerable<string?> Categories() => Entry().GetProperty("samples").GetProperty("categories").EnumerateArray().Select(s => s.GetString());
        private string Starter() => Entry().GetProperty("samples").GetProperty("starter").GetString()!;

        private sealed class Store : IEdgeConfigStore
        {
            public Dictionary<string, string> Values { get; } = [];
            public List<string> Log { get; } = [];
            public bool Fails { get; set; }
            public bool IsConfigured => true;

            public Task PutAsync(string key, string json, CancellationToken cancellationToken)
            {
                if (Fails)
                {
                    throw new InvalidOperationException("The edge could not be reached.");
                }
                Values[key] = json;
                Log.Add($"put {key}");
                return Task.CompletedTask;
            }

            public Task DeleteAsync(string key, CancellationToken cancellationToken)
            {
                Values.Remove(key);
                Log.Add($"delete {key}");
                return Task.CompletedTask;
            }
        }

        /// <summary>Refuses one save, the way the database does when another got there first</summary>
        private sealed class FailingSave : SaveChangesInterceptor
        {
            public Action? Before { get; set; }

            public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                if (Before is not { } before)
                {
                    return base.SavingChangesAsync(eventData, result, cancellationToken);
                }
                Before = null;
                before();
                eventData.Context!.ChangeTracker.Clear();
                throw new DbUpdateException("Cannot insert duplicate key row in object 'TenantSetting'.");
            }
        }
    }
}
