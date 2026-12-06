using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// Folders and a folder's shared page: what the page holds (only what each gallery's own link shows
    /// before its code), when it is written and taken down, and that it never crosses to another site
    /// </summary>
    public sealed class ClientGalleryFolderTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };

        private readonly TestHost host = new();
        private readonly GalleryWorld world = new();
        private readonly GalleryKit kit;

        public ClientGalleryFolderTests()
        {
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        private static string Key(string slug, string tenant = "test") => $"gallery-folder:{tenant}:{slug}";

        private async Task Into(Guid galleryId, Guid? folderId, GalleryKit? of = null)
        {
            var on = of ?? kit;
            on.Context.ClientGalleries.Single(g => g.GalleryId == galleryId).FolderId = folderId;
            await on.Context.SaveChangesAsync();
        }

        private async Task<ClientGalleryFolderModel> Shared(string name = "Weddings 2026", GalleryKit? of = null)
        {
            var on = of ?? kit;
            var folder = await on.CreateFolder(name);
            folder = await on.UpdateFolder(folder.Id, name, shared: true);
            await on.Drain(ClientGalleryJobNames.PublishFolder);
            return folder;
        }

        private string SlugOf(Guid folderId) => host.Context.ClientGalleryFolders.Single(f => f.FolderId == folderId).Slug;

        [Fact]
        public async Task A_new_folder_is_not_shared_and_has_a_link_only_once_it_is_shared()
        {
            host.Context.TenantDomains.Add(new TenantDomain { Host = "smith.framenice.com", Kind = TenantDomainKinds.Subdomain, Status = TenantDomainStatuses.Active, IsPrimary = true });
            await host.Context.SaveChangesAsync();

            var folder = await kit.CreateFolder("  Weddings 2026 ");
            Assert.Equal(("Weddings 2026", false, (string?)null, 0), (folder.Name, folder.Shared, folder.Link, folder.Galleries));
            Assert.Empty(world.Edge.Values);
            Assert.Matches("^[a-z0-9]{10}$", SlugOf(folder.Id));

            var shared = await kit.UpdateFolder(folder.Id, "Weddings 2026", shared: true);
            Assert.True(shared.Shared);
            Assert.Equal($"https://smith.framenice.com/g/f/{SlugOf(folder.Id)}", shared.Link);
            Assert.Equal(shared, Assert.Single((await kit.Folders()).Folders));

            // Written by the job, which the change queued
            var queued = Assert.Single(world.Queue.Of(ClientGalleryJobNames.PublishFolder));
            Assert.Equal((folder.Id, Guid.Empty), (queued.FolderId, queued.GalleryId));
            Assert.DoesNotContain("galleryId", queued.Serialize());
            Assert.Equal(queued, ClientGalleryJobMessage.Deserialize(queued.Serialize()));
            await kit.Drain(ClientGalleryJobNames.PublishFolder);
            Assert.True(world.Edge.Values.ContainsKey(Key(SlugOf(folder.Id))));
        }

        [Fact]
        public async Task The_page_lists_only_published_galleries_that_have_not_closed_newest_event_first_and_nothing_behind_their_codes()
        {
            var folder = await kit.CreateFolder();

            var (older, _) = await kit.Published(accessCode: "ABC234", title: "Older Wedding");
            var (newer, _) = await kit.Published(accessCode: "XYZ789", title: "Newer Wedding");
            var undated = (await kit.Published(title: "No Date")).Gallery;
            await kit.Update(await kit.Current(older.Id) with { EventDate = new DateOnly(2026, 6, 1) });
            await kit.Update(await kit.Current(newer.Id) with { EventDate = new DateOnly(2026, 10, 3) });
            var draft = await kit.Create("A Draft");
            var archived = (await kit.Published(title: "Archived")).Gallery;
            await kit.SetStatus(archived.Id, "archived");
            var closed = (await kit.Published(title: "Closed")).Gallery;
            await kit.Update(await kit.Current(closed.Id) with { ExpiresAt = world.Clock.Now.AddDays(-1) });
            var elsewhere = (await kit.Published(title: "Not In The Folder")).Gallery;
            foreach (var id in new[] { older.Id, newer.Id, undated.Id, draft.Id, archived.Id, closed.Id })
            {
                await Into(id, folder.Id);
            }

            await kit.UpdateFolder(folder.Id, "Weddings 2026", shared: true);
            await kit.Drain(ClientGalleryJobNames.PublishFolder);

            var json = world.Edge.Values[Key(SlugOf(folder.Id))];
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            Assert.Equal("test", root.GetProperty("tenant").GetString());
            Assert.Equal(SlugOf(folder.Id), root.GetProperty("slug").GetString());
            Assert.Equal(folder.Id, root.GetProperty("folderId").GetGuid());
            Assert.Equal("Weddings 2026", root.GetProperty("name").GetString());
            Assert.True(root.GetProperty("version").GetInt32() >= 1);
            Assert.Equal(["Newer Wedding", "Older Wedding", "No Date"],
                root.GetProperty("galleries").EnumerateArray().Select(g => g.GetProperty("title").GetString()!).ToArray());
            var first = root.GetProperty("galleries")[0];
            Assert.Equal(newer.Slug, first.GetProperty("slug").GetString());
            Assert.Equal("2026-10-03", first.GetProperty("eventDate").GetString());
            // With its zone, so the edge never has to guess one
            Assert.Equal("2027-03-04T15:00:00Z", first.GetProperty("expiresAt").GetString());
            Assert.Equal(JsonValueKind.Null, root.GetProperty("galleries")[2].GetProperty("eventDate").ValueKind);
            Assert.Equal(["cover", "eventDate", "expiresAt", "slug", "title"], first.EnumerateObject().Select(p => p.Name).Order().ToArray());

            // Never a code, a PIN, a gallery id, or a gallery that is not open to visitors
            Assert.DoesNotContain("ABC234", json);
            Assert.DoesNotContain("XYZ789", json);
            foreach (var gallery in host.Context.ClientGalleries.ToList())
            {
                Assert.DoesNotContain(gallery.GalleryId.ToString(), json);
                Assert.DoesNotContain($"\"{gallery.DownloadPin}\"", json);
            }
            foreach (var slug in new[] { draft.Slug, archived.Slug, closed.Slug, elsewhere.Slug })
            {
                Assert.DoesNotContain(slug, json);
            }

            // The Worker's read when the key is missing is the same document
            var page = await kit.FolderPage(SlugOf(folder.Id));
            Assert.Equal(json, JsonSerializer.Serialize(page, new JsonSerializerOptions(JsonSerializerDefaults.Web)));
        }

        [Fact]
        public async Task The_page_holds_no_more_galleries_than_the_host_allows()
        {
            world.Settings.FolderPageMaxGalleries = 2;
            var folder = await kit.CreateFolder();
            for (var i = 0; i < 3; i++)
            {
                await Into((await kit.Published(title: $"Gallery {i}")).Gallery.Id, folder.Id);
            }
            await kit.UpdateFolder(folder.Id, "Weddings 2026", true);

            Assert.Equal(2, (await kit.FolderPage(SlugOf(folder.Id))).Galleries.Count);
        }

        [Fact]
        public async Task A_gallery_in_a_folder_queues_the_folders_page_when_it_is_published_taken_back_or_deleted()
        {
            var folder = await Shared();
            var gallery = await kit.Create("Smith Wedding");
            await Into(gallery.Id, folder.Id);
            var key = Key(SlugOf(folder.Id));

            await kit.SetStatus(gallery.Id, "published");
            Assert.Equal(1, await kit.Drain(ClientGalleryJobNames.PublishFolder));
            Assert.Contains(gallery.Slug, world.Edge.Values[key]);

            await kit.SetStatus(gallery.Id, "draft");
            Assert.Equal(1, await kit.Drain(ClientGalleryJobNames.PublishFolder));
            Assert.DoesNotContain(gallery.Slug, world.Edge.Values[key]);

            await kit.SetStatus(gallery.Id, "published");
            await kit.Drain(ClientGalleryJobNames.PublishFolder);
            Assert.Contains(gallery.Slug, world.Edge.Values[key]);

            await kit.Delete(gallery.Id);
            Assert.Equal(1, await kit.Drain(ClientGalleryJobNames.PublishFolder));
            Assert.DoesNotContain(gallery.Slug, world.Edge.Values[key]);

            // A gallery in no folder queues nothing of the kind
            var loose = await kit.Create("Loose");
            await kit.SetStatus(loose.Id, "published");
            Assert.Equal(0, await kit.Drain(ClientGalleryJobNames.PublishFolder));
        }

        [Fact]
        public async Task Each_write_of_the_page_names_a_newer_version_and_running_the_job_twice_is_harmless()
        {
            var folder = await Shared();
            var key = Key(SlugOf(folder.Id));
            var first = JsonDocument.Parse(world.Edge.Values[key]).RootElement.GetProperty("version").GetInt32();

            await kit.Run(ClientGalleryJobMessage.ForFolder("test", folder.Id));
            await kit.Run(ClientGalleryJobMessage.ForFolder("test", folder.Id));

            Assert.Equal(first + 2, JsonDocument.Parse(world.Edge.Values[key]).RootElement.GetProperty("version").GetInt32());
            Assert.Single(world.Edge.Values);
        }

        [Fact]
        public async Task Stopping_sharing_takes_the_page_down_before_saving_and_an_unreachable_edge_changes_nothing()
        {
            var folder = await Shared();
            var key = Key(SlugOf(folder.Id));
            Assert.True(world.Edge.Values.ContainsKey(key));

            world.Edge.Broken = true;
            await Assert.ThrowsAnyAsync<Exception>(() => kit.UpdateFolder(folder.Id, "Weddings 2026", shared: false));
            Assert.True(host.Context.ClientGalleryFolders.Single().IsShared);

            world.Edge.Broken = false;
            var unshared = await kit.UpdateFolder(folder.Id, "Weddings 2026", shared: false);
            Assert.False(unshared.Shared);
            Assert.Null(unshared.Link);
            Assert.False(world.Edge.Values.ContainsKey(key));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.FolderPage(SlugOf(folder.Id)));

            // The job for a folder that is not shared removes, never writes
            await kit.Drain(ClientGalleryJobNames.PublishFolder);
            Assert.Empty(world.Edge.Values);
        }

        [Fact]
        public async Task A_new_link_stops_the_old_one_answering_at_once()
        {
            var folder = await Shared();
            var old = SlugOf(folder.Id);

            await kit.NewFolderLink(folder.Id);
            var fresh = SlugOf(folder.Id);

            Assert.NotEqual(old, fresh);
            Assert.False(world.Edge.Values.ContainsKey(Key(old)));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.FolderPage(old));
            Assert.Equal(fresh, (await kit.FolderPage(fresh)).Slug);

            await kit.Drain(ClientGalleryJobNames.PublishFolder);
            Assert.Equal([Key(fresh)], world.Edge.Values.Keys.ToArray());
        }

        [Fact]
        public async Task Deleting_a_folder_takes_its_page_down_and_leaves_its_galleries_in_no_folder()
        {
            var folder = await Shared();
            var (gallery, _) = await kit.Published();
            await Into(gallery.Id, folder.Id);
            var slug = SlugOf(folder.Id);

            Assert.True(await kit.DeleteFolder(folder.Id));

            Assert.DoesNotContain(world.Edge.Values.Keys, k => k.StartsWith("gallery-folder:"));
            Assert.Null(host.Context.ClientGalleries.Single(g => g.GalleryId == gallery.Id).FolderId);
            Assert.Null((await kit.Get(gallery.Id)).FolderId);
            Assert.Empty((await kit.Folders()).Folders);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.FolderPage(slug));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.UpdateFolder(folder.Id, "Again", true));

            // A job queued before the delete finds nothing to write
            await kit.Run(ClientGalleryJobMessage.ForFolder("test", folder.Id));
            Assert.DoesNotContain(world.Edge.Values.Keys, k => k.StartsWith("gallery-folder:"));
        }

        [Fact]
        public async Task The_list_and_a_gallery_say_which_folder_it_is_in_and_the_folders_say_how_many_they_hold()
        {
            var folder = await kit.CreateFolder();
            var gallery = await kit.Create();
            var loose = await kit.Create("Loose");
            await Into(gallery.Id, folder.Id);

            Assert.Equal(folder.Id, (await kit.Get(gallery.Id)).FolderId);
            Assert.Null((await kit.Get(loose.Id)).FolderId);
            var list = await kit.List();
            Assert.Equal(folder.Id, list.Single(g => g.Id == gallery.Id).FolderId);
            Assert.Null(list.Single(g => g.Id == loose.Id).FolderId);
            Assert.Equal(1, Assert.Single((await kit.Folders()).Folders).Galleries);

            // A gallery left pointing at a folder that has gone reads as in none
            host.Context.ClientGalleryFolders.Single().IsDeleted = true;
            await host.Context.SaveChangesAsync();
            Assert.Null((await kit.List()).Single(g => g.Id == gallery.Id).FolderId);
        }

        [Fact]
        public async Task A_site_keeps_no_more_folders_than_the_host_allows_and_a_folder_needs_a_name()
        {
            world.Settings.MaxFolders = 2;
            await kit.CreateFolder("One");
            await kit.CreateFolder("Two");

            var refused = await Assert.ThrowsAsync<ConflictException>(() => kit.CreateFolder("Three"));
            Assert.Equal(ClientGalleryFolderLookups.TooMany(2), refused.Message);

            var validator = new CreateClientGalleryFolderCommandValidator();
            Assert.Equal(ClientGalleryFolderLookups.NameRequired, Assert.Single(validator.Validate(new CreateClientGalleryFolderCommand("  ")).Errors).ErrorMessage);
            Assert.Equal(ClientGalleryFolderLookups.NameTooLong,
                Assert.Single(validator.Validate(new CreateClientGalleryFolderCommand(new string('a', 121))).Errors).ErrorMessage);
            Assert.True(validator.Validate(new CreateClientGalleryFolderCommand("<b>Weddings</b> & more")).IsValid);
            Assert.False(new UpdateClientGalleryFolderCommandValidator().Validate(new UpdateClientGalleryFolderCommand(Guid.NewGuid(), "", true)).IsValid);
        }

        [Fact]
        public async Task The_public_read_checks_the_slugs_shape_only_and_prints_as_its_name()
        {
            var validator = new GetClientGalleryFolderQueryValidator();
            Assert.True(validator.Validate(new GetClientGalleryFolderQuery("q7m2x9kd4t")).IsValid);
            Assert.False(validator.Validate(new GetClientGalleryFolderQuery("../etc")).IsValid);
            Assert.False(validator.Validate(new GetClientGalleryFolderQuery(new string('a', 300))).IsValid);
            Assert.Equal(nameof(GetClientGalleryFolderQuery), new GetClientGalleryFolderQuery("q7m2x9kd4t").ToString());

            await Assert.ThrowsAsync<NotFoundException>(() => kit.FolderPage("q7m2x9kd4t"));
            var folder = await kit.CreateFolder();
            // Not shared is the same answer as no folder at all
            await Assert.ThrowsAsync<NotFoundException>(() => kit.FolderPage(SlugOf(folder.Id)));
        }

        // ---- Another site

        [Fact]
        public async Task Another_site_cannot_see_change_share_or_delete_a_folder_it_does_not_have()
        {
            var folder = await Shared();
            var slug = SlugOf(folder.Id);
            var other = GalleryKit.For(host, world, Other);

            Assert.Empty((await other.Folders()).Folders);
            await Assert.ThrowsAsync<NotFoundException>(() => other.UpdateFolder(folder.Id, "Mine now", false));
            await Assert.ThrowsAsync<NotFoundException>(() => other.NewFolderLink(folder.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => other.DeleteFolder(folder.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => other.FolderPage(slug));

            var kept = host.Context.ClientGalleryFolders.Single();
            Assert.Equal(("Weddings 2026", true, slug, false), (kept.Name, kept.IsShared, kept.Slug, kept.IsDeleted));
            Assert.True(world.Edge.Values.ContainsKey(Key(slug)));
        }

        [Fact]
        public async Task A_folders_page_is_written_only_under_its_own_site_from_its_own_sites_galleries()
        {
            var other = GalleryKit.For(host, world, Other);
            var mine = await Shared();
            var theirs = await Shared("Their Folder", other);
            var (theirGallery, _) = await other.Published(title: "Their Wedding");
            var (myGallery, _) = await kit.Published(title: "My Wedding");
            await Into(myGallery.Id, mine.Id);
            await Into(theirGallery.Id, theirs.Id, other);
            // A gallery of another site that names this site's folder is still not on its page
            other.Context.ClientGalleries.Single(g => g.GalleryId == theirGallery.Id).FolderId = mine.Id;
            await other.Context.SaveChangesAsync();

            // A message for one site naming the other site's folder finds nothing to write
            await other.Run(ClientGalleryJobMessage.ForFolder("other", mine.Id));
            await kit.Run(ClientGalleryJobMessage.ForFolder("test", mine.Id));
            await other.Run(ClientGalleryJobMessage.ForFolder("other", theirs.Id));
            // And never runs in a site other than the one it was queued for
            await Assert.ThrowsAsync<InvalidOperationException>(() => other.Run(ClientGalleryJobMessage.ForFolder("test", mine.Id)));

            var folderKeys = world.Edge.Values.Keys.Where(k => k.StartsWith("gallery-folder:")).Order().ToArray();
            Assert.Equal([Key(other.Context.ClientGalleryFolders.Single().Slug, "other"), Key(SlugOf(mine.Id))], folderKeys);
            var page = world.Edge.Values[Key(SlugOf(mine.Id))];
            Assert.Contains("My Wedding", page);
            Assert.DoesNotContain("Their Wedding", page);
            Assert.DoesNotContain("Their Wedding", world.Edge.Values[folderKeys[0]]);
            Assert.Contains("\"tenant\":\"other\"", world.Edge.Values[folderKeys[0]]);
        }

        // ---- The site's export

        [Fact]
        public async Task The_sites_export_has_its_folders_with_their_links_and_galleries_each_gallerys_folder_and_no_copy_on_its_way()
        {
            host.Context.TenantDomains.Add(new TenantDomain { Host = "smith.framenice.com", Kind = TenantDomainKinds.Subdomain, Status = TenantDomainStatuses.Active, IsPrimary = true });
            await host.Context.SaveChangesAsync();
            var shared = await Shared("Weddings 2026");
            await kit.CreateFolder("Archive");
            var (smith, photo) = await kit.Published(title: "Smith Wedding");
            var jones = await kit.Create("Jones Album");
            var loose = await kit.Create("Loose");
            await Into(smith.Id, shared.Id);
            await Into(jones.Id, shared.Id);
            // A copy saved but not yet made is not a photo of the gallery it goes to
            await kit.Copy(smith.Id, loose.Id, loose.Sets[0].Id, false, photo.MediaId);
            var other = GalleryKit.For(host, world, Other);
            await other.CreateFolder("Not ours");

            var export = await new Elysian.Application.Features.Sites.ExportSiteQueryHandler(host.Context, host.TenantAccessor, world.Clock, null, world.Storage)
                .Handle(new Elysian.Application.Features.Sites.ExportSiteQuery(), default);

            Assert.Equal([("Archive", false, (string?)null, Array.Empty<string>()), ("Weddings 2026", true, $"https://smith.framenice.com/g/f/{SlugOf(shared.Id)}",
                new[] { "Smith Wedding", "Jones Album" })],
                export.ClientGalleryFolders!.Select(f => (f.Name, f.Shared, f.Link, f.Galleries.ToArray())));
            Assert.Equal([("Smith Wedding", "Weddings 2026"), ("Jones Album", "Weddings 2026"), ("Loose", (string?)null)],
                export.ClientGalleries!.Select(g => (g.Title, g.Folder)));
            Assert.Empty(export.ClientGalleries!.Single(g => g.Title == "Loose").Sets.SelectMany(s => s.Photos));
            Assert.Equal([photo.MediaId], export.ClientGalleries!.Single(g => g.Title == "Smith Wedding").Sets.SelectMany(s => s.Photos).Select(p => p.Id));
        }
    }
}
