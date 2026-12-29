using Elysian.Application.Exceptions;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Text.Json;
using Elysian.Application.Features.RichText;
using Elysian.Tests.RichText;
using Moq;

namespace Elysian.Tests.Sites
{
    using RichText = Elysian.Application.Features.RichText.RichText;

    public sealed class SiteContentTests : IDisposable
    {
        private const string Schema = """
            {
              "key": "classic", "version": 1, "name": "Classic",
              "allowCustomAccent": true,
              "palettes": [
                { "key": "paper", "name": "Paper", "background": "#ffffff", "surface": "#f3f5f7", "text": "#16181d", "muted": "#4a5160", "accent": "#1f5f4f", "onAccent": "#ffffff" },
                { "key": "night", "name": "Night", "background": "#101214", "surface": "#181b1f", "text": "#f2f3f5", "muted": "#b3b9c2", "accent": "#e8b84a", "onAccent": "#101214" }
              ],
              "fonts": [ { "key": "sans", "name": "Modern sans" }, { "key": "serif", "name": "Classic serif" } ],
              "fields": [
                { "key": "home.heading", "label": "Home heading", "group": "Home", "maxLength": 60, "required": true, "default": "Photographs you will want on the wall." },
                { "key": "home.intro", "label": "Home introduction", "group": "Home", "type": "multiline", "maxLength": 200 },
                { "key": "footer.line", "label": "Footer line", "group": "Footer", "maxLength": 40 },
                { "key": "about.body", "label": "About you", "group": "Home", "type": "richtext", "maxLength": 100 }
              ],
              "links": [ "instagram", "facebook" ],
              "categories": [ { "slug": "weddings", "name": "Weddings" }, { "slug": "families", "name": "Families" } ]
            }
            """;

        private static readonly SiteTemplate Template = SiteTemplate.FromJson(Schema);

        private readonly TestHost host = new();
        private readonly PlatformContext platform;
        private readonly SiteTemplateCatalog catalog = new([Template]);
        private readonly RecordingEdge edge = new();
        private ElysianTenantInfo tenant = TestHost.Tenant with { TemplateKey = "classic", TemplateVersion = 1 };

        public SiteContentTests()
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

        // ---- The template's own schema

        [Fact]
        public void A_schema_that_holds_together_is_read()
        {
            Assert.Equal(("classic", 1), (Template.Key, Template.Version));
            Assert.Equal(2, Template.Palettes.Count);
            Assert.Equal(SiteTemplateFieldTypes.Multiline, Template.FindField("home.intro")!.Type);
            Assert.Same(Template, catalog.Find("classic", 1));
            Assert.Null(catalog.Find("classic", 2));
            Assert.Null(catalog.Find(null, null));
        }

        [Theory]
        [InlineData("\"background\": \"#ffffff\"", "\"background\": \"white\"", "must be a colour")]
        [InlineData("\"muted\": \"#4a5160\"", "\"muted\": \"#c8ccd2\"", "muted text is too close")]
        [InlineData("\"accent\": \"#1f5f4f\"", "\"accent\": \"#f4f4f4\"", "its own accent fails")]
        [InlineData("\"key\": \"night\"", "\"key\": \"paper\"", "listed twice")]
        [InlineData("\"key\": \"footer.line\"", "\"key\": \"Footer Line\"", "the key must be")]
        [InlineData("\"type\": \"multiline\"", "\"type\": \"html\"", "text, multiline or richtext")]
        [InlineData("\"required\": true, \"default\": \"Photographs you will want on the wall.\"", "\"required\": true", "needs a default")]
        [InlineData("\"maxLength\": 60, \"required\": true", "\"maxLength\": 10, \"required\": true", "default breaks its own rules")]
        [InlineData("\"version\": 1", "\"version\": 0", "version must be 1 or more")]
        [InlineData("\"slug\": \"families\"", "\"slug\": \"Our Families\"", "every category needs a slug")]
        public void A_schema_with_a_mistake_is_refused_with_the_reason(string find, string replace, string expected)
        {
            Assert.Contains(find, Schema);
            var error = Assert.Throws<InvalidOperationException>(() => SiteTemplate.FromJson(Schema.Replace(find, replace)));
            Assert.Contains(expected, error.Message);
        }

        // The schema above with its wording laid out on pages
        private static string WithPages(string pages) => Schema
            .Replace("\"group\": \"Home\"", "\"group\": \"Home\", \"section\": \"home.top\", \"help\": \"The first thing visitors read.\"")
            .Replace("\"group\": \"Footer\"", "\"group\": \"Footer\", \"section\": \"site.footer\"")
            .Replace("\"links\":", $"\"pages\": {pages}, \"links\":");

        private const string Pages = """
            [
              { "key": "home", "name": "Home", "path": "/", "sections": [ { "key": "home.top", "name": "Top of the page" } ] },
              { "key": "booking", "name": "Booking", "path": "/booking", "module": "booking", "sections": [ { "key": "booking.top", "name": "Top of the page" } ] },
              { "key": "site", "name": "Name and footer", "path": "/", "wholeSite": true, "sections": [
                { "key": "site.footer", "name": "Footer" }, { "key": "site.links", "name": "Social links", "kind": "links" } ] }
            ]
            """;

