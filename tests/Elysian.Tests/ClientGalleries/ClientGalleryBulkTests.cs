using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// Bulk actions on galleries and bulk create: every id checked before anything changes, the one-save
    /// actions all at once, archive and delete one by one, and never a touch on another site's galleries
    /// </summary>
    public sealed class ClientGalleryBulkTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };

        private readonly TestHost host = new();
        private readonly GalleryWorld world = new();
        private readonly GalleryKit kit;

        public ClientGalleryBulkTests()
        {
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        private ClientGallery Row(Guid id) => host.Context.ClientGalleries.Single(g => g.GalleryId == id);

        [Fact]
        public async Task Star_stars_every_named_gallery_in_one_save_and_says_how_many_changed()
        {
            var a = await kit.Create("A");
            var b = await kit.Create("B");
            var c = await kit.Create("C");
            await kit.Star(a.Id);

            Assert.Equal(1, (await kit.Bulk([a.Id, b.Id], ClientGalleryBulkActions.Star, starred: true)).Changed);
            Assert.True(Row(a.Id).IsStarred);
            Assert.True(Row(b.Id).IsStarred);
            Assert.False(Row(c.Id).IsStarred);

            Assert.Equal(2, (await kit.Bulk([a.Id, b.Id, c.Id], " STAR ", starred: false)).Changed);
            Assert.Empty(world.Queue.Sent);
        }

        [Fact]
        public async Task Folder_moves_galleries_in_and_out_and_queues_the_page_of_every_folder_touched()
        {
            var one = await kit.CreateFolder("One");
            var two = await kit.CreateFolder("Two");
            var a = (await kit.Published(title: "A")).Gallery;
            var b = await kit.Create("B");
            world.Queue.Sent.Clear();

            Assert.Equal(2, (await kit.Bulk([a.Id, b.Id], "folder", folderId: one.Id)).Changed);
            Assert.Equal([one.Id], world.Queue.Of(ClientGalleryJobNames.PublishFolder).Select(m => m.FolderId!.Value));
            world.Queue.Sent.Clear();

            Assert.Equal(1, (await kit.Bulk([a.Id], "folder", folderId: two.Id)).Changed);
            Assert.Equal(new[] { one.Id, two.Id }.Order(), world.Queue.Of(ClientGalleryJobNames.PublishFolder).Select(m => m.FolderId!.Value).Order());
            Assert.Equal((two.Id, one.Id), (Row(a.Id).FolderId!.Value, Row(b.Id).FolderId!.Value));
            world.Queue.Sent.Clear();

            // Null is no folder
            Assert.Equal(2, (await kit.Bulk([a.Id, b.Id], "folder", folderId: null)).Changed);
            Assert.Null(Row(a.Id).FolderId);
            Assert.Null(Row(b.Id).FolderId);
            Assert.Equal(new[] { one.Id, two.Id }.Order(), world.Queue.Of(ClientGalleryJobNames.PublishFolder).Select(m => m.FolderId!.Value).Order());

            // A folder the site does not have changes nothing
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Bulk([a.Id], "folder", folderId: Guid.NewGuid()));
            Assert.Null(Row(a.Id).FolderId);
        }

        [Fact]
        public async Task Expiry_sets_each_date_moves_each_head_on_and_publishes_the_ones_visitors_can_reach()
        {
            var published = (await kit.Published(title: "Published")).Gallery;
            var draft = await kit.Create("Draft");
            var date = world.Clock.Now.AddDays(10);
            var versions = (Row(published.Id).HeadVersion, Row(draft.Id).HeadVersion);
            var head = world.Edge.Values[$"gallery:test:{published.Slug}"];

            Assert.Equal(2, (await kit.Bulk([published.Id, draft.Id], "expiry", expiresAt: date)).Changed);

            Assert.Equal((date, date), (Row(published.Id).ExpiresAt!.Value, Row(draft.Id).ExpiresAt!.Value));
            Assert.Equal((versions.Item1 + 1, versions.Item2 + 1), (Row(published.Id).HeadVersion, Row(draft.Id).HeadVersion));
            Assert.NotEqual(head, world.Edge.Values[$"gallery:test:{published.Slug}"]);
            Assert.False(world.Edge.Values.ContainsKey($"gallery:test:{draft.Slug}"));

            // Null is never; one already so is not counted
            Assert.Equal(2, (await kit.Bulk([published.Id, draft.Id], "expiry", expiresAt: null)).Changed);
            Assert.Equal(0, (await kit.Bulk([published.Id, draft.Id], "expiry", expiresAt: null)).Changed);
            Assert.Null(Row(published.Id).ExpiresAt);
        }

        [Fact]
        public async Task Archive_goes_through_the_status_path_for_each_gallery()
        {
            var a = (await kit.Published(title: "A")).Gallery;
            var b = (await kit.Published(title: "B")).Gallery;
            var archived = (await kit.Published(title: "Already")).Gallery;
            await kit.SetStatus(archived.Id, "archived");

            Assert.Equal(2, (await kit.Bulk([a.Id, b.Id, archived.Id], "archive")).Changed);

            Assert.All(new[] { a.Id, b.Id, archived.Id }, id => Assert.Equal(ClientGalleryStatus.Archived, Row(id).Status));
            Assert.Contains("archived", world.Edge.Values[$"gallery:test:{a.Slug}"]);
        }

        [Fact]
        public async Task Delete_goes_through_the_delete_path_for_each_gallery()
        {
            var folder = await kit.CreateFolder();
            var a = (await kit.Published(title: "A")).Gallery;
            var b = await kit.Create("B");
            await kit.Bulk([a.Id], "folder", folderId: folder.Id);
            world.Queue.Sent.Clear();

            Assert.Equal(2, (await kit.BulkDelete([a.Id, b.Id])).Changed);

            Assert.Empty(host.Context.ClientGalleries);
            Assert.False(world.Edge.Values.ContainsKey($"gallery:test:{a.Slug}"));
            Assert.Equal(new[] { a.Id, b.Id }.Order(), world.Queue.Of(ClientGalleryJobNames.DeleteGallery).Select(m => m.GalleryId).Order());
            Assert.Equal(folder.Id, Assert.Single(world.Queue.Of(ClientGalleryJobNames.PublishFolder)).FolderId);
        }

        [Fact]
        public async Task A_bulk_that_fails_part_way_leaves_the_earlier_ones_done_and_says_how_many_and_pressing_again_does_the_rest()
        {
            var a = (await kit.Published(title: "A")).Gallery;
            var b = (await kit.Published(title: "B")).Gallery;
            var c = (await kit.Published(title: "C")).Gallery;
            world.Edge.BrokenKeys.Add($"gallery:test:{b.Slug}");

            Assert.Equal(1, (await kit.BulkDelete([a.Id, b.Id, c.Id])).Changed);
            Assert.Equal(new[] { b.Id, c.Id }.Order(), host.Context.ClientGalleries.Select(g => g.GalleryId).AsEnumerable().Order());

            world.Edge.BrokenKeys.Clear();
            // A was deleted the first time: naming it again refuses the whole request
            await Assert.ThrowsAsync<NotFoundException>(() => kit.BulkDelete([a.Id, b.Id, c.Id]));
            Assert.Equal(2, (await kit.BulkDelete([b.Id, c.Id])).Changed);
            Assert.Empty(host.Context.ClientGalleries);
        }

        [Fact]
        public async Task A_bulk_whose_first_gallery_fails_is_refused_as_that_gallery_would_be()
        {
            var a = (await kit.Published(title: "A")).Gallery;
            world.Edge.Broken = true;

            await Assert.ThrowsAnyAsync<InvalidOperationException>(() => kit.BulkDelete([a.Id]));
            Assert.Single(host.Context.ClientGalleries);
        }

        [Fact]
        public async Task The_ids_are_checked_first_and_the_host_ceiling_holds()
        {
            world.Settings.MaxBulkGalleries = 2;
            var a = await kit.Create("A");
            var b = await kit.Create("B");
            var c = await kit.Create("C");

            await Assert.ThrowsAsync<CustomValidationException>(() => kit.Bulk([a.Id, b.Id, c.Id], "star", starred: true));
            // The same id twice is one gallery
            Assert.Equal(2, (await kit.Bulk([a.Id, b.Id, a.Id], "star", starred: true)).Changed);

            var validator = new BulkClientGalleriesCommandValidator();
            Assert.False(validator.Validate(new BulkClientGalleriesCommand([], "star", true)).IsValid);
            Assert.False(validator.Validate(new BulkClientGalleriesCommand([Guid.Empty], "star", true)).IsValid);
            Assert.False(validator.Validate(new BulkClientGalleriesCommand([a.Id], "star")).IsValid);
            Assert.False(validator.Validate(new BulkClientGalleriesCommand([a.Id], "delete")).IsValid);
            Assert.False(validator.Validate(new BulkClientGalleriesCommand([a.Id], "publish")).IsValid);
            Assert.True(validator.Validate(new BulkClientGalleriesCommand([a.Id], "archive")).IsValid);
            Assert.False(new DeleteClientGalleriesCommandValidator().Validate(new DeleteClientGalleriesCommand([])).IsValid);
        }

        // ---- Another site

        [Fact]
        public async Task A_bulk_naming_any_gallery_of_another_site_is_refused_whole_and_changes_nothing_anywhere()
        {
            var other = GalleryKit.For(host, world, Other);
            var mine = (await kit.Published(title: "Mine")).Gallery;
            var theirs = (await other.Published(title: "Theirs")).Gallery;
            var folder = await kit.CreateFolder();
            var before = world.Edge.Values.ToDictionary();
            world.Queue.Sent.Clear();

            foreach (var action in new[] { "star", "folder", "expiry", "archive" })
            {
                await Assert.ThrowsAsync<NotFoundException>(() => kit.Bulk([mine.Id, theirs.Id], action, starred: true, folderId: folder.Id, expiresAt: world.Clock.Now.AddDays(3)));
                await Assert.ThrowsAsync<NotFoundException>(() => other.Bulk([theirs.Id, mine.Id], action, starred: true, expiresAt: world.Clock.Now.AddDays(3)));
            }
            await Assert.ThrowsAsync<NotFoundException>(() => kit.BulkDelete([mine.Id, theirs.Id]));
            await Assert.ThrowsAsync<NotFoundException>(() => other.BulkDelete([mine.Id]));
            // Its own gallery into this site's folder
            await Assert.ThrowsAsync<NotFoundException>(() => other.Bulk([theirs.Id], "folder", folderId: folder.Id));

            foreach (var row in new[] { Row(mine.Id), other.Context.ClientGalleries.Single() })
            {
                Assert.Equal((false, (Guid?)null, ClientGalleryStatus.Published, false), (row.IsStarred, row.FolderId, row.Status, row.IsDeleted));
            }
            Assert.Equal(before, world.Edge.Values);
            Assert.Empty(world.Queue.Sent);
        }

        // ---- Bulk create

        private static ClientGalleryBulkLine Line(string title, string? name = null, string? email = null, DateOnly? date = null) => new(title, date, name, email);

        [Fact]
        public async Task Bulk_create_makes_each_gallery_as_new_gallery_does_with_its_client_in_the_folder_in_one_save()
        {
            var folder = await kit.CreateFolder();
            var made = await kit.BulkCreate(
            [
                Line("  Smith Wedding ", "Ann Smith", " Ann@Example.com ", new DateOnly(2026, 10, 3)),
                Line("Jones Family"),
                Line("Lee Portraits", "Lee", "lee@example.com"),
            ], folderId: folder.Id);

            Assert.Equal(["Smith Wedding", "Jones Family", "Lee Portraits"], made.Galleries.Select(g => g.Title));
            Assert.Equal(3, made.Galleries.Select(g => g.Slug).Distinct().Count());

            var rows = made.Galleries.Select(g => Row(g.Id)).ToList();
            Assert.All(rows, row =>
            {
                Assert.Equal(ClientGalleryStatus.Draft, row.Status);
                Assert.Equal(folder.Id, row.FolderId);
                Assert.Equal(6, row.AccessCode!.Length);
                Assert.NotNull(row.DownloadPin);
                Assert.Equal(world.Clock.Now.AddDays(90), row.ExpiresAt);
                Assert.Equal(CreateClientGalleryCommandHandler.FirstSetName, host.Context.ClientGallerySets.Single(s => s.GalleryId == row.GalleryId).Name);
            });
            Assert.Equal(new DateOnly(2026, 10, 3), rows[0].EventDate);
            // Each its own code and PIN
            Assert.Equal(3, rows.Select(r => r.AccessCode).Distinct().Count());
            Assert.Equal(3, rows.Select(r => r.DownloadPin).Distinct().Count());

            var contacts = host.Context.ClientGalleryContacts.OrderBy(c => c.Name).ToList();
            Assert.Equal([("Ann Smith", "ann@example.com", rows[0].GalleryId), ("Lee", "lee@example.com", rows[2].GalleryId)],
                contacts.Select(c => (c.Name, c.Email, c.GalleryId)));
            Assert.All(contacts, c => Assert.Equal(ClientGalleryContactRoles.Client, c.Role));

            // No invitation, nothing published, no folder page for drafts
            Assert.Empty(world.Queue.Sent);
            Assert.Empty(world.Edge.Values);
            Assert.Empty(world.Email.Sent);
        }

        [Fact]
        public async Task Bulk_create_starts_every_gallery_from_the_preset_it_names()
        {
            var preset = await kit.CreatePreset("No code", expiryDays: null, accessCode: false, setNames: ["Ceremony", "Party"]);

            var made = await kit.BulkCreate([Line("A"), Line("B")], preset: preset.Id.ToString());

            Assert.All(made.Galleries, g =>
            {
                Assert.Null(Row(g.Id).AccessCode);
                Assert.Null(Row(g.Id).ExpiresAt);
                Assert.Equal(["Ceremony", "Party"], host.Context.ClientGallerySets.Where(s => s.GalleryId == g.Id).OrderBy(s => s.SortOrder).Select(s => s.Name));
            });
            await Assert.ThrowsAsync<NotFoundException>(() => kit.BulkCreate([Line("C")], preset: Guid.NewGuid().ToString()));
            Assert.Equal(2, host.Context.ClientGalleries.Count());
        }

        [Fact]
        public async Task Every_line_is_checked_first_each_problem_names_its_line_and_nothing_is_made()
        {
            var command = new BulkCreateClientGalleriesCommand(
            [
                Line("Fine", "Ann", "ann@example.com"),
                Line("  "),
                Line("Name only", "Ann"),
                Line("Email only", null, "ann@example.com"),
                Line("Bad email", "Ann", "not an address"),
                Line(new string('t', 161)),
                Line("Fine too"),
            ]);

            var result = new BulkCreateClientGalleriesCommandValidator().Validate(command);

            Assert.Equal(
            [
                ("galleries[1].title", BulkCreateClientGalleriesCommandValidator.TitleRequired),
                ("galleries[2].contactEmail", BulkCreateClientGalleriesCommandValidator.NameWithoutEmail),
                ("galleries[3].contactName", BulkCreateClientGalleriesCommandValidator.EmailWithoutName),
                ("galleries[4].contactEmail", ClientGalleryEmailAddresses.Invalid),
                ("galleries[5].title", BulkCreateClientGalleriesCommandValidator.TitleTooLong),
            ], result.Errors.Select(e => (e.PropertyName, e.ErrorMessage)));
            Assert.Equal("galleries[3].contactName", new Elysian.Application.Exceptions.CustomValidationException(result.Errors).Errors.Keys.ElementAt(2));
            Assert.False(new BulkCreateClientGalleriesCommandValidator().Validate(new BulkCreateClientGalleriesCommand([])).IsValid);
            Assert.True(new BulkCreateClientGalleriesCommandValidator().Validate(new BulkCreateClientGalleriesCommand([Line("<b>Smith</b> & Co", "Ann <x>", "ann@example.com")])).IsValid);

            world.Settings.MaxBulkCreate = 2;
            await Assert.ThrowsAsync<CustomValidationException>(() => kit.BulkCreate([Line("A"), Line("B"), Line("C")]));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.BulkCreate([Line("A")], folderId: Guid.NewGuid()));
            Assert.Empty(host.Context.ClientGalleries);
        }

        [Fact]
        public async Task Bulk_create_refuses_a_folder_of_another_site_and_makes_nothing()
        {
            var other = GalleryKit.For(host, world, Other);
            var theirs = await other.CreateFolder("Theirs");

            await Assert.ThrowsAsync<NotFoundException>(() => kit.BulkCreate([Line("A")], folderId: theirs.Id));
            var preset = await other.CreatePreset("Theirs");
            await Assert.ThrowsAsync<NotFoundException>(() => kit.BulkCreate([Line("A")], preset: preset.Id.ToString()));
            Assert.Empty(host.Context.ClientGalleries);
            Assert.Empty(other.Context.ClientGalleries);
        }

        [Fact]
        public void A_bulk_create_written_to_the_log_shows_no_name_or_address()
        {
            var command = new BulkCreateClientGalleriesCommand([Line("Smith Wedding", "Ann Smith", "ann@example.com")]);

            Assert.Equal("BulkCreateClientGalleriesCommand { Galleries = 1 }", command.ToString());
        }
    }
}
