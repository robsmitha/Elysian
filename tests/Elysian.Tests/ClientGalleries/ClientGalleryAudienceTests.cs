using System.Text.Json;
using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Finbuckle.MultiTenant;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// Who is listed what. A gallery with a set for everyone, one for contacts only and a hidden one, each
    /// with photos for everyone, for contacts and hidden, asked by: a guest; a contact who read the code
    /// emailed to them; a guest who only typed a contact's address and so is on the contact's row; a contact
    /// taken off the list; a contact whose visitor row has gone. Only the second is a contact. Every "no" is
    /// the answer an id that does not exist gets.
    /// </summary>
    public sealed class ClientGalleryAudienceTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other" };
        private static readonly JsonSerializerOptions HostJson = ClientGalleryUnchangedTests.HostJson;

        private readonly GalleryWorld world = new();
        private readonly TestHost host;
        private readonly GalleryKit kit;

        public ClientGalleryAudienceTests()
        {
            host = new TestHost(clock: world.Clock);
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        /// <param name="Everyone">In the public set, for everyone: the one photo a guest is listed</param>
        /// <param name="Contacts">In the public set, for contacts only</param>
        /// <param name="Hidden">In the public set, hidden</param>
        /// <param name="InContactSet">For everyone, in the set for contacts</param>
        /// <param name="PrivateInContactSet">For contacts, in the set for contacts</param>
        /// <param name="InHiddenSet">For everyone, in the hidden set</param>
        private sealed record Gallery(Guid Id, string Slug, Guid PublicSet, Guid ContactSet, Guid HiddenSet, Guid ContactId,
            Guid Everyone, Guid Contacts, Guid Hidden, Guid InContactSet, Guid PrivateInContactSet, Guid InHiddenSet)
        {
            public Guid[] Photos => [Everyone, Contacts, Hidden, InContactSet, PrivateInContactSet, InHiddenSet];
            public Guid[] Sets => [PublicSet, ContactSet, HiddenSet];

            public Guid[] ListedTo(bool contact) => contact ? [Everyone, Contacts, InContactSet, PrivateInContactSet] : [Everyone];
            public Guid[] SetsListedTo(bool contact) => contact ? [PublicSet, ContactSet] : [PublicSet];
        }

        private async Task<Gallery> Arrange(GalleryKit? on = null)
        {
            on ??= kit;
            var (gallery, everyone) = await on.Published(d => d with { RequirePin = false, Pin = null });
            var publicSet = gallery.Sets[0].Id;
            var contacts = await on.AddReadyPhoto(gallery.Id, publicSet, "contacts.jpg");
            var hidden = await on.AddReadyPhoto(gallery.Id, publicSet, "hidden.jpg");

            var contactSet = (await on.AddSet(gallery.Id, "For the two of you")).Id;
            await on.UpdateSet(gallery.Id, contactSet, "For the two of you", visibility: "clientonly");
            var inContactSet = await on.AddReadyPhoto(gallery.Id, contactSet, "in-contact-set.jpg");
            var privateInContactSet = await on.AddReadyPhoto(gallery.Id, contactSet, "private-in-contact-set.jpg");

            var hiddenSet = (await on.AddSet(gallery.Id, "Outtakes")).Id;
            await on.UpdateSet(gallery.Id, hiddenSet, "Outtakes", visibility: "hidden");
            var inHiddenSet = await on.AddReadyPhoto(gallery.Id, hiddenSet, "in-hidden-set.jpg");

            contacts.IsClientPrivate = true;
            privateInContactSet.IsClientPrivate = true;
            hidden.IsHidden = true;
            await on.Context.SaveChangesAsync();

            var contact = await on.AddContact(gallery.Id, "Jo", "jo@example.com");
            await on.SetFavorites(gallery.Id);

            return new Gallery(gallery.Id, gallery.Slug, publicSet, contactSet, hiddenSet, contact.Id,
                everyone.MediaId, contacts.MediaId, hidden.MediaId, inContactSet.MediaId, privateInContactSet.MediaId, inHiddenSet.MediaId);
        }

        // ---- The five callers

        private async Task<string> Guest(Gallery g, GalleryKit? on = null) => (await (on ?? kit).Register(g.Slug, "sam@example.com", "Sam")).Token!;

        private async Task<string> Contact(Gallery g, GalleryKit? on = null)
        {
            on ??= kit;
            var me = (await on.Register(g.Slug, "jo@example.com", "Jo")).Token!;
            Assert.True((await on.ContactCode(g.Slug, "jo@example.com", me)).Sent);
            var verified = await on.ContactVerify(g.Slug, "jo@example.com", world.Email.LastCode, me);
            Assert.True(verified.Verified);
            return verified.Token!;
        }

        /// <summary>Someone on another device who typed the contact's address: they get the contact's row, not their proof</summary>
        private async Task<string> Typed(Gallery g)
        {
            await Contact(g);
            return (await kit.Register(g.Slug, "jo@example.com", "Not Jo")).Token!;
        }

        private async Task<string> Removed(Gallery g)
        {
            var token = await Contact(g);
            await kit.DeleteContact(g.Id, g.ContactId);
            return token;
        }

        private async Task<string> Gone(Gallery g)
        {
            var token = await Contact(g);
            kit.Context.ClientGalleryVisitors.RemoveRange(kit.Context.ClientGalleryVisitors.Where(v => v.Email == "jo@example.com"));
            await kit.Context.SaveChangesAsync();
            return token;
        }

        private Task<string> As(Gallery g, string who) => who switch
        {
            "guest" => Guest(g),
            "contact" => Contact(g),
            "typed" => Typed(g),
            "removed" => Removed(g),
            _ => Gone(g),
        };

        public static TheoryData<string> Everyone => ["guest", "contact", "typed", "removed", "gone"];

        /// <summary>The callers who reach favorites, comments and ZIPs, which need a known address</summary>
        public static TheoryData<string> WithAddress => ["guest", "contact", "typed", "removed"];

        // ---- Who is a contact

        [Theory]
        [InlineData(true, ClientGalleryGrants.Code | ClientGalleryGrants.Email | ClientGalleryGrants.Contact, true, true)]
        [InlineData(true, ClientGalleryGrants.Email | ClientGalleryGrants.Contact, true, true)]
        [InlineData(true, ClientGalleryGrants.Email | ClientGalleryGrants.Contact, false, false)]
        [InlineData(true, ClientGalleryGrants.Code | ClientGalleryGrants.Email, true, false)]
        [InlineData(true, ClientGalleryGrants.None, true, false)]
        [InlineData(false, ClientGalleryGrants.Email | ClientGalleryGrants.Contact, true, false)]
        [InlineData(false, ClientGalleryGrants.Email | ClientGalleryGrants.Contact, false, false)]
        [InlineData(false, ClientGalleryGrants.None, false, false)]
        public void A_contact_needs_to_view_the_proof_in_their_token_and_their_address_on_the_list_now(bool canView, ClientGalleryGrants grants,
            bool isContactNow, bool contact)
        {
            var claims = new ClientGalleryVisitorClaims("test", Guid.NewGuid(), 1, Guid.NewGuid(), grants, DateTimeOffset.MaxValue);
            var decision = new ClientGalleryDecision(ClientGalleryAvailability.Open, canView ? [] : [ClientGalleryAccess.CodeGate], claims);

            Assert.Equal(contact ? ClientGalleryAudience.Contact : ClientGalleryAudience.Guest, ClientGalleryAccess.Audience(decision, isContactNow));

            // No token at all is a guest whatever else is said
            Assert.Equal(ClientGalleryAudience.Guest, ClientGalleryAccess.Audience(decision with { Visitor = null }, isContactNow));
        }

        [Fact]
        public async Task A_guest_costs_no_query_to_tell_apart_from_a_contact()
        {
            var g = await Arrange();
            var token = await Guest(g);
            var visit = await kit.Visitors.OpenAsync(g.Slug, token, tracked: false, default);

            // A context that can no longer be used: anything asked of it throws
            var gone = host.OtherContext();
            gone.Dispose();
            var visitors = new ClientGalleryVisitors(gone, world.Tokens, world.Hashes, world.Options, host.TenantAccessor, world.Clock);

            Assert.Equal(ClientGalleryAudience.Guest, await visitors.AudienceAsync(visit, default));
            Assert.Equal(ClientGalleryAudience.Guest, await visitors.AudienceAsync(visit with { Decision = visit.Decision with { Visitor = null } }, default));

            var contact = await kit.Visitors.OpenAsync(g.Slug, await Contact(g), tracked: false, default);
            await Assert.ThrowsAsync<ObjectDisposedException>(() => visitors.AudienceAsync(contact, default));
            Assert.Equal(ClientGalleryAudience.Contact, await kit.Visitors.AudienceAsync(contact, default));
        }

        // ---- The photo list

        [Theory]
        [MemberData(nameof(Everyone))]
        public async Task The_photo_list_holds_what_the_caller_is_listed_and_nothing_of_the_rest(string who)
        {
            var g = await Arrange();
            var token = await As(g, who);
            var contact = who == "contact";

            var result = await kit.Media(g.Slug, token);
            var list = result.List!;

            Assert.Equal(g.SetsListedTo(contact), list.Sets.Select(s => s.Id));
            Assert.Equal(g.ListedTo(contact), list.Media.Select(m => m.Id));
            Assert.True(result.VaryByCookie);
            Assert.False(result.Preview);

            var json = JsonSerializer.Serialize(list, HostJson);
            Assert.DoesNotContain("Outtakes", json);
            Assert.DoesNotContain("hidden", json);
            if (contact)
            {
                // Marked for the contact alone: the set, and each photo only a contact is listed
                Assert.Equal([false, true], list.Sets.Select(s => s.Private));
                Assert.Equal([false, true, true, true], list.Media.Select(m => m.Private));
                Assert.Contains("\"name\":\"For the two of you\",\"description\":null,\"private\":true}", json);
                Assert.Contains($"[\"{g.Contacts}\",0,3000,2000,\"#8a7f72\",1,\"contacts.jpg\",1]", json);
                Assert.EndsWith("-c\"", result.ETag);
            }
            else
            {
                // Not the set's name, not its id, not a count; and no eighth value, no "private"
                Assert.DoesNotContain("For the two of you", json);
                Assert.DoesNotContain(g.ContactSet.ToString(), json);
                Assert.DoesNotContain("private", json);
                using var document = JsonDocument.Parse(json);
                Assert.All(document.RootElement.GetProperty("media").EnumerateArray(), photo => Assert.Equal(7, photo.GetArrayLength()));
                Assert.Matches("^\"[0-9a-f]{32}-[0-9]+-[0-9]+\"$", result.ETag);
            }
        }

        [Fact]
        public async Task A_guests_photo_list_is_answered_with_no_token_too_and_an_open_gallery_reads_a_contacts_token()
        {
            var g = await Arrange();

            Assert.Equal([g.Everyone], (await kit.Media(g.Slug)).List!.Media.Select(m => m.Id));

            // The gallery has no gate, and the token is read all the same
            Assert.Null(kit.Context.ClientGalleries.Single().AccessCode);
            Assert.Equal(g.ListedTo(true), (await kit.Media(g.Slug, await Contact(g))).List!.Media.Select(m => m.Id));
        }

        [Fact]
        public async Task Behind_an_access_code_a_contact_is_listed_more_once_they_are_in()
        {
            var g = await Arrange();
            await kit.Update(await kit.Current(g.Id) with { AccessCode = "ABC234" });

            var entered = (await kit.Enter(g.Slug, "ABC234")).Token!;
            var registered = (await kit.Register(g.Slug, "jo@example.com", "Jo", entered)).Token!;
            await kit.ContactCode(g.Slug, "jo@example.com", registered);
            var contact = (await kit.ContactVerify(g.Slug, "jo@example.com", world.Email.LastCode, registered)).Token!;

            Assert.Equal(["code"], (await kit.Media(g.Slug)).Requires);
            Assert.Equal([g.Everyone], (await kit.Media(g.Slug, entered)).List!.Media.Select(m => m.Id));
            Assert.Equal(g.ListedTo(true), (await kit.Media(g.Slug, contact)).List!.Media.Select(m => m.Id));
        }

        // ---- The ETag

        [Fact]
        public async Task Each_audience_has_its_own_ETag_and_only_the_callers_own_can_answer_not_modified()
        {
            var g = await Arrange();
            var guest = await Guest(g);
            var contact = await Contact(g);
            var row = kit.Context.ClientGalleries.Single();

            var guestTag = (await kit.Media(g.Slug, guest)).ETag!;
            var contactTag = (await kit.Media(g.Slug, contact)).ETag!;

            Assert.Equal($"\"{g.Id:N}-{row.ContentVersion}-{ClientGalleryPaths.SignatureExpiry(world.Clock.Now)}\"", guestTag);
            Assert.Equal($"\"{g.Id:N}-{row.ContentVersion}-{ClientGalleryPaths.SignatureExpiry(world.Clock.Now)}-c\"", contactTag);

            // Each caller crossed with each tag: a 304 only when both are the caller's own
            foreach (var (token, own, other) in new[] { (guest, guestTag, contactTag), (contact, contactTag, guestTag) })
            {
                var same = await kit.Media(g.Slug, token, own);
                Assert.True(same.NotModified);
                Assert.Null(same.List);
                Assert.Equal(own, same.ETag);
                Assert.True(same.VaryByCookie);

                var crossed = await kit.Media(g.Slug, token, other);
                Assert.False(crossed.NotModified);
                Assert.NotNull(crossed.List);
                Assert.Equal(own, crossed.ETag);

                Assert.True((await kit.Media(g.Slug, token, $"{other}, {own}")).NotModified);
            }

            // A guest who presents a contact's tag, and one who sends nothing at all, get the guest list whole
            var guessed = await kit.Media(g.Slug, null, contactTag);
            Assert.Equal([g.Everyone], guessed.List!.Media.Select(m => m.Id));
        }

        [Fact]
        public async Task A_contact_taken_off_the_list_is_a_guest_at_once_and_their_tag_no_longer_matches()
        {
            var g = await Arrange();
            var contact = await Contact(g);
            var tag = (await kit.Media(g.Slug, contact)).ETag!;
            var version = kit.Context.ClientGalleries.Single().ContentVersion;

            await kit.DeleteContact(g.Id, g.ContactId);

            var after = await kit.Media(g.Slug, contact, tag);
            Assert.False(after.NotModified);
            Assert.Equal([g.Everyone], after.List!.Media.Select(m => m.Id));
            Assert.DoesNotContain("-c", after.ETag);

            // The audience is worked out per request: neither removing a contact nor adding one moves the content
            await kit.AddContact(g.Id, "Jo", "jo@example.com");
            Assert.Equal(version, kit.Context.ClientGalleries.Single().ContentVersion);

            // On the list again, their proof counts again
            Assert.Equal(tag, (await kit.Media(g.Slug, contact)).ETag);
        }

        [Fact]
        public async Task A_sets_visibility_moves_the_content_version_and_the_head_stays()
        {
            var g = await Arrange();
            var row = kit.Context.ClientGalleries.Single();
            var (content, head) = (row.ContentVersion, row.HeadVersion);

            await kit.UpdateSet(g.Id, g.ContactSet, "For the two of you", visibility: "public");

            Assert.Equal((content + 1, head), (row.ContentVersion, row.HeadVersion));
            Assert.Equal([g.Everyone, g.InContactSet], (await kit.Media(g.Slug)).List!.Media.Select(m => m.Id));
        }

        // ---- What the page is told of the caller

        [Theory]
        [MemberData(nameof(Everyone))]
        public async Task Sets_that_cant_be_downloaded_are_told_only_of_sets_the_caller_is_listed_and_sign_in_is_offered_until_they_are_a_contact(string who)
        {
            var g = await Arrange();
            var token = await As(g, who);
            foreach (var set in kit.Context.ClientGallerySets)
            {
                set.CanDownload = false;
            }
            await kit.Context.SaveChangesAsync();

            var me = (await kit.Me(g.Slug, token)).Me!;

            Assert.Equal(g.SetsListedTo(who == "contact"), me.Downloads.SetsOff);
            // A contact taken off the list leaves this gallery with none, so there is nobody to sign in as
            Assert.Equal(who is not ("contact" or "removed"), me.SignIn);
            Assert.Equal(who == "contact", me.Visitor.Contact);
        }

        [Fact]
        public async Task Sign_in_is_offered_only_where_there_is_a_contact_and_says_nothing_of_whether_anything_is_private()
        {
            var (gallery, _) = await kit.Published();
            Assert.False((await kit.Me(gallery.Slug)).Me!.SignIn);

            // A contact, and nothing private at all: the same answer as a gallery that has private photos
            await kit.AddContact(gallery.Id, "Jo", "jo@example.com");
            var me = await kit.Me(gallery.Slug);
            Assert.True(me.Me!.SignIn);
            Assert.Contains("\"signIn\":true", JsonSerializer.Serialize(me.Me, HostJson));
        }

        // ---- Downloads and ZIPs

        [Theory]
        [MemberData(nameof(Everyone))]
        public async Task One_photo_downloads_only_when_it_is_listed_to_the_caller(string who)
        {
            var g = await Arrange();
            var token = await As(g, who);
            var listed = g.ListedTo(who == "contact");

            var unknown = await Assert.ThrowsAsync<NotFoundException>(() => kit.Download(g.Slug, Guid.NewGuid(), token: token));
            foreach (var photo in g.Photos)
            {
                if (listed.Contains(photo))
                {
                    Assert.NotNull((await kit.Download(g.Slug, photo, token: token)).Link);
                }
                else
                {
                    var refused = await Assert.ThrowsAsync<NotFoundException>(() => kit.Download(g.Slug, photo, token: token));
                    Assert.Equal(unknown.Message, refused.Message);
                }
            }
        }

        [Theory]
        [MemberData(nameof(WithAddress))]
        public async Task A_sets_ZIP_is_given_only_for_a_set_the_caller_is_listed(string who)
        {
            var g = await Arrange();
            var token = await As(g, who);
            var listed = g.SetsListedTo(who == "contact");

            var unknown = await Assert.ThrowsAsync<NotFoundException>(() => kit.Archive(g.Slug, "set", Guid.NewGuid(), token: token));
            foreach (var set in g.Sets)
            {
                if (listed.Contains(set))
                {
                    Assert.NotNull((await kit.Archive(g.Slug, "set", set, token: token)).Archive);
                }
                else
                {
                    var refused = await Assert.ThrowsAsync<NotFoundException>(() => kit.Archive(g.Slug, "set", set, token: token));
                    Assert.Equal(unknown.Message, refused.Message);
                }
            }
        }

        private ClientGalleryZipManifest Manifest(Guid galleryId, Guid archiveId) =>
            ClientGalleryZipManifest.FromBytes(world.Storage.Archives[ClientGalleryPaths.ArchiveManifest("test", galleryId, archiveId)].Content);

        [Theory]
        [MemberData(nameof(WithAddress))]
        public async Task A_gallerys_ZIP_holds_exactly_what_the_caller_is_listed(string who)
        {
            var g = await Arrange();
            var token = await As(g, who);
            var contact = who == "contact";

            var archive = (await kit.Archive(g.Slug, "gallery", token: token)).Archive!;

            Assert.Equal(g.ListedTo(contact), Manifest(g.Id, archive.ArchiveId).Parts.SelectMany(p => p.Files).Select(f => f.MediaId));
            Assert.Equal(contact ? "contact" : "guest", kit.Context.ClientGalleryArchives.Single(a => a.ArchiveId == archive.ArchiveId).Audience);
            Assert.Equal(g.ListedTo(contact).Length, archive.Photos);
        }

        [Fact]
        public async Task A_guests_ZIP_and_a_contacts_are_never_handed_to_each_other()
        {
            var g = await Arrange();
            var guest = await Guest(g);
            var contact = await Contact(g);

            var guests = (await kit.Archive(g.Slug, "gallery", token: guest)).Archive!;
            var contacts = (await kit.Archive(g.Slug, "gallery", token: contact)).Archive!;
            Assert.NotEqual(guests.ArchiveId, contacts.ArchiveId);

            // Each asks again and is given their own
            Assert.Equal(guests.ArchiveId, (await kit.Archive(g.Slug, "gallery", token: guest)).Archive!.ArchiveId);
            Assert.Equal(contacts.ArchiveId, (await kit.Archive(g.Slug, "gallery", token: contact)).Archive!.ArchiveId);
            var typed = (await kit.Register(g.Slug, "jo@example.com", "Not Jo")).Token!;
            Assert.Equal(guests.ArchiveId, (await kit.Archive(g.Slug, "gallery", token: typed)).Archive!.ArchiveId);

            // By the cookie, the other audience's is no download at all, on both routes
            var none = await Assert.ThrowsAsync<NotFoundException>(() => kit.ArchiveStatus(g.Slug, Guid.NewGuid(), guest));
            foreach (var (token, theirs) in new[] { (guest, contacts.ArchiveId), (typed, contacts.ArchiveId), (contact, guests.ArchiveId) })
            {
                Assert.Equal(none.Message, (await Assert.ThrowsAsync<NotFoundException>(() => kit.ArchiveStatus(g.Slug, theirs, token))).Message);
                Assert.Equal(none.Message, (await Assert.ThrowsAsync<NotFoundException>(() => kit.ArchiveLinks(g.Slug, theirs, token: token))).Message);
            }
            Assert.NotNull((await kit.ArchiveStatus(g.Slug, contacts.ArchiveId, contact)).Archive);
            Assert.Equal("building", (await kit.ArchiveLinks(g.Slug, contacts.ArchiveId, token: contact)).Status);
        }

        [Fact]
        public async Task The_emailed_link_to_a_contacts_ZIP_stops_when_the_address_is_no_longer_a_contact()
        {
            var g = await Arrange();
            var contact = await Contact(g);
            var guest = await Guest(g);
            var contacts = (await kit.Archive(g.Slug, "gallery", token: contact)).Archive!;
            var guests = (await kit.Archive(g.Slug, "gallery", token: guest)).Archive!;
            await kit.Drain(ClientGalleryJobNames.ZipPart);

            var row = kit.Context.ClientGalleries.Single();
            var jo = kit.Context.ClientGalleryVisitors.Single(v => v.Email == "jo@example.com").VisitorId;
            var sam = kit.Context.ClientGalleryVisitors.Single(v => v.Email == "sam@example.com").VisitorId;
            string Link(Guid archiveId, Guid visitorId) => world.Hashes.ArchiveLink("test", g.Id, archiveId, row.AccessVersion, visitorId, world.Clock.Now.AddDays(1));

            Assert.NotNull((await kit.ArchiveLinks(g.Slug, contacts.ArchiveId, Link(contacts.ArchiveId, jo))).Links);

            await kit.DeleteContact(g.Id, g.ContactId);

            var refused = await kit.ArchiveLinks(g.Slug, contacts.ArchiveId, Link(contacts.ArchiveId, jo));
            Assert.Equal((null, "contact"), (refused.Links, refused.Reason));

            // A link made for a guest's ZIP never pointed at anything private, and goes on working
            Assert.NotNull((await kit.ArchiveLinks(g.Slug, guests.ArchiveId, Link(guests.ArchiveId, sam))).Links);
            Assert.NotNull((await kit.ArchiveLinks(g.Slug, guests.ArchiveId, Link(guests.ArchiveId, jo))).Links);
        }

        [Fact]
        public async Task A_ZIP_from_before_audiences_is_a_guests()
        {
            Assert.Equal("guest", new ClientGalleryArchive().Audience);

            var g = await Arrange();
            var guest = await Guest(g);
            var archive = (await kit.Archive(g.Slug, "gallery", token: guest)).Archive!;
            Assert.Equal("guest", kit.Context.ClientGalleryArchives.Single().Audience);
            Assert.NotNull((await kit.ArchiveStatus(g.Slug, archive.ArchiveId, guest)).Archive);
        }

        [Fact]
        public async Task A_lists_ZIP_holds_the_lists_photos_the_caller_is_listed_and_the_photographers_holds_them_all()
        {
            // Three ZIPs being made at once
            world.Settings.MaxArchivesBuilding = 3;
            var g = await Arrange();
            var contact = await Contact(g);
            var list = (await kit.Favorite(g.Slug, contact, add: g.ListedTo(true))).List!;
            Assert.Equal(4, list.Count);

            var contacts = (await kit.ArchiveList(g.Slug, contact, list.Id)).Archive!;
            Assert.Equal(g.ListedTo(true), Manifest(g.Id, contacts.ArchiveId).Parts.SelectMany(p => p.Files).Select(f => f.MediaId));

            // On the contact's row by typing the address: the same list, as a guest
            var typed = (await kit.Register(g.Slug, "jo@example.com", "Not Jo")).Token!;
            var guests = (await kit.ArchiveList(g.Slug, typed, list.Id)).Archive!;
            Assert.NotEqual(contacts.ArchiveId, guests.ArchiveId);
            Assert.Equal([g.Everyone], Manifest(g.Id, guests.ArchiveId).Parts.SelectMany(p => p.Files).Select(f => f.MediaId));

            var owners = (await kit.ListArchive(g.Id, list.Id)).Archive!;
            Assert.Equal(4, owners.Photos);
        }

        // ---- Favorites, notes and comments

        [Theory]
        [MemberData(nameof(WithAddress))]
        public async Task A_favorite_is_added_only_for_a_photo_the_caller_is_listed_and_the_rest_come_back_skipped(string who)
        {
            var g = await Arrange();
            var token = await As(g, who);
            var listed = g.ListedTo(who == "contact");
            var guessed = Guid.NewGuid();

            var changed = await kit.Favorite(g.Slug, token, add: [.. g.Photos, guessed]);

            Assert.Equal(listed.Length, changed.List!.Count);
            Assert.Equal([.. g.Photos.Where(p => !listed.Contains(p)), guessed], changed.Skipped);
            var read = (await kit.Favorites(g.Slug, token)).Favorites!.Lists.Single(l => l.IsDefault);
            Assert.Equal(listed.Order(), read.Photos!.Order());
        }

        [Theory]
        [MemberData(nameof(WithAddress))]
        public async Task A_comment_is_written_only_on_a_photo_the_caller_is_listed(string who)
        {
            var g = await Arrange();
            var token = await As(g, who);
            var listed = g.ListedTo(who == "contact");

            var unknown = await Assert.ThrowsAsync<NotFoundException>(() => kit.Comment(g.Slug, token, Guid.NewGuid(), "Lovely"));
            foreach (var photo in g.Photos)
            {
                if (listed.Contains(photo))
                {
                    Assert.NotNull((await kit.Comment(g.Slug, token, photo, "Lovely")).Comment);
                }
                else
                {
                    Assert.Equal(unknown.Message, (await Assert.ThrowsAsync<NotFoundException>(() => kit.Comment(g.Slug, token, photo, "Lovely"))).Message);
                }
            }
            Assert.Equal(listed.Order(), (await kit.Comments(g.Slug, token)).Comments!.Select(c => c.MediaId).Order());
        }

        [Fact]
        public async Task A_guest_on_a_contacts_row_sees_nothing_of_what_only_the_contact_is_listed()
        {
            var g = await Arrange();
            var contact = await Contact(g);
            var list = (await kit.Favorite(g.Slug, contact, add: g.ListedTo(true))).List!;
            foreach (var photo in g.ListedTo(true))
            {
                Assert.True((await kit.Note(g.Slug, contact, list.Id, photo, $"Note on {photo}")).Saved);
            }
            var privateComment = (await kit.Comment(g.Slug, contact, g.Contacts, "Can this one be warmer?")).Comment!;
            await kit.Comment(g.Slug, contact, g.Everyone, "Love it");

            var typed = (await kit.Register(g.Slug, "jo@example.com", "Not Jo")).Token!;

            // Their favorites: the ids, the notes and the count of what a guest is listed, and no more
            var lists = (await kit.Favorites(g.Slug, typed)).Favorites!;
            var seen = lists.Lists.Single();
            Assert.Equal([g.Everyone], seen.Photos!);
            Assert.Equal(1, seen.Count);
            Assert.Equal([g.Everyone], seen.Notes!.Keys);
            var json = JsonSerializer.Serialize(lists, HostJson);
            foreach (var hidden in g.ListedTo(true).Skip(1))
            {
                Assert.DoesNotContain(hidden.ToString(), json);
            }

            // Their comments, and the private one can't be read, changed or taken away by its id
            Assert.Equal([g.Everyone], (await kit.Comments(g.Slug, typed)).Comments!.Select(c => c.MediaId));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.EditComment(g.Slug, typed, privateComment.Id, "Changed"));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.RemoveComment(g.Slug, typed, privateComment.Id));

            // Notes and favorites of private photos: not there to write on or take out
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Note(g.Slug, typed, list.Id, g.Contacts, "Mine now"));
            var removed = await kit.Favorite(g.Slug, typed, list.Id, remove: [g.Contacts, g.PrivateInContactSet]);
            Assert.Equal(1, removed.List!.Count);
            Assert.Equal(1, (await kit.RenameList(g.Slug, typed, list.Id, "Ours")).List!.Count);

            // Sending the list is counted over what a guest is listed
            var sent = (await kit.Submit(g.Slug, typed, list.Id)).List!;
            Assert.Equal(1, sent.Count);

            // The contact still has all four, with their notes and comments
            var theirs = (await kit.Favorites(g.Slug, contact)).Favorites!.Lists.Single();
            Assert.Equal((4, 4), (theirs.Count, theirs.Notes!.Count));
            Assert.Equal(2, (await kit.Comments(g.Slug, contact)).Comments!.Count);

            // And the photographer sees every one, each saying who it is for
            var detail = await kit.List(g.Id, list.Id);
            Assert.Equal(4, detail.Photos.Count);
            Assert.Equal(["everyone", "contacts", "everyone", "contacts"],
                g.ListedTo(true).Select(id => detail.Photos.Single(p => p.MediaId == id).Visibility));
            Assert.Equal([true, false, false, false], g.ListedTo(true).Select(id => detail.Photos.Single(p => p.MediaId == id).Listed));
            Assert.Equal(2, (await kit.Threads(g.Id)).Threads.Count);
        }

        [Fact]
        public async Task The_photographers_own_views_show_every_photo_and_say_who_each_is_for()
        {
            var g = await Arrange();

            var media = (await kit.AdminMedia(g.Id)).Media;

            Assert.Equal(6, media.Count);
            Assert.Equal(["everyone", "contacts", "hidden", "everyone", "contacts", "everyone"], g.Photos.Select(id => media.Single(m => m.Id == id).Visibility));
            var sets = (await kit.Get(g.Id)).Sets;
            Assert.Equal(["public", "clientonly", "hidden"], sets.Select(s => s.Visibility));
        }

        // ---- One function decides

        [Fact]
        public void The_listed_photos_in_memory_answer_as_the_query_does()
        {
            foreach (var visibility in Enum.GetValues<ClientGallerySetVisibility>())
            {
                foreach (var (hidden, isPrivate) in new[] { (false, false), (false, true), (true, false), (true, true) })
                {
                    foreach (var status in new[] { ClientGalleryMediaStatus.Ready, ClientGalleryMediaStatus.Processing })
                    {
                        var set = new ClientGallerySet { Visibility = visibility };
                        var media = new ClientGalleryMedia { IsHidden = hidden, IsClientPrivate = isPrivate, Status = status };
                        var ready = status == ClientGalleryMediaStatus.Ready && !hidden;

                        Assert.Equal(ready && visibility == ClientGallerySetVisibility.Public && !isPrivate, media.IsListedTo(set, ClientGalleryAudience.Guest));
                        Assert.Equal(ready && visibility != ClientGallerySetVisibility.Hidden, media.IsListedTo(set, ClientGalleryAudience.Contact));
                        Assert.False(media.IsListedTo(null, ClientGalleryAudience.Contact));
                    }
                }
            }
            Assert.Equal("hidden", ClientGalleryLookups.VisibilityName(true, true));
        }

        /// <summary>
        /// Only the two helpers in ClientGalleryLookups name a set's Visibility or a photo's IsClientPrivate and
        /// IsHidden. The photographer's own requests may, and are named here; anything new that does fails.
        /// </summary>
        [Fact]
        public void No_file_that_serves_a_visitor_writes_its_own_filter()
        {
            var root = AppContext.BaseDirectory;
            while (!Directory.Exists(Path.Combine(root, "src", "Application", "Features", "ClientGalleries")))
            {
                root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("The source is not beside the tests.");
            }
            var folder = Path.Combine(root, "src", "Application", "Features", "ClientGalleries");
            // Read as a member (s.Visibility, m => m.IsHidden), or set in an initializer
            var naming = new Regex(@"(?<!request)\.(Visibility|IsClientPrivate|IsHidden)\b|^\s*(Visibility|IsClientPrivate|IsHidden)\s*=[^=>]", RegexOptions.Multiline);

            var files = Directory.GetFiles(folder, "*.cs", SearchOption.AllDirectories)
                .Where(f => naming.IsMatch(string.Join('\n', File.ReadAllLines(f).Where(l => !l.TrimStart().StartsWith("//")))))
                .Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/'))
                .Order(StringComparer.Ordinal)
                .ToList();

            Assert.Equal(
            [
                // The helpers
                "ClientGalleryLookups.cs",
                // Copying a photo's choice to its copy in another gallery or set
                "Commands/ClientGalleryCopyCommands.cs",
                // Copying a photo's choice to the file that replaces it (here and in the swap, below), as it is when the swap is made
                "Commands/ClientGalleryReplaceCommands.cs",
                // The photographer's: making a set, choosing who sees it, and reading it back
                "Commands/ClientGallerySetCommands.cs", "Commands/ClientGalleryVisibilityCommands.cs", "Commands/CreateClientGalleryCommand.cs",
                "Commands/CreateClientGallerySetFromListCommand.cs",
                "Commands/ProcessClientGalleryMediaCommand.cs",
                "Queries/ClientGalleryAdminQueries.cs",
            ], files);
        }

        // ---- Another site

        [Fact]
        public async Task A_contacts_token_from_one_site_is_nobody_on_another()
        {
            var g = await Arrange();
            var contact = await Contact(g);
            var other = GalleryKit.For(host, world, Other);
            var theirs = await Arrange(other);

            // The same slug cannot be had, so their own gallery; the token is not theirs
            var result = await other.Media(theirs.Slug, contact);
            Assert.Equal([theirs.Everyone], result.List!.Media.Select(m => m.Id));
            Assert.DoesNotContain("-c", result.ETag);
            await Assert.ThrowsAsync<NotFoundException>(() => other.Media(g.Slug, contact));
        }

        // ---- The preview's two routes

        [Fact]
        public async Task A_preview_lists_a_drafts_photos_for_its_audience_and_is_kept_by_nobody()
        {
            var g = await Arrange();
            await kit.SetStatus(g.Id, "draft");
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Media(g.Slug));

            var asGuest = world.Previews.Issue("test", g.Id, ClientGalleryAudience.Guest).Token;
            var asContact = world.Previews.Issue("test", g.Id, ClientGalleryAudience.Contact).Token;

            var guest = await kit.Media(g.Slug, preview: asGuest);
            Assert.Equal([g.Everyone], guest.List!.Media.Select(m => m.Id));
            Assert.Equal((true, null, false, false), (guest.Preview, guest.ETag, guest.VaryByCookie, guest.NotModified));

            var contact = await kit.Media(g.Slug, preview: asContact);
            Assert.Equal(g.ListedTo(true), contact.List!.Media.Select(m => m.Id));
            Assert.Null(contact.ETag);

            // Whatever is presented as having been seen before
            Assert.False((await kit.Media(g.Slug, ifNoneMatch: "*", preview: asContact)).NotModified);
        }

        [Fact]
        public async Task A_preview_counts_no_view_makes_nobody_and_sets_no_cookie()
        {
            var g = await Arrange();
            await kit.Update(await kit.Current(g.Id) with { AccessCode = "ABC234" });
            var token = world.Previews.Issue("test", g.Id, ClientGalleryAudience.Contact).Token;
            var (visitors, stats) = (kit.Context.ClientGalleryVisitors.Count(), kit.Context.ClientGalleryDailyStats.Count());

            var me = await kit.Me(g.Slug, preview: token);

            Assert.True(me.Preview);
            Assert.Equal((null, null, null), (me.Token, me.ExpiresAt, me.Requires));
            Assert.Equal(VisitClientGalleryCommandHandler.NothingOn, me.Me);
            Assert.Equal(("[]", "[]", "[]", "[]"), (Json(me.Me!.Downloads.Photo), Json(me.Me.Downloads.Gallery), Json(me.Me.Downloads.SetsOff), Json(me.Me.Proofing.Needs)));
            Assert.False(me.Me.SignIn);
            Assert.False(me.Me.Proofing.Favorites);
            Assert.Equal((visitors, stats), (kit.Context.ClientGalleryVisitors.Count(), kit.Context.ClientGalleryDailyStats.Count()));

            // The code gate is not the preview's road: a guest without it is still asked
            Assert.Equal(["code"], (await kit.Me(g.Slug)).Requires);

            static string Json(object value) => JsonSerializer.Serialize(value);
        }

        [Fact]
        public async Task A_preview_token_that_does_not_stand_for_this_gallery_is_no_preview_at_all()
        {
            var g = await Arrange();
            var (other, _) = await kit.Published(title: "Another");
            await kit.SetStatus(g.Id, "draft");

            var forOther = world.Previews.Issue("test", other.Id, ClientGalleryAudience.Contact).Token;
            var forOtherSite = world.Previews.Issue("other", g.Id, ClientGalleryAudience.Contact).Token;
            var expired = world.Previews.Issue("test", g.Id, ClientGalleryAudience.Contact).Token;
            world.Clock.Now = world.Clock.Now.AddMinutes(31);

            foreach (var token in new[] { forOther, forOtherSite, expired, "not-a-token", forOther[..^1] + (forOther[^1] == 'A' ? 'B' : 'A') })
            {
                // The draft is not found, as without the header
                await Assert.ThrowsAsync<NotFoundException>(() => kit.Media(g.Slug, preview: token));
                await Assert.ThrowsAsync<NotFoundException>(() => kit.Me(g.Slug, preview: token));
            }

            // And on a published gallery it is ignored: the visitor's own answer, with its own tag and its cookie
            var published = await kit.Media(other.Slug, preview: world.Previews.Issue("test", g.Id, ClientGalleryAudience.Contact).Token);
            Assert.Equal((false, true), (published.Preview, published.VaryByCookie));
            Assert.NotNull(published.ETag);
            var me = await kit.Me(other.Slug, preview: world.Previews.Issue("test", g.Id, ClientGalleryAudience.Contact).Token);
            Assert.False(me.Preview);
            Assert.NotNull(me.Token);
        }

        [Fact]
        public async Task The_preview_head_is_the_gallery_as_it_would_be_published_for_a_good_token_and_nothing_for_any_other()
        {
            var g = await Arrange();
            await kit.SetStatus(g.Id, "draft");
            var token = world.Previews.Issue("test", g.Id, ClientGalleryAudience.Guest).Token;

            var head = (await kit.PreviewHead(token)).Head;
            Assert.Equal((g.Id, g.Slug, "draft", "Smith Wedding"), (head.GalleryId, head.Slug, head.Status, head.Title));

            var other = GalleryKit.For(host, world, Other);
            var none = await Assert.ThrowsAsync<NotFoundException>(() => kit.PreviewHead("not-a-token"));
            Assert.Equal(GetClientGalleryPreviewQueryHandler.NotValid, none.Message);
            foreach (var refused in new Func<Task>[]
            {
                // Another site, the same gallery id
                () => other.PreviewHead(token),
                () => other.PreviewHead(world.Previews.Issue("other", g.Id, ClientGalleryAudience.Guest).Token),
                () => kit.PreviewHead(world.Previews.Issue("other", g.Id, ClientGalleryAudience.Guest).Token),
                () => kit.PreviewHead(world.Previews.Issue("test", Guid.NewGuid(), ClientGalleryAudience.Guest).Token),
                () => kit.PreviewHead(null),
            })
            {
                Assert.Equal(GetClientGalleryPreviewQueryHandler.NotValid, (await Assert.ThrowsAsync<NotFoundException>(refused)).Message);
            }

            // Run out, or the gallery deleted
            world.Clock.Now = world.Clock.Now.AddMinutes(30);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.PreviewHead(token));
            world.Clock.Now = world.Clock.Now.AddMinutes(-1);
            await kit.Delete(g.Id);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.PreviewHead(token));
        }

        [Fact]
        public async Task Without_the_key_an_open_gallery_ignores_a_preview_header_rather_than_failing()
        {
            var g = await Arrange();
            var token = world.Previews.Issue("test", g.Id, ClientGalleryAudience.Contact).Token;
            world.Settings.VisitorTokenKey = null;

            var media = await kit.Media(g.Slug, preview: token);

            Assert.False(media.Preview);
            Assert.Equal([g.Everyone], media.List!.Media.Select(m => m.Id));
        }

        [Fact]
        public void Only_the_photo_list_and_me_take_a_preview_token_and_the_preview_request_checks_length_alone()
        {
            var takers = ClientGalleryDeliveryAccessTests.PublicRequests
                .Where(t => t.GetProperty("Preview") != null || t == typeof(GetClientGalleryPreviewQuery))
                .Select(t => t.Name).Order().ToList();
            Assert.Equal(["GetClientGalleryMediaQuery", "GetClientGalleryPreviewQuery", "VisitClientGalleryCommand"], takers);

            var validator = new GetClientGalleryPreviewQueryValidator();
            Assert.True(validator.Validate(new GetClientGalleryPreviewQuery(new string('a', 512))).IsValid);
            Assert.False(validator.Validate(new GetClientGalleryPreviewQuery(new string('a', 513))).IsValid);
            Assert.False(new GetClientGalleryMediaQueryValidator().Validate(new GetClientGalleryMediaQuery("smith", Preview: new string('a', 513))).IsValid);
            Assert.False(new VisitClientGalleryCommandValidator().Validate(new VisitClientGalleryCommand("smith", Preview: new string('a', 513))).IsValid);
        }
    }
}