        [Fact]
        public void A_schema_can_lay_its_wording_out_on_pages()
        {
            var template = SiteTemplate.FromJson(WithPages(Pages));

            Assert.Equal(["home", "booking", "site"], template.Pages.Select(p => p.Key));
            Assert.Equal(("booking", false), (template.Pages[1].Module, template.Pages[1].WholeSite));
            Assert.True(template.Pages[2].WholeSite);
            Assert.Equal([SiteTemplateSection.Fields, "links"], template.Pages[2].Sections.Select(s => s.Kind));
            Assert.Equal(("home.top", "The first thing visitors read."), (template.FindField("home.heading")!.Section, template.FindField("home.heading")!.Help));

            // A template that doesn't say is still a template
            Assert.Empty(Template.Pages);
            Assert.Null(Template.FindField("home.heading")!.Section);
        }

        [Theory]
        [InlineData("\"key\": \"home.top\"", "\"key\": \"site.footer\"", "section site.footer is listed twice")]
        [InlineData("\"key\": \"booking\", \"name\"", "\"key\": \"home\", \"name\"", "page home is listed twice")]
        [InlineData("\"path\": \"/booking\"", "\"path\": \"booking\"", "the path must start with one /")]
        [InlineData("\"path\": \"/booking\"", "\"path\": \"//elsewhere.example\"", "the path must start with one /")]
        [InlineData("[ { \"key\": \"booking.top\", \"name\": \"Top of the page\" } ]", "[]", "at least one section is needed")]
        [InlineData("\"key\": \"site.footer\", \"name\"", "\"key\": \"site.foot\", \"name\"", "there is no section site.footer")]
        [InlineData("\"kind\": \"links\"", "\"kind\": \"Not A Kind\"", "every section needs a key, a name and a kind")]
        public void Pages_with_a_mistake_are_refused_with_the_reason(string find, string replace, string expected)
        {
            Assert.Contains(find, Pages);
            var error = Assert.Throws<InvalidOperationException>(() => SiteTemplate.FromJson(WithPages(Pages.Replace(find, replace))));
            Assert.Contains(expected, error.Message);
        }

        [Fact]
        public void Once_pages_are_listed_every_field_has_a_place_on_one()
        {
            var json = WithPages(Pages).Replace(", \"section\": \"site.footer\"", "");
            var error = Assert.Throws<InvalidOperationException>(() => SiteTemplate.FromJson(json));
            Assert.Contains("every field needs a section", error.Message);
        }

        [Fact]
        public void A_schema_that_is_not_json_is_refused()
        {
            Assert.Throws<InvalidOperationException>(() => SiteTemplate.FromJson("{ not json"));
            Assert.Throws<InvalidOperationException>(() => SiteTemplate.FromJson(" "));
        }

        // ---- Colours

        [Fact]
        public void Contrast_is_the_wcag_ratio()
        {
            Assert.Equal(21, SiteColors.Contrast("#000000", "#FFFFFF"), 2);
            Assert.Equal(1, SiteColors.Contrast("#1f5f4f", "#1F5F4F"), 2);
            // A grey that is known to sit just under AA on white
            Assert.InRange(SiteColors.Contrast("#777777", "#ffffff"), 4.4, 4.5);
        }

        [Theory]
        [InlineData("#1f5f4f", true)]
        [InlineData(" #1F5F4F ", true)]
        [InlineData("1f5f4f", false)]
        [InlineData("#fff", false)]
        [InlineData("#1f5f4g", false)]
        [InlineData("red", false)]
        [InlineData("#1f5f4f;background:url(x)", false)]
        [InlineData("var(--x)", false)]
        [InlineData(null, false)]
        public void Only_six_digit_hex_is_a_colour(string? value, bool expected) => Assert.Equal(expected, SiteColors.IsHex(value));

        // ---- Checking content

        [Fact]
        public void A_new_sites_defaults_are_valid()
        {
            var content = SiteContentDocument.DefaultFor(Template).Normalize();
            Assert.Empty(content.Validate(Template));
            Assert.Equal("paper", content.Theme.Palette);
            Assert.Equal(["weddings", "families"], content.Categories.Select(c => c.Slug));
        }

        [Fact]
        public void Content_is_stored_in_one_spelling()
        {
            var content = Content(theme: new("paper", " #2A4F8F ", "sans"),
                text: new() { ["home.intro"] = "  Line one\r\nLine two  ", ["footer.line"] = "   " },
                links: new() { ["instagram"] = " https://www.instagram.com/harborandpine " }).Normalize();

            Assert.Equal("#2a4f8f", content.Theme.Accent);
            Assert.Equal("Line one\nLine two", content.Text["home.intro"]);
            Assert.False(content.Text.ContainsKey("footer.line"));
            Assert.Equal("https://www.instagram.com/harborandpine", content.Links["instagram"]);
            Assert.Empty(content.Validate(Template));

            // Saying the same thing twice gives the same document
            Assert.Equal(content.ToJson(), SiteContentDocument.FromJson(content.ToJson()).Normalize().ToJson());
        }

