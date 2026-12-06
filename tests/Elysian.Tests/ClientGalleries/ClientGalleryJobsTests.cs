using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Platform.Commands;
using Elysian.Application.Features.Sites;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// The queued jobs, the CDN purge that follows a delete, the sweep, and what one tenant can reach of another's
    /// </summary>
    public sealed class ClientGalleryJobsTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };

        private readonly TestHost host = new();
        private readonly GalleryWorld world = new();
        private readonly GalleryKit kit;

        public ClientGalleryJobsTests()
        {
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        private static string Address(string blobName) => $"https://images.example.com/galleries/{blobName}";

        // ---- The message

        [Fact]
        public void A_job_message_names_its_tenant_in_lowercase_for_the_host_to_resolve()
        {
            var gallery = Guid.Parse("11111111-2222-3333-4444-555555555555");
            var media = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

            Assert.Equal("gallery-media", ClientGalleryJobMessage.QueueName);
            Assert.Equal("""{"tenant":"test","job":"process","galleryId":"11111111-2222-3333-4444-555555555555","mediaId":"aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"}""",
                new ClientGalleryJobMessage("test", "process", gallery, media).Serialize());
            Assert.Equal("""{"tenant":"test","job":"delete-gallery","galleryId":"11111111-2222-3333-4444-555555555555"}""",
                new ClientGalleryJobMessage("test", "delete-gallery", gallery).Serialize());

            var back = ClientGalleryJobMessage.Deserialize(new ClientGalleryJobMessage("test", "delete-media", gallery, media).Serialize());
            Assert.Equal(("test", "delete-media", gallery, media), (back.Tenant, back.Job, back.GalleryId, back.MediaId!.Value));

            Assert.Throws<InvalidOperationException>(() => ClientGalleryJobMessage.Deserialize("""{"job":"process","galleryId":"11111111-2222-3333-4444-555555555555"}"""));
            Assert.Throws<InvalidOperationException>(() => ClientGalleryJobMessage.Deserialize("""{"tenant":"test","job":"process"}"""));
            Assert.Equal(["process", "delete-media", "delete-gallery", "publish-head", "delete-covers", "zip-part", "zip-finish", "copy-media", "publish-folder", "mark-gallery", "delete-marks"], ClientGalleryJobNames.All);
        }

        [Fact]
        public void The_sweep_is_a_job_of_the_delivery_module()
        {
            var job = TenantJobCatalog.Find("delivery-sweep")!;

            Assert.Equal((ModuleNames.Delivery, false), (job.Module, job.OnRequest));
            Assert.IsType<SweepClientGalleryUploadsCommand>(job.CreateRequest());
        }

        [Fact]
        public async Task A_job_is_refused_outside_its_tenant_and_an_unknown_job_is_an_error()
        {
            var gallery = await kit.Create();
            var photo = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id);
            var files = world.Storage.Media.Count;

            await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Run(new ClientGalleryJobMessage("other", "delete-gallery", gallery.Id)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Run(new ClientGalleryJobMessage("Test", "delete-media", gallery.Id, photo.MediaId)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Run(new ClientGalleryJobMessage("test", "format-disk", gallery.Id)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Run(new ClientGalleryJobMessage("test", "process", gallery.Id)));
            await Assert.ThrowsAsync<InvalidOperationException>(() => kit.Run(new ClientGalleryJobMessage("test", "delete-media", gallery.Id)));

            Assert.Equal(files, world.Storage.Media.Count);
            Assert.Empty(world.Purger.Purged);
        }

        // ---- Removing files, and purging them from the CDN

        [Fact]
        public async Task A_deleted_photos_files_are_removed_and_purged_from_the_cdn_at_their_exact_addresses()
        {
            var gallery = await kit.Create();
            var set = gallery.Sets[0].Id;
            var gone = await kit.AddReadyPhoto(gallery.Id, set, "gone.jpg");
            var kept = await kit.AddReadyPhoto(gallery.Id, set, "kept.jpg");
            await kit.DeleteMedia(gallery.Id, gone.MediaId);
            var message = Assert.Single(world.Queue.Of("delete-media"));

            Assert.Equal("Removed 6 files", await kit.Run(message));

            var folder = $"test/{gallery.Id:D}/{gone.MediaId:D}";
            Assert.DoesNotContain(world.Storage.Media.Keys, k => k.StartsWith(folder));
            Assert.DoesNotContain(world.Storage.Originals.Keys, k => k.StartsWith(folder));
            Assert.Equal(
            [
                $"https://images.example.com/galleries/test/{gallery.Id:D}/{gone.MediaId:D}/v1/1280.webp",
                $"https://images.example.com/galleries/test/{gallery.Id:D}/{gone.MediaId:D}/v1/2048.webp",
                $"https://images.example.com/galleries/test/{gallery.Id:D}/{gone.MediaId:D}/v1/400.webp",
                $"https://images.example.com/galleries/test/{gallery.Id:D}/{gone.MediaId:D}/v1/800.webp",
                $"https://images.example.com/galleries/test/{gallery.Id:D}/{gone.MediaId:D}/v1/web.jpg",
            ], world.Purger.Purged.Order());

            // The other photo is untouched
            Assert.Equal(5, world.Storage.Media.Keys.Count(k => k.StartsWith($"test/{gallery.Id:D}/{kept.MediaId:D}/")));
            Assert.Contains(kept.OriginalBlobName, world.Storage.Originals.Keys);

            // The queue delivers at least once: a second run finds nothing and purges nothing
            world.Purger.Purged.Clear();
            Assert.Equal("Removed 0 files", await kit.Run(message));
            Assert.Empty(world.Purger.Purged);
        }

        [Fact]
        public async Task A_deleted_gallerys_photos_and_covers_are_removed_and_purged()
        {
            var gallery = await kit.Create();
            var other = await kit.Create("Kept");
            var photo = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id);
            var keptPhoto = await kit.AddReadyPhoto(other.Id, other.Sets[0].Id);
            await kit.Update(await kit.Current(gallery.Id) with { CoverMediaId = photo.MediaId });
            await kit.Delete(gallery.Id);

            Assert.Equal("Removed 9 files", await kit.Run(Assert.Single(world.Queue.Of("delete-gallery"))));

            Assert.DoesNotContain(world.Storage.Media.Keys, k => k.StartsWith($"test/{gallery.Id:D}/"));
            Assert.Equal([keptPhoto.OriginalBlobName], world.Storage.Originals.Keys);
            Assert.Equal(new[]
            {
                $"test/{gallery.Id:D}/cover-v1-800.webp", $"test/{gallery.Id:D}/cover-v1-1280.webp", $"test/{gallery.Id:D}/cover-v1-2048.webp",
                $"test/{gallery.Id:D}/{photo.MediaId:D}/v1/400.webp", $"test/{gallery.Id:D}/{photo.MediaId:D}/v1/800.webp",
                $"test/{gallery.Id:D}/{photo.MediaId:D}/v1/1280.webp", $"test/{gallery.Id:D}/{photo.MediaId:D}/v1/2048.webp",
                $"test/{gallery.Id:D}/{photo.MediaId:D}/v1/web.jpg",
            }.Select(Address).Order(), world.Purger.Purged.Order());
        }

        [Fact]
        public async Task A_replaced_covers_files_are_removed_and_purged_and_the_one_in_use_is_kept()
        {
            var gallery = await kit.Create();
            var set = gallery.Sets[0].Id;
            var first = await kit.AddReadyPhoto(gallery.Id, set, "first.jpg");
            var second = await kit.AddReadyPhoto(gallery.Id, set, "second.jpg", width: 1500, height: 1000);
            await kit.Update(await kit.Current(gallery.Id) with { CoverMediaId = first.MediaId });
            await kit.Update(await kit.Current(gallery.Id) with { CoverMediaId = second.MediaId });
            var message = world.Queue.Of("delete-covers").Last();

            Assert.Equal("Removed 3 covers", await kit.Run(message));

            Assert.Equal(new[] { 800, 1280, 2048 }.Select(w => Address($"test/{gallery.Id:D}/cover-v1-{w}.webp")).Order(), world.Purger.Purged.Order());
            Assert.Equal([$"test/{gallery.Id:D}/cover-v2-1280.webp", $"test/{gallery.Id:D}/cover-v2-1500.webp", $"test/{gallery.Id:D}/cover-v2-800.webp"],
                world.Storage.Media.Keys.Where(k => k.Contains("/cover-")).Order());

            // Nothing more to do the second time
            world.Purger.Purged.Clear();
            Assert.Equal("Removed 0 covers", await kit.Run(message));
            Assert.Empty(world.Purger.Purged);

            // The cover photo is deleted: no cover is in use, so none is kept
            await kit.DeleteMedia(gallery.Id, second.MediaId);
            Assert.Equal("Removed 3 covers", await kit.Run(message));
            Assert.DoesNotContain(world.Storage.Media.Keys, k => k.Contains("/cover-"));
            Assert.Equal(3, world.Purger.Purged.Count);
            Assert.All(world.Purger.Purged, url => Assert.StartsWith($"https://images.example.com/galleries/test/{gallery.Id:D}/cover-v2-", url));
        }

        [Fact]
        public async Task A_purge_that_fails_does_not_fail_the_delete()
        {
            var gallery = await kit.Create();
            var photo = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id);
            await kit.Update(await kit.Current(gallery.Id) with { CoverMediaId = photo.MediaId });
            var replacement = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id);
            await kit.Update(await kit.Current(gallery.Id) with { CoverMediaId = replacement.MediaId });
            await kit.DeleteMedia(gallery.Id, photo.MediaId);
            world.Purger.Broken = true;

            Assert.Equal("Removed 6 files", await kit.Run(world.Queue.Of("delete-media").Single()));
            Assert.Equal("Removed 3 covers", await kit.Run(world.Queue.Of("delete-covers").Last()));
            await kit.Delete(gallery.Id);
            Assert.StartsWith("Removed ", await kit.Run(world.Queue.Of("delete-gallery").Single()));

            Assert.Empty(world.Storage.Media);
            Assert.Empty(world.Storage.Originals);
            Assert.Empty(world.Purger.Purged);
        }

        [Theory]
        [InlineData("no purger")]
        [InlineData("purger not configured")]
        [InlineData("no address for gallery images")]
        public async Task With_no_cdn_to_purge_the_files_are_still_removed(string situation)
        {
            var gallery = await kit.Create();
            var photo = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id);
            await kit.DeleteMedia(gallery.Id, photo.MediaId);
            var message = world.Queue.Of("delete-media").Single();

            world.Purger.IsConfigured = situation != "purger not configured";
            if (situation == "no address for gallery images")
            {
                world.Settings.MediaBaseUrl = null;
            }
            var cdn = situation == "no purger" ? new ClientGalleryCdn(world.Urls, NullLogger<ClientGalleryCdn>.Instance) : kit.Cdn;
            var handler = new RunClientGalleryJobCommandHandler(host.Context, Mock.Of<MediatR.ISender>(), world.Storage, host.TenantAccessor,
                NullLogger<RunClientGalleryJobCommandHandler>.Instance, cdn);

            Assert.Equal("Removed 6 files", await handler.Handle(new RunClientGalleryJobCommand(message), default));

            Assert.Empty(world.Storage.Media);
            Assert.Empty(world.Purger.Purged);

            // And a host that registered no CDN helper at all
            var bare = new RunClientGalleryJobCommandHandler(host.Context, Mock.Of<MediatR.ISender>(), world.Storage, host.TenantAccessor,
                NullLogger<RunClientGalleryJobCommandHandler>.Instance);
            Assert.Equal("Removed 0 files", await bare.Handle(new RunClientGalleryJobCommand(message), default));
            Assert.Equal("Skipped: this host has no edge", await bare.Handle(new RunClientGalleryJobCommand(new ClientGalleryJobMessage("test", "publish-head", gallery.Id)), default));
        }

        [Fact]
        public async Task A_stray_message_cant_take_the_files_of_a_photo_or_gallery_that_is_still_there()
        {
            var gallery = await kit.Create();
            var photo = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id);
            var (media, originals) = (world.Storage.Media.Count, world.Storage.Originals.Count);

            Assert.Equal(RunClientGalleryJobCommandHandler.StillInUse, await kit.Run(new ClientGalleryJobMessage("test", "delete-media", gallery.Id, photo.MediaId)));
            Assert.Equal(RunClientGalleryJobCommandHandler.StillInUse, await kit.Run(new ClientGalleryJobMessage("test", "delete-gallery", gallery.Id)));

            Assert.Equal((media, originals), (world.Storage.Media.Count, world.Storage.Originals.Count));
            Assert.Empty(world.Purger.Purged);
        }

        [Fact]
        public async Task Publishing_a_head_again_writes_it_for_a_published_gallery_and_removes_it_for_one_that_isnt()
        {
            var gallery = await kit.Create();
            await kit.SetStatus(gallery.Id, "published");
            world.Edge.Values.Clear();
            var message = new ClientGalleryJobMessage("test", "publish-head", gallery.Id);

            Assert.Equal("Published", await kit.Run(message));
            Assert.Equal([$"gallery:test:{gallery.Slug}"], world.Edge.Values.Keys);

            // Back to a draft while the edge was unreachable for the write but not the read: the job leaves no head behind
            host.Context.ClientGalleries.Single().Status = ClientGalleryStatus.Draft;
            await host.Context.SaveChangesAsync();
            await kit.Run(message);
            Assert.Empty(world.Edge.Values);

            // A gallery deleted in the meantime is nothing to publish
            await kit.Run(new ClientGalleryJobMessage("test", "publish-head", Guid.NewGuid()));
            Assert.Empty(world.Edge.Values);
        }

        // ---- The sweep

        [Fact]
        public async Task The_sweep_finishes_uploads_that_arrived_and_clears_those_that_never_did()
        {
            var gallery = await kit.Create();
            var uploads = (await kit.Uploads(gallery.Id, gallery.Sets[0].Id, new ClientGalleryUploadFile("arrived.jpg", 10),
                new ClientGalleryUploadFile("never.jpg", 10), new ClientGalleryUploadFile("recent.jpg", 10))).Uploads;
            var rows = uploads.Select(u => host.Context.ClientGalleryMedia.Single(m => m.MediaId == u.MediaId)).ToList();
            rows[0].CreatedAt = world.Clock.Now.AddHours(-2);
            rows[1].CreatedAt = world.Clock.Now.AddMinutes(-61);
            rows[2].CreatedAt = world.Clock.Now.AddMinutes(-59);
            await host.Context.SaveChangesAsync();
            world.Storage.Originals[rows[0].OriginalBlobName] = new byte[10];

            Assert.StartsWith("Queued 1, removed 1,", await kit.Sweep());

            var queued = Assert.Single(world.Queue.Sent);
            Assert.Equal(("test", "process", gallery.Id, rows[0].MediaId, null), (queued.Message.Tenant, queued.Message.Job, queued.Message.GalleryId, queued.Message.MediaId!.Value, queued.Delay));
            Assert.Equal(["arrived.jpg", "recent.jpg"], (await kit.AdminMedia(gallery.Id)).Media.Select(m => m.FileName));

            // The room the missing file was holding is given back
            Assert.Equal(20, (await kit.Storage()).UsedBytes);
        }

        // ---- One tenant and another

        [Fact]
        public async Task Another_tenant_can_reach_nothing_of_a_gallery_through_any_admin_request()
        {
            var gallery = await kit.Create();
            var set = gallery.Sets[0].Id;
            var photo = await kit.AddReadyPhoto(gallery.Id, set);
            var waiting = (await kit.Uploads(gallery.Id, set, new ClientGalleryUploadFile("a.jpg", 10))).Uploads[0].MediaId;
            await kit.SetStatus(gallery.Id, "published");
            var edge = world.Edge.Values[$"gallery:test:{gallery.Slug}"];
            var links = world.Storage.UploadLinks.Count;
            world.Queue.Sent.Clear();

            var other = GalleryKit.For(host, world, Other);

            Assert.Empty(await other.List());
            Assert.Equal((0L, 0), ((await other.Storage()).UsedBytes, (await other.Storage()).Galleries));
            var refused = new Func<Task>[]
            {
                () => other.Get(gallery.Id),
                () => other.AdminMedia(gallery.Id),
                () => other.Update(new UpdateClientGalleryCommand(gallery.Id, "Taken over", "taken-over", null, null, null)),
                () => other.SetStatus(gallery.Id, "draft"),
                () => other.Delete(gallery.Id),
                () => other.AddSet(gallery.Id, "Theirs"),
                () => other.UpdateSet(gallery.Id, set, "Renamed"),
                () => other.DeleteSet(gallery.Id, set),
                () => other.ReorderSets(gallery.Id, set),
                () => other.Uploads(gallery.Id, set, new ClientGalleryUploadFile("theirs.jpg", 10)),
                () => other.Finished(gallery.Id, waiting),
                () => other.ReorderMedia(gallery.Id, set, photo.MediaId),
                () => other.DeleteMedia(gallery.Id, photo.MediaId),
                () => other.Reprocess(gallery.Id, waiting),
            };
            foreach (var request in refused)
            {
                await Assert.ThrowsAsync<NotFoundException>(request);
            }

            // A gallery of their own doesn't let them name the first tenant's set, photo or cover either
            var theirs = await other.Create("Theirs");
            await Assert.ThrowsAsync<NotFoundException>(() => other.Uploads(theirs.Id, set, new ClientGalleryUploadFile("theirs.jpg", 10)));
            await Assert.ThrowsAsync<NotFoundException>(() => other.ReorderMedia(theirs.Id, set, photo.MediaId));
            await Assert.ThrowsAsync<NotFoundException>(() => other.UpdateSet(theirs.Id, set, "Renamed"));
            await Assert.ThrowsAsync<ConflictException>(async () => await other.Update(await other.Current(theirs.Id) with { CoverMediaId = photo.MediaId }));
            Assert.Equal(0, await other.DeleteMedia(theirs.Id, photo.MediaId));
            Assert.Equal(0, await other.Finished(theirs.Id, waiting));
            Assert.Equal(0, await other.Reprocess(theirs.Id, waiting));
            await other.ReorderMedia(theirs.Id, theirs.Sets[0].Id, photo.MediaId);

            // Nothing of the first tenant's changed, nothing was queued, linked or written to the edge
            using var fresh = host.OtherContext();
            var stored = fresh.ClientGalleries.Single();
            Assert.Equal((gallery.Title, gallery.Slug, ClientGalleryStatus.Published), (stored.Title, stored.Slug, stored.Status));
            Assert.Equal("Highlights", fresh.ClientGallerySets.Single().Name);
            Assert.Equal(2, fresh.ClientGalleryMedia.Count());
            Assert.All(fresh.ClientGalleryMedia, m => Assert.Equal(set, m.SetId));
            Assert.Empty(world.Queue.Sent);
            Assert.Equal(links, world.Storage.UploadLinks.Count);
            Assert.Equal(edge, world.Edge.Values[$"gallery:test:{gallery.Slug}"]);
            Assert.DoesNotContain(world.Storage.Media.Keys, k => k.StartsWith("other/"));
        }

        [Fact]
        public async Task Another_tenant_can_reach_nothing_of_a_gallery_through_any_public_request()
        {
            var gallery = await kit.Create();
            await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id);
            await kit.Update(await kit.Current(gallery.Id) with { AccessCode = "ABC234" });
            await kit.SetStatus(gallery.Id, "published");
            var token = (await kit.Enter(gallery.Slug, "ABC234")).Token;

            var other = GalleryKit.For(host, world, Other);

            await Assert.ThrowsAsync<NotFoundException>(() => other.Head(gallery.Slug));
            await Assert.ThrowsAsync<NotFoundException>(() => other.Enter(gallery.Slug, "ABC234"));
            await Assert.ThrowsAsync<NotFoundException>(() => other.Media(gallery.Slug, token));
            Assert.Equal(0, host.Context.ClientGalleries.Single().WrongCodeCount);

            // The same slug and code on the other site: the first site's token opens nothing there
            var theirs = await other.Create("Theirs");
            await other.AddReadyPhoto(theirs.Id, theirs.Sets[0].Id);
            await other.Update(await other.Current(theirs.Id) with { Slug = gallery.Slug, AccessCode = "ABC234" });
            await other.SetStatus(theirs.Id, "published");

            Assert.Equal(["code"], (await other.Media(gallery.Slug, token)).Requires);
            Assert.False((await other.Enter(gallery.Slug, null, token)).Granted);
            Assert.Null(world.Tokens.Read("other", token));

            // Each site's slug leads to its own gallery, at its own addresses, with its own signature
            var mine = (await kit.Media(gallery.Slug, token)).List!;
            var theirList = (await other.Media(gallery.Slug, (await other.Enter(gallery.Slug, "ABC234")).Token)).List!;
            Assert.StartsWith("https://images.example.com/galleries/test/", mine.Base);
            Assert.StartsWith("https://images.example.com/galleries/other/", theirList.Base);
            Assert.NotEqual(mine.Sign, theirList.Sign);
            Assert.NotEqual(mine.Media.Single().Id, theirList.Media.Single().Id);
            Assert.Equal(gallery.Id, (await kit.Head(gallery.Slug)).GalleryId);
            Assert.Equal(("other", theirs.Id), ((await other.Head(gallery.Slug)).Tenant, (await other.Head(gallery.Slug)).GalleryId));
        }

        [Fact]
        public async Task A_job_or_sweep_run_as_another_tenant_touches_nothing_of_the_first()
        {
            var gallery = await kit.Create();
            var set = gallery.Sets[0].Id;
            var photo = await kit.AddReadyPhoto(gallery.Id, set);
            await kit.Update(await kit.Current(gallery.Id) with { CoverMediaId = photo.MediaId });
            var waiting = (await kit.Uploads(gallery.Id, set, new ClientGalleryUploadFile("a.jpg", 10))).Uploads[0].MediaId;
            var row = host.Context.ClientGalleryMedia.Single(m => m.MediaId == waiting);
            row.CreatedAt = world.Clock.Now.AddHours(-3);
            await host.Context.SaveChangesAsync();
            world.Storage.Originals[row.OriginalBlobName] = new byte[10];
            world.Queue.Sent.Clear();
            var (media, originals) = (world.Storage.Media.Keys.Order().ToList(), world.Storage.Originals.Keys.Order().ToList());

            var other = GalleryKit.For(host, world, Other);

            // Named for the other tenant, they act only inside that tenant's folder, where none of this is
            Assert.Equal("Removed 0 files", await other.Run(new ClientGalleryJobMessage("other", "delete-gallery", gallery.Id)));
            Assert.Equal("Removed 0 files", await other.Run(new ClientGalleryJobMessage("other", "delete-media", gallery.Id, photo.MediaId)));
            Assert.Equal("Skipped: the gallery is gone", await other.Run(new ClientGalleryJobMessage("other", "delete-covers", gallery.Id)));
            Assert.Equal(ProcessClientGalleryMediaCommandHandler.Gone, await other.Run(new ClientGalleryJobMessage("other", "process", gallery.Id, waiting)));
            await other.Run(new ClientGalleryJobMessage("other", "publish-head", gallery.Id));
            Assert.Equal("Queued 0, removed 0, corrected 0", await other.Sweep());

            // Named for the first tenant, they are refused outright
            await Assert.ThrowsAsync<InvalidOperationException>(() => other.Run(new ClientGalleryJobMessage("test", "delete-gallery", gallery.Id)));

            Assert.Equal(media, world.Storage.Media.Keys.Order());
            Assert.Equal(originals, world.Storage.Originals.Keys.Order());
            Assert.Empty(world.Purger.Purged);
            Assert.Empty(world.Queue.Sent);
            Assert.Empty(world.Edge.Values);
            Assert.Equal(ClientGalleryMediaStatus.Uploading, row.Status);
        }

        [Fact]
        public void Storage_refuses_a_folder_that_isnt_one_tenants_or_one_gallerys()
        {
            Assert.All(new[] { "", " ", "/", "//", "test", "test/a" }, folder => Assert.ThrowsAny<ArgumentException>(() => AzureClientGalleryStorage.RequireFolder(folder)));
            AzureClientGalleryStorage.RequireFolder("test/");
            AzureClientGalleryStorage.RequireFolder($"test/{Guid.NewGuid():D}/");

            Assert.All(new[] { "", "test/", "test/cover-" }, prefix => Assert.ThrowsAny<ArgumentException>(() => AzureClientGalleryStorage.RequireInsideGallery(prefix)));
            AzureClientGalleryStorage.RequireInsideGallery($"test/{Guid.NewGuid():D}/cover-v");
        }

        // ---- A whole site: its export, and its deletion

        private sealed class NoRows : ITenantDataEraser
        {
            public Task<int> EraseAsync(string tenantId, string tenantIdentifier, CancellationToken cancellationToken = default) => Task.FromResult(0);
        }

        [Fact]
        public async Task Deleting_a_site_for_good_takes_its_galleries_off_the_edge_out_of_storage_and_out_of_the_cdn()
        {
            var gallery = await kit.Create();
            var photo = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id);
            await kit.Update(await kit.Current(gallery.Id) with { CoverMediaId = photo.MediaId });
            await kit.SetStatus(gallery.Id, "published");
            var draft = await kit.Create("A draft");

            var other = GalleryKit.For(host, world, Other);
            var theirs = await other.Create("Theirs");
            var theirPhoto = await other.AddReadyPhoto(theirs.Id, theirs.Sets[0].Id);
            await other.SetStatus(theirs.Id, "published");

            // A ZIP of each site, in the third container
            var theirZip = ClientGalleryPaths.ArchivePart("other", theirs.Id, Guid.NewGuid(), 1);
            world.Storage.Archives[ClientGalleryPaths.ArchivePart("test", gallery.Id, Guid.NewGuid(), 1)] = (new byte[10], "application/zip");
            world.Storage.Archives[ClientGalleryPaths.ArchiveManifest("test", gallery.Id, Guid.NewGuid())] = (new byte[2], "application/json");
            world.Storage.Archives[theirZip] = (new byte[10], "application/zip");

            using var platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            var doomed = TestHost.Tenant with { Runtime = RuntimeNames.Cloud, Status = TenantStatusNames.Deleting, DeleteAfter = world.Clock.Now.AddMinutes(-1) };
            platform.Tenants.Add(doomed);
            await platform.SaveChangesAsync();
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(new MultiTenantContext<ElysianTenantInfo> { TenantInfo = doomed });

            await new PurgeSiteCommandHandler(host.Context, platform, new NoRows(), accessor.Object, NullLogger<PurgeSiteCommandHandler>.Instance,
                world.Edge, purger: world.Purger, timeProvider: world.Clock, galleries: world.Storage, galleryUrls: world.Urls).Handle(new PurgeSiteCommand(), default);

            // The edge: only the other site's head is left (a draft never had one)
            Assert.Equal([$"gallery:other:{theirs.Slug}"], world.Edge.Values.Keys);
            Assert.NotEqual(draft.Slug, gallery.Slug);

            // Storage: all three containers, this site's folder only
            Assert.Equal([theirZip], world.Storage.Archives.Keys);
            Assert.All(world.Storage.Media.Keys, k => Assert.StartsWith("other/", k));
            Assert.Equal([theirPhoto.OriginalBlobName], world.Storage.Originals.Keys);
            Assert.Equal(5, world.Storage.Media.Count);

            // The CDN: every display file and cover of this site, and none of the other's
            Assert.Equal(8, world.Purger.Purged.Count);
            Assert.All(world.Purger.Purged, url => Assert.StartsWith($"https://images.example.com/galleries/test/{gallery.Id:D}/", url));
            Assert.Contains($"https://images.example.com/galleries/test/{gallery.Id:D}/cover-v1-800.webp", world.Purger.Purged);
            Assert.Contains($"https://images.example.com/galleries/test/{gallery.Id:D}/{photo.MediaId:D}/v1/web.jpg", world.Purger.Purged);
        }

        [Fact]
        public void A_sites_rows_are_erased_from_the_three_gallery_tables_too()
        {
            Assert.Contains("ClientGallery", RowLevelSecurity.ProtectedTables);
            Assert.Contains("ClientGallerySet", RowLevelSecurity.ProtectedTables);
            Assert.Contains("ClientGalleryMedia", RowLevelSecurity.ProtectedTables);
        }

        [Fact]
        public async Task A_sites_export_lists_its_galleries_with_a_link_to_each_file_as_uploaded_and_no_access_code()
        {
            var gallery = await kit.Create("Smith Wedding", new DateOnly(2026, 10, 3));
            var set = gallery.Sets[0].Id;
            var ceremony = await kit.AddSet(gallery.Id, "Ceremony");
            await kit.UpdateSet(gallery.Id, ceremony.Id, "Ceremony", visibility: "hidden");
            var photo = await kit.AddReadyPhoto(gallery.Id, set, "DSC_0042.jpg");
            await kit.Uploads(gallery.Id, ceremony.Id, new ClientGalleryUploadFile("on-its-way.jpg", 10));
            await kit.Update(await kit.Current(gallery.Id) with { AccessCode = "SECRET9" });

            var other = GalleryKit.For(host, world, Other);
            await other.Create("Theirs");

            var export = await new ExportSiteQueryHandler(host.Context, host.TenantAccessor, world.Clock, null, world.Storage).Handle(new ExportSiteQuery(), default);

            var exported = Assert.Single(export.ClientGalleries!);
            Assert.Equal((gallery.Id, "Smith Wedding", gallery.Slug, "Draft", new DateOnly(2026, 10, 3)), (exported.Id, exported.Title, exported.Slug, exported.Status, exported.EventDate!.Value));
            Assert.Equal([("Highlights", "Public"), ("Ceremony", "Hidden")], exported.Sets.Select(s => (s.Name, s.Visibility)));

            var file = Assert.Single(exported.Sets[0].Photos);
            Assert.Equal((photo.MediaId, "DSC_0042.jpg", 5000L, 3000, 2000), (file.Id, file.FileName, file.FileSize, file.Width!.Value, file.Height!.Value));
            Assert.Equal($"https://storage.example.com/gallery-originals/{photo.OriginalBlobName}?sig=read", file.OriginalUrl);

            // A file that hasn't been measured isn't known to be there, so it has no link
            var pending = Assert.Single(exported.Sets[1].Photos);
            Assert.Equal(("on-its-way.jpg", null), (pending.FileName, pending.OriginalUrl));

            Assert.Equal(world.Clock.Now + ExportSiteQueryHandler.LinkLifetime, export.LinksExpireAt);
            Assert.DoesNotContain("SECRET9", JsonSerializer.Serialize(export));

            // Without gallery storage the galleries are still listed, without links
            var bare = await new ExportSiteQueryHandler(host.Context, host.TenantAccessor, world.Clock).Handle(new ExportSiteQuery(), default);
            Assert.Null(bare.ClientGalleries!.Single().Sets[0].Photos.Single().OriginalUrl);
        }
    }
}
