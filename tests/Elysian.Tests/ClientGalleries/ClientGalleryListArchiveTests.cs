using System.IO.Compression;
using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// The ZIP of a list of favorites, the visitor's own and the photographer's, and the set a photographer
    /// makes from a list. What each holds, when the one that is there is the answer, and that a visitor never
    /// gets another visitor's ZIP or the photographer's, by any id, cookie or emailed link, and no other
    /// gallery or site gets any of it.
    /// </summary>
    public sealed class ClientGalleryListArchiveTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };

        private readonly GalleryWorld world = new();
        private readonly TestHost host;
        private readonly GalleryKit kit;

        public ClientGalleryListArchiveTests()
        {
            host = new TestHost(clock: world.Clock);
            kit = GalleryKit.For(host, world);
            Address(kit, "smith.framenice.com");
        }

        public void Dispose() => host.Dispose();

        private static void Address(GalleryKit of, string hostName)
        {
            of.Context.TenantDomains.Add(new TenantDomain { Host = hostName, Kind = TenantDomainKinds.Subdomain, Status = TenantDomainStatuses.Active, IsPrimary = true });
            of.Context.SaveChanges();
        }

        private static ClientGalleryDownloadsModel NoPin(ClientGalleryDownloadsModel d) => d with { RequirePin = false };

        /// <summary>A published gallery with favorites on, downloads behind no PIN, and this many photos in its first set</summary>
        private async Task<(ClientGalleryDetailModel Gallery, List<Guid> Photos)> Open(int photos = 3, GalleryKit? of = null, string title = "Smith Wedding",
            Func<ClientGalleryDownloadsModel, ClientGalleryDownloadsModel>? downloads = null)
        {
            of ??= kit;
            var (gallery, first) = await of.Published(downloads ?? NoPin, title: title);
            var all = new List<ClientGalleryMedia> { first };
            for (var i = 2; i <= photos; i++)
            {
                all.Add(await of.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, $"DSC_{i:0000}.jpg"));
            }
            for (var i = 0; i < all.Count; i++)
            {
                world.Storage.Originals[all[i].OriginalBlobName] = [.. Enumerable.Range(0, 5000).Select(n => (byte)(n + i))];
            }
            return (await of.Get(gallery.Id), [.. all.Select(p => p.MediaId)]);
        }

        private async Task<string> Visitor(string slug, string email = "jo@example.com", string? name = "Jo", GalleryKit? on = null) =>
            (await (on ?? kit).Register(slug, email, name)).Token!;

        private async Task Build(GalleryKit? of = null)
        {
            await (of ?? kit).Drain("zip-part");
            await (of ?? kit).Drain("zip-finish");
        }

        private ClientGalleryArchive Row(Guid archiveId) => host.Context.ClientGalleryArchives.AsNoTracking().Single(a => a.ArchiveId == archiveId);

        private List<string> Names(Guid galleryId, Guid archiveId, string tenant = "test") =>
            [.. ClientGalleryZipManifest.FromBytes(world.Storage.Archives[ClientGalleryPaths.ArchiveManifest(tenant, galleryId, archiveId)].Content)
                .Parts.SelectMany(p => p.Files).Select(f => f.Name)];

        /// <summary>"{archiveId}.{token}" from the newest "download ready" email</summary>
        private (Guid ArchiveId, string LinkToken) Emailed()
        {
            var match = Regex.Match(world.Email.Sent[^1].TextBody, @"#archive=([0-9a-f-]{36})\.([A-Za-z0-9_-]+\.[A-Za-z0-9_-]+)");
            Assert.True(match.Success, "The email holds no download link");
            return (Guid.Parse(match.Groups[1].Value), match.Groups[2].Value);
        }

        private string Snapshot() => System.Text.Json.JsonSerializer.Serialize(new
        {
            Archives = host.Context.ClientGalleryArchives.AsNoTracking().OrderBy(a => a.ArchiveId).Select(a => new { a.ArchiveId, a.Status, a.ListId, a.ForOwner }).ToList(),
            Downloads = host.Context.ClientGalleryDownloads.AsNoTracking().Count(),
            Emails = host.Context.ClientGalleryEmails.AsNoTracking().Count(),
            Sets = host.Context.ClientGallerySets.AsNoTracking().OrderBy(s => s.SetId).Select(s => new { s.SetId, s.Name }).ToList(),
            Media = host.Context.ClientGalleryMedia.AsNoTracking().OrderBy(m => m.MediaId).Select(m => new { m.MediaId, m.SetId, m.SortOrder }).ToList(),
            Versions = host.Context.ClientGalleries.AsNoTracking().OrderBy(g => g.GalleryId).Select(g => g.ContentVersion).ToList(),
            Files = world.Storage.Archives.Keys.Where(k => k.StartsWith("test/", StringComparison.Ordinal)).Order().ToList(),
            Links = world.Storage.ArchiveLinks.Count(l => l.BlobName.StartsWith("test/", StringComparison.Ordinal)),
        });

        // ---- A visitor's ZIP of their own list

        [Fact]
        public async Task A_visitors_ZIP_of_their_list_holds_the_photos_they_may_download_in_the_gallerys_order_with_no_folders()
        {
            var (gallery, photos) = await Open(3);
            var party = await kit.AddSet(gallery.Id, "Party");
            var partyPhoto = await kit.AddReadyPhoto(gallery.Id, party.Id, "DSC_0042.jpg");
            var hidden = await kit.AddReadyPhoto(gallery.Id, party.Id, "hidden.jpg");
            var off = await kit.AddSet(gallery.Id, "Not for download");
            var offPhoto = await kit.AddReadyPhoto(gallery.Id, off.Id, "off.jpg");
            var command = await kit.Current(gallery.Id);
            await kit.Update(command with { Downloads = command.Downloads! with { SetsOff = [off.Id] } });
            var jo = await Visitor(gallery.Slug);

            // Chosen in another order than the gallery shows them, and one of them hidden afterwards
            var list = (await kit.Favorite(gallery.Slug, jo, add: [partyPhoto.MediaId, photos[2], photos[0], hidden.MediaId, offPhoto.MediaId])).List!;
            host.Context.ClientGalleryMedia.Single(m => m.MediaId == hidden.MediaId).IsHidden = true;
            await host.Context.SaveChangesAsync();

            var asked = await kit.ArchiveList(gallery.Slug, jo, list.Id);

            var archive = asked.Archive!;
            Assert.Equal((null, null), (asked.Reason, asked.Requires));
            Assert.Equal(("building", 1, 3, "jo@example.com"), (archive.Status, archive.Parts, archive.Photos, archive.EmailTo));
            var row = Row(archive.ArchiveId);
            Assert.Equal(("list", null, list.Id, list.Version, false, "Smith Wedding - My favorites", host.Context.ClientGalleries.Single().ContentVersion),
                (row.Scope, row.SetId, row.ListId!.Value, row.ListVersion!.Value, row.ForOwner, row.FileName, row.ContentVersion));
            Assert.Equal(world.Tokens.Read("test", jo)!.VisitorId, row.RequestedByVisitorId);

            // The gallery's order, not the order they were chosen in; no folders; a repeated name told apart.
            // Not the hidden photo, and not the one in a set that can't be downloaded.
            Assert.Equal(["DSC_0042.jpg", "DSC_0003.jpg", "DSC_0042 (2).jpg"], Names(gallery.Id, archive.ArchiveId));
            Assert.Equal("""{"kind":"list","size":"original","photos":3}""",
                host.Context.ClientGalleryActivities.Single(a => a.Kind == ClientGalleryActivityKinds.ZipRequested).Detail);
            Assert.Equal(("download-ready", "waiting", "jo@example.com"),
                host.Context.ClientGalleryEmails.Select(e => new { e.Kind, e.Status, e.ToEmail }).ToList().Select(e => (e.Kind, e.Status, e.ToEmail)).Single());

            await Build();

            Assert.Equal("ready", (await kit.ArchiveStatus(gallery.Slug, archive.ArchiveId, jo)).Archive!.Status);
            using (var zip = new ZipArchive(new MemoryStream(world.Storage.Archives[ClientGalleryPaths.ArchivePart("test", gallery.Id, archive.ArchiveId, 1)].Content), ZipArchiveMode.Read))
            {
                Assert.Equal(["DSC_0042.jpg", "DSC_0003.jpg", "DSC_0042 (2).jpg"], zip.Entries.Select(e => e.FullName));
            }

            // By the cookie: the links, and the download written down once as a list
            var links = (await kit.ArchiveLinks(gallery.Slug, archive.ArchiveId, token: jo)).Links!;
            Assert.Equal("Smith Wedding - My favorites.zip", Assert.Single(links.Parts).FileName);
            await kit.ArchiveLinks(gallery.Slug, archive.ArchiveId, token: jo);
            var download = host.Context.ClientGalleryDownloads.Single();
            Assert.Equal(("list", "original", archive.ArchiveId, null, "jo@example.com", 3), (download.Kind, download.Size, download.ArchiveId!.Value, download.SetId, download.Email, download.Photos));
            Assert.Equal("""{"kind":"list","size":"original","photos":3}""", host.Context.ClientGalleryActivities.Single(a => a.Kind == ClientGalleryActivityKinds.Downloaded).Detail);
            Assert.Equal("list", (await kit.DownloadLog(gallery.Id)).Downloads.Single().Kind);

            // By the emailed link, with no cookie
            var (emailedId, linkToken) = Emailed();
            Assert.Equal(("jo@example.com", archive.ArchiveId), (world.Email.Sent[^1].To, emailedId));
            Assert.NotNull((await kit.ArchiveLinks(gallery.Slug, archive.ArchiveId, linkToken)).Links);

            // The web size is another ZIP, of the JPEGs made for it
            var web = (await kit.ArchiveList(gallery.Slug, jo, list.Id, "web")).Archive!;
            Assert.NotEqual(archive.ArchiveId, web.ArchiveId);
            Assert.Equal("Smith Wedding - My favorites (web size)", Row(web.ArchiveId).FileName);
        }

        [Fact]
        public async Task The_ZIP_that_is_there_is_the_answer_until_the_lists_photos_or_the_gallerys_change()
        {
            var (gallery, photos) = await Open(3);
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [photos[0], photos[1]])).List!;

            var first = (await kit.ArchiveList(gallery.Slug, jo, list.Id)).Archive!;
            Assert.Equal(first.ArchiveId, (await kit.ArchiveList(gallery.Slug, jo, list.Id)).Archive!.ArchiveId);
            await Build();
            var again = (await kit.ArchiveList(gallery.Slug, jo, list.Id)).Archive!;
            Assert.Equal((first.ArchiveId, "ready"), (again.ArchiveId, again.Status));

            // A note and a new name change no photo: the same ZIP
            await kit.Note(gallery.Slug, jo, list.Id, photos[0], "Brighten");
            await kit.RenameList(gallery.Slug, jo, list.Id, "Album");
            Assert.Equal(first.ArchiveId, (await kit.ArchiveList(gallery.Slug, jo, list.Id)).Archive!.ArchiveId);
            Assert.Single(host.Context.ClientGalleryArchives);

            // One more photo: the ZIP made before is no longer handed out, by cookie or by the emailed link
            var (_, linkToken) = Emailed();
            await kit.Favorite(gallery.Slug, jo, list.Id, add: [photos[2]]);
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveStatus(gallery.Slug, first.ArchiveId, jo));
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveLinks(gallery.Slug, first.ArchiveId, token: jo));
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveLinks(gallery.Slug, first.ArchiveId, linkToken));
            Assert.Empty(world.Storage.ArchiveLinks);

            var second = (await kit.ArchiveList(gallery.Slug, jo, list.Id)).Archive!;
            Assert.NotEqual(first.ArchiveId, second.ArchiveId);
            Assert.Equal((3, "Smith Wedding - Album"), (second.Photos, Row(second.ArchiveId).FileName));
            await Build();
            Assert.NotNull((await kit.ArchiveLinks(gallery.Slug, second.ArchiveId, token: jo)).Links);

            // The gallery's photos change: again a new one
            await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, "late.jpg");
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveStatus(gallery.Slug, second.ArchiveId, jo));
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveLinks(gallery.Slug, second.ArchiveId, token: jo));
            Assert.NotEqual(second.ArchiveId, (await kit.ArchiveList(gallery.Slug, jo, list.Id)).Archive!.ArchiveId);
        }

        [Fact]
        public async Task A_list_ZIP_is_refused_as_favorites_are_and_then_as_a_gallery_ZIP_is()
        {
            var (gallery, photos) = await Open(2);
            var off = await kit.AddSet(gallery.Id, "Not for download");
            var offPhoto = await kit.AddReadyPhoto(gallery.Id, off.Id, "off.jpg");
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [photos[0]])).List!;
            var onlyOff = (await kit.NewList(gallery.Slug, jo, "Only off")).List!;
            await kit.Favorite(gallery.Slug, jo, onlyOff.Id, add: [offPhoto.MediaId]);
            var empty = (await kit.NewList(gallery.Slug, jo, "Empty")).List!;
            var downloads = (await kit.Current(gallery.Id)).Downloads!;

            async Task<string?> With(Func<ClientGalleryDownloadsModel, ClientGalleryDownloadsModel> change, Guid? listId = null, string? token = null, string size = "original")
            {
                await kit.Update(await kit.Current(gallery.Id) with { Downloads = change(downloads with { SetsOff = [off.Id] }) });
                return (await kit.ArchiveList(gallery.Slug, token ?? jo, listId ?? list.Id, size)).Reason;
            }

            Assert.Null(await With(d => d));
            Assert.Equal("off", await With(d => d with { Enabled = false }));
            Assert.Equal("off", await With(d => d with { Gallery = new ClientGalleryDownloadKind { Enabled = false } }));
            Assert.Equal("off", await With(d => d with { Gallery = new ClientGalleryDownloadKind { Sizes = ["web"] } }));
            Assert.Null(await With(d => d with { Gallery = new ClientGalleryDownloadKind { Sizes = ["web"] } }, size: "web"));
            Assert.Null(await With(d => d with { Photo = new ClientGalleryDownloadKind { Enabled = false } }));
            Assert.Equal("off", await With(d => d with { Limit = 5 }));
            Assert.Equal("contact", await With(d => d with { ContactsOnly = true }));

            // Nothing in it that can be downloaded: never "set-off", and never a ZIP of nothing
            Assert.Equal("off", await With(d => d, onlyOff.Id));
            Assert.Equal("off", await With(d => d, empty.Id));

            // Favorites come first: nobody without an address has a list, and with the switch off nobody reads one
            var stranger = (await kit.Me(gallery.Slug)).Token;
            Assert.Equal("email", (await kit.ArchiveList(gallery.Slug, stranger, list.Id)).Reason);
            Assert.Equal("email", (await kit.ArchiveList(gallery.Slug, null, list.Id)).Reason);
            await kit.SetFavorites(gallery.Id, f => f with { Enabled = false });
            Assert.Equal("off", (await kit.ArchiveList(gallery.Slug, jo, list.Id)).Reason);
            Assert.Equal("off", (await kit.ArchiveList(gallery.Slug, jo, Guid.NewGuid())).Reason);
            await kit.SetFavorites(gallery.Id, f => f with { ContactsOnly = true });
            Assert.Equal("contact", (await kit.ArchiveList(gallery.Slug, jo, list.Id)).Reason);

            // A sent, locked list can still be downloaded
            await kit.SetFavorites(gallery.Id);
            await kit.Submit(gallery.Slug, jo, list.Id);
            Assert.NotNull((await kit.ArchiveList(gallery.Slug, jo, list.Id)).Archive);

            // Closed: gone, like everything else
            await kit.SetStatus(gallery.Id, "archived");
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveList(gallery.Slug, jo, list.Id));
        }

        [Fact]
        public void Asking_for_a_list_ZIP_takes_only_the_right_shape_and_prints_nothing()
        {
            var validator = new RequestClientGalleryArchiveCommandValidator();
            var id = Guid.NewGuid();

            Assert.True(validator.Validate(new RequestClientGalleryArchiveCommand("smith", "list", null, "original", null, id)).IsValid);
            Assert.True(validator.Validate(new RequestClientGalleryArchiveCommand("smith", "gallery", null, "web")).IsValid);
            Assert.False(validator.Validate(new RequestClientGalleryArchiveCommand("smith", "list", null, "original")).IsValid);
            Assert.False(validator.Validate(new RequestClientGalleryArchiveCommand("smith", "list", id, "original", null, Guid.Empty)).IsValid);
            Assert.False(validator.Validate(new RequestClientGalleryArchiveCommand("smith", "lists", null, "original", null, id)).IsValid);
            Assert.False(validator.Validate(new RequestClientGalleryArchiveCommand("smith", "list", null, "huge", null, id)).IsValid);

            Assert.Equal("RequestClientGalleryArchiveCommand", new RequestClientGalleryArchiveCommand("smith", "list", null, "original", "s3cr3t", id).ToString());

            Assert.True(new RequestClientGalleryListArchiveCommandValidator().Validate(new RequestClientGalleryListArchiveCommand(id, id, "web")).IsValid);
            Assert.False(new RequestClientGalleryListArchiveCommandValidator().Validate(new RequestClientGalleryListArchiveCommand(id, id, "huge")).IsValid);
            Assert.False(new RequestClientGalleryListArchiveCommandValidator().Validate(new RequestClientGalleryListArchiveCommand(id, id, null)).IsValid);
            Assert.True(new CreateClientGallerySetFromListCommandValidator().Validate(new CreateClientGallerySetFromListCommand(id, id, "Album")).IsValid);
            Assert.False(new CreateClientGallerySetFromListCommandValidator().Validate(new CreateClientGallerySetFromListCommand(id, id, "  ")).IsValid);
            Assert.False(new CreateClientGallerySetFromListCommandValidator().Validate(new CreateClientGallerySetFromListCommand(id, id, new string('x', 121))).IsValid);
        }

        // ---- One visitor and another

        [Fact]
        public async Task A_visitor_gets_no_ZIP_and_no_links_of_another_visitors_list_by_id_cookie_or_emailed_link()
        {
            world.Settings.MaxArchivesBuilding = 5;
            var (gallery, photos) = await Open(3);
            var (second, secondPhotos) = await Open(1, title: "Jones Wedding");
            var jo = await Visitor(gallery.Slug);
            var sam = await Visitor(gallery.Slug, "sam@example.com", "Sam");
            var josList = (await kit.Favorite(gallery.Slug, jo, add: [photos[0], photos[1]])).List!;
            var samsList = (await kit.Favorite(gallery.Slug, sam, add: [photos[2]])).List!;
            var elsewhere = await Visitor(second.Slug);
            var listElsewhere = (await kit.Favorite(second.Slug, elsewhere, add: secondPhotos)).List!;

            var jos = (await kit.ArchiveList(gallery.Slug, jo, josList.Id)).Archive!;
            var sams = (await kit.ArchiveList(gallery.Slug, sam, samsList.Id)).Archive!;
            var whole = (await kit.Archive(gallery.Slug, token: sam)).Archive!;
            await Build();
            var samsLink = world.Email.Sent.Select((_, i) => i).Select(i =>
            {
                var match = Regex.Match(world.Email.Sent[i].TextBody, @"#archive=([0-9a-f-]{36})\.([A-Za-z0-9_-]+\.[A-Za-z0-9_-]+)");
                return (To: world.Email.Sent[i].To, ArchiveId: Guid.Parse(match.Groups[1].Value), Token: match.Groups[2].Value);
            }).ToList();
            var samsListLink = samsLink.Single(l => l.ArchiveId == sams.ArchiveId).Token;
            var samsGalleryLink = samsLink.Single(l => l.ArchiveId == whole.ArchiveId).Token;
            var josLink = samsLink.Single(l => l.ArchiveId == jos.ArchiveId).Token;
            Assert.Equal(["jo@example.com", "sam@example.com", "sam@example.com"], samsLink.Select(l => l.To).Order());
            var before = Snapshot();

            // Sam, with a real id of Jo's: the same answer as an id that does not exist
            var missing = await Assert.ThrowsAsync<NotFoundException>(() => kit.ArchiveList(gallery.Slug, sam, Guid.NewGuid()));
            var refused = new Func<Task>[]
            {
                // Jo's list, and a list of another gallery of the same site
                () => kit.ArchiveList(gallery.Slug, sam, josList.Id),
                () => kit.ArchiveList(gallery.Slug, sam, josList.Id, "web"),
                () => kit.ArchiveList(gallery.Slug, sam, listElsewhere.Id),
                () => kit.ArchiveList(gallery.Slug, jo, listElsewhere.Id),
            };
            foreach (var request in refused)
            {
                Assert.Equal(missing.Message, (await Assert.ThrowsAsync<NotFoundException>(request)).Message);
            }

            var noArchive = await Assert.ThrowsAsync<NotFoundException>(() => kit.ArchiveStatus(gallery.Slug, Guid.NewGuid(), sam));
            var hidden = new Func<Task>[]
            {
                // Jo's ZIP by Sam's cookie, and with no cookie at all
                () => kit.ArchiveStatus(gallery.Slug, jos.ArchiveId, sam),
                () => kit.ArchiveStatus(gallery.Slug, jos.ArchiveId),
                () => kit.ArchiveLinks(gallery.Slug, jos.ArchiveId, token: sam),
                () => kit.ArchiveLinks(gallery.Slug, jos.ArchiveId),
                // By a link emailed to Sam: for Sam's own list, and for the whole gallery
                () => kit.ArchiveLinks(gallery.Slug, jos.ArchiveId, samsListLink),
                () => kit.ArchiveLinks(gallery.Slug, jos.ArchiveId, samsGalleryLink),
                // Jo's own link opens Jo's ZIP and no other
                () => kit.ArchiveLinks(gallery.Slug, sams.ArchiveId, josLink),
                // Through another gallery of the same site
                () => kit.ArchiveStatus(second.Slug, jos.ArchiveId, elsewhere),
                () => kit.ArchiveLinks(second.Slug, jos.ArchiveId, token: elsewhere),
                () => kit.ArchiveLinks(second.Slug, jos.ArchiveId, josLink),
            };
            foreach (var request in hidden)
            {
                Assert.Equal(noArchive.Message, (await Assert.ThrowsAsync<NotFoundException>(request)).Message);
            }
            Assert.Equal(before, Snapshot());

            // A link signed for Sam but altered to name Jo's ZIP reads as nothing
            await Assert.ThrowsAsync<NotFoundException>(() => kit.ArchiveLinks(gallery.Slug, jos.ArchiveId, samsListLink + "x"));
            Assert.Equal(before, Snapshot());

            // A visitor who moves to another address leaves the first address's lists, and their ZIPs, behind
            var moved = (await kit.Register(gallery.Slug, "jo.other@example.com", "Jo", jo)).Token!;
            await Assert.ThrowsAsync<NotFoundException>(() => kit.ArchiveList(gallery.Slug, moved, josList.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.ArchiveStatus(gallery.Slug, jos.ArchiveId, moved));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.ArchiveLinks(gallery.Slug, jos.ArchiveId, token: moved));

            // Each still has their own, and the gallery's ZIP is anyone's who may download
            Assert.Single((await kit.ArchiveLinks(gallery.Slug, jos.ArchiveId, token: jo)).Links!.Parts);
            Assert.Single((await kit.ArchiveLinks(gallery.Slug, jos.ArchiveId, josLink)).Links!.Parts);
            Assert.Single((await kit.ArchiveLinks(gallery.Slug, sams.ArchiveId, token: sam)).Links!.Parts);
            Assert.Single((await kit.ArchiveLinks(gallery.Slug, whole.ArchiveId, token: jo)).Links!.Parts);
            Assert.Equal(new[] { jos.ArchiveId, sams.ArchiveId, whole.ArchiveId }.Order(),
                host.Context.ClientGalleryDownloads.Select(d => d.ArchiveId!.Value).ToList().Distinct().Order());
        }

        // ---- The photographer's ZIP of a list

        [Fact]
        public async Task The_photographers_ZIP_holds_every_ready_photo_of_the_list_whatever_downloads_say_and_emails_nobody()
        {
            var (gallery, photos) = await Open(3, downloads: d => d with { Enabled = false });
            var party = await kit.AddSet(gallery.Id, "Party");
            var hidden = await kit.AddReadyPhoto(gallery.Id, party.Id, "hidden.jpg");
            var draft = await kit.AddReadyPhoto(gallery.Id, party.Id, "draft.jpg");
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [draft.MediaId, hidden.MediaId, photos[1], photos[0]])).List!;
            var pending = (await kit.Uploads(gallery.Id, gallery.Sets[0].Id, new ClientGalleryUploadFile("pending.jpg", 5000))).Uploads.Single().MediaId;
            host.Context.ClientGalleryFavorites.Add(new ClientGalleryFavorite { GalleryId = gallery.Id, ListId = list.Id, MediaId = pending });
            host.Context.ClientGalleryMedia.Single(m => m.MediaId == hidden.MediaId).IsHidden = true;
            await host.Context.SaveChangesAsync();
            await kit.UpdateSet(gallery.Id, party.Id, "Party", visibility: "hidden");
            var emails = world.Email.Sent.Count;

            // Downloads are off for visitors
            Assert.Equal("off", (await kit.ArchiveList(gallery.Slug, jo, list.Id)).Reason);

            var asked = await kit.ListArchive(gallery.Id, list.Id);

            var archive = asked.Archive!;
            Assert.Equal((null, null, "building", 4, null), (asked.Reason, asked.Requires, archive.Status, archive.Photos, archive.EmailTo));
            var row = Row(archive.ArchiveId);
            Assert.Equal(("list", list.Id, list.Version, true, null, "Smith Wedding - My favorites"),
                (row.Scope, row.ListId!.Value, row.ListVersion!.Value, row.ForOwner, row.RequestedByVisitorId, row.FileName));
            // The gallery's order across every set, the hidden photo and the hidden set's included; not the one still uploading
            Assert.Equal(["DSC_0042.jpg", "DSC_0002.jpg", "hidden.jpg", "draft.jpg"], Names(gallery.Id, archive.ArchiveId));

            var early = await kit.OwnerArchiveLinks(gallery.Id, archive.ArchiveId);
            Assert.Equal((null, "building"), (early.Links, early.Status));
            Assert.Equal(archive.ArchiveId, (await kit.ListArchive(gallery.Id, list.Id)).Archive!.ArchiveId);

            await Build();

            var ready = await kit.OwnerArchive(gallery.Id, archive.ArchiveId);
            Assert.Equal(("ready", 1, 1, 4), (ready.Status, ready.Parts, ready.PartsDone, ready.Photos));
            Assert.Equal("ready", (await kit.ListArchive(gallery.Id, list.Id)).Archive!.Status);
            var links = (await kit.OwnerArchiveLinks(gallery.Id, archive.ArchiveId)).Links!;
            Assert.Equal(world.Clock.Now.AddHours(24), links.ExpiresAt);
            Assert.Equal(("Smith Wedding - My favorites.zip", $"https://storage.example.com/gallery-archives/test/{gallery.Id:D}/{archive.ArchiveId:D}/part-1.zip?sig=read"),
                (links.Parts.Single().FileName, links.Parts.Single().Url));

            // No email, no "your download is ready" row, no line in the visitors' download log or the feed
            Assert.Equal(emails, world.Email.Sent.Count);
            Assert.Empty(host.Context.ClientGalleryEmails.Where(e => e.Kind == ClientGalleryEmailKinds.DownloadReady));
            Assert.Empty(host.Context.ClientGalleryDownloads);
            Assert.Empty(host.Context.ClientGalleryActivities.Where(a => a.Kind == ClientGalleryActivityKinds.ZipRequested || a.Kind == ClientGalleryActivityKinds.Downloaded));
            Assert.Equal(ClientGalleryArchiveJobs.ForOwner, await kit.ArchiveJobs.FinishAsync(gallery.Id, archive.ArchiveId, default));

            // The web size is another ZIP
            Assert.NotEqual(archive.ArchiveId, (await kit.ListArchive(gallery.Id, list.Id, "web")).Archive!.ArchiveId);

            // A list with nothing ready in it
            var empty = (await kit.NewList(gallery.Slug, jo, "Empty")).List!;
            var nothing = await kit.ListArchive(gallery.Id, empty.Id);
            Assert.Equal((null, "empty"), (nothing.Archive, nothing.Reason));

            // The night clears it away with the rest
            world.Clock.Now = world.Clock.Now.AddDays(8);
            await kit.Nightly();
            Assert.Empty(host.Context.ClientGalleryArchives);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.OwnerArchive(gallery.Id, archive.ArchiveId));
        }

        [Fact]
        public async Task The_photographers_ZIP_and_a_visitors_are_never_the_answer_for_each_other_and_no_public_request_finds_the_photographers()
        {
            var (gallery, photos) = await Open(2);
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: photos)).List!;

            var owners = (await kit.ListArchive(gallery.Id, list.Id)).Archive!;
            var visitors = (await kit.ArchiveList(gallery.Slug, jo, list.Id)).Archive!;
            Assert.NotEqual(owners.ArchiveId, visitors.ArchiveId);
            await Build();
            Assert.Equal(owners.ArchiveId, (await kit.ListArchive(gallery.Id, list.Id)).Archive!.ArchiveId);
            Assert.Equal(visitors.ArchiveId, (await kit.ArchiveList(gallery.Slug, jo, list.Id)).Archive!.ArchiveId);
            Assert.Equal(2, host.Context.ClientGalleryArchives.Count());
            var (_, linkToken) = Emailed();

            // The photographer's, asked for by the visitor whose list it is: not found, by cookie or by their emailed link
            var noArchive = await Assert.ThrowsAsync<NotFoundException>(() => kit.ArchiveStatus(gallery.Slug, Guid.NewGuid(), jo));
            var links = world.Storage.ArchiveLinks.Count;
            foreach (var request in new Func<Task>[]
            {
                () => kit.ArchiveStatus(gallery.Slug, owners.ArchiveId, jo),
                () => kit.ArchiveStatus(gallery.Slug, owners.ArchiveId),
                () => kit.ArchiveLinks(gallery.Slug, owners.ArchiveId, token: jo),
                () => kit.ArchiveLinks(gallery.Slug, owners.ArchiveId),
                () => kit.ArchiveLinks(gallery.Slug, owners.ArchiveId, linkToken),
            })
            {
                Assert.Equal(noArchive.Message, (await Assert.ThrowsAsync<NotFoundException>(request)).Message);
            }
            Assert.Equal(links, world.Storage.ArchiveLinks.Count);
            Assert.Empty(host.Context.ClientGalleryDownloads);

            // A visitor's, asked for in the admin app: not found there
            await Assert.ThrowsAsync<NotFoundException>(() => kit.OwnerArchive(gallery.Id, visitors.ArchiveId));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.OwnerArchiveLinks(gallery.Id, visitors.ArchiveId));
            var whole = (await kit.Archive(gallery.Slug, token: jo)).Archive!;
            await Assert.ThrowsAsync<NotFoundException>(() => kit.OwnerArchive(gallery.Id, whole.ArchiveId));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.OwnerArchiveLinks(gallery.Id, whole.ArchiveId));
            Assert.Equal(links, world.Storage.ArchiveLinks.Count);

            // The list changes: the photographer's is no longer handed out, and asking makes a new one
            await kit.Favorite(gallery.Slug, jo, list.Id, remove: [photos[1]]);
            await Assert.ThrowsAsync<GoneException>(() => kit.OwnerArchiveLinks(gallery.Id, owners.ArchiveId));
            Assert.Equal("ready", (await kit.OwnerArchive(gallery.Id, owners.ArchiveId)).Status);
            var next = (await kit.ListArchive(gallery.Id, list.Id)).Archive!;
            Assert.NotEqual(owners.ArchiveId, next.ArchiveId);
            Assert.Equal(1, next.Photos);

            // The list deleted: gone
            await Build();
            await kit.DeleteList(gallery.Id, list.Id);
            await Assert.ThrowsAsync<GoneException>(() => kit.OwnerArchiveLinks(gallery.Id, next.ArchiveId));
        }

        [Fact]
        public async Task The_photographers_ZIPs_count_towards_how_many_a_gallery_makes_at_once()
        {
            world.Settings.MaxArchivesBuilding = 1;
            var (gallery, photos) = await Open(2);
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: photos)).List!;

            Assert.NotNull((await kit.ListArchive(gallery.Id, list.Id)).Archive);
            var busy = await kit.ListArchive(gallery.Id, list.Id, "web");
            Assert.Equal((null, "busy", world.Clock.Now.AddMinutes(2)), (busy.Archive, busy.Reason, busy.RetryAt));
            Assert.Equal("busy", (await kit.ArchiveList(gallery.Slug, jo, list.Id)).Reason);

            await Build();
            Assert.NotNull((await kit.ListArchive(gallery.Id, list.Id, "web")).Archive);
        }

        // ---- A set from a list

        [Fact]
        public async Task Making_a_set_from_a_list_moves_its_photos_in_order_and_ZIPs_made_before_are_no_longer_handed_out()
        {
            world.Settings.MaxArchivesBuilding = 5;
            var (gallery, photos) = await Open(3);
            var party = await kit.AddSet(gallery.Id, "Party");
            var partyPhoto = await kit.AddReadyPhoto(gallery.Id, party.Id, "party.jpg");
            var hidden = await kit.AddReadyPhoto(gallery.Id, party.Id, "hidden.jpg");
            var cover = await kit.Update(await kit.Current(gallery.Id) with { CoverMediaId = photos[0] });
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [hidden.MediaId, partyPhoto.MediaId, photos[2], photos[0]])).List!;
            await kit.Note(gallery.Slug, jo, list.Id, photos[0], "Brighten");
            host.Context.ClientGalleryMedia.Single(m => m.MediaId == hidden.MediaId).IsHidden = true;
            await host.Context.SaveChangesAsync();

            var whole = (await kit.Archive(gallery.Slug, token: jo)).Archive!;
            var ofSet = (await kit.Archive(gallery.Slug, "set", party.Id, token: jo)).Archive!;
            var ofList = (await kit.ArchiveList(gallery.Slug, jo, list.Id)).Archive!;
            var owners = (await kit.ListArchive(gallery.Id, list.Id)).Archive!;
            await Build();
            var row = host.Context.ClientGalleries.AsNoTracking().Single(g => g.GalleryId == gallery.Id);
            var mediaBefore = await kit.Media(gallery.Slug, jo);

            var made = await kit.SetFromList(gallery.Id, list.Id, "  Album picks ");

            Assert.Equal(4, made.Moved);
            Assert.Equal(("Album picks", "public", true, 4), (made.Set.Name, made.Set.Visibility, made.Set.CanDownload, made.Set.Photos));

            // Last in the gallery; the sets they left are kept
            var after = await kit.Get(gallery.Id);
            Assert.Equal([gallery.Sets[0].Id, party.Id, made.Set.Id], after.Sets.Select(s => s.Id));
            Assert.Equal([1, 0, 4], after.Sets.Select(s => s.Photos));

            // In the order the gallery showed them, hidden one and all
            var moved = host.Context.ClientGalleryMedia.AsNoTracking().Where(m => m.SetId == made.Set.Id).OrderBy(m => m.SortOrder).Select(m => m.MediaId).ToList();
            Assert.Equal([photos[0], photos[2], partyPhoto.MediaId, hidden.MediaId], moved);

            // The content version goes up once; nothing the edge draws and nobody's token moves; the cover stays
            var now = host.Context.ClientGalleries.AsNoTracking().Single(g => g.GalleryId == gallery.Id);
            Assert.Equal((row.ContentVersion + 1, row.HeadVersion, row.AccessVersion, photos[0]), (now.ContentVersion, now.HeadVersion, now.AccessVersion, now.CoverMediaId!.Value));
            Assert.Equal(cover.Cover!.Base, after.Cover!.Base);

            // Visitors are listed the same photos afresh, in the new set
            var media = await kit.Media(gallery.Slug, jo);
            Assert.NotEqual(mediaBefore.ETag, media.ETag);
            Assert.Equal(mediaBefore.List!.Media.Select(m => m.Id).Order(), media.List!.Media.Select(m => m.Id).Order());
            Assert.Equal(["Album picks"], media.List.Sets.Where(s => s.Id == made.Set.Id).Select(s => s.Name));

            // The list is untouched: it holds photos, not sets
            var lists = (await kit.Favorites(gallery.Slug, jo)).Favorites!.Lists.Single();
            Assert.Equal((list.Id, list.Version, 3, "Brighten"), (lists.Id, lists.Version, lists.Count, lists.Notes![photos[0]]));
            Assert.Equal(4, (await kit.List(gallery.Id, list.Id)).Photos.Count);

            // Every ZIP made before, of the gallery, a set or the list, is no longer handed out
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveLinks(gallery.Slug, whole.ArchiveId, token: jo));
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveLinks(gallery.Slug, ofSet.ArchiveId, token: jo));
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveLinks(gallery.Slug, ofList.ArchiveId, token: jo));
            await Assert.ThrowsAsync<GoneException>(() => kit.ArchiveStatus(gallery.Slug, ofList.ArchiveId, jo));
            await Assert.ThrowsAsync<GoneException>(() => kit.OwnerArchiveLinks(gallery.Id, owners.ArchiveId));

            // And asking again makes a new one: the gallery's now has the new set's folder
            var again = (await kit.Archive(gallery.Slug, token: jo)).Archive!;
            Assert.NotEqual(whole.ArchiveId, again.ArchiveId);
            Assert.Equal(["Highlights/DSC_0002.jpg", "Album picks/DSC_0042.jpg", "Album picks/DSC_0003.jpg", "Album picks/party.jpg"], Names(gallery.Id, again.ArchiveId));
            Assert.NotEqual(ofList.ArchiveId, (await kit.ArchiveList(gallery.Slug, jo, list.Id)).Archive!.ArchiveId);
            Assert.NotEqual(owners.ArchiveId, (await kit.ListArchive(gallery.Id, list.Id)).Archive!.ArchiveId);
        }

        [Fact]
        public async Task A_set_from_an_empty_list_is_refused_and_a_second_press_makes_a_second_set_of_the_same_name()
        {
            var (gallery, photos) = await Open(2);
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: [photos[1]])).List!;
            var empty = (await kit.NewList(gallery.Slug, jo, "Empty")).List!;
            var version = host.Context.ClientGalleries.AsNoTracking().Single().ContentVersion;

            var refused = await Assert.ThrowsAsync<ConflictException>(() => kit.SetFromList(gallery.Id, empty.Id, "Album"));
            Assert.Equal(CreateClientGallerySetFromListCommandHandler.NothingToMove, refused.Message);
            Assert.Single((await kit.Get(gallery.Id)).Sets);
            Assert.Equal(version, host.Context.ClientGalleries.AsNoTracking().Single().ContentVersion);

            // A name another set has is allowed, here as anywhere else
            var first = await kit.SetFromList(gallery.Id, list.Id, gallery.Sets[0].Name);
            var second = await kit.SetFromList(gallery.Id, list.Id, gallery.Sets[0].Name);

            Assert.NotEqual(first.Set.Id, second.Set.Id);
            Assert.Equal((1, 1), (first.Moved, second.Moved));
            var sets = (await kit.Get(gallery.Id)).Sets;
            Assert.Equal([gallery.Sets[0].Id, first.Set.Id, second.Set.Id], sets.Select(s => s.Id));
            Assert.Equal([1, 0, 1], sets.Select(s => s.Photos));
            Assert.Equal(version + 2, host.Context.ClientGalleries.AsNoTracking().Single().ContentVersion);

            // A photo deleted since leaves nothing to move
            await kit.DeleteMedia(gallery.Id, photos[1]);
            await Assert.ThrowsAsync<ConflictException>(() => kit.SetFromList(gallery.Id, list.Id, "Album"));
        }

        // ---- One site and another

        [Fact]
        public async Task Another_site_can_ask_for_read_or_download_no_ZIP_of_a_list_and_can_make_no_set_from_one()
        {
            var (gallery, photos) = await Open(2);
            var (second, _) = await Open(1, title: "Jones Wedding");
            var jo = await Visitor(gallery.Slug);
            var list = (await kit.Favorite(gallery.Slug, jo, add: photos)).List!;
            var visitors = (await kit.ArchiveList(gallery.Slug, jo, list.Id)).Archive!;
            var owners = (await kit.ListArchive(gallery.Id, list.Id)).Archive!;
            await Build();
            var (_, linkToken) = Emailed();
            var before = Snapshot();

            var other = GalleryKit.For(host, world, Other);
            Address(other, "other.framenice.com");

            // The slug does not exist there
            await Assert.ThrowsAsync<NotFoundException>(() => other.ArchiveList(gallery.Slug, jo, list.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => other.ArchiveStatus(gallery.Slug, visitors.ArchiveId, jo));
            await Assert.ThrowsAsync<NotFoundException>(() => other.ArchiveLinks(gallery.Slug, visitors.ArchiveId, token: jo));
            await Assert.ThrowsAsync<NotFoundException>(() => other.ArchiveLinks(gallery.Slug, visitors.ArchiveId, linkToken));

            // The same slug on the other site, with a visitor and a list of its own
            var (theirs, theirPhotos) = await Open(1, other);
            await other.Update(await other.Current(theirs.Id) with { Slug = gallery.Slug });
            var there = await Visitor(gallery.Slug, on: other);
            var theirList = (await other.Favorite(gallery.Slug, there, add: theirPhotos)).List!;

            // The first site's token proves nothing there; its own visitor finds none of the first site's by id
            Assert.Equal("email", (await other.ArchiveList(gallery.Slug, jo, list.Id)).Reason);
            await Assert.ThrowsAsync<NotFoundException>(() => other.ArchiveList(gallery.Slug, there, list.Id));
            foreach (var archiveId in new[] { visitors.ArchiveId, owners.ArchiveId })
            {
                await Assert.ThrowsAsync<NotFoundException>(() => other.ArchiveStatus(gallery.Slug, archiveId, there));
                await Assert.ThrowsAsync<NotFoundException>(() => other.ArchiveLinks(gallery.Slug, archiveId, token: there));
                await Assert.ThrowsAsync<NotFoundException>(() => other.ArchiveLinks(gallery.Slug, archiveId, linkToken));
            }

            // The admin requests: the first site's gallery id there; its own gallery with the first site's
            // ids; and, on the first site, another gallery of its own
            foreach (var (site, id) in new[] { (other, gallery.Id), (other, theirs.Id), (kit, second.Id) })
            {
                var requests = new Func<Task>[]
                {
                    () => site.ListArchive(id, list.Id),
                    () => site.OwnerArchive(id, owners.ArchiveId),
                    () => site.OwnerArchiveLinks(id, owners.ArchiveId),
                    () => site.OwnerArchive(id, visitors.ArchiveId),
                    () => site.SetFromList(id, list.Id, "Taken"),
                };
                foreach (var request in requests)
                {
                    await Assert.ThrowsAsync<NotFoundException>(request);
                }
            }
            Assert.Equal(before, Snapshot());

            // What the other site makes is its own, in its own folder, and the first site's is as it was
            var made = (await other.ArchiveList(gallery.Slug, there, theirList.Id)).Archive!;
            var madeForOwner = (await other.ListArchive(theirs.Id, theirList.Id)).Archive!;
            await Build(other);
            Assert.All(world.Storage.Archives.Keys.Where(k => k.Contains(made.ArchiveId.ToString("D")) || k.Contains(madeForOwner.ArchiveId.ToString("D"))),
                k => Assert.StartsWith($"other/{theirs.Id:D}/", k));
            Assert.NotNull((await other.OwnerArchiveLinks(theirs.Id, madeForOwner.ArchiveId)).Links);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.OwnerArchive(gallery.Id, madeForOwner.ArchiveId));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.ArchiveStatus(gallery.Slug, made.ArchiveId, jo));
            var set = await other.SetFromList(theirs.Id, theirList.Id, "Theirs");
            Assert.Equal(1, set.Moved);
            Assert.Equal(before, Snapshot());
            Assert.Equal(2, host.Context.ClientGalleryArchives.Count());
            Assert.Equal(2, other.Context.ClientGalleryArchives.Count());
        }
    }
}