        [Theory]
        [InlineData("theme.palette", "neon", null, "sans")]
        [InlineData("theme.font", "paper", null, "comic")]
        [InlineData("theme.accent", "paper", "#f2f2f2", "sans")]
        [InlineData("theme.accent", "paper", "#ff0", "sans")]
        [InlineData("theme.accent", "night", "#1f5f4f", "sans")]
        public void A_theme_outside_the_template_is_refused(string field, string palette, string? accent, string font)
        {
            var problems = Content(theme: new(palette, accent, font)).Normalize().Validate(Template);
            Assert.Contains(problems, p => p.Field == field);
        }

        [Fact]
        public void An_accent_that_reads_on_one_palette_may_not_on_another()
        {
            // Dark green: white button text reads on it and it stands out on white, but it vanishes on near-black
            Assert.Null(SiteContentRules.AccentProblem(Template.FindPalette("paper")!, "#1f5f4f"));
            Assert.NotNull(SiteContentRules.AccentProblem(Template.FindPalette("night")!, "#1f5f4f"));
            Assert.Null(SiteContentRules.AccentProblem(Template.FindPalette("night")!, "#8fd0b4"));
        }

        [Fact]
        public void Wording_is_held_to_its_field()
        {
            var problems = Content(text: new()
            {
                ["home.heading"] = new string('a', 61),
                ["footer.line"] = "two\nlines",
                ["home.intro"] = "fine\nover two lines",
                ["home.secret"] = "not a field",
            }).Normalize().Validate(Template);

            Assert.Equal(["text.footer.line", "text.home.heading", "text.home.secret"], problems.Select(p => p.Field).Order());
            Assert.Contains("60 characters or fewer", problems.Single(p => p.Field == "text.home.heading").Message);
        }

        [Fact]
        public void Formatted_wording_is_a_checked_document_with_its_plain_words_written_beside_it()
        {
            var body = Docs.Doc(Docs.H(3, Docs.T("Hello")), Docs.P(Docs.T("I am "), Docs.T("Ana", "bold"), Docs.T(". "), Docs.T("Write to me", "https://example.com/contact")),
                Docs.Ul(Docs.P(Docs.T("<script>alert(1)</script>"))));
            // What a request sends under the same key in text is never taken: the words are made from the document
            var content = Content(text: new() { ["about.body"] = "<b>anything</b>", ["home.heading"] = "Hi" }, rich: new() { ["about.body"] = Docs.Json(body) }).Normalize();

            Assert.Empty(content.Validate(Template));
            Assert.Equal(body, content.Rich!["about.body"].GetRawText());
            Assert.Equal("Hello\n\nI am Ana. Write to me\n\n- <script>alert(1)</script>", content.Text["about.body"]);
            // Said twice it is the same document, and it reads back as it was written
            var again = SiteContentDocument.FromJson(content.ToJson()).Normalize();
            Assert.Equal(content.ToJson(), again.ToJson());
            Assert.Contains("\"rich\":{\"about.body\":{\"type\":\"doc\"", content.ToJson());

            // Content with no formatted wording has no "rich" at all, as before there was any
            Assert.DoesNotContain("\"rich\"", Content(text: new() { ["home.heading"] = "Hi" }).Normalize().ToJson());
            Assert.Null(SiteContentDocument.FromJson("""{"theme":{"palette":"paper","font":"sans"},"text":{"home.heading":"Hi"},"links":{},"categories":[]}""").Normalize().Rich);

            // Emptied, the field goes back to the template's default: neither the document nor old words are kept
            var emptied = Content(text: new() { ["about.body"] = "Old words" }, rich: new() { ["about.body"] = Docs.Of(Docs.P()) }).Normalize();
            Assert.Null(emptied.Rich);
            Assert.False(emptied.Text.ContainsKey("about.body"));
        }

        [Fact]
        public void A_formatted_field_with_only_plain_words_is_held_to_what_a_multiline_field_is()
        {
            // A draft from before the field had an editor, or from an admin app that has none yet
            var old = Content(text: new() { ["about.body"] = "  One.\r\n\r\nTwo.  " }).Normalize();
            Assert.Empty(old.Validate(Template));
            Assert.Equal("One.\n\nTwo.", old.Text["about.body"]);
            Assert.Null(old.Rich);

            var problem = Assert.Single(Content(text: new() { ["about.body"] = new string('a', 101) }).Normalize().Validate(Template));
            Assert.Equal("text.about.body", problem.Field);
            Assert.Contains("100 characters or fewer", problem.Message);
        }

