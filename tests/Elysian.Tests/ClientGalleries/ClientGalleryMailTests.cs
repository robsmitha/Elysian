using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Application.Features.Platform;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.RichText;
using Elysian.Application.Features.RichText;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.ClientGalleries
{
    using RichText = Elysian.Application.Features.RichText.RichText;

    /// <summary>
    /// Client-gallery email: the one layout and what can and can't get into it, the site's wording and its
    /// tags, invitations now and later against the day's share, the log, and the job that sends what is due.
    /// And that none of it reaches across to another site.
    /// </summary>
    public sealed class ClientGalleryMailTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };
        private static readonly DateTimeOffset Midnight = new(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);

        private readonly TestHost host = new();
        private readonly GalleryWorld world = new();
        private readonly GalleryKit kit;

        public ClientGalleryMailTests()
        {
            kit = GalleryKit.For(host, world);
            Address(kit, "smith.framenice.com");
        }

        public void Dispose() => host.Dispose();

        private static void Address(GalleryKit of, string hostName)
        {
            of.Context.TenantDomains.Add(new TenantDomain { Host = hostName, Kind = TenantDomainKinds.Subdomain, Status = TenantDomainStatuses.Active, IsPrimary = true });
            of.Context.SaveChanges();
        }

        private async Task<(ClientGalleryDetailModel Gallery, List<ClientGalleryContactModel> Contacts)> WithContacts(int count, string? accessCode = null,
            GalleryKit? of = null, string title = "Smith Wedding")
        {
            of ??= kit;
            var (gallery, _) = await of.Published(accessCode: accessCode, title: title);
            var contacts = new List<ClientGalleryContactModel>();
            for (var i = 1; i <= count; i++)
            {
                contacts.Add(await of.AddContact(gallery.Id, $"Person {i}", $"person{i}@example.com"));
            }
            return (gallery, contacts);
        }

        private static IReadOnlyDictionary<string, string[]> Errors(CustomValidationException thrown) => (IReadOnlyDictionary<string, string[]>)thrown.Errors;

        // ---- The layout

        private static ClientGalleryEmailParts Parts(string text = "Hello", string siteName = "Smith Photo", string heading = "Smith Wedding",
            ClientGalleryEmailButton? button = null, string? logo = null, ClientGalleryEmailCover? cover = null, string accent = "#aa3355", string subject = "Subject") =>
            new(siteName, logo, logo == null ? 0 : 160, logo == null ? 0 : 40, accent, cover, heading, subject, text, button);

        [Fact]
        public void The_layout_is_the_logo_the_cover_the_message_and_a_button_in_the_sites_color()
        {
            var html = ClientGalleryEmails.Html(Parts("Hi Jo,\n\nYour photos are ready.\nEnjoy.", button: new("View gallery", "https://smith.framenice.com/g/abc#code=XY12"),
                logo: "https://cdn.example.com/placements/test/logo-v3-96.webp", cover: new("https://images.example.com/galleries/test/g/cover-v1-800.webp", "#8A7F72", 3000, 2000)));

            Assert.StartsWith("<!DOCTYPE html>", html);
            Assert.Contains("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">", html);
            Assert.Contains("max-width: 600px", html);
            Assert.Contains("<img src=\"https://cdn.example.com/placements/test/logo-v3-96.webp\" alt=\"Smith Photo\" width=\"160\" height=\"40\"", html);
            // The cover keeps its shape, on its own color while it loads, and reads as the title with images off
            Assert.Contains("background-color: #8a7f72;", html);
            Assert.Contains("<img src=\"https://images.example.com/galleries/test/g/cover-v1-800.webp\" alt=\"Smith Wedding\" width=\"600\" height=\"400\"", html);
            Assert.Contains(">Hi Jo,</p>", html);
            Assert.Contains(">Your photos are ready.<br>Enjoy.</p>", html);
            Assert.Contains("<a href=\"https://smith.framenice.com/g/abc#code=XY12\" style=\"display: inline-block; padding: 14px 30px; background-color: #aa3355; color: #ffffff;", html);
            Assert.DoesNotContain("<script", html);
            Assert.DoesNotContain("<style", html);

            var text = ClientGalleryEmails.Text(Parts("Hi Jo,\n\nYour photos are ready.", button: new("View gallery", "https://smith.framenice.com/g/abc")));
            Assert.Equal("Smith Wedding\n\nHi Jo,\n\nYour photos are ready.\n\nView gallery: https://smith.framenice.com/g/abc", text);
        }

        [Fact]
        public void A_site_with_no_logo_shows_its_name_and_a_pale_button_gets_dark_words()
        {
            var html = ClientGalleryEmails.Html(Parts(button: new("View gallery", "https://smith.framenice.com/g/abc"), accent: "#F5E9C8"));

            Assert.DoesNotContain("<img", html);
            Assert.Contains("color: #222222;\">Smith Photo</td>", html);
            Assert.Contains("background-color: #f5e9c8; color: #111111;", html);
        }

        [Fact]
        public void Nothing_anyone_typed_becomes_markup_and_nothing_but_a_web_address_becomes_a_link()
        {
            const string hostile = "<script>alert(1)</script><img src=x onerror=alert(2)>\"'&";
            var html = ClientGalleryEmails.Html(Parts(
                text: $"{hostile}\n\n</td></tr></table><a href=\"https://evil.example\">click</a>",
                siteName: hostile, heading: hostile, subject: hostile,
                button: new(hostile, "javascript:alert(3)"),
                logo: "javascript:alert(4)",
                cover: new("data:text/html,<script>alert(5)</script>", "red; background: url(https://evil.example)", 3000, 2000),
                accent: "#fff\"><script>alert(6)</script>"));

            Assert.DoesNotContain("<script", html);
            Assert.DoesNotContain("<img", html);
            Assert.DoesNotContain("<a ", html);
            Assert.DoesNotContain("javascript:", html);
            Assert.DoesNotContain("data:", html);
            Assert.DoesNotContain("evil.example\">", html);
            Assert.DoesNotContain("url(", html);
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);
            Assert.Contains($"background-color: {ClientGalleryEmails.DefaultAccent}", ClientGalleryEmails.Html(Parts(button: new("Go", "https://ok.example"), accent: "#fff\"><script>")));

            // An address that is a web address is still written as an attribute's value, never as markup
            var linked = ClientGalleryEmails.Html(Parts(button: new("Go", "https://ok.example/g/a?x=\"><script>alert(7)</script>")));
            Assert.DoesNotContain("<script", linked);
        }

        [Fact]
        public void A_subject_is_one_line_whatever_the_wording_or_a_name_holds()
        {
            var values = new Dictionary<string, string>
            {
                ["gallery_title"] = "Smith\r\nBcc: everyone@example.com",
                ["client_name"] = "Jo\nX-Injected: 1\u0000\u0007",
            };

            var subject = ClientGalleryEmails.FillSubject("Ready:\r\n{{gallery_title}} for {{ client_name }}\n", values);

            Assert.Equal("Ready: Smith Bcc: everyone@example.com for Jo X-Injected: 1", subject);
            Assert.DoesNotContain(subject, c => char.IsControl(c));
            Assert.Equal(200, ClientGalleryEmails.FillSubject(new string('a', 150) + "{{gallery_title}}", new Dictionary<string, string> { ["gallery_title"] = new string('b', 150) }).Length);
        }

        [Fact]
        public void A_line_whose_tags_are_all_empty_is_left_out_and_a_value_is_never_read_as_a_tag()
        {
            var values = new Dictionary<string, string>
            {
                ["client_name"] = "{{access_code}} Jo\nSmith",
                ["access_code"] = "",
                ["download_pin"] = " ",
                ["expiry_date"] = "3 March 2027",
                ["site_name"] = "Smith Photo",
            };
            const string message = "Hi {{client_name}},\n\nAccess code: {{access_code}}\nDownload PIN: {{download_pin}}\n\n\nCode and PIN: {{access_code}}{{download_pin}}\n"
                + "Open until {{expiry_date}} ({{access_code}}).\nA line with no tags stays.\n{{unknown}} stays as written.\n\n{{site_name}}\n\n";

            var filled = ClientGalleryEmails.FilledText(ClientGalleryEmails.Document(ClientGalleryEmailKinds.Invitation, message), values);

            Assert.Equal("Hi {{access_code}} Jo Smith,\n\nOpen until 3 March 2027 ().\nA line with no tags stays.\n{{unknown}} stays as written.\n\nSmith Photo", filled);
        }

        // ---- The site's wording

        [Fact]
        public async Task A_site_starts_with_the_standard_wording_for_each_kind_and_the_tags_each_may_use()
        {
            var all = await kit.Templates();

            Assert.Equal(["invitation", "verification", "download-ready", "reminder"], all.Templates.Select(t => t.Kind));
            Assert.All(all.Templates, t => Assert.True(t.IsDefault));
            Assert.All(all.Templates, t => Assert.Equal((t.DefaultSubject, Docs.Stored(t.DefaultMessage)), (t.Subject, Docs.Stored(t.Message))));
            Assert.Equal(["View gallery", null, "Download photos", "View gallery"], all.Templates.Select(t => t.Button));
            Assert.Equal("Your photos are ready: {{gallery_title}}", all.Templates[0].Subject);

            Assert.Equal(["client_name", "gallery_title", "site_name", "event_date", "expiry_date", "gallery_link", "access_code", "download_pin", "code", "minutes", "download_expiry"],
                all.Tags.Select(t => t.Tag));
            Assert.Equal(["verification"], all.Tags.Single(t => t.Tag == "code").Kinds);
            Assert.Equal(["invitation", "reminder"], all.Tags.Single(t => t.Tag == "access_code").Kinds);
            Assert.Equal(["invitation", "reminder"], all.Tags.Single(t => t.Tag == "download_pin").Kinds);
            Assert.Equal(["invitation", "download-ready", "reminder"], all.Tags.Single(t => t.Tag == "gallery_link").Kinds);
            // The standard wording passes its own rules
            Assert.All(ClientGalleryEmails.Kinds, kind => Assert.Empty(ClientGalleryEmails.Problems(kind, ClientGalleryEmails.Default(kind).Subject, Docs.Str(ClientGalleryEmails.Default(kind).Message))));
            // Each is given as a document, its tags as tags, and reads as the same words it always was
            Assert.All(all.Templates, t => Assert.Equal(ClientGalleryEmails.Default(t.Kind).Message, Docs.Text(t.Message)));
            Assert.Contains("""{"type":"mergeTag","attrs":{"name":"client_name"}}""", Docs.Stored(all.Templates[0].Message));
        }

        [Fact]
        public async Task Wording_is_saved_for_the_site_and_reset_goes_back_to_the_standard()
        {
            var saved = await kit.SaveTemplate(" Invitation ", "  Come and see:\r\n{{gallery_title}} ", "Hi {{client_name}},\r\n\r\nThey are ready.\r\n");

            Assert.Equal(("invitation", "Come and see: {{gallery_title}}", "Hi {{client_name}},\n\nThey are ready.", false), (saved.Kind, saved.Subject, Docs.Text(saved.Message), saved.IsDefault));
            Assert.Equal("Your photos are ready: {{gallery_title}}", saved.DefaultSubject);

            await kit.SaveTemplate("invitation", "Second thoughts", "Hello");
            var row = Assert.Single(host.Context.ClientGalleryEmailTemplates);
            Assert.Equal(("invitation", "Second thoughts", Docs.Doc(Docs.P(Docs.T("Hello")))), (row.Kind, row.Subject, row.Message));
            Assert.Equal([false, true, true, true], (await kit.Templates()).Templates.Select(t => t.IsDefault));

            // Wording saved before there was an editor is plain text in its row: it reads as paragraphs, its tags as tags
            row.Message = "Hi {{client_name}},\n\n<b>They</b> are ready.";
            host.Context.SaveChanges();
            Assert.Equal(Docs.Doc(Docs.P(Docs.T("Hi "), Docs.Tag("client_name"), Docs.T(",")), Docs.P(Docs.T("<b>They</b> are ready."))),
                Docs.Stored((await kit.Templates()).Templates[0].Message));

            var reset = await kit.ResetTemplate("invitation");

            Assert.True(reset.IsDefault);
            Assert.Equal(Docs.Stored(reset.DefaultMessage), Docs.Stored(reset.Message));
            Assert.Empty(host.Context.ClientGalleryEmailTemplates);
            // Nothing to reset is not an error, and wording can be saved again afterwards
            await kit.ResetTemplate("invitation");
            Assert.False((await kit.SaveTemplate("invitation", "Again", "Hello")).IsDefault);
        }

        public static TheoryData<string?, string?, string?, string, string> BadWording() => new()
        {
            { "invitation", "Hi {{client_nam}}", "Hello", "subject", "{{client_nam}} isn't a tag this email can use. Pick from the ones listed, or take it out." },
            { "invitation", "Hi", "Your code is {{code}} for {{minutes}}", "message", RichText.UnknownTag("code") },
            { "download-ready", "Hi", "PIN {{download_pin}}", "message", RichText.UnknownTag("download_pin") },
            { "verification", "Your code", "Use the code we sent.", "message", "The message must include {{code}}, or nobody can read their code." },
            { "verification", "{{code}}", "See {{gallery_link}} {{code}}", "message", RichText.UnknownTag("gallery_link") },
            { "invitation", " ", "Hello", "subject", "Write a subject." },
            { "invitation", "Hi", null, "message", "Write a message." },
            { "invitation", new string('a', 201), "Hello", "subject", "The subject can be up to 200 characters." },
            { "invitation", "Hi", new string('a', 4001), "message", RichText.TooLong(4001, 4000) },
            { "newsletter", "Hi", "Hello", "Kind", ClientGalleryMail.NoKind },
            { null, "Hi", "Hello", "Kind", ClientGalleryMail.NoKind },
        };

        [Theory]
        [MemberData(nameof(BadWording))]
        public void Wording_with_a_tag_the_kind_does_not_have_or_a_code_email_without_its_code_is_refused(string? kind, string? subject, string? message, string field, string says)
        {
            var result = new SaveClientGalleryMailTemplateCommandValidator().Validate(new SaveClientGalleryMailTemplateCommand(kind, subject, message == null ? null : Docs.Str(message)));

            var error = Assert.Single(result.Errors);
            Assert.Equal((field, says), (error.PropertyName, error.ErrorMessage));
        }

        [Fact]
        public void Wording_sent_as_a_document_is_held_to_what_an_email_can_show_and_the_tags_its_kind_has()
        {
            var validator = new SaveClientGalleryMailTemplateCommandValidator();
            string[] Problems(string kind, JsonElement? message) => [.. validator.Validate(new SaveClientGalleryMailTemplateCommand(kind, "Hi", message)).Errors
                .Select(e => { Assert.Equal("message", e.PropertyName); return e.ErrorMessage; })];

            Assert.Empty(Problems("invitation", Docs.Of(Docs.H(2, Docs.T("Ready")), Docs.P(Docs.T("Hi "), Docs.Tag("client_name"), Docs.T(", "), Docs.T("look", "bold", "https://example.com")),
                Docs.Ul(Docs.P(Docs.Tag("gallery_link"))))));
            Assert.Equal([RichText.UnknownTag("code")], Problems("invitation", Docs.Of(Docs.P(Docs.Tag("code")))));
            Assert.Equal([RichText.UnknownTag("nope")], Problems("invitation", Docs.Words("Hi {{nope}}")));
            // A tag typed as words inside a document would reach the client as braces
            Assert.Equal([RichText.TypedTag("client_name")], Problems("invitation", Docs.Words("Hi {{client_name}}")));
            Assert.Equal(["The message must include {{code}}, or nobody can read their code."], Problems("verification", Docs.Words("Use the code we sent.")));
            Assert.Equal(["The message must include {{code}}, or nobody can read their code."], Problems("verification", Docs.Words("Your code is 123456")));
            Assert.Empty(Problems("verification", Docs.Of(Docs.P(Docs.T("Your code is "), Docs.Tag("code")))));
            Assert.Equal(["Write a message."], Problems("invitation", Docs.Of(Docs.P())));
            Assert.Equal([RichText.Broken], Problems("invitation", Docs.Json("""{"type":"doc","content":[{"type":"paragraph","content":[{"type":"text","text":"x","marks":[{"type":"link","attrs":{"href":"https://example.com","onclick":"x()"}}]}]}]}""")));
            Assert.Equal([RichText.LinkRule(RichTextPreset.Email.Links)], Problems("invitation", Docs.Of(Docs.P(Docs.T("x", "javascript:alert(1)")))));
            Assert.Equal([RichText.NotHere("A photo")], Problems("invitation", Docs.Of(Docs.Photo(Guid.NewGuid()))));
        }

        [Fact]
        public async Task Wording_is_kept_as_a_document_and_an_email_shows_its_formatting_with_every_value_encoded()
        {
            var (gallery, _) = await kit.Published(title: "Smith Wedding");
            var contact = await kit.AddContact(gallery.Id, "<script>alert(1)</script> Lima", "ana@example.com");
            var message = Docs.Doc(Docs.H(2, Docs.T("They are ready")),
                Docs.P(Docs.T("Hi "), Docs.Tag("client_name"), Docs.T(", <img src=x onerror=alert(1)> is only words.")),
                // This gallery has no access code: the line that is only that detail is left out
                Docs.P(Docs.T("Access code: "), Docs.Tag("access_code")),
                Docs.P(Docs.T("Open it "), Docs.T("here", "bold", "https://example.com/a?b=1&c=2"), Docs.T(".")),
                Docs.P(Docs.Tag("site_name")));

            var saved = await kit.SaveTemplate("invitation", "Ready", "", Docs.Json(message));

            Assert.Equal(message, Docs.Stored(saved.Message));
            Assert.Equal(message, host.Context.ClientGalleryEmailTemplates.AsNoTracking().Single().Message);
            Assert.Equal(["paragraph", "paragraph", "paragraph"], Docs.Types(saved.DefaultMessage).Take(3));

            await kit.Invite(gallery.Id, [contact.Id]);
            var email = Assert.Single(world.Email.Sent);

            Assert.Contains("Hi &lt;script&gt;alert(1)&lt;/script&gt; Lima, &lt;img src=x onerror=alert(1)&gt; is only words.", email.HtmlBody);
            Assert.DoesNotContain("<script", email.HtmlBody);
            Assert.DoesNotContain("<img src=x", email.HtmlBody);
            Assert.Contains("<strong>here</strong>", email.HtmlBody);
            Assert.Contains("href=\"https://example.com/a?b=1&amp;c=2\"", email.HtmlBody);
            Assert.DoesNotContain("Access code", email.HtmlBody);
            Assert.DoesNotContain("Access code", email.TextBody);
            Assert.DoesNotContain("{{", email.HtmlBody + email.TextBody);
            Assert.DoesNotContain("mergeTag", email.HtmlBody + email.TextBody);
            Assert.Contains("Hi <script>alert(1)</script> Lima, <img src=x onerror=alert(1)> is only words.", email.TextBody);
            // What is kept of the send is the words that went, not a document
            Assert.StartsWith("They are ready\n\nHi <script>", host.Context.ClientGalleryEmails.AsNoTracking().Single().Message);
        }

        [Fact]
        public void Wording_at_its_longest_with_every_tag_of_its_kind_is_taken()
        {
            var validator = new SaveClientGalleryMailTemplateCommandValidator();

            Assert.True(validator.Validate(new SaveClientGalleryMailTemplateCommand("invitation", new string('a', 200), Docs.Str(new string('a', 4000)))).IsValid);
            Assert.All(ClientGalleryEmails.Kinds, kind => Assert.True(validator.Validate(new SaveClientGalleryMailTemplateCommand(kind, "Hi",
                Docs.Str(string.Join(" ", ClientGalleryEmails.TagsFor(kind).Select(t => "{{ " + t + " }}"))))).IsValid));
            Assert.False(new ResetClientGalleryMailTemplateCommandValidator().Validate(new ResetClientGalleryMailTemplateCommand("newsletter")).IsValid);
            Assert.True(new ResetClientGalleryMailTemplateCommandValidator().Validate(new ResetClientGalleryMailTemplateCommand("download-ready")).IsValid);
        }

        // ---- Preview

        [Fact]
        public async Task A_preview_fills_the_tags_from_sample_values_or_a_real_gallery_and_sends_and_keeps_nothing()
        {
            var sample = await kit.Preview("invitation");

            Assert.Equal("Your photos are ready: Smith Wedding", sample.Subject);
            Assert.StartsWith("Hi Alex,\n\nYour gallery \"Smith Wedding\" is ready to view.\n\nAccess code: ABC234\nDownload PIN: 4821\n", sample.Text);
            Assert.EndsWith("\n\nTest App", sample.Text);
            Assert.Equal(new ClientGalleryMailButtonModel("View gallery", "https://smith.framenice.com/g/sample#code=ABC234"), sample.Button);
            Assert.Equal(("Test App", ClientGalleryEmails.DefaultAccent, null, null), (sample.SiteName, sample.Accent, sample.Logo, sample.Cover));

            var (gallery, contacts) = await WithContacts(1);
            await kit.Update(await kit.Current(gallery.Id) with { CoverMediaId = (await kit.AdminMedia(gallery.Id)).Media[0].Id });
            var real = await kit.Preview("invitation", "For {{client_name}}", "Hi {{client_name}}\nCode: {{access_code}}\n{{gallery_link}}", gallery.Id, contacts[0].Id);

            Assert.Equal("For Person 1", real.Subject);
            Assert.Equal($"Hi Person 1\nhttps://smith.framenice.com/g/{gallery.Slug}", real.Text);
            Assert.Equal($"https://smith.framenice.com/g/{gallery.Slug}", real.Button!.Url);
            Assert.Equal(($"{GalleryWorld.MediaBaseUrl}/test/{gallery.Id:D}/cover-v1-800.webp", "#8a7f72"), (real.Cover, real.CoverColor));

            var code = await kit.Preview("verification");
            Assert.Equal("123456 is your code for Smith Wedding", code.Subject);
            Assert.Contains("It works for 15 minutes.", code.Text);
            Assert.Null(code.Button);
            Assert.Null(code.Cover);

            var ready = await kit.Preview("download-ready", galleryId: gallery.Id);
            Assert.Contains("The link works until 11 December 2026.", ready.Text);
            Assert.Equal(new ClientGalleryMailButtonModel("Download photos", $"https://smith.framenice.com/g/{gallery.Slug}"), ready.Button);

            Assert.Empty(world.Email.Sent);
            Assert.Empty(host.Context.ClientGalleryEmails);
            Assert.Empty(host.Context.ClientGalleryEmailTemplates);

            var validator = new GetClientGalleryMailPreviewQueryValidator();
            Assert.False(validator.Validate(new GetClientGalleryMailPreviewQuery("newsletter")).IsValid);
            Assert.False(validator.Validate(new GetClientGalleryMailPreviewQuery("invitation", new string('a', 201))).IsValid);
            Assert.False(validator.Validate(new GetClientGalleryMailPreviewQuery("invitation", ContactId: Guid.NewGuid())).IsValid);
            // Half-written wording can be looked at: a tag that is not one is shown as it was typed
            Assert.True(validator.Validate(new GetClientGalleryMailPreviewQuery("invitation", "{{nope}}", Docs.Str("{{nope}}"))).IsValid);
            Assert.Equal("{{nope}}", (await kit.Preview("invitation", "{{nope}}", "x")).Subject);
        }

        // ---- Invitations, now

        [Fact]
        public async Task An_invitation_goes_to_each_person_in_the_sites_wording_with_a_button_that_opens_the_gallery()
        {
            var (gallery, contacts) = await WithContacts(3, accessCode: "XY12AB");
            host.Context.TenantContactEmails.Add(new TenantContactEmail { Email = "hello@smithphoto.com" });
            await host.Context.SaveChangesAsync();
            await kit.SaveTemplate("invitation", "{{client_name}}, your photos: {{gallery_title}}", "Hi {{client_name}},\n\nCode: {{access_code}}\nPIN: {{download_pin}}\nUntil {{expiry_date}}.\n\n{{site_name}}");

            var result = await kit.Invite(gallery.Id, [contacts[2].Id, contacts[0].Id]);

            Assert.Equal([(contacts[2].Id, "person3@example.com", "sent"), (contacts[0].Id, "person1@example.com", "sent")],
                result.Emails!.Select(e => (e.ContactId, e.To, e.Status)));
            Assert.Equal((28, null, null), (result.LeftToday, result.LeftForInvitations, result.RetryAt));

            Assert.Equal(2, world.Email.Sent.Count);
            var email = world.Email.Sent[0];
            Assert.Equal(("person3@example.com", "Person 3, your photos: Smith Wedding", "hello@smithphoto.com"), (email.To, email.Subject, email.ReplyTo));
            // The PIN is there because downloads ask for one
            Assert.Equal($"Smith Wedding\n\nHi Person 3,\n\nCode: XY12AB\nPIN: {gallery.Downloads.Pin}\nUntil {ClientGalleryEmails.Date(gallery.ExpiresAt)}.\n\nTest App\n\nView gallery: https://smith.framenice.com/g/{gallery.Slug}#code=XY12AB",
                email.TextBody);
            Assert.Contains($"<a href=\"https://smith.framenice.com/g/{gallery.Slug}#code=XY12AB\"", email.HtmlBody);

            // One pause between two sends, none before the first: under two a second
            Assert.Equal([ClientGalleryMailer.Pace], world.Waits);
            Assert.True(ClientGalleryMailer.Pace >= TimeSpan.FromMilliseconds(500));

            var rows = host.Context.ClientGalleryEmails.ToList();
            Assert.Equal(2, rows.Count);
            Assert.All(rows, r => Assert.Equal((gallery.Id, "invitation", "sent", world.Clock.Now, 1, null), (r.GalleryId!.Value, r.Kind, r.Status, r.SentAt, r.Attempts, r.Error)));
            var kept = rows.Single(r => r.ContactId == contacts[2].Id);
            Assert.Equal(("person3@example.com", "Person 3", "Person 3, your photos: Smith Wedding"), (kept.ToEmail, kept.ToName, kept.Subject));
            Assert.StartsWith("Hi Person 3,\n\nCode: XY12AB", kept.Message);

            var line = Assert.Single(host.Context.ClientGalleryActivities, a => a.Kind == ClientGalleryActivityKinds.Invited);
            Assert.Equal(("""{"count":2}""", world.Clock.Now, null), (line.Detail, line.At, line.Email));

            // The contact list says who was invited, and when
            var listed = (await kit.Contacts(gallery.Id)).Contacts;
            Assert.Equal([world.Clock.Now, null, world.Clock.Now], listed.OrderBy(c => c.Name).Select(c => c.InvitedAt));
        }

        [Fact]
        public async Task Wording_typed_for_one_send_is_used_for_that_send_and_held_to_the_same_rules()
        {
            var (gallery, contacts) = await WithContacts(1);

            await kit.Invite(gallery.Id, [contacts[0].Id], "Just for {{client_name}}", "<b>Hello</b> {{client_name}} & co\n{{gallery_link}}");

            var email = Assert.Single(world.Email.Sent);
            Assert.Equal("Just for Person 1", email.Subject);
            Assert.Contains("&lt;b&gt;Hello&lt;/b&gt; Person 1 &amp; co", email.HtmlBody);
            Assert.DoesNotContain("<b>", email.HtmlBody);
            Assert.Empty(host.Context.ClientGalleryEmailTemplates);

            var validator = new SendClientGalleryInvitationsCommandValidator();
            SendClientGalleryInvitationsCommand Send(string? subject = null, string? message = null, params Guid[] ids) => new(gallery.Id, ids, subject, message == null ? null : Docs.Str(message));
            Assert.True(validator.Validate(Send(null, null, contacts[0].Id)).IsValid);
            Assert.Equal("subject", Assert.Single(validator.Validate(Send("{{code}}", null, contacts[0].Id)).Errors).PropertyName);
            Assert.Equal("message", Assert.Single(validator.Validate(Send(null, "{{download_expiry}}", contacts[0].Id)).Errors).PropertyName);
            Assert.False(validator.Validate(Send(" ", null, contacts[0].Id)).IsValid);
            Assert.False(validator.Validate(Send()).IsValid);
            Assert.False(validator.Validate(new SendClientGalleryInvitationsCommand(gallery.Id, null)).IsValid);
            Assert.False(validator.Validate(Send(null, null, contacts[0].Id, contacts[0].Id)).IsValid);
            Assert.False(validator.Validate(Send(null, null, Guid.Empty)).IsValid);
        }

        [Fact]
        public async Task Whatever_a_photographer_or_a_contact_typed_reaches_the_email_as_text()
        {
            const string hostile = "<img src=x onerror=alert(1)>";
            var (gallery, _) = await kit.Published(title: $"Smith {hostile}\r\nBcc: all@example.com");
            var contact = await kit.AddContact(gallery.Id, $"Jo {hostile} {{{{access_code}}}}", "jo@example.com");
            await kit.SaveTemplate("invitation", "For {{client_name}}: {{gallery_title}}", $"Hi {{{{client_name}}}}\n{hostile}</td></table>\n[link](javascript:alert(2)) {{{{gallery_title}}}}");

            await kit.Invite(gallery.Id, [contact.Id]);

            var email = Assert.Single(world.Email.Sent);
            Assert.DoesNotContain("<img src=x", email.HtmlBody);
            Assert.DoesNotContain("</td></table>\n[", email.HtmlBody);
            Assert.DoesNotContain("href=\"javascript", email.HtmlBody);
            Assert.Contains("&lt;img src=x onerror=alert(1)&gt;", email.HtmlBody);
            Assert.Single(System.Text.RegularExpressions.Regex.Matches(email.HtmlBody, "<a "));
            Assert.DoesNotContain(email.Subject, c => c is '\r' or '\n');
            Assert.Contains("Bcc: all@example.com", email.Subject);
            // A tag in a name is a name, not a tag
            Assert.Contains("{{access_code}}", email.TextBody);
        }

        // ---- The day's share

        [Theory]
        [InlineData(30, 5, 0, 30, 25)]
        [InlineData(30, 5, 24, 6, 1)]
        [InlineData(30, 5, 25, 5, 0)]
        [InlineData(30, 5, 26, 4, 0)]
        [InlineData(30, 5, 29, 1, 0)]
        [InlineData(30, 5, 30, 0, 0)]
        [InlineData(30, 5, 31, 0, 0)]
        [InlineData(30, 0, 29, 1, 1)]
        [InlineData(30, 40, 0, 30, 0)]
        [InlineData(0, 5, 0, 0, 0)]
        [InlineData(-3, -5, 0, 0, 0)]
        public void The_reserve_is_kept_back_from_invitations_and_from_nothing_else(int share, int reserve, int sent, int left, int forInvitations)
        {
            var settings = new ClientGallerySettings { DailyEmailShare = share, DailyEmailReserve = reserve };

            Assert.Equal(new ClientGalleryMailQuota(Math.Max(0, share), sent, left, forInvitations, Midnight), ClientGalleryMailer.Quota(settings, sent, Midnight));
        }

        [Fact]
        public async Task More_people_than_todays_share_has_room_for_and_nobody_is_sent_anything()
        {
            world.Settings.DailyEmailShare = 6;
            world.Settings.DailyEmailReserve = 2;
            var (gallery, contacts) = await WithContacts(6);
            Assert.Equal(new ClientGalleryMailQuota(6, 0, 6, 4, Midnight), await kit.MailQuota());

            // One too many: nothing goes, nothing is written, and the answer says how many could
            var refused = await kit.Invite(gallery.Id, [.. contacts.Take(5).Select(c => c.Id)]);

            Assert.Equal(new ClientGalleryInvitationsResult(null, 6, 4, Midnight), refused);
            Assert.Empty(world.Email.Sent);
            Assert.Empty(host.Context.ClientGalleryEmails);
            Assert.Empty(host.Context.ClientGalleryActivities.Where(a => a.Kind == ClientGalleryActivityKinds.Invited));

            // Exactly as many as there is room for: they all go
            var sent = await kit.Invite(gallery.Id, [.. contacts.Take(4).Select(c => c.Id)]);

            Assert.Equal(4, sent.Emails!.Count);
            Assert.All(sent.Emails, e => Assert.Equal("sent", e.Status));
            Assert.Equal((2, null), (sent.LeftToday, sent.LeftForInvitations));
            Assert.Equal(new ClientGalleryMailQuota(6, 4, 2, 0, Midnight), await kit.MailQuota());

            // The two that are left are not for invitations, not even for one
            Assert.Equal(new ClientGalleryInvitationsResult(null, 2, 0, Midnight), await kit.Invite(gallery.Id, [contacts[4].Id]));
            Assert.Equal(4, world.Email.Sent.Count);

            // They are for codes: two go, the third is told the day is used up
            await kit.Update(await kit.Current(gallery.Id) with { Downloads = (await kit.Current(gallery.Id)).Downloads! with { ContactsOnly = true } });
            var me = await kit.Me(gallery.Slug);
            Assert.True((await kit.ContactCode(gallery.Slug, "person1@example.com", me.Token)).Sent);
            world.Clock.Now = world.Clock.Now.AddMinutes(2);
            Assert.True((await kit.ContactCode(gallery.Slug, "person1@example.com", me.Token)).Sent);
            world.Clock.Now = world.Clock.Now.AddMinutes(2);
            Assert.Equal((false, "mail"), ((await kit.ContactCode(gallery.Slug, "person1@example.com", me.Token)).Sent, (await kit.ContactCode(gallery.Slug, "person1@example.com", me.Token)).Reason));
            Assert.Equal(6, world.Email.Sent.Count);
            Assert.Equal(new ClientGalleryMailQuota(6, 6, 0, 0, Midnight), await kit.MailQuota());

            // The next UTC day starts again
            world.Clock.Now = Midnight;
            Assert.Equal(new ClientGalleryMailQuota(6, 0, 6, 4, Midnight.AddDays(1)), await kit.MailQuota());
            Assert.Equal("sent", (await kit.Invite(gallery.Id, [contacts[4].Id])).Emails!.Single().Status);
        }

        [Fact]
        public async Task One_send_takes_up_to_the_most_people_allowed_and_not_one_more()
        {
            world.Settings.MaxInvitationRecipients = 3;
            var (gallery, contacts) = await WithContacts(4);

            var thrown = await Assert.ThrowsAsync<CustomValidationException>(() => kit.Invite(gallery.Id, [.. contacts.Select(c => c.Id)]));

            Assert.Equal("You can invite 3 people at a time. Take some off and send to the rest afterwards.", Errors(thrown)["contactIds"].Single());
            Assert.Empty(world.Email.Sent);
            Assert.Equal(3, (await kit.Invite(gallery.Id, [.. contacts.Take(3).Select(c => c.Id)])).Emails!.Count);
            Assert.Equal(25, new ClientGallerySettings().MaxInvitationRecipients);
        }

        [Fact]
        public async Task An_invitation_needs_a_gallery_that_is_open_people_who_are_its_contacts_and_a_site_with_an_address()
        {
            var (gallery, contacts) = await WithContacts(1);
            var (second, others) = await WithContacts(1, title: "Jones Wedding");

            // A contact of another gallery of the same site is nobody here
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Invite(gallery.Id, [contacts[0].Id, others[0].Id]));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Invite(gallery.Id, [Guid.NewGuid()]));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Invite(Guid.NewGuid(), [contacts[0].Id]));

            await kit.SetStatus(gallery.Id, "draft");
            Assert.Equal(SendClientGalleryInvitationsCommandHandler.NotPublished, (await Assert.ThrowsAsync<ConflictException>(() => kit.Invite(gallery.Id, [contacts[0].Id]))).Message);
            await kit.SetStatus(gallery.Id, "published");

            await kit.Update(await kit.Current(gallery.Id) with { ExpiresAt = world.Clock.Now.AddDays(1) });
            world.Clock.Now = world.Clock.Now.AddDays(2);
            Assert.Equal(SendClientGalleryInvitationsCommandHandler.Expired, (await Assert.ThrowsAsync<ConflictException>(() => kit.Invite(gallery.Id, [contacts[0].Id]))).Message);

            host.Context.TenantDomains.RemoveRange(host.Context.TenantDomains);
            host.Context.TenantDomains.Add(new TenantDomain { Host = "pending.example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Pending });
            await host.Context.SaveChangesAsync();
            Assert.Equal(ClientGalleryMailer.NoAddress, (await Assert.ThrowsAsync<ConflictException>(() => kit.Invite(second.Id, [others[0].Id]))).Message);

            Assert.Empty(world.Email.Sent);
            Assert.Empty(host.Context.ClientGalleryEmails);
        }

        [Fact]
        public async Task Each_person_has_their_own_outcome_when_the_provider_takes_some_and_not_others()
        {
            var (gallery, contacts) = await WithContacts(2);
            world.Email.Fails = new InvalidOperationException("smtp exploded for person1@example.com");

            var result = await kit.Invite(gallery.Id, [.. contacts.Select(c => c.Id)]);

            Assert.All(result.Emails!, e => Assert.Equal("failed", e.Status));
            Assert.Equal(30, result.LeftToday);
            Assert.All(host.Context.ClientGalleryEmails.ToList(), r => Assert.Equal(("failed", "The email could not be sent.", null), (r.Status, r.Error, r.SentAt)));
            // Nobody was reached, so the feed says nothing
            Assert.Empty(host.Context.ClientGalleryActivities.Where(a => a.Kind == ClientGalleryActivityKinds.Invited));

            world.Email.Fails = new TooManyRequestsException("This site has sent its emails for today.", Midnight);
            Assert.Equal("refused", (await kit.Invite(gallery.Id, [contacts[0].Id])).Emails!.Single().Status);
        }

        // ---- Invitations, later

        [Fact]
        public async Task An_invitation_for_later_is_kept_as_written_and_counts_for_nothing_until_it_goes()
        {
            world.Settings.DailyEmailShare = 3;
            world.Settings.DailyEmailReserve = 1;
            var (gallery, contacts) = await WithContacts(5);
            var at = world.Clock.Now.AddDays(3);

            // More than today could take: they are not for today
            var result = await kit.Invite(gallery.Id, [.. contacts.Select(c => c.Id)], sendAt: at);

            Assert.Equal(5, result.Emails!.Count);
            Assert.All(result.Emails, e => Assert.Equal("scheduled", e.Status));
            Assert.Equal((3, null), (result.LeftToday, result.LeftForInvitations));
            Assert.Empty(world.Email.Sent);
            Assert.Equal(0, (await kit.MailQuota()).SentToday);
            Assert.Empty(host.Context.ClientGalleryActivities.Where(a => a.Kind == ClientGalleryActivityKinds.Invited));
            var rows = host.Context.ClientGalleryEmails.ToList();
            Assert.All(rows, r => Assert.Equal(("scheduled", at, null, 0, "Your photos are ready: {{gallery_title}}"), (r.Status, r.DueAt, r.SentAt, r.Attempts, r.Subject)));
            // As written: a document whose details are still to be filled in
            Assert.All(rows, r => Assert.Contains("{{client_name}}", Docs.TextOf(r.Message)));
            Assert.All(rows, r => Assert.StartsWith("{\"type\":\"doc\"", r.Message));
        }

        [Fact]
        public async Task Later_means_from_five_minutes_to_ninety_days_ahead_and_before_the_gallery_closes()
        {
            var (gallery, contacts) = await WithContacts(1);
            var now = world.Clock.Now;
            await kit.Update(await kit.Current(gallery.Id) with { ExpiresAt = now.AddDays(30) });
            Task<ClientGalleryInvitationsResult> At(DateTimeOffset when) => kit.Invite(gallery.Id, [contacts[0].Id], sendAt: when);

            Assert.Equal("Choose a time at least 5 minutes from now.", Errors(await Assert.ThrowsAsync<CustomValidationException>(() => At(now.AddMinutes(5).AddSeconds(-1))))["sendAt"].Single());
            Assert.Equal("Choose a time at least 5 minutes from now.", Errors(await Assert.ThrowsAsync<CustomValidationException>(() => At(now.AddDays(-1))))["sendAt"].Single());
            Assert.StartsWith("The gallery will have expired by then.", Errors(await Assert.ThrowsAsync<CustomValidationException>(() => At(now.AddDays(30))))["sendAt"].Single());
            Assert.Empty(host.Context.ClientGalleryEmails);

            Assert.Equal("scheduled", (await At(now.AddMinutes(5))).Emails!.Single().Status);
            Assert.Equal("scheduled", (await At(now.AddDays(30).AddSeconds(-1))).Emails!.Single().Status);

            await kit.Update(await kit.Current(gallery.Id) with { ExpiresAt = null });
            Assert.Equal("Choose a time within the next 90 days.", Errors(await Assert.ThrowsAsync<CustomValidationException>(() => At(now.AddDays(90).AddSeconds(1))))["sendAt"].Single());
            Assert.Equal("scheduled", (await At(now.AddDays(90))).Emails!.Single().Status);
        }

        [Fact]
        public async Task An_email_that_is_waiting_can_be_cancelled_and_one_that_has_gone_cannot()
        {
            var (gallery, contacts) = await WithContacts(2);
            var later = (await kit.Invite(gallery.Id, [contacts[0].Id], sendAt: world.Clock.Now.AddHours(1))).Emails!.Single();
            var gone = (await kit.Invite(gallery.Id, [contacts[1].Id])).Emails!.Single();

            var cancelled = await kit.CancelEmail(gallery.Id, later.Id);

            Assert.Equal((later.Id, "cancelled", "person1@example.com"), (cancelled.Id, cancelled.Status, cancelled.To));
            Assert.Equal(CancelClientGalleryEmailCommandHandler.NotScheduled, (await Assert.ThrowsAsync<ConflictException>(() => kit.CancelEmail(gallery.Id, later.Id))).Message);
            await Assert.ThrowsAsync<ConflictException>(() => kit.CancelEmail(gallery.Id, gone.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.CancelEmail(gallery.Id, Guid.NewGuid()));

            // Its time comes and nothing goes
            world.Clock.Now = world.Clock.Now.AddHours(2);
            Assert.Equal("Sent 0, waiting 0, cancelled 0, failed 0, download-ready 0", await kit.MailJob());
            Assert.Single(world.Email.Sent);
        }

        // ---- The job that sends what is due

        [Fact]
        public async Task The_job_sends_what_is_due_and_only_that_to_each_contact_as_they_are_now()
        {
            var (gallery, contacts) = await WithContacts(3, accessCode: "XY12AB");
            var soon = world.Clock.Now.AddHours(1);
            await kit.Invite(gallery.Id, [contacts[0].Id, contacts[1].Id], "For {{client_name}}", "Hi {{client_name}}, code {{access_code}}", soon);
            await kit.Invite(gallery.Id, [contacts[2].Id], sendAt: soon.AddDays(1));

            // Nothing is due yet
            Assert.Equal("Sent 0, waiting 0, cancelled 0, failed 0, download-ready 0", await kit.MailJob());

            // Since it was scheduled: the site's wording changed, a contact's address was corrected, the code was changed
            await kit.SaveTemplate("invitation", "New wording", "New wording");
            await kit.UpdateContact(gallery.Id, contacts[0].Id, "Pat One", "pat@example.com");
            await kit.Update(await kit.Current(gallery.Id) with { AccessCode = "NEW999" });
            world.Clock.Now = soon;

            Assert.Equal("Sent 2, waiting 0, cancelled 0, failed 0, download-ready 0", await kit.MailJob());

            Assert.Equal(["pat@example.com", "person2@example.com"], world.Email.Sent.Select(e => e.To).Order());
            var email = world.Email.Sent.Single(e => e.To == "pat@example.com");
            Assert.Equal("For Pat One", email.Subject);
            Assert.Contains("Hi Pat One, code NEW999", email.TextBody);
            Assert.Contains("#code=NEW999", email.TextBody);
            Assert.Equal([ClientGalleryMailer.Pace], world.Waits);

            var rows = host.Context.ClientGalleryEmails.ToList();
            var sent = rows.Single(r => r.ContactId == contacts[0].Id);
            Assert.Equal(("sent", "pat@example.com", "Pat One", "For Pat One", soon, 1), (sent.Status, sent.ToEmail, sent.ToName, sent.Subject, sent.SentAt, sent.Attempts));
            Assert.Equal("scheduled", rows.Single(r => r.ContactId == contacts[2].Id).Status);
            Assert.Equal("""{"count":2}""", host.Context.ClientGalleryActivities.Single(a => a.Kind == ClientGalleryActivityKinds.Invited).Detail);

            // Run again, and again: what went has gone
            Assert.Equal("Sent 0, waiting 0, cancelled 0, failed 0, download-ready 0", await kit.MailJob());
            Assert.Equal(2, world.Email.Sent.Count);
            Assert.Single(host.Context.ClientGalleryActivities.Where(a => a.Kind == ClientGalleryActivityKinds.Invited));
        }

        [Fact]
        public async Task The_jobs_do_nothing_and_say_so_for_a_site_with_no_galleries_however_often_they_run()
        {
            for (var i = 0; i < 2; i++)
            {
                Assert.Equal("Sent 0, waiting 0, cancelled 0, failed 0, download-ready 0", await kit.MailJob());
                Assert.Equal("Deleted 0 ZIPs, gave up 0, forgot 0 visitors", await kit.Nightly());
            }
            Assert.Empty(world.Email.Sent);
            Assert.Empty(world.Queue.Sent);
        }

        [Fact]
        public void The_mail_and_the_nightly_tidying_are_jobs_of_the_delivery_module()
        {
            var mail = TenantJobCatalog.Find("delivery-mail")!;
            var nightly = TenantJobCatalog.Find("delivery-nightly")!;

            Assert.Equal((ModuleNames.Delivery, false), (mail.Module, mail.OnRequest));
            Assert.Equal((ModuleNames.Delivery, false), (nightly.Module, nightly.OnRequest));
            Assert.IsType<SendDueClientGalleryEmailsCommand>(mail.CreateRequest());
            Assert.IsType<RunClientGalleryNightlyCommand>(nightly.CreateRequest());
        }

        [Fact]
        public async Task An_invitation_the_day_has_no_room_for_waits_for_the_next_day_and_is_given_up_after_three()
        {
            world.Settings.DailyEmailShare = 3;
            world.Settings.DailyEmailReserve = 1;
            var (gallery, contacts) = await WithContacts(3);
            var due = world.Clock.Now.AddHours(1);
            await kit.Invite(gallery.Id, [.. contacts.Select(c => c.Id)], sendAt: due);
            world.Clock.Now = due;

            // Room for two today: the third waits for midnight, as it was written
            Assert.Equal("Sent 2, waiting 1, cancelled 0, failed 0, download-ready 0", await kit.MailJob());

            var waiting = host.Context.ClientGalleryEmails.Single(r => r.Status == "scheduled");
            Assert.Equal((Midnight, 1, null, null, "Your photos are ready: {{gallery_title}}"), (waiting.DueAt, waiting.Attempts, waiting.SentAt, waiting.Error, waiting.Subject));
            Assert.Contains("{{client_name}}", Docs.TextOf(waiting.Message));
            Assert.Equal(2, world.Email.Sent.Count);
            // Not due again today, however often the job runs
            Assert.Equal("Sent 0, waiting 0, cancelled 0, failed 0, download-ready 0", await kit.MailJob());

            // The next day the share is taken again before the job gets to it, and the day after
            for (var day = 1; day <= 2; day++)
            {
                world.Clock.Now = Midnight.AddDays(day - 1).AddMinutes(3);
                for (var i = 0; i < 2; i++)
                {
                    host.Context.ClientGalleryEmails.Add(new ClientGalleryEmail { EmailId = Guid.NewGuid(), Kind = "verification", ToEmail = "x@example.com", Subject = "x", Status = "sent", SentAt = world.Clock.Now });
                }
                await host.Context.SaveChangesAsync();

                var said = await kit.MailJob();
                waiting = host.Context.ClientGalleryEmails.Single(r => r.EmailId == waiting.EmailId);
                if (day == 1)
                {
                    Assert.Equal("Sent 0, waiting 1, cancelled 0, failed 0, download-ready 0", said);
                    Assert.Equal(("scheduled", Midnight.AddDays(1), 2), (waiting.Status, waiting.DueAt, waiting.Attempts));
                }
                else
                {
                    Assert.Equal("Sent 0, waiting 0, cancelled 0, failed 0, download-ready 0", said);
                    Assert.Equal(("refused", 3, SendDueClientGalleryEmailsCommandHandler.GaveUp, null), (waiting.Status, waiting.Attempts, waiting.Error, waiting.SentAt));
                }
            }
            Assert.Equal(2, world.Email.Sent.Count);

            // Given up is given up
            world.Clock.Now = Midnight.AddDays(5);
            Assert.Equal("Sent 0, waiting 0, cancelled 0, failed 0, download-ready 0", await kit.MailJob());
        }

        [Fact]
        public async Task An_invitation_the_site_or_the_provider_refuses_waits_for_the_next_day_too_and_goes_when_there_is_room()
        {
            var (gallery, contacts) = await WithContacts(2);
            var due = world.Clock.Now.AddHours(1);
            await kit.Invite(gallery.Id, [.. contacts.Select(c => c.Id)], sendAt: due);
            world.Clock.Now = due;
            world.Email.Fails = new TooManyRequestsException("This site has sent its emails for today.", Midnight);

            Assert.Equal("Sent 0, waiting 2, cancelled 0, failed 0, download-ready 0", await kit.MailJob());

            Assert.All(host.Context.ClientGalleryEmails.ToList(), r => Assert.Equal(("scheduled", Midnight, 1, null), (r.Status, r.DueAt, r.Attempts, r.Error)));
            Assert.All(host.Context.ClientGalleryEmails.ToList(), r => Assert.Contains("{{gallery_title}}", r.Subject));

            world.Email.Fails = null;
            world.Clock.Now = Midnight.AddMinutes(3);
            Assert.Equal("Sent 2, waiting 0, cancelled 0, failed 0, download-ready 0", await kit.MailJob());
            Assert.All(host.Context.ClientGalleryEmails.ToList(), r => Assert.Equal(("sent", "Your photos are ready: Smith Wedding"), (r.Status, r.Subject)));
        }

        [Fact]
        public async Task What_was_scheduled_is_cancelled_when_its_gallery_has_closed_or_its_contact_is_gone()
        {
            var (gallery, contacts) = await WithContacts(2);
            var (closed, theirs) = await WithContacts(1, title: "Jones Wedding");
            var due = world.Clock.Now.AddHours(1);
            await kit.Invite(gallery.Id, [.. contacts.Select(c => c.Id)], sendAt: due);
            await kit.Invite(closed.Id, [theirs[0].Id], sendAt: due);
            // Removing a contact cancels what was scheduled for them there and then; this is a contact that
            // went without that, as one removed at the very moment the job ran would
            host.Context.ClientGalleryContacts.Single(c => c.ContactId == contacts[0].Id).IsDeleted = true;
            await host.Context.SaveChangesAsync();
            await kit.SetStatus(closed.Id, "draft");
            world.Clock.Now = due;

            Assert.Equal("Sent 1, waiting 0, cancelled 2, failed 0, download-ready 0", await kit.MailJob());

            Assert.Equal("person2@example.com", Assert.Single(world.Email.Sent).To);
            var rows = host.Context.ClientGalleryEmails.ToList();
            Assert.Equal(("cancelled", "The contact was removed before this was due."), (rows.Single(r => r.ContactId == contacts[0].Id).Status, rows.Single(r => r.ContactId == contacts[0].Id).Error));
            Assert.Equal(("cancelled", "The gallery was no longer open when this was due."), (rows.Single(r => r.GalleryId == closed.Id).Status, rows.Single(r => r.GalleryId == closed.Id).Error));
        }

        [Fact]
        public async Task The_job_takes_a_few_at_a_time_oldest_first()
        {
            world.Settings.DailyEmailShare = 100;
            world.Settings.MaxInvitationRecipients = 30;
            var (gallery, contacts) = await WithContacts(28);
            await kit.Invite(gallery.Id, [.. contacts.Skip(3).Select(c => c.Id)], sendAt: world.Clock.Now.AddHours(2));
            await kit.Invite(gallery.Id, [.. contacts.Take(3).Select(c => c.Id)], sendAt: world.Clock.Now.AddHours(1));
            world.Clock.Now = world.Clock.Now.AddHours(3);

            Assert.StartsWith("Sent 25,", await kit.MailJob());

            Assert.Equal(25, SendDueClientGalleryEmailsCommandHandler.BatchSize);
            Assert.Equal(["person1@example.com", "person2@example.com", "person3@example.com"], world.Email.Sent.Take(3).Select(e => e.To).Order());
            Assert.Equal(24, world.Waits.Count);
            Assert.StartsWith("Sent 3,", await kit.MailJob());
            Assert.Equal(28, world.Email.Sent.Select(e => e.To).Distinct().Count());
        }

        // ---- The code email

        [Fact]
        public async Task The_code_email_uses_the_sites_wording_and_the_record_of_it_never_holds_the_code()
        {
            var (gallery, _) = await kit.Published(d => d with { RequirePin = false, ContactsOnly = true });
            await kit.AddContact(gallery.Id, "Jo Smith", "jo@example.com");
            await kit.SaveTemplate("verification", "Code {{code}} for {{client_name}}", "Hello {{client_name}}, type {{code}} within {{minutes}} minutes.\n{{code}}");
            var me = await kit.Me(gallery.Slug);

            Assert.True((await kit.ContactCode(gallery.Slug, "jo@example.com", me.Token)).Sent);

            var email = Assert.Single(world.Email.Sent);
            var code = System.Text.RegularExpressions.Regex.Match(email.Subject, "[0-9]{6}").Value;
            Assert.Equal($"Code {code} for Jo Smith", email.Subject);
            Assert.Contains($"Hello Jo Smith, type {code} within 15 minutes.\n{code}", email.TextBody);
            Assert.DoesNotContain("<a ", email.HtmlBody);
            Assert.DoesNotContain("<img", email.HtmlBody);

            var row = host.Context.ClientGalleryEmails.Single();
            Assert.Equal(("Code ...... for Jo Smith", null, "sent"), (row.Subject, row.Message, row.Status));
            Assert.DoesNotContain(code, System.Text.Json.JsonSerializer.Serialize(new { row.Subject, row.Message, row.Error, row.ToName, row.ProviderId }));
            Assert.True((await kit.ContactVerify(gallery.Slug, "jo@example.com", code, me.Token)).Verified);
        }

        // ---- The log

        [Fact]
        public async Task The_email_log_is_read_a_page_at_a_time_newest_first_with_every_outcome_in_it()
        {
            world.Settings.DailyEmailShare = 100;
            var (gallery, contacts) = await WithContacts(7);
            var (second, others) = await WithContacts(1, title: "Jones Wedding");
            await kit.Invite(gallery.Id, [.. contacts.Take(4).Select(c => c.Id)], sendAt: world.Clock.Now.AddHours(1));
            await kit.Invite(gallery.Id, [.. contacts.Skip(4).Select(c => c.Id)]);
            await kit.Invite(second.Id, [others[0].Id]);
            var scheduled = host.Context.ClientGalleryEmails.First(e => e.GalleryId == gallery.Id && e.Status == "scheduled");
            await kit.CancelEmail(gallery.Id, scheduled.EmailId);

            // The four scheduled together were written at one instant: a page can end in the middle of them
            var seen = new List<ClientGalleryEmailItemModel>();
            string? before = null;
            var pages = 0;
            do
            {
                var page = await kit.EmailLog(gallery.Id, before, 3);
                Assert.InRange(page.Emails.Count, 1, 3);
                seen.AddRange(page.Emails);
                before = page.Next;
                pages++;
            }
            while (before != null && pages < 10);

            Assert.Equal(3, pages);
            Assert.Equal(7, seen.Select(e => e.Id).Distinct().Count());
            Assert.Equal(host.Context.ClientGalleryEmails.Where(e => e.GalleryId == gallery.Id).Select(e => e.EmailId).ToList().Order(), seen.Select(e => e.Id).Order());
            Assert.Equal(["sent", "sent", "sent"], seen.Take(3).Select(e => e.Status));
            Assert.Equal(["cancelled", "scheduled", "scheduled", "scheduled"], seen.Skip(3).Select(e => e.Status).Order());
            var item = seen.First(e => e.Status == "scheduled");
            Assert.Equal(("invitation", world.Clock.Now.AddHours(1), null, null), (item.Kind, item.DueAt, item.SentAt, item.Error));
            Assert.StartsWith("Person ", item.ToName);
            Assert.Equal((world.Clock.Now, "Your photos are ready: Smith Wedding"), (seen[0].SentAt, seen[0].Subject));

            Assert.Equal(7, (await kit.EmailLog(gallery.Id)).Emails.Count);
            Assert.Null((await kit.EmailLog(gallery.Id)).Next);
            Assert.Single((await kit.EmailLog(second.Id)).Emails);

            var validator = new GetClientGalleryEmailsQueryValidator();
            Assert.True(validator.Validate(new GetClientGalleryEmailsQuery(gallery.Id, Before: null, Take: 200)).IsValid);
            Assert.False(validator.Validate(new GetClientGalleryEmailsQuery(gallery.Id, Take: 0)).IsValid);
            Assert.False(validator.Validate(new GetClientGalleryEmailsQuery(gallery.Id, Take: 201)).IsValid);
            Assert.False(validator.Validate(new GetClientGalleryEmailsQuery(gallery.Id, "'; drop table--")).IsValid);
            Assert.False(validator.Validate(new GetClientGalleryEmailsQuery(gallery.Id, "99999999999999999999.1")).IsValid);
        }

        // ---- One site, one gallery

        [Fact]
        public async Task Another_tenant_can_read_change_cancel_or_send_none_of_a_sites_email()
        {
            var (gallery, contacts) = await WithContacts(2);
            await kit.SaveTemplate("invitation", "Ours: {{gallery_title}}", "Ours");
            var later = (await kit.Invite(gallery.Id, [contacts[0].Id], sendAt: world.Clock.Now.AddHours(1))).Emails!.Single();
            await kit.Invite(gallery.Id, [contacts[1].Id]);

            var other = GalleryKit.For(host, world, Other);
            Address(other, "other.framenice.com");

            var refused = new Func<Task>[]
            {
                () => other.Invite(gallery.Id, [contacts[0].Id]),
                () => other.Invite(gallery.Id, [contacts[0].Id], sendAt: world.Clock.Now.AddHours(1)),
                () => other.CancelEmail(gallery.Id, later.Id),
                () => other.EmailLog(gallery.Id),
                () => other.Preview("invitation", galleryId: gallery.Id),
                () => other.Preview("invitation", galleryId: gallery.Id, contactId: contacts[0].Id),
            };
            foreach (var request in refused)
            {
                await Assert.ThrowsAsync<NotFoundException>(request);
            }

            // A gallery of their own doesn't let them name the first site's contact or email either
            var (theirs, theirContacts) = await WithContacts(1, of: other, title: "Theirs");
            await Assert.ThrowsAsync<NotFoundException>(() => other.Invite(theirs.Id, [contacts[0].Id]));
            await Assert.ThrowsAsync<NotFoundException>(() => other.Invite(theirs.Id, [theirContacts[0].Id, contacts[0].Id]));
            await Assert.ThrowsAsync<NotFoundException>(() => other.CancelEmail(theirs.Id, later.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => other.Preview("invitation", galleryId: theirs.Id, contactId: contacts[0].Id));

            // Their wording, their share, their log and their address are their own
            Assert.All((await other.Templates()).Templates, t => Assert.True(t.IsDefault));
            await other.ResetTemplate("invitation");
            await other.SaveTemplate("invitation", "Theirs: {{gallery_title}}", "Theirs");
            Assert.Equal("Ours: {{gallery_title}}", (await kit.Templates()).Templates[0].Subject);
            Assert.Equal("Theirs: {{gallery_title}}", (await other.Templates()).Templates[0].Subject);
            Assert.Equal(0, (await other.MailQuota()).SentToday);
            Assert.Equal(1, (await kit.MailQuota()).SentToday);
            Assert.Empty((await other.EmailLog(theirs.Id)).Emails);
            Assert.StartsWith("https://other.framenice.com/g/", (await other.Preview("invitation", galleryId: theirs.Id)).Button!.Url);

            // Their job sends nothing of the first site's when its time comes, and the first site's job nothing of theirs
            await other.Invite(theirs.Id, [theirContacts[0].Id], sendAt: world.Clock.Now.AddHours(1));
            world.Clock.Now = world.Clock.Now.AddHours(2);
            world.Email.Sent.Clear();
            Assert.Equal("Sent 1, waiting 0, cancelled 0, failed 0, download-ready 0", await other.MailJob());
            var sent = Assert.Single(world.Email.Sent);
            Assert.Equal(("person1@example.com", "Theirs: Theirs"), (sent.To, sent.Subject));
            Assert.Contains("https://other.framenice.com/g/", sent.TextBody);
            Assert.Equal("scheduled", host.Context.ClientGalleryEmails.Single(e => e.EmailId == later.Id).Status);

            Assert.Equal("Sent 1, waiting 0, cancelled 0, failed 0, download-ready 0", await kit.MailJob());
            Assert.Equal("Ours: Smith Wedding", world.Email.Sent[1].Subject);
            Assert.Contains("https://smith.framenice.com/g/", world.Email.Sent[1].TextBody);

            Assert.All(host.Context.ClientGalleryEmails.ToList(), e => Assert.Equal(gallery.Id, e.GalleryId));
            Assert.All(other.Context.ClientGalleryEmails.ToList(), e => Assert.Equal(theirs.Id, e.GalleryId));
        }

        [Fact]
        public async Task One_gallerys_email_cant_be_read_or_cancelled_through_another_gallery_of_the_same_site()
        {
            var (first, contacts) = await WithContacts(1);
            var (second, _) = await WithContacts(0, title: "Jones Wedding");
            var later = (await kit.Invite(first.Id, [contacts[0].Id], sendAt: world.Clock.Now.AddHours(1))).Emails!.Single();

            await Assert.ThrowsAsync<NotFoundException>(() => kit.CancelEmail(second.Id, later.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Invite(second.Id, [contacts[0].Id]));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Preview("invitation", galleryId: second.Id, contactId: contacts[0].Id));
            Assert.Empty((await kit.EmailLog(second.Id)).Emails);
            Assert.Equal("scheduled", host.Context.ClientGalleryEmails.Single().Status);
        }
    }
}
