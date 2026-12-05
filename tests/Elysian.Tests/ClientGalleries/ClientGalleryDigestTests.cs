using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.Platform;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// The day's summary to the photographer: what causes one and what only rides along, that it is sent
    /// once, made up for after a day it could not go, takes no markup from anything anyone typed, and that
    /// one site's summary never speaks of another site.
    /// </summary>
    public sealed class ClientGalleryDigestTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };
        private const string Owner = "owner@smithphoto.com";

        private readonly GalleryWorld world = new();
        private readonly TestHost host;
        private readonly GalleryKit kit;

        public ClientGalleryDigestTests()
        {
            host = new TestHost(clock: world.Clock);
            kit = GalleryKit.For(host, world);
            Address(kit, "smith.framenice.com", Owner);
        }

        public void Dispose() => host.Dispose();

        private static void Address(GalleryKit of, string hostName, string owner)
        {
            of.Context.TenantDomains.Add(new TenantDomain { Host = hostName, Kind = TenantDomainKinds.Subdomain, Status = TenantDomainStatuses.Active, IsPrimary = true });
            of.Context.TenantContactEmails.Add(new TenantContactEmail { Email = owner });
            of.Context.SaveChanges();
        }

        /// <summary>A published gallery with favorites, comments and downloads all open, and this many photos</summary>
        private async Task<(ClientGalleryDetailModel Gallery, List<Guid> Photos)> Open(int photos = 3, GalleryKit? of = null, string title = "Smith Wedding")
        {
            of ??= kit;
            var (gallery, first) = await of.Published(d => d with { RequirePin = false }, title: title);
            var all = new List<ClientGalleryMedia> { first };
            for (var i = 2; i <= photos; i++)
            {
                all.Add(await of.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, $"DSC_{i:0000}.jpg"));
            }
            foreach (var photo in all)
            {
                world.Storage.Originals[photo.OriginalBlobName] = [.. Enumerable.Range(0, 5000).Select(n => (byte)n)];
            }
            return (await of.SetFavorites(gallery.Id), [.. all.Select(p => p.MediaId)]);
        }

        private async Task<string> Visitor(string slug, string email = "jo@example.com", string? name = "Jo", GalleryKit? on = null) =>
            (await (on ?? kit).Register(slug, email, name)).Token!;

        /// <summary>The visitor downloads a ZIP: asked for, built, and its links fetched</summary>
        private async Task Zip(ClientGalleryDetailModel gallery, string token, string scope = "gallery", Guid? setId = null, Guid? listId = null, GalleryKit? of = null)
        {
            of ??= kit;
            var asked = (await of.Archive(gallery.Slug, scope, setId, token: token, listId: listId)).Archive!;
            await of.Drain("zip-part");
            await of.Drain("zip-finish");
            Assert.NotNull((await of.ArchiveLinks(gallery.Slug, asked.ArchiveId, token: token)).Links);
        }

        private List<Elysian.Application.Interfaces.OutgoingEmail> To(string address) => [.. world.Email.Sent.Where(e => e.To == address)];

        private List<ClientGalleryEmail> Rows(GalleryKit? of = null) =>
            [.. (of ?? kit).Context.ClientGalleryEmails.AsNoTracking().Where(e => e.Kind == ClientGalleryEmailKinds.Digest).ToList().OrderBy(e => e.CreatedAt)];

        // ---- What causes one

        [Fact]
        public async Task Nothing_is_sent_or_written_when_nothing_happened_or_only_addresses_and_single_photos_did()
        {
            Assert.Equal(SendClientGalleryDigestCommandHandler.NothingNew, await kit.Digest());

            var (gallery, photos) = await Open();
            var jo = await Visitor(gallery.Slug);
            Assert.NotNull((await kit.Download(gallery.Slug, photos[0], token: jo)).Link);
            await kit.Favorite(gallery.Slug, jo, add: photos);
            await kit.Archive(gallery.Slug, token: jo);

            // An address given, a single photo downloaded, hearts not yet sent, a ZIP asked for and not fetched
            Assert.Equal(SendClientGalleryDigestCommandHandler.NothingNew, await kit.Digest());
            Assert.Empty(Rows());
            Assert.Empty(To(Owner));
        }

        [Fact]
        public async Task A_list_sent_alone_is_worth_a_summary_and_it_carries_what_else_happened()
        {
            var (gallery, photos) = await Open();
            var jo = await Visitor(gallery.Slug);
            var sam = await Visitor(gallery.Slug, "sam@example.com", null);
            await kit.Download(gallery.Slug, photos[0], token: jo);
            await kit.Download(gallery.Slug, photos[1], token: jo);
            await kit.Download(gallery.Slug, photos[1], token: sam);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [photos[0], photos[2]])).List!;
            await kit.Submit(gallery.Slug, jo, list.Id, "The album, please.\nThank you!");
            var newest = host.Context.ClientGalleryActivities.Max(a => a.ActivityId);

            Assert.Equal("Sent: 1 lists, 0 comments, 0 downloads", await kit.Digest());

            var email = Assert.Single(To(Owner));
            Assert.Equal("Client galleries: 1 list sent", email.Subject);
            Assert.Null(email.ReplyTo);
            Assert.Contains("Your client galleries", email.TextBody);
            Assert.Contains("Smith Wedding\nJo sent the list \"My favorites\" (2 photos).\nTheir message: \"The album, please. Thank you!\"\n"
                + "2 people gave their email address.\n2 people downloaded single photos.", email.TextBody.ReplaceLineEndings("\n"));
            Assert.Contains("Open client galleries", email.TextBody);
            Assert.Contains("https://manage.example.com/s/test/galleries", email.TextBody);
            Assert.Contains("https://manage.example.com/s/test/galleries", email.HtmlBody);
            Assert.Contains(ClientGalleryDigest.Note, email.TextBody);
            Assert.Contains("You get this once a day when there is something new.", email.HtmlBody);

            var row = Assert.Single(Rows());
            Assert.Equal((null, "digest", Owner, "sent", newest, world.Clock.Now, "Client galleries: 1 list sent"),
                (row.GalleryId, row.Kind, row.ToEmail, row.Status, row.ThroughActivityId!.Value, row.SentAt!.Value, row.Subject));
            Assert.Contains("Jo sent the list", row.Message);
        }

        [Fact]
        public async Task A_comment_alone_is_worth_a_summary_and_its_words_are_not_in_it()
        {
            var (gallery, photos) = await Open();
            var jo = await Visitor(gallery.Slug);
            await kit.Comment(gallery.Slug, jo, photos[0], "Secret words about the first");
            await kit.Comment(gallery.Slug, jo, photos[0], "More secret words");
            await kit.Comment(gallery.Slug, jo, photos[1], "And the second");

            Assert.Equal("Sent: 0 lists, 3 comments, 0 downloads", await kit.Digest());

            var email = Assert.Single(To(Owner));
            Assert.Equal("Client galleries: 3 new comments", email.Subject);
            Assert.Contains("3 new comments on 2 photos.", email.TextBody);
            Assert.Contains("1 person gave their email address.", email.TextBody);
            Assert.DoesNotContain("ecret", email.TextBody + email.HtmlBody);
            Assert.DoesNotContain("the second", email.TextBody + email.HtmlBody);
            Assert.DoesNotContain("DSC_", email.TextBody + email.HtmlBody);
        }

        [Fact]
        public async Task A_ZIP_downloaded_alone_is_worth_a_summary_whether_of_the_gallery_a_set_or_a_list()
        {
            world.Settings.MaxArchivesBuilding = 5;
            var (gallery, photos) = await Open();
            var jo = await Visitor(gallery.Slug);
            var sam = await Visitor(gallery.Slug, "sam@example.com", null);
            var list = (await kit.Favorite(gallery.Slug, sam, add: photos)).List!;
            await Zip(gallery, jo);
            await Zip(gallery, jo, "set", gallery.Sets[0].Id);
            await Zip(gallery, sam, "list", listId: list.Id);

            Assert.Equal("Sent: 0 lists, 0 comments, 3 downloads", await kit.Digest());

            var email = Assert.Single(To(Owner));
            Assert.Equal("Client galleries: 3 downloads", email.Subject);
            Assert.Contains($"Jo downloaded the whole gallery.\nJo downloaded the set \"{gallery.Sets[0].Name}\".\nsam@example.com downloaded their list.",
                email.TextBody.ReplaceLineEndings("\n"));

            // A set's download written before the set's name was kept still reads
            var content = ClientGalleryDigest.Build([new ClientGalleryDigestEvent(1, gallery.Id, "downloaded", null, null, """{"kind":"set","size":"web","photos":3}""")],
                new Dictionary<Guid, string> { [gallery.Id] = "Smith Wedding" }, new Dictionary<Guid, string?>(), new Dictionary<Guid, string?>(), 40);
            Assert.Equal("Smith Wedding\nSomeone downloaded a set.", content!.Text);
        }

        [Fact]
        public void The_summary_reads_nothing_it_can_not_make_sense_of_and_galleries_come_newest_first()
        {
            var (a, b, gone, list) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var titles = new Dictionary<Guid, string> { [a] = "First", [b] = "Second" };
            var none = new Dictionary<Guid, string?>();
            ClientGalleryDigestEvent Event(long id, Guid gallery, string kind, string? detail, string? email = "jo@example.com") => new(id, gallery, kind, null, email, detail);

            Assert.Null(ClientGalleryDigest.Build([], titles, none, none, 40));
            Assert.Null(ClientGalleryDigest.Build([Event(1, gone, "submitted", null)], titles, none, none, 40));
            Assert.Null(ClientGalleryDigest.Build([Event(1, a, "downloaded", "not json"), Event(2, a, "downloaded", """{"kind":"photo"}"""),
                Event(3, a, "downloaded", """{"kind":7}"""), Event(4, a, "downloaded", "[]"), Event(5, a, "registered", null), Event(6, a, "viewed", null)], titles, none, none, 40));

            var content = ClientGalleryDigest.Build([
                Event(1, a, "submitted", $$"""{"listId":"{{list}}","list":"Album","photos":1}"""),
                Event(2, b, "commented", """{"mediaId":"x"}"""),
                Event(3, a, "submitted", $$"""{"listId":"{{list}}","list":"Album two","photos":12}"""),
                Event(4, gone, "commented", null),
                Event(5, b, "submitted", "{}", email: null),
            ], titles, none, new Dictionary<Guid, string?> { [list] = new string('x', 400) }, 40)!;

            // The list sent twice is said once, as it was sent last; the gallery that has gone is not counted
            Assert.Equal("Client galleries: 2 lists sent, 1 new comment", content.Subject);
            Assert.Equal((2, 1, 0), (content.Lists, content.Comments, content.Downloads));
            Assert.Equal($"Second\nSomeone sent the list \"\".\n1 new comment on 1 photo.\n\nFirst\njo@example.com sent the list \"Album two\" (12 photos).\n"
                + $"Their message: \"{new string('x', 300)}...\"", content.Text);
        }

        [Fact]
        public async Task Only_so_many_lines_are_shown_and_the_rest_are_counted()
        {
            world.Settings.DigestMaxLines = 2;
            var (gallery, photos) = await Open();
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: photos)).List!;
            await kit.Submit(gallery.Slug, jo, list.Id);
            await kit.Comment(gallery.Slug, jo, photos[0], "Lovely");
            await Zip(gallery, jo);

            await kit.Digest();

            var email = Assert.Single(To(Owner));
            Assert.Equal("Client galleries: 1 list sent, 1 new comment, 1 download", email.Subject);
            Assert.Contains("Smith Wedding\nJo sent the list \"My favorites\" (3 photos).\n1 new comment on 1 photo.\n\nAnd 2 more. See the Activity tab of each gallery.",
                email.TextBody.ReplaceLineEndings("\n"));
            Assert.DoesNotContain("downloaded", email.TextBody);
        }

        // ---- Once a day, and made up for

        [Fact]
        public async Task A_second_run_sends_nothing_and_the_next_days_says_only_what_is_new()
        {
            var (gallery, photos) = await Open();
            var jo = await Visitor(gallery.Slug);
            await kit.Comment(gallery.Slug, jo, photos[0], "One");
            Assert.StartsWith("Sent", await kit.Digest());

            // The job delivered twice, and run again a few hours on with something new
            Assert.Equal(SendClientGalleryDigestCommandHandler.AlreadySent, await kit.Digest());
            world.Clock.Now = world.Clock.Now.AddHours(19);
            await kit.Comment(gallery.Slug, jo, photos[1], "Two");
            await kit.Comment(gallery.Slug, jo, photos[2], "Three");
            Assert.Equal(SendClientGalleryDigestCommandHandler.AlreadySent, await kit.Digest());
            Assert.Single(To(Owner));
            Assert.Single(Rows());

            // The next day's run: only what came after the last one that was sent
            world.Clock.Now = world.Clock.Now.AddHours(5);
            Assert.Equal("Sent: 0 lists, 2 comments, 0 downloads", await kit.Digest());
            var second = To(Owner)[1];
            Assert.Contains("2 new comments on 2 photos.", second.TextBody);
            Assert.DoesNotContain("gave their email address", second.TextBody);

            // And with nothing since, nothing
            world.Clock.Now = world.Clock.Now.AddDays(1);
            Assert.Equal(SendClientGalleryDigestCommandHandler.NothingNew, await kit.Digest());
            Assert.Equal(2, Rows().Count);
        }

        [Fact]
        public async Task It_may_use_the_days_share_less_the_reserve_and_a_day_refused_or_failed_is_in_the_next_one_sent()
        {
            world.Settings.DailyEmailShare = 8;
            world.Settings.DailyEmailReserve = 5;
            var (gallery, photos) = await Open();
            var jo = await Visitor(gallery.Slug);
            await kit.Comment(gallery.Slug, jo, photos[0], "One");

            // Three sent today leaves five: all of it kept back for codes and "download ready"
            for (var i = 0; i < 3; i++)
            {
                host.Context.ClientGalleryEmails.Add(new ClientGalleryEmail
                {
                    EmailId = Guid.NewGuid(), Kind = ClientGalleryEmailKinds.Verification, ToEmail = "x@example.com", Subject = "Code", Status = ClientGalleryEmailStatuses.Sent, SentAt = world.Clock.Now,
                });
            }
            await host.Context.SaveChangesAsync();

            Assert.Equal(SendClientGalleryDigestCommandHandler.Refused, await kit.Digest());
            Assert.Empty(To(Owner));
            var refused = Assert.Single(Rows());
            Assert.Equal(("refused", null, ClientGalleryMailer.ShareUsedUp), (refused.Status, refused.SentAt, refused.Error));
            Assert.Equal("refused", (await kit.DigestSettings()).LastStatus);

            // The next day the provider is down
            world.Clock.Now = world.Clock.Now.AddDays(1);
            await kit.Comment(gallery.Slug, jo, photos[1], "Two");
            world.Email.Fails = new InvalidOperationException("down");
            Assert.StartsWith("Not sent", await kit.Digest());
            world.Email.Fails = null;
            Assert.Empty(To(Owner));
            Assert.Equal(2, Rows().Count);
            Assert.Null((await kit.DigestSettings()).LastSentAt);

            // The day after: one summary, with all three days in it. Two sent today leaves one more than the reserve.
            world.Clock.Now = world.Clock.Now.AddDays(1);
            await kit.Comment(gallery.Slug, jo, photos[2], "Three");
            for (var i = 0; i < 2; i++)
            {
                host.Context.ClientGalleryEmails.Add(new ClientGalleryEmail
                {
                    EmailId = Guid.NewGuid(), Kind = ClientGalleryEmailKinds.Verification, ToEmail = "x@example.com", Subject = "Code", Status = ClientGalleryEmailStatuses.Sent, SentAt = world.Clock.Now,
                });
            }
            await host.Context.SaveChangesAsync();
            Assert.Equal("Sent: 0 lists, 3 comments, 0 downloads", await kit.Digest());
            var email = Assert.Single(To(Owner));
            Assert.Contains("3 new comments on 3 photos.", email.TextBody);
            Assert.Contains("1 person gave their email address.", email.TextBody);
            var settings = await kit.DigestSettings();
            Assert.Equal((true, Owner, world.Clock.Now, "sent"), (settings.Enabled, settings.To, settings.LastSentAt!.Value, settings.LastStatus));
        }

        [Fact]
        public async Task What_happened_too_long_ago_drops_out_of_the_email_and_stays_in_the_feed()
        {
            var (gallery, photos) = await Open();
            var jo = await Visitor(gallery.Slug);
            await kit.Comment(gallery.Slug, jo, photos[0], "Old");
            world.Email.Fails = new InvalidOperationException("down");
            await kit.Digest();
            world.Email.Fails = null;

            world.Clock.Now = world.Clock.Now.AddDays(world.Settings.DigestMaxDays).AddMinutes(1);
            Assert.Equal(SendClientGalleryDigestCommandHandler.NothingNew, await kit.Digest());

            await kit.Comment(gallery.Slug, jo, photos[1], "New");
            Assert.Equal("Sent: 0 lists, 1 comments, 0 downloads", await kit.Digest());
            Assert.DoesNotContain("gave their email address", To(Owner).Single().TextBody);
            Assert.Equal(2, (await kit.Activity(gallery.Id)).Items.Count(a => a.Kind == ClientGalleryActivityKinds.Commented));
        }

        // ---- Who it goes to, and the switch

        [Fact]
        public async Task It_goes_where_booking_mail_for_the_photographer_goes_and_nowhere_when_the_site_has_no_address()
        {
            var (gallery, photos) = await Open();
            var jo = await Visitor(gallery.Slug);
            await kit.Comment(gallery.Slug, jo, photos[0], "One");

            // No address the owner confirmed, and none in the settings: never a sign-in address
            host.Context.TenantContactEmails.RemoveRange(host.Context.TenantContactEmails);
            host.Context.TenantContactEmails.Add(new TenantContactEmail { PendingEmail = "typo@example.com" });
            await host.Context.SaveChangesAsync();
            Assert.Equal(SendClientGalleryDigestCommandHandler.NoAddress, await kit.Digest());
            Assert.Empty(Rows());
            Assert.Null((await kit.DigestSettings()).To);

            // The settings' inbox, in the order booking uses
            world.Resend.ToEmailAddress = "resend@smithphoto.com";
            Assert.Equal("resend@smithphoto.com", (await kit.DigestSettings()).To);
            world.Booking.NotificationEmailAddress = "bookings@smithphoto.com";
            Assert.Equal("bookings@smithphoto.com", (await kit.DigestSettings()).To);
            Assert.StartsWith("Sent", await kit.Digest());
            Assert.Single(To("bookings@smithphoto.com"));
        }

        [Fact]
        public async Task A_site_switches_its_own_summary_off_and_on_and_no_other_sites()
        {
            var (gallery, photos) = await Open();
            var jo = await Visitor(gallery.Slug);
            await kit.Comment(gallery.Slug, jo, photos[0], "One");
            var other = GalleryKit.For(host, world, Other);
            Address(other, "other.framenice.com", "owner@other.example.com");
            var (theirs, theirPhotos) = await Open(1, other, "Jones Wedding");
            var there = await Visitor(theirs.Slug, "pat@example.com", "Pat", other);
            await other.Comment(theirs.Slug, there, theirPhotos[0], "One");

            var read = await kit.DigestSettings();
            Assert.Equal((true, Owner, null, null), (read.Enabled, read.To, read.LastSentAt, read.LastStatus));

            var saved = await kit.SaveDigestSettings(false);
            Assert.Equal((false, Owner), (saved.Enabled, saved.To));
            Assert.False((await kit.DigestSettings()).Enabled);
            Assert.Equal(SendClientGalleryDigestCommandHandler.SwitchedOff, await kit.Digest());
            Assert.Empty(Rows());

            // The row is the site's own, in its own section, and holds only this
            var row = host.Context.TenantSettings.AsNoTracking().Single();
            Assert.Equal((ClientGalleryNoticeSettings.SectionName, """{"DailyDigest":false}"""), (row.Section, row.Json.Replace(" ", "").ReplaceLineEndings("")));
            Assert.Empty(other.Context.TenantSettings);

            // The other site is as it was
            var theirSettings = await other.DigestSettings();
            Assert.Equal((true, "owner@other.example.com"), (theirSettings.Enabled, theirSettings.To));
            Assert.StartsWith("Sent", await other.Digest());
            Assert.Empty(To(Owner));

            // On again: what happened while it was off is still said
            Assert.True((await kit.SaveDigestSettings(true)).Enabled);
            Assert.Single(host.Context.TenantSettings);
            Assert.StartsWith("Sent", await kit.Digest());
            Assert.Single(To(Owner));

            // And the other site switching off leaves this one on
            await other.SaveDigestSettings(false);
            Assert.True((await kit.DigestSettings()).Enabled);
            Assert.False((await other.DigestSettings()).Enabled);
        }

        // ---- Nothing anyone typed is markup

        [Fact]
        public async Task Everything_typed_is_encoded_in_the_HTML_and_plain_in_the_text()
        {
            world.Settings.MaxArchivesBuilding = 5;
            var (gallery, photos) = await Open(2, title: "<script>alert(1)</script> & Sons");
            var party = await kit.AddSet(gallery.Id, "<b>Party</b> & dancing");
            await kit.AddReadyPhoto(gallery.Id, party.Id, "<b>file</b> & name.jpg");
            gallery = await kit.Get(gallery.Id);
            var jo = await Visitor(gallery.Slug, "jo@example.com", "<b>Jo</b> & Sam");
            var list = (await kit.NewList(gallery.Slug, jo, "<b>Album</b> & prints")).List!;
            await kit.Favorite(gallery.Slug, jo, list.Id, add: photos);
            await kit.Submit(gallery.Slug, jo, list.Id, "<b>Thanks</b> & see you <a href=\"https://evil.example\">here</a>");
            await kit.Comment(gallery.Slug, jo, photos[0], "<b>comment</b> & words");
            await Zip(gallery, jo, "set", party.Id);

            Assert.StartsWith("Sent", await kit.Digest());

            var email = Assert.Single(To(Owner));
            var text = email.TextBody.ReplaceLineEndings("\n");
            Assert.Contains("<script>alert(1)</script> & Sons\n", text);
            Assert.Contains("<b>Jo</b> & Sam sent the list \"<b>Album</b> & prints\" (2 photos).", text);
            Assert.Contains("Their message: \"<b>Thanks</b> & see you <a href=\"https://evil.example\">here</a>\"", text);
            Assert.Contains("<b>Jo</b> & Sam downloaded the set \"<b>Party</b> & dancing\".", text);
            Assert.DoesNotContain("&amp;", text);
            Assert.DoesNotContain("&lt;", text);

            var html = email.HtmlBody;
            Assert.DoesNotContain("<script", html);
            Assert.DoesNotContain("<b>", html);
            Assert.DoesNotContain("evil.example\">", html);
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt; &amp; Sons", html);
            Assert.Contains("&lt;b&gt;Jo&lt;/b&gt; &amp; Sam sent the list &quot;&lt;b&gt;Album&lt;/b&gt; &amp; prints&quot;", html);
            Assert.Contains("&lt;b&gt;Thanks&lt;/b&gt; &amp; see you &lt;a href=", html);
            Assert.Contains("&lt;b&gt;Party&lt;/b&gt; &amp; dancing", html);

            // The comment's words and the file's name are in neither
            Assert.DoesNotContain("words", text + html);
            Assert.DoesNotContain("name.jpg", text + html);

            // The subject is fixed words and numbers
            Assert.Equal("Client galleries: 1 list sent, 1 new comment, 1 download", email.Subject);
        }

        // ---- One site and another

        [Fact]
        public async Task Each_sites_summary_speaks_only_of_its_own_galleries_people_and_activity()
        {
            var (gallery, photos) = await Open(title: "Smith Wedding");
            var jo = await Visitor(gallery.Slug, "jo@example.com", "Jo Smithside");
            var list = (await kit.Favorite(gallery.Slug, jo, add: photos)).List!;
            await kit.Submit(gallery.Slug, jo, list.Id, "Message for Smith");
            await kit.Comment(gallery.Slug, jo, photos[0], "One");
            await Zip(gallery, jo);

            var other = GalleryKit.For(host, world, Other);
            Address(other, "other.framenice.com", "owner@other.example.com");
            var (theirs, theirPhotos) = await Open(2, other, "Jones Wedding");
            var pat = await Visitor(theirs.Slug, "pat@example.com", "Pat Otherside", other);
            var theirList = (await other.NewList(theirs.Slug, pat, "Jones picks")).List!;
            await other.Favorite(theirs.Slug, pat, theirList.Id, add: theirPhotos);
            await other.Submit(theirs.Slug, pat, theirList.Id, "Message for Jones");
            await other.Comment(theirs.Slug, pat, theirPhotos[0], "One");
            await other.Comment(theirs.Slug, pat, theirPhotos[1], "Two");

            // Run as the tenant job runs it: once inside each site
            Assert.Equal(TenantJobCatalog.DeliveryDigest, TenantJobCatalog.All.Single(j => j.Key == "delivery-digest").Key);
            Assert.Equal("Sent: 1 lists, 1 comments, 1 downloads", await kit.Digest());
            Assert.Equal("Sent: 1 lists, 2 comments, 0 downloads", await other.Digest());

            var mine = Assert.Single(To(Owner));
            var their = Assert.Single(To("owner@other.example.com"));
            foreach (var foreign in new[] { "Jones", "Pat", "Otherside", "pat@example.com", "2 new comments", "/s/other/" })
            {
                Assert.DoesNotContain(foreign, mine.Subject + mine.TextBody + mine.HtmlBody);
            }
            foreach (var foreign in new[] { "Smith Wedding", "Jo ", "Smithside", "jo@example.com", "My favorites", "Message for Smith", "downloaded", "/s/test/" })
            {
                Assert.DoesNotContain(foreign, their.Subject + their.TextBody + their.HtmlBody);
            }
            Assert.Contains("Jo Smithside sent the list \"My favorites\" (3 photos).", mine.TextBody);
            Assert.Contains("Pat Otherside sent the list \"Jones picks\" (2 photos).", their.TextBody);
            Assert.Contains("https://manage.example.com/s/other/galleries", their.TextBody);

            // Each site's row is its own, and marks its own place in its own feed
            Assert.Equal(host.Context.ClientGalleryActivities.Max(a => a.ActivityId), Assert.Single(Rows()).ThroughActivityId);
            Assert.Equal(other.Context.ClientGalleryActivities.Max(a => a.ActivityId), Assert.Single(Rows(other)).ThroughActivityId);
            Assert.Equal("sent", (await kit.DigestSettings()).LastStatus);

            // One site's summary having gone does not stand in for the other's
            world.Clock.Now = world.Clock.Now.AddDays(1);
            await other.Comment(theirs.Slug, pat, theirPhotos[0], "Three");
            Assert.Equal(SendClientGalleryDigestCommandHandler.NothingNew, await kit.Digest());
            Assert.Equal("Sent: 0 lists, 1 comments, 0 downloads", await other.Digest());
            Assert.Single(To(Owner));
        }

        [Fact]
        public void The_job_is_in_the_catalog_for_sites_with_the_module_at_its_own_time_and_prints_nothing()
        {
            var job = TenantJobCatalog.All.Single(j => j.Key == TenantJobCatalog.DeliveryDigest);

            Assert.Equal(("delivery-digest", ModuleNames.Delivery, "0 20 23 * * *"), (job.Key, job.Module, TenantJobCatalog.DeliveryDigestCron));
            Assert.IsType<SendClientGalleryDigestCommand>(job.CreateRequest());
            Assert.Equal("SaveClientGalleryDigestSettingsCommand { Enabled = True }", new SaveClientGalleryDigestSettingsCommand(true).ToString());
        }
    }
}