        [Fact]
        public void Formatted_wording_is_refused_where_the_template_has_no_formatted_field_or_the_document_cannot_be_drawn()
        {
            (string Field, string Message)[] Problems(string key, JsonElement value) =>
                [.. Content(rich: new() { [key] = value }).Normalize().Validate(Template).Select(p => (p.Field, p.Message))];

            Assert.Equal([("rich.home.secret", "This isn't one of the template's fields.")], Problems("home.secret", Docs.Words("Hello")));
            Assert.Equal([("rich.home.intro", "Home introduction is plain wording in this template, so it can't have formatting.")], Problems("home.intro", Docs.Words("Hello")));
            Assert.Equal([("rich.about.body", RichText.NotHere("Underline"))], Problems("about.body", Docs.Of(Docs.P(Docs.T("x", "underline")))));
            Assert.Equal([("rich.about.body", RichText.Broken)], Problems("about.body", Docs.Json("""{"type":"html","html":"<script>"}""")));
            Assert.Equal([("rich.about.body", RichText.LinkRule(RichTextPreset.Site.Links))], Problems("about.body", Docs.Of(Docs.P(Docs.T("x", "javascript:alert(1)")))));
            Assert.Equal([("rich.about.body", RichText.NotHere("A photo"))], Problems("about.body", Docs.Of(Docs.Photo(Guid.NewGuid()))));
            Assert.Equal([("rich.about.body", RichText.NotHere("A filled-in detail"))], Problems("about.body", Docs.Of(Docs.P(Docs.Tag("client_name")))));
            // The field's length is counted in the document's words; the plain words beside it are not held to it again
            Assert.Equal([("rich.about.body", RichText.TooLong(101, 100))], Problems("about.body", Docs.Words(new string('a', 101))));
            // Paragraphs of 50 each make 100 in the document and 102 as plain words, with the blank line between them
            Assert.Empty(Problems("about.body", Docs.Words(new string('a', 50), new string('b', 50))));
        }

        [Fact]
        public void Markup_in_wording_is_kept_as_the_text_it_is()
        {
            // Nothing is stripped here: whatever draws the page escapes it. It only has to fit the field.
            var content = Content(text: new() { ["footer.line"] = "<b>Made</b> with \"care\" & tea" }).Normalize();
            Assert.Empty(content.Validate(Template));
            Assert.Equal("<b>Made</b> with \"care\" & tea", content.Text["footer.line"]);
        }

        [Theory]
        [InlineData("https://www.instagram.com/harborandpine", true)]
        [InlineData("HTTPS://Example.com/a?b=c", true)]
        [InlineData("http://www.instagram.com/x", false)]
        [InlineData("javascript:alert(1)", false)]
        [InlineData("data:text/html,<script>", false)]
        [InlineData("//example.com/x", false)]
        [InlineData("https://user:pass@example.com", false)]
        [InlineData("https://localhost/x", false)]
        [InlineData("https://192.168.0.1/x", false)]
        [InlineData("https://example.com/a b", false)]
        [InlineData("https://example.com/\nx", false)]
        [InlineData("mailto:a@example.com", false)]
        public void A_link_is_an_ordinary_https_address(string link, bool ok) =>
            Assert.Equal(ok, SiteContentRules.LinkProblem(link) == null);

        [Fact]
        public void Links_and_categories_must_be_the_templates()
        {
            var problems = Content(
                links: new() { ["tiktok"] = "https://www.tiktok.com/@x", ["facebook"] = "http://facebook.com/x" },
                categories: [new("weddings", "Wedding days"), new("weddings", null), new("pets", null), new("families", new string('x', 41))])
                .Normalize().Validate(Template);

            Assert.Equal(["categories.families", "categories.pets", "categories.weddings", "links.facebook", "links.tiktok"], problems.Select(p => p.Field).Order());
        }

        // A template that lists more kinds of work than most sites offer, with only some on to begin with
        private static readonly SiteTemplate Wide = SiteTemplate.FromJson(Schema.Replace(
            """{ "slug": "families", "name": "Families" } ]""",
            """{ "slug": "families", "name": "Families" }, { "slug": "newborns", "name": "Newborns", "enabled": false }, { "slug": "events", "name": "Events", "enabled": false } ]"""));

        [Fact]
        public void A_category_is_on_to_begin_with_unless_its_template_says_otherwise()
        {
            Assert.Equal([true, true], Template.Categories.Select(c => c.Enabled));
            Assert.Equal([true, true, false, false], Wide.Categories.Select(c => c.Enabled));
        }

        [Fact]
        public void A_new_site_has_only_the_categories_its_template_starts_with_and_can_turn_the_others_on()
        {
            var content = SiteContentDocument.DefaultFor(Wide).Normalize();

            Assert.Empty(content.Validate(Wide));
            Assert.Equal(["weddings", "families", "newborns", "events"], content.Categories.Select(c => c.Slug));
            Assert.Equal([true, true, false, false], content.Categories.Select(c => c.Enabled));

            var turnedOn = Content(categories: [new("weddings", null), new("families", null), new("newborns", "Fresh 48"), new("events", null, false)]);
            Assert.Empty(turnedOn.Normalize().Validate(Wide));
        }

        [Fact]
        public void A_category_the_owner_never_mentioned_counts_as_its_template_has_it()
        {
            // Both of the ones that start on are switched off, and the others were never mentioned: nothing is left
            var nothingLeft = Content(categories: [new("weddings", null, false), new("families", null, false)]).Normalize().Validate(Wide);
            Assert.Equal("categories", Assert.Single(nothingLeft).Field);

            // One that starts off is switched on instead
            Assert.Empty(Content(categories: [new("weddings", null, false), new("families", null, false), new("events", null)]).Normalize().Validate(Wide));

            // Nothing mentioned at all: the template's own are on
            Assert.Empty(Content().Normalize().Validate(Wide));
        }

