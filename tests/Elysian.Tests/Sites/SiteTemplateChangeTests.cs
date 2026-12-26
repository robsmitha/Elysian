using Elysian.Application.Exceptions;
using Elysian.Application.Features.Placements;
using Elysian.Application.Features.Placements.Commands;
using Elysian.Application.Features.Placements.Models;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Sites
{
    /// <summary>
    /// Moving a site from one shared template to another: the new look's images first, the switch second
    /// </summary>
    public sealed class SiteTemplateChangeTests : IDisposable
    {
        private static string Schema(string key, string name, string palette, string font, int? order = null, int version = 1) => $$"""
            {
              "key": "{{key}}", "version": {{version}},{{(order is { } o ? $" \"order\": {o}," : "")}} "name": "{{name}}", "description": "How {{name}} looks.",
              "allowCustomAccent": true,
              "palettes": [
                { "key": "{{palette}}", "name": "First", "background": "#ffffff", "surface": "#f3f5f7", "text": "#16181d", "muted": "#4a5160", "accent": "#1f5f4f", "onAccent": "#ffffff" },
                { "key": "night", "name": "Night", "background": "#101214", "surface": "#181b1f", "text": "#f2f3f5", "muted": "#b3b9c2", "accent": "#e8b84a", "onAccent": "#101214" }
              ],
              "fonts": [ { "key": "{{font}}", "name": "First" }, { "key": "shared", "name": "Shared" } ],
              "fields": [ { "key": "home.heading", "label": "Heading", "group": "Home", "maxLength": 60, "required": true, "default": "Hello" } ],
              "links": [ "instagram" ],
              "categories": [ { "slug": "weddings", "name": "Weddings" } ]
            }
            """;

        private static string Manifest(string prefix, double ratio) => $$"""
            {
              "version": 1,
              "site": { "name": "", "publicUrl": "" },
              "categories": [ { "slug": "weddings", "name": "Weddings", "hasGallery": true, "hasStories": false } ],
              "pages": [ { "key": "home", "name": "Home", "path": "/" }, { "key": "site", "name": "Whole site", "path": "/" } ],
              "spots": [ { "key": "home-hero", "label": "Hero", "page": "home" }, { "key": "site-default", "label": "Fallback", "page": "site" } ],
              "placements": {
                "recipeVersion": 1,
                "siteDefaultKey": "site-default",
                "slots": [ { "key": "home-hero", "name": "{{prefix}}home-hero", "ratio": {{ratio}}, "widths": [320, 640], "alt": "Featured" } ]
              }
            }
            """;

        internal static readonly SiteTemplateCatalog Catalog = SiteTemplateCatalog.FromFiles([
            (Schema("classic", "Classic", "linen", "serif"), Manifest("", 2.2)),
            (Schema("gallery", "Gallery", "paper", "sans"), Manifest("g-", 0.8)),
            // A template with no image slots of its own can't be moved to
            (Schema("plain", "Plain", "paper", "sans"), null),
        ]);

        private readonly TestHost host = new();
        private readonly PlatformContext platform;
        private readonly ElysianTenantInfo tenant = TestHost.Tenant with { Runtime = RuntimeNames.Cloud, TemplateKey = "classic", TemplateVersion = 1 };
        private readonly List<PlacementPublishMessage> queued = [];
        private readonly List<string> steps = [];
        private bool edgeFails;
        private bool queueFails;

        public SiteTemplateChangeTests()
        {
            platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            platform.Tenants.Add(tenant with { });
            platform.SaveChanges();
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        private IMultiTenantContextAccessor<ElysianTenantInfo> Accessor()
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(tenant));
            return accessor.Object;
        }

        private IPlacementPublishQueue Queue()
        {
            var queue = new Mock<IPlacementPublishQueue>();
            queue.Setup(q => q.SendAsync(It.IsAny<PlacementPublishMessage>(), It.IsAny<TimeSpan?>(), It.IsAny<CancellationToken>()))
                .Returns((PlacementPublishMessage m, TimeSpan? _, CancellationToken _) =>
                {
                    if (queueFails)
                    {
                        throw new InvalidOperationException("The queue could not be reached.");
                    }
                    queued.Add(m);
                    steps.Add($"queue {m.Reason}");
                    return Task.CompletedTask;
                });
            return queue.Object;
        }

        private SiteTemplateChanger Changer(bool withQueue = true, SiteTemplateCatalog? catalog = null)
        {
            var hostMap = new Mock<IEdgeHostMap>();
            hostMap.Setup(m => m.SyncAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns(async (string identifier, CancellationToken _) =>
                {
                    if (edgeFails)
                    {
                        throw new InvalidOperationException("The edge could not be reached.");
                    }
                    // What the edge is told is whatever the tenant's record says at that moment
                    var row = await platform.Tenants.AsNoTracking().SingleAsync();
                    steps.Add($"edge {identifier} {row.TemplateKey}@{row.TemplateVersion}{(row.ContentVersion is { } v ? $" showing {v}" : "")}");
                });
            return new SiteTemplateChanger(host.Context, platform, catalog ?? Catalog, Accessor(), hostMap: hostMap.Object, queue: withQueue ? Queue() : null, contentEdge: ContentEdge());
        }

        private readonly Dictionary<int, string> written = [];
        private bool contentEdgeFails;

        private ISiteContentEdge ContentEdge()
        {
            var edge = new Mock<ISiteContentEdge>();
            edge.Setup(e => e.WriteVersionAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Returns((string identifier, int version, string key, int templateVersion, string json, CancellationToken _) =>
                {
                    if (contentEdgeFails)
                    {
                        throw new InvalidOperationException("The edge could not be reached.");
                    }
                    written[version] = json;
                    steps.Add($"write {identifier} {version} {key}@{templateVersion}");
                    return Task.CompletedTask;
                });
            return edge.Object;
        }

        /// <summary>The site as it is after its owner published this, with nothing changed since</summary>
        private async Task PublishedAsync(SiteContentDocument content)
        {
            await SaveDraftAsync(content.Normalize());
            host.Context.SiteContentVersions.Add(new SiteContentVersion { Version = 3, Json = content.Normalize().ToJson(), TemplateKey = "classic", TemplateVersion = 1 });
            await host.Context.SaveChangesAsync();
            var row = await platform.Tenants.SingleAsync();
            row.ContentVersion = 3;
            await platform.SaveChangesAsync();
        }

        private Task<SiteContentModel> GetAsync() => new GetSiteContentQueryHandler(host.Context, Reader(), Changer()).Handle(new GetSiteContentQuery(), default);

        private static SiteContentDocument Wording(string heading, string palette = "linen", string? accent = "#1f5f4f") => new()
        {
            Theme = new SiteContentTheme(palette, accent, "shared"),
            Text = new Dictionary<string, string> { ["home.heading"] = heading },
            Categories = [new SiteContentCategory("weddings", "Elopements")],
        };

        private SiteContentReader Reader() => new(host.Context, Catalog, Accessor());

        private Task<SiteTemplateChangeModel> ChangeAsync(string? template, bool withQueue = true) =>
            new ChangeSiteTemplateCommandHandler(Reader(), Catalog, Changer(withQueue)).Handle(new ChangeSiteTemplateCommand(template), default);

        private async Task SaveDraftAsync(SiteContentDocument content)
        {
            host.Context.SiteContentDrafts.Add(new SiteContentDraft { Json = content.ToJson(), TemplateKey = "classic", TemplateVersion = 1 });
            await host.Context.SaveChangesAsync();
        }

        // ---- Asking

        [Fact]
        public async Task Templates_are_listed_in_the_order_they_ask_for_and_the_rest_by_name_after_them()
        {
            var catalog = SiteTemplateCatalog.FromFiles([
                (Schema("alpha", "Alpha", "paper", "sans"), Manifest("al-", 1)),
                (Schema("beta", "beta", "paper", "sans"), Manifest("be-", 1)),
                (Schema("second", "Second", "paper", "sans", order: 2), Manifest("se-", 1)),
                // The newest version's place is the one that counts
                (Schema("first", "Zebra", "paper", "sans", order: 9), Manifest("z1-", 1)),
                (Schema("first", "Zebra", "paper", "sans", order: 1, version: 2), Manifest("z2-", 1)),
                (Schema("bare", "Bare", "paper", "sans", order: 0), null),
            ]);

            Assert.Equal([("first", 2), ("second", 1), ("alpha", 1), ("beta", 1)], catalog.Choices().Select(t => (t.Key, t.Version)));

            // A new site's list and an owner's are the same one
            var forNewSites = await new GetSiteTemplatesQueryHandler(catalog).Handle(new GetSiteTemplatesQuery(), default);
            Assert.Equal(catalog.Choices().Select(t => t.Key), forNewSites.Select(t => t.Key));
        }

        [Fact]
        public async Task A_site_is_offered_and_can_move_to_only_its_own_platforms_templates()
        {
            var catalog = SiteTemplateCatalog.FromFiles([
                (Schema("classic", "Classic", "linen", "serif"), Manifest("", 2.2)),
                (Schema("gallery", "Gallery", "paper", "sans"), Manifest("g-", 0.8)),
                (Schema("haven", "Haven", "paper", "sans").Replace("\"key\": \"haven\",", "\"key\": \"haven\", \"platform\": \"stays\","), Manifest("hv-", 1.6)),
            ]);

            // This site is a photographer's, whether or not its record says so
            Assert.Equal(["classic", "gallery"], Changer(catalog: catalog).Options().Select(o => o.Key));
            var reader = new SiteContentReader(host.Context, catalog, Accessor());
            await Assert.ThrowsAsync<CustomValidationException>(() =>
                new ChangeSiteTemplateCommandHandler(reader, catalog, Changer(catalog: catalog)).Handle(new ChangeSiteTemplateCommand("haven"), default));
            Assert.Empty(queued);
            Assert.Null(await Changer(catalog: catalog).PendingAsync(default));
        }

        [Fact]
        public async Task The_templates_on_offer_are_the_ones_with_their_own_image_slots()
        {
            var options = Changer().Options();

            Assert.Equal([("classic", true), ("gallery", false)], options.Select(o => (o.Key, o.Current)));
            Assert.Equal("How Gallery looks.", options[1].Description);
            // Each says the shape it crops a spot to, so a change can be looked at before it is made
            Assert.Equal([("home-hero", 2.2)], options[0].Shapes!.Select(s => (s.Key, s.Ratio)));
            Assert.Equal([("home-hero", 0.8)], options[1].Shapes!.Select(s => (s.Key, s.Ratio)));
            Assert.All(options, o => Assert.All(o.Shapes!, s => Assert.False(string.IsNullOrWhiteSpace(s.Label))));
        }

        [Fact]
        public async Task A_site_on_an_older_version_can_move_up_to_the_newest_and_keeps_its_colours_and_font()
        {
            var catalog = SiteTemplateCatalog.FromFiles([
                (Schema("classic", "Classic", "linen", "serif"), Manifest("", 2.2)),
                (Schema("classic", "Classic", "linen", "serif", version: 2), Manifest("cl2-", 2.2)),
                (Schema("gallery", "Gallery", "paper", "sans"), Manifest("g-", 0.8)),
            ]);
            var reader = new SiteContentReader(host.Context, catalog, Accessor());
            var changer = Changer(catalog: catalog);
            await SaveDraftAsync(new SiteContentDocument { Theme = new SiteContentTheme("linen", "#1f5f4f", "serif") });

            // The newest Classic is on offer, and isn't said to be the one the site has
            Assert.Equal([("classic", 2, false), ("gallery", 1, false)], changer.Options().Select(o => (o.Key, o.Version, o.Current)));

            var change = await new ChangeSiteTemplateCommandHandler(reader, catalog, changer).Handle(new ChangeSiteTemplateCommand("classic"), default);
            Assert.Equal(("classic", 2), (change.TemplateKey, change.TemplateVersion));
            // Nothing has moved until its images are ready
            Assert.Equal(1, (await platform.Tenants.AsNoTracking().SingleAsync()).TemplateVersion);

            Assert.True(await changer.CompleteAsync("classic", 2, default));
            var row = await platform.Tenants.AsNoTracking().SingleAsync();
            Assert.Equal(("classic", 2), (row.TemplateKey, row.TemplateVersion));
            var draft = await host.Context.SiteContentDrafts.AsNoTracking().SingleAsync();
            Assert.Equal(2, draft.TemplateVersion);
            Assert.Equal(new SiteContentTheme("linen", "#1f5f4f", "serif"), SiteContentDocument.FromJson(draft.Json).Theme);
        }

        [Fact]
        public async Task Asking_for_a_change_records_it_and_queues_the_new_templates_images_and_changes_nothing_else()
        {
            var change = await ChangeAsync(" Gallery ");

            Assert.Equal(("gallery", 1, "Gallery"), (change.TemplateKey, change.TemplateVersion, change.TemplateName));
            var message = Assert.Single(queued);
            Assert.Equal((tenant.Identifier, SiteTemplateChanger.PublishReason, "gallery", 1), (message.Tenant, message.Reason, message.TemplateKey, message.TemplateVersion));

            // Still on the old template, and the editing screen can say a change is under way
            Assert.Equal("classic", (await platform.Tenants.AsNoTracking().SingleAsync()).TemplateKey);
            Assert.Equal("gallery", (await Changer().PendingAsync(default))!.TemplateKey);
            var model = await new GetSiteContentQueryHandler(host.Context, Reader(), Changer()).Handle(new GetSiteContentQuery(), default);
            Assert.Equal("classic", model.Template.Key);
            Assert.Equal("gallery", model.TemplateChange!.TemplateKey);
            Assert.Equal(2, model.Templates!.Count);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("nope")]
        [InlineData("plain")]
        public async Task A_template_that_cannot_be_moved_to_is_refused(string? template)
        {
            await Assert.ThrowsAsync<CustomValidationException>(() => ChangeAsync(template));
            Assert.Empty(queued);
            Assert.Null(await Changer().PendingAsync(default));
        }

        [Fact]
        public async Task The_template_a_site_is_already_on_is_refused_and_so_is_a_host_that_cannot_render()
        {
            await Assert.ThrowsAsync<ConflictException>(() => ChangeAsync("classic"));
            await Assert.ThrowsAsync<ConflictException>(() => ChangeAsync("gallery", withQueue: false));
            Assert.Null(await Changer().PendingAsync(default));
        }

        [Fact]
        public async Task A_change_can_be_given_up_before_it_finishes()
        {
            await ChangeAsync("gallery");
            await new CancelSiteTemplateChangeCommandHandler(Reader(), Changer()).Handle(new CancelSiteTemplateChangeCommand(), default);

            Assert.Null(await Changer().PendingAsync(default));
            // The images may still be rendered, but the site is not moved
            Assert.False(await Changer().CompleteAsync("gallery", 1, default));
            Assert.Equal("classic", (await platform.Tenants.AsNoTracking().SingleAsync()).TemplateKey);
        }

        // ---- Finishing

        [Fact]
        public async Task Finishing_moves_the_draft_then_the_record_then_the_edge()
        {
            await SaveDraftAsync(new SiteContentDocument
            {
                Theme = new SiteContentTheme("linen", "#1f5f4f", "shared"),
                Text = new Dictionary<string, string> { ["home.heading"] = "What I wrote" },
                Links = new Dictionary<string, string> { ["instagram"] = "https://www.instagram.com/example" },
                Categories = [new SiteContentCategory("weddings", "Elopements")],
            });
            await ChangeAsync("gallery");
            steps.Clear();

            Assert.True(await Changer().CompleteAsync("gallery", 1, default));

            var row = await platform.Tenants.AsNoTracking().SingleAsync();
            Assert.Equal(("gallery", 1), (row.TemplateKey, row.TemplateVersion));
            // The edge is told only once the record says gallery, and a follow-up publish catches late picks
            Assert.Equal(["edge test gallery@1", $"queue {SiteTemplateChanger.SettledReason}"], steps);
            Assert.Null(await Changer().PendingAsync(default));

            var draft = await host.Context.SiteContentDrafts.AsNoTracking().SingleAsync();
            Assert.Equal(("gallery", 1), (draft.TemplateKey, draft.TemplateVersion));
            var content = SiteContentDocument.FromJson(draft.Json);
            // Wording, links and category names are kept; a palette the new template lacks becomes its first,
            // and the accent chosen against it goes too; a font both have is kept
            Assert.Equal("What I wrote", content.Text["home.heading"]);
            Assert.Equal("https://www.instagram.com/example", content.Links["instagram"]);
            Assert.Equal("Elopements", content.Categories[0].Name);
            Assert.Equal(new SiteContentTheme("paper", null, "shared"), content.Theme);
            Assert.Empty(content.Validate(Catalog.Find("gallery", 1)!));
        }

        [Fact]
        public async Task A_published_site_shows_its_wording_in_the_new_template_and_has_nothing_left_to_publish()
        {
            await PublishedAsync(Wording("What I wrote"));
            host.Context.Testimonials.Add(new Testimonial { Quote = "Lovely.", Name = "Ana", Status = Elysian.Domain.Constants.TestimonialStatuses.Shown, Source = Elysian.Domain.Constants.TestimonialSources.Owner });
            await host.Context.SaveChangesAsync();
            await ChangeAsync("gallery");
            steps.Clear();

            Assert.True(await Changer().CompleteAsync("gallery", 1, default));
            (tenant.TemplateKey, tenant.TemplateVersion) = ("gallery", 1);

            // The version is there before anything names it, and one write moves visitors to the template and its version together
            Assert.Equal(["write test 4 gallery@1", "edge test gallery@1 showing 4", $"queue {SiteTemplateChanger.SettledReason}"], steps);
            Assert.Equal(4, (await platform.Tenants.AsNoTracking().SingleAsync()).ContentVersion);
            var live = SiteContentDocument.FromJson(written[4]);
            Assert.Equal("What I wrote", live.Text["home.heading"]);
            // The accent chosen against the old template's colours goes, for visitors as in the draft
            Assert.Equal(new SiteContentTheme("paper", null, "shared"), live.Theme);
            Assert.Contains("Lovely.", written[4]);

            var model = await GetAsync();
            Assert.Equal(4, model.PublishedVersion);
            Assert.False(model.HasUnpublishedChanges);
        }

        [Fact]
        public async Task What_was_not_published_is_not_published_by_a_change_of_template()
        {
            await PublishedAsync(Wording("Live"));
            var draft = await host.Context.SiteContentDrafts.SingleAsync();
            draft.Json = Wording("Still thinking").Normalize().ToJson();
            await host.Context.SaveChangesAsync();
            await ChangeAsync("gallery");

            Assert.True(await Changer().CompleteAsync("gallery", 1, default));
            (tenant.TemplateKey, tenant.TemplateVersion) = ("gallery", 1);

            Assert.Contains("Live", written[4]);
            Assert.DoesNotContain("Still thinking", written[4]);
            var model = await GetAsync();
            Assert.Equal("Still thinking", model.Draft.Text["home.heading"]);
            Assert.True(model.HasUnpublishedChanges);
        }

        [Fact]
        public async Task A_site_never_published_is_not_published_by_a_change_of_template()
        {
            await SaveDraftAsync(Wording("Not yet").Normalize());
            await ChangeAsync("gallery");
            Assert.True(await Changer().CompleteAsync("gallery", 1, default));

            Assert.Empty(written);
            Assert.Null((await platform.Tenants.AsNoTracking().SingleAsync()).ContentVersion);
            Assert.Empty(await host.Context.SiteContentVersions.ToListAsync());
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Finishing_again_after_the_edge_failed_makes_no_second_version(bool atTheVersion)
        {
            await PublishedAsync(Wording("What I wrote"));
            await ChangeAsync("gallery");
            steps.Clear();
            (contentEdgeFails, edgeFails) = (atTheVersion, !atTheVersion);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Changer().CompleteAsync("gallery", 1, default));
            // Nothing names a version that the edge doesn't have
            Assert.Equal(atTheVersion ? 3 : 4, (await platform.Tenants.AsNoTracking().SingleAsync()).ContentVersion);

            (contentEdgeFails, edgeFails) = (false, false);
            Assert.True(await Changer().CompleteAsync("gallery", 1, default));
            Assert.Equal([3, 4], await host.Context.SiteContentVersions.Select(v => v.Version).Order().ToListAsync());
            Assert.Contains("edge test gallery@1 showing 4", steps);
        }

        [Fact]
        public async Task A_site_that_changed_before_its_wording_was_published_again_is_compared_with_what_visitors_see()
        {
            // As a change used to leave it: the live version is still the old template's, and the draft fits the new one
            var gallery = Catalog.Find("gallery", 1)!;
            await PublishedAsync(Wording("What I wrote", accent: null));
            var draft = await host.Context.SiteContentDrafts.SingleAsync();
            draft.Json = SiteTemplateChanger.Fitted(Wording("What I wrote", accent: null).Normalize(), gallery).ToJson();
            await host.Context.SaveChangesAsync();
            (tenant.TemplateKey, tenant.TemplateVersion) = ("gallery", 1);
            Assert.False((await GetAsync()).HasUnpublishedChanges);

            // Edited since
            draft.Json = SiteTemplateChanger.Fitted(Wording("Something new", accent: null).Normalize(), gallery).ToJson();
            await host.Context.SaveChangesAsync();
            Assert.True((await GetAsync()).HasUnpublishedChanges);

            // Visitors still get the accent picked for the old colours, which the draft has dropped
            draft.Json = SiteTemplateChanger.Fitted(Wording("What I wrote").Normalize(), gallery).ToJson();
            (await host.Context.SiteContentVersions.SingleAsync()).Json = Wording("What I wrote").Normalize().ToJson();
            await host.Context.SaveChangesAsync();
            Assert.True((await GetAsync()).HasUnpublishedChanges);
        }

        [Fact]
        public void Formatted_wording_comes_along_only_where_the_new_template_has_a_formatted_field_for_it()
        {
            var doc = Elysian.Tests.RichText.Docs.Words("Hello there");
            var content = new SiteContentDocument
            {
                Theme = new SiteContentTheme("night", null, "shared"),
                Text = new Dictionary<string, string> { ["home.heading"] = "Hello there" },
                Rich = new Dictionary<string, System.Text.Json.JsonElement> { ["home.heading"] = doc },
            };
            var formatted = SiteTemplate.FromJson(Schema("gallery", "Gallery", "paper", "sans").Replace("\"maxLength\": 60", "\"type\": \"richtext\", \"maxLength\": 60"));

            Assert.Equal(doc.GetRawText(), SiteTemplateChanger.Fitted(content, formatted).Rich!["home.heading"].GetRawText());

            // A template where that field is plain keeps the words and lets the formatting go, so the draft still fits it
            var plain = SiteTemplateChanger.Fitted(content, Catalog.Find("gallery", 1)!);
            Assert.Null(plain.Rich);
            Assert.Equal("Hello there", plain.Text["home.heading"]);
            Assert.Empty(plain.Normalize().Validate(Catalog.Find("gallery", 1)!));
        }

        [Fact]
        public void A_palette_both_templates_have_keeps_its_accent_when_it_still_reads()
        {
            var gallery = Catalog.Find("gallery", 1)!;
            var kept = SiteTemplateChanger.Fitted(new SiteContentDocument { Theme = new SiteContentTheme("night", "#e8b84a", "serif") }, gallery);
            Assert.Equal(new SiteContentTheme("night", "#e8b84a", "sans"), kept.Theme);

            // An accent that can't be read on the palette doesn't come along
            var dropped = SiteTemplateChanger.Fitted(new SiteContentDocument { Theme = new SiteContentTheme("night", "#101214", "shared") }, gallery);
            Assert.Equal(new SiteContentTheme("night", null, "shared"), dropped.Theme);
        }

        [Fact]
        public async Task When_the_edge_cannot_be_told_the_change_stays_under_way_and_finishing_again_completes_it()
        {
            await ChangeAsync("gallery");
            edgeFails = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => Changer().CompleteAsync("gallery", 1, default));
            Assert.NotNull(await Changer().PendingAsync(default));

            edgeFails = false;
            Assert.True(await Changer().CompleteAsync("gallery", 1, default));
            Assert.Null(await Changer().PendingAsync(default));
            Assert.Equal("gallery", (await platform.Tenants.AsNoTracking().SingleAsync()).TemplateKey);
        }

        [Fact]
        public async Task Only_the_change_that_was_asked_for_last_is_finished()
        {
            await ChangeAsync("gallery");
            Assert.False(await Changer().CompleteAsync("classic", 1, default));
            Assert.False(await Changer().CompleteAsync("gallery", 7, default));
            Assert.Equal("classic", (await platform.Tenants.AsNoTracking().SingleAsync()).TemplateKey);
        }

        // ---- The whole way: the queue message renders the new template's images, then the site moves

        [Fact]
        public async Task The_new_templates_images_are_all_written_before_the_site_is_pointed_at_it()
        {
            await ChangeAsync("gallery");
            steps.Clear();

            var result = await PublishHandler().Handle(new PublishPlacementsCommand(queued[0]), default);

            Assert.Equal(PlacementPublishOutcome.Published, result.Outcome);
            // The gallery template's own files, never the classic ones the site is still showing
            var uploads = steps.Where(s => s.StartsWith("upload")).ToList();
            Assert.Equal(["upload test/g-home-hero-320.webp", "upload test/g-home-hero-640.webp"], uploads);
            Assert.True(steps.IndexOf("edge test gallery@1") > steps.IndexOf(uploads[^1]), string.Join(" | ", steps));
            Assert.Equal("gallery", (await platform.Tenants.AsNoTracking().SingleAsync()).TemplateKey);
        }

        [Fact]
        public async Task A_site_moving_back_to_images_it_already_has_still_moves()
        {
            await ChangeAsync("gallery");
            var handler = PublishHandler();
            await handler.Handle(new PublishPlacementsCommand(queued[0]), default);

            // Asked for again by a retry of the same message: nothing to render, and the site is where it should be
            steps.Clear();
            var again = await handler.Handle(new PublishPlacementsCommand(queued[0]), default);
            Assert.Equal(PlacementPublishOutcome.UpToDate, again.Outcome);
            Assert.DoesNotContain(steps, s => s.StartsWith("upload"));
            Assert.Equal("gallery", (await platform.Tenants.AsNoTracking().SingleAsync()).TemplateKey);
        }

        [Fact]
        public async Task An_ordinary_publish_while_a_change_is_under_way_leaves_the_site_where_it_is()
        {
            await ChangeAsync("gallery");
            steps.Clear();

            await PublishHandler().Handle(new PublishPlacementsCommand(new PlacementPublishMessage(tenant.Identifier!, "update-photo")), default);

            Assert.Contains("upload test/home-hero-640.webp", steps);
            Assert.DoesNotContain(steps, s => s.StartsWith("edge"));
            Assert.Equal("classic", (await platform.Tenants.AsNoTracking().SingleAsync()).TemplateKey);
            Assert.NotNull(await Changer().PendingAsync(default));
        }

        private readonly Dictionary<string, PlacementMetadata> files = [];

        // ---- When it can't be finished: the owner is told, and is never left unable to choose

        [Fact]
        public async Task A_change_whose_last_try_fails_is_marked_failed_and_not_before()
        {
            await ChangeAsync("gallery");
            uploadFails = true;

            for (var attempt = 1; attempt < PublishPlacementsCommandHandler.LastTry; attempt++)
            {
                await Assert.ThrowsAsync<IOException>(() => PublishHandler().Handle(new PublishPlacementsCommand(queued[0], attempt), default));
                Assert.False((await Changer().PendingAsync(default))!.Failed);
            }

            // It still throws, so the message goes to the poison queue
            await Assert.ThrowsAsync<IOException>(() => PublishHandler().Handle(new PublishPlacementsCommand(queued[0], PublishPlacementsCommandHandler.LastTry), default));
            Assert.True((await Changer().PendingAsync(default))!.Failed);
            Assert.Equal("classic", (await platform.Tenants.AsNoTracking().SingleAsync()).TemplateKey);

            // Asking again starts afresh, and it can finish
            uploadFails = false;
            Assert.False((await ChangeAsync("gallery")).Failed);
            Assert.False((await Changer().PendingAsync(default))!.Failed);
            await PublishHandler().Handle(new PublishPlacementsCommand(queued[^1], 1), default);
            Assert.Null(await Changer().PendingAsync(default));
            Assert.Equal("gallery", (await platform.Tenants.AsNoTracking().SingleAsync()).TemplateKey);
        }

        [Fact]
        public async Task The_failure_of_a_change_given_up_or_replaced_says_nothing_about_the_one_asked_for_now()
        {
            await ChangeAsync("gallery");
            await Changer().FailAsync("gallery", 7, default);
            await Changer().FailAsync("classic", 1, default);
            Assert.False((await Changer().PendingAsync(default))!.Failed);

            await Changer().ClearAsync(default);
            await Changer().FailAsync("gallery", 1, default);
            Assert.Null(await Changer().PendingAsync(default));
        }

        [Fact]
        public async Task A_failed_change_can_be_given_up()
        {
            await ChangeAsync("gallery");
            await Changer().FailAsync("gallery", 1, default);
            await new CancelSiteTemplateChangeCommandHandler(Reader(), Changer()).Handle(new CancelSiteTemplateChangeCommand(), default);
            Assert.Null(await Changer().PendingAsync(default));
        }

        [Fact]
        public async Task A_change_that_could_not_be_queued_is_not_left_looking_as_if_it_were_under_way()
        {
            queueFails = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() => ChangeAsync("gallery"));
            Assert.True((await Changer().PendingAsync(default))!.Failed);
        }

        [Fact]
        public async Task A_host_that_publishes_no_images_fails_the_change_at_once()
        {
            await ChangeAsync("gallery");
            Assert.Equal(PlacementPublishOutcome.Disabled, (await PublishHandler(enabled: false).Handle(new PublishPlacementsCommand(queued[0], 1), default)).Outcome);
            Assert.True((await Changer().PendingAsync(default))!.Failed);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task A_change_that_moved_the_record_but_not_the_edge_can_still_be_finished(bool byAskingAgain)
        {
            await ChangeAsync("gallery");
            edgeFails = true;
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                PublishHandler().Handle(new PublishPlacementsCommand(queued[0], PublishPlacementsCommandHandler.LastTry), default));
            Assert.True((await Changer().PendingAsync(default))!.Failed);

            // The next request reads the record as it now is
            (tenant.TemplateKey, tenant.TemplateVersion) = ("gallery", 1);
            edgeFails = false;
            steps.Clear();
            if (byAskingAgain)
            {
                await ChangeAsync("gallery");
                await PublishHandler().Handle(new PublishPlacementsCommand(queued[^1], 1), default);
            }
            else
            {
                // Giving up can't put the old look back, so it finishes the new one
                await new CancelSiteTemplateChangeCommandHandler(Reader(), Changer()).Handle(new CancelSiteTemplateChangeCommand(), default);
            }

            Assert.Contains("edge test gallery@1", steps);
            Assert.Null(await Changer().PendingAsync(default));
        }

        private bool uploadFails;

        private PublishPlacementsCommandHandler PublishHandler(bool enabled = true)
        {
            var photoSettings = Options.Create(new PhotoStorageSettings());

            var store = new Mock<IPlacementStore>();
            store.Setup(s => s.GetPublicUrl(It.IsAny<string>())).Returns<string>(path => $"https://cdn.example.com/placements/{path}");
            store.Setup(s => s.GetPublishedAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string path, CancellationToken _) =>
                    files.TryGetValue(path, out var m) ? new PublishedPlacement(m.Fingerprint, m.Source.ToString(), m.PublishedAt) : null);
            store.Setup(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<PlacementMetadata>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string path, byte[] _, PlacementMetadata metadata, CancellationToken _) =>
                {
                    if (uploadFails)
                    {
                        throw new IOException("The storage could not be reached.");
                    }
                    files[path] = metadata;
                    steps.Add($"upload {path}");
                    return "\"etag\"";
                });
            store.Setup(s => s.TryAcquireLockAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new Mock<IPlacementLock>().Object);

            var purger = new Mock<ICdnPurger>();
            purger.SetupGet(p => p.IsConfigured).Returns(false);

            // The tenant's own catalog is the template it is on now
            var current = new Mock<IPlacementCatalogSource>();
            current.Setup(c => c.GetAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => Changer().CatalogFor(platform.Tenants.AsNoTracking().Single().TemplateKey!, 1));

            return new PublishPlacementsCommandHandler(
                current.Object,
                new PlacementResolver(host.Context, photoSettings),
                new ImageSharpPlacementRenderer(photoSettings),
                store.Object,
                purger.Object,
                Queue(),
                new Mock<IPhotoStorage>().Object,
                Options.Create(new PlacementPublishingSettings { Enabled = enabled }),
                Accessor(),
                NullLogger<PublishPlacementsCommandHandler>.Instance,
                Changer());
        }
    }
}