        [Fact]
        public void A_template_needs_a_category_that_is_on_to_begin_with()
        {
            var json = Schema
                .Replace("""{ "slug": "weddings", "name": "Weddings" }""", """{ "slug": "weddings", "name": "Weddings", "enabled": false }""")
                .Replace("""{ "slug": "families", "name": "Families" }""", """{ "slug": "families", "name": "Families", "enabled": false }""");

            var error = Assert.Throws<InvalidOperationException>(() => SiteTemplate.FromJson(json));
            Assert.Contains("on to begin with", error.Message);
        }

        [Fact]
        public void At_least_one_category_stays_on()
        {
            var problems = Content(categories: [new("weddings", null, false), new("families", null, false)]).Normalize().Validate(Template);
            Assert.Equal("categories", Assert.Single(problems).Field);

            Assert.Empty(Content(categories: [new("weddings", null, false)]).Normalize().Validate(Template));
        }

        // ---- Draft and publish

        [Fact]
        public async Task A_site_nobody_has_edited_shows_the_templates_defaults()
        {
            var model = await GetAsync();

            Assert.Same(Template, model.Template);
            Assert.Equal("paper", model.Draft.Theme.Palette);
            Assert.Null(model.PublishedVersion);
            Assert.True(model.HasUnpublishedChanges);
        }

        [Fact]
        public async Task Saving_stores_the_draft_and_changes_nothing_for_visitors()
        {
            var saved = await SaveAsync(Content(text: new() { ["home.heading"] = "  Hello  " }));
            Assert.Equal("Hello", saved.Text["home.heading"]);

            var model = await GetAsync();
            Assert.Equal("Hello", model.Draft.Text["home.heading"]);
            Assert.Null(model.PublishedVersion);
            Assert.Empty(edge.Calls);

            var row = await host.Context.SiteContentDrafts.SingleAsync();
            Assert.Equal(("classic", 1), (row.TemplateKey, row.TemplateVersion));
        }

        [Fact]
        public async Task Saving_content_with_a_problem_stores_nothing()
        {
            await SaveAsync(Content(text: new() { ["home.heading"] = "Kept" }));

            var error = await Assert.ThrowsAsync<CustomValidationException>(() => SaveAsync(Content(
                theme: new("paper", "#ffffff", "sans"), text: new() { ["home.heading"] = new string('a', 100) })));
            Assert.Equal(["text.home.heading", "theme.accent"], error.Errors.Keys.Order());

            Assert.Equal("Kept", (await GetAsync()).Draft.Text["home.heading"]);
            await Assert.ThrowsAsync<CustomValidationException>(() => SaveAsync(null));
        }

        [Fact]
        public async Task Publishing_writes_the_version_to_the_edge_before_pointing_at_it()
        {
            await SaveAsync(Content(text: new() { ["home.heading"] = "Hello" }));

            var first = await PublishAsync();
            Assert.Equal(1, first.Version);
            Assert.Equal(["write test 1 classic@1", "point test 1"], edge.Calls);
            Assert.Contains("\"home.heading\":\"Hello\"", edge.Written[1]);
            Assert.Equal(1, (await platform.Tenants.AsNoTracking().SingleAsync()).ContentVersion);

            var model = await GetAsync();
            Assert.Equal(1, model.PublishedVersion);
            Assert.False(model.HasUnpublishedChanges);

            await SaveAsync(Content(text: new() { ["home.heading"] = "Hello again" }));
            Assert.True((await GetAsync()).HasUnpublishedChanges);

            Assert.Equal(2, (await PublishAsync()).Version);
            Assert.Equal(2, await host.Context.SiteContentVersions.CountAsync());
            Assert.Equal(2, (await platform.Tenants.AsNoTracking().SingleAsync()).ContentVersion);
        }

        [Fact]
        public async Task A_site_with_a_sign_up_form_says_it_is_published_once_it_is()
        {
            // The published document carries the sign-up beside the wording; the draft never does
            host.Context.MailingListSettings.Add(new Elysian.Domain.Data.MailingListSettings { Enabled = true, Heading = "Stay in touch", Text = "News now and then." });
            await host.Context.SaveChangesAsync();
            await SaveAsync(Content(text: new() { ["home.heading"] = "Hello" }));

            await PublishAsync();
            Assert.Contains("\"signup\"", edge.Written[1]);
            Assert.False((await GetAsync()).HasUnpublishedChanges);

            await SaveAsync(Content(text: new() { ["home.heading"] = "Hello again" }));
            Assert.True((await GetAsync()).HasUnpublishedChanges);
        }

        [Fact]
        public async Task Formatted_wording_is_saved_given_back_and_published_to_the_edge_with_its_plain_words()
        {
            var body = Docs.Doc(Docs.P(Docs.T("I am "), Docs.T("Ana", "italic"), Docs.T(".")));
            var saved = await SaveAsync(Content(text: new() { ["home.heading"] = "Hello" }, rich: new() { ["about.body"] = Docs.Json(body) }));
            Assert.Equal((body, "I am Ana."), (saved.Rich!["about.body"].GetRawText(), saved.Text["about.body"]));

            var draft = (await GetAsync()).Draft;
            Assert.Equal((body, "I am Ana."), (draft.Rich!["about.body"].GetRawText(), draft.Text["about.body"]));

            await PublishAsync();
            Assert.Contains($"\"rich\":{{\"about.body\":{body}}}", edge.Written[1]);
            Assert.Contains("\"about.body\":\"I am Ana.\"", edge.Written[1]);
            Assert.False((await GetAsync()).HasUnpublishedChanges);

            // A bad document stores nothing, and says which field
            var error = await Assert.ThrowsAsync<CustomValidationException>(() => SaveAsync(Content(rich: new() { ["about.body"] = Docs.Of(Docs.Button("Go", "/contact")) })));
            Assert.Equal(["rich.about.body"], error.Errors.Keys);
            Assert.Equal(body, (await GetAsync()).Draft.Rich!["about.body"].GetRawText());

            // A site published before there was formatted wording goes on publishing exactly what it did
            await SaveAsync(Content(text: new() { ["home.heading"] = "Hello", ["about.body"] = "Plain.\n\nWords." }));
            await PublishAsync();
            Assert.DoesNotContain("\"rich\"", edge.Written[2]);
            Assert.Contains("\"about.body\":\"Plain.\\n\\nWords.\"", edge.Written[2]);
        }

        [Fact]
        public async Task A_site_can_be_published_with_the_defaults()
        {
            Assert.Equal(1, (await PublishAsync()).Version);
            Assert.Contains("\"palette\":\"paper\"", edge.Written[1]);
        }

        [Fact]
        public async Task When_the_edge_cannot_be_written_the_live_version_does_not_move()
        {
            await PublishAsync();
            edge.FailWrites = true;

            await Assert.ThrowsAsync<InvalidOperationException>(PublishAsync);
            Assert.DoesNotContain("point test 2", edge.Calls);
            Assert.Equal(1, (await platform.Tenants.AsNoTracking().SingleAsync()).ContentVersion);

            // Trying again makes a fresh version and goes through
            edge.FailWrites = false;
            Assert.Equal(3, (await PublishAsync()).Version);
            Assert.Equal(3, (await platform.Tenants.AsNoTracking().SingleAsync()).ContentVersion);
        }

        [Fact]
        public async Task A_host_with_no_edge_store_says_so_when_publishing()
        {
            var handler = new PublishSiteContentCommandHandler(host.Context, platform, Reader(), new UnconfiguredSiteContentEdge(),
                NullLogger<PublishSiteContentCommandHandler>.Instance);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => handler.Handle(new PublishSiteContentCommand(), CancellationToken.None));
            Assert.Equal(UnconfiguredSiteContentEdge.Message, error.Message);
        }

        [Fact]
        public async Task A_draft_that_no_longer_fits_the_template_cannot_be_published()
        {
            host.Context.SiteContentDrafts.Add(new SiteContentDraft
            {
                Json = Content(text: new() { ["home.retired"] = "From an older template" }).Normalize().ToJson(),
                TemplateKey = "classic",
                TemplateVersion = 1,
            });
            await host.Context.SaveChangesAsync();

            var error = await Assert.ThrowsAsync<CustomValidationException>(PublishAsync);
            Assert.Equal(["text.home.retired"], error.Errors.Keys);
            Assert.Empty(edge.Calls);
        }

        [Fact]
        public async Task A_site_with_its_own_code_has_no_content_to_edit()
        {
            tenant = TestHost.Tenant with { TemplateKey = null, TemplateVersion = null };
            await Assert.ThrowsAsync<ConflictException>(GetAsync);
            await Assert.ThrowsAsync<ConflictException>(() => SaveAsync(Content()));
            await Assert.ThrowsAsync<ConflictException>(PublishAsync);

            tenant = TestHost.Tenant with { TemplateKey = "classic", TemplateVersion = 9 };
            var error = await Assert.ThrowsAsync<ConflictException>(GetAsync);
            Assert.Contains("version 9", error.Message);
        }

        // ---- Preview

        [Fact]
        public async Task A_preview_link_opens_the_draft_until_it_expires()
        {
            var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-22T12:00:00Z"));
            var tokens = Tokens(time);
            await SaveAsync(Content(text: new() { ["home.heading"] = "Unpublished" }));

            var link = await new CreateSitePreviewLinkCommandHandler(Reader(), tokens).Handle(new CreateSitePreviewLinkCommand(), CancellationToken.None);
            Assert.Equal(time.GetUtcNow().AddMinutes(60), link.ExpiresAt);

            var preview = await PreviewAsync(tokens, link.Token);
            Assert.Equal(("classic", 1), (preview.TemplateKey, preview.TemplateVersion));
            Assert.Equal("Unpublished", preview.Content.Text["home.heading"]);

            // A site with no testimonials sends none, so its preview is drawn as it always was
            Assert.Null(preview.Testimonials);
            // Nor anything of a shop's: the answer has no such keys at all
            Assert.Equal((null, null, null), (preview.Business, preview.Catalog, preview.OrderWays));
            var wire = System.Text.Json.JsonSerializer.Serialize(preview, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
            Assert.DoesNotContain("\"business\"", wire);
            Assert.DoesNotContain("\"catalog\"", wire);
            Assert.DoesNotContain("\"orderWays\"", wire);

            // A local business's locations and a shop's things for sale are no part of the draft: they ride beside it as they
            // are now, so a preview shows a location or an item that was saved a moment ago and has never been published
            var place = Guid.NewGuid();
            var item = Guid.NewGuid();
            host.Context.BusinessLocations.Add(new Elysian.Domain.Data.BusinessLocation
            {
                BusinessLocationId = place, Slug = "mill-street", Name = "Mill Street", TimeZone = "America/New_York",
                HoursJson = Elysian.Application.Features.Business.BusinessHours.WeekJson([new(1, "09:00", "17:00")]),
            });
            host.Context.ShopLocations.Add(new Elysian.Domain.Data.ShopLocation { ShopLocationId = Guid.NewGuid(), BusinessLocationId = place, PickupEnabled = true });
            host.Context.ShopItems.Add(new Elysian.Domain.Data.ShopItem
            {
                ShopItemId = item, Slug = "loaf", Name = "Loaf", Status = Elysian.Domain.Data.ShopItemStatuses.Active, PriceCents = 800,
                Variants = [new Elysian.Domain.Data.ShopVariant { ShopVariantId = Guid.NewGuid(), ShopItemId = item }],
            });
            await host.Context.SaveChangesAsync();
            var shop = await PreviewAsync(tokens, link.Token);
            Assert.Equal("Mill Street", Assert.Single(shop.Business!.Locations).Name);
            Assert.Equal("loaf", Assert.Single(shop.Catalog!.Items).Slug);
            Assert.Equal([Elysian.Domain.Data.ShopMethods.Pickup], shop.OrderWays);
            host.Context.BusinessLocations.RemoveRange(host.Context.BusinessLocations);
            host.Context.ShopItems.RemoveRange(host.Context.ShopItems);
            host.Context.ShopLocations.RemoveRange(host.Context.ShopLocations);
            await host.Context.SaveChangesAsync();
            host.Context.Testimonials.Add(new Elysian.Domain.Data.Testimonial { TestimonialId = Guid.NewGuid(), Quote = "Lovely.", Name = "Ana", Status = Elysian.Domain.Constants.TestimonialStatuses.Shown, Source = Elysian.Domain.Constants.TestimonialSources.Owner });
            host.Context.Testimonials.Add(new Elysian.Domain.Data.Testimonial { TestimonialId = Guid.NewGuid(), Quote = "Hidden.", Name = "Ben", Status = Elysian.Domain.Constants.TestimonialStatuses.Hidden, Source = Elysian.Domain.Constants.TestimonialSources.Owner });
            await host.Context.SaveChangesAsync();
            var shown = Assert.Single((await PreviewAsync(tokens, link.Token)).Testimonials!);
            Assert.Equal(("Lovely.", "Ana"), (shown.Quote, shown.Name));

            time.Advance(TimeSpan.FromMinutes(61));
            await Assert.ThrowsAsync<NotFoundException>(() => PreviewAsync(tokens, link.Token));
        }

        [Fact]
        public async Task A_preview_link_is_good_for_one_site_and_one_purpose()
        {
            var time = new FakeTimeProvider(DateTimeOffset.Parse("2026-11-22T12:00:00Z"));
            var tokens = Tokens(time);
            var (token, _) = tokens.Issue("test");

            Assert.True(tokens.IsValid("test", token));
            Assert.False(tokens.IsValid("other", token));
            Assert.False(tokens.IsValid("test", token[..^2] + "AA"));
            Assert.False(tokens.IsValid("test", "not-a-token"));
            Assert.False(tokens.IsValid("test", null));

            // A story preview token, signed with the same key, is not a site preview token
            var storyToken = new HmacStoryPreviewTokens(Settings(), time).Issue("test", Guid.NewGuid()).Token;
            Assert.False(tokens.IsValid("test", storyToken));

            await Assert.ThrowsAsync<NotFoundException>(() => PreviewAsync(tokens, null));
        }

        // ---- Who may do what

        [Fact]
        public void An_editor_prepares_content_and_an_owner_publishes_it()
        {
            var editor = PolicyNames.GetDefaultPolicies([RoleNames.Editor]);
            Assert.Contains(PolicyNames.SiteRead, editor);
            Assert.Contains(PolicyNames.SiteWrite, editor);
            Assert.DoesNotContain(PolicyNames.SitePublish, editor);

            var owner = PolicyNames.GetDefaultPolicies([RoleNames.Owner]);
            Assert.Contains(PolicyNames.SiteWrite, owner);
            Assert.Contains(PolicyNames.SitePublish, owner);

            Assert.DoesNotContain(PolicyNames.SiteRead, PolicyNames.GetDefaultPolicies([RoleNames.Authenticated]));
        }

        // ---- Helpers

        private static SiteContentDocument Content(SiteContentTheme? theme = null, Dictionary<string, string>? text = null,
            Dictionary<string, string>? links = null, List<SiteContentCategory>? categories = null, Dictionary<string, JsonElement>? rich = null) => new()
        {
            Rich = rich,
            Theme = theme ?? new SiteContentTheme("paper", null, "sans"),
            Text = text ?? [],
            Links = links ?? [],
            Categories = categories ?? [],
        };

        [Fact]
        public async Task A_stays_site_nobody_has_worded_is_called_what_it_was_named_and_a_photographers_is_left_as_it_was()
        {
            const string nameField = """{ "key": "site.name", "label": "Your business name", "group": "Site", "maxLength": 20, "required": true, "default": "Your Stays" }, """;
            var named = Schema.Replace("\"fields\": [", "\"fields\": [ " + nameField);
            var haven = SiteTemplate.FromJson(named.Replace("\"key\": \"classic\"", "\"key\": \"haven\", \"platform\": \"stays\""));
            var photography = SiteTemplate.FromJson(named);
            Assert.Equal((PlatformNames.Stays, PlatformNames.Photography), (haven.Platform, photography.Platform));

            async Task<string?> NameAsync(SiteTemplate template, string? siteName)
            {
                tenant = tenant with { Name = siteName, TemplateKey = template.Key };
                return (await Reader().DraftAsync(template, CancellationToken.None)).Text.GetValueOrDefault(SiteContentReader.NameField);
            }

            Assert.Equal("Lakeside Stays", await NameAsync(haven, "  Lakeside Stays "));
            // Nothing to call it, or a name the template has no room for: the template's own words stand
            Assert.Null(await NameAsync(haven, null));
            Assert.Null(await NameAsync(haven, "   "));
            Assert.Null(await NameAsync(haven, "A name far longer than the header has room for"));
            // A template with nowhere to put a name
            Assert.Null(await NameAsync(SiteTemplate.FromJson(Schema.Replace("\"key\": \"classic\"", "\"key\": \"haven\", \"platform\": \"stays\"")), "Lakeside Stays"));
            // A photographer's site gets its name with its samples, or from its owner: nothing changes for one
            Assert.Null(await NameAsync(photography, "Ana Reyes Photography"));

            // It is the draft like any other from then on: what is saved is what is read
            var first = await Reader().DraftAsync(haven, CancellationToken.None);
            Assert.Null(SiteContentReader.Checked(first, haven).Text.GetValueOrDefault("home.intro"));
            host.Context.SiteContentDrafts.Add(new SiteContentDraft { TemplateKey = haven.Key, TemplateVersion = haven.Version, Json = new SiteContentDocument { Theme = first.Theme, Text = new Dictionary<string, string> { ["site.name"] = "Ours" }, Categories = first.Categories }.ToJson() });
            await host.Context.SaveChangesAsync();
            Assert.Equal("Ours", await NameAsync(haven, "Lakeside Stays"));
        }

        private SiteContentReader Reader()
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(tenant));
            return new SiteContentReader(host.Context, catalog, accessor.Object);
        }

        private Task<SiteContentModel> GetAsync() =>
            new GetSiteContentQueryHandler(host.Context, Reader()).Handle(new GetSiteContentQuery(), CancellationToken.None);

        private Task<SiteContentDocument> SaveAsync(SiteContentDocument? content) =>
            new SaveSiteContentDraftCommandHandler(host.Context, Reader()).Handle(new SaveSiteContentDraftCommand(content), CancellationToken.None);

        private Task<SiteContentPublishedModel> PublishAsync() =>
            new PublishSiteContentCommandHandler(host.Context, platform, Reader(), edge, NullLogger<PublishSiteContentCommandHandler>.Instance)
                .Handle(new PublishSiteContentCommand(), CancellationToken.None);

        private Task<SiteContentPreviewModel> PreviewAsync(ISitePreviewTokens tokens, string? token) =>
            new GetSiteContentPreviewQueryHandler(Reader(), tokens).Handle(new GetSiteContentPreviewQuery(token), CancellationToken.None);

        private static IOptions<StoryPreviewSettings> Settings() =>
            Options.Create(new StoryPreviewSettings { SigningKey = Convert.ToBase64String(new byte[32].Select((_, i) => (byte)i).ToArray()) });

        private static HmacSitePreviewTokens Tokens(TimeProvider time) => new(Settings(), time);

        private sealed class FakeTimeProvider(DateTimeOffset now) : TimeProvider
        {
            private DateTimeOffset now = now;
            public override DateTimeOffset GetUtcNow() => now;
            public void Advance(TimeSpan by) => now += by;
        }

        private sealed class RecordingEdge : ISiteContentEdge
        {
            public List<string> Calls { get; } = [];
            public Dictionary<int, string> Written { get; } = [];
            public bool FailWrites { get; set; }

            public Task WriteVersionAsync(string tenantIdentifier, int version, string templateKey, int templateVersion, string json, CancellationToken cancellationToken)
            {
                if (FailWrites)
                {
                    throw new InvalidOperationException("The edge store could not be reached.");
                }
                Calls.Add($"write {tenantIdentifier} {version} {templateKey}@{templateVersion}");
                Written[version] = json;
                return Task.CompletedTask;
            }

            public Task PointToVersionAsync(string tenantIdentifier, int version, CancellationToken cancellationToken)
            {
                Calls.Add($"point {tenantIdentifier} {version}");
                return Task.CompletedTask;
            }
        }
    }
}
