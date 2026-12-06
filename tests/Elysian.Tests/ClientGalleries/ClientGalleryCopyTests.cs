using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// Moving photos between sets, and copying or moving them to another gallery: one save of new rows, the
    /// copy-media job that copies the files inside storage and makes them photos, and never a step outside
    /// the site's own galleries and folders
    /// </summary>
    public sealed class ClientGalleryCopyTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };

        private readonly GalleryWorld world = new();
        private readonly TestHost host;
        private readonly GalleryKit kit;

        public ClientGalleryCopyTests()
        {
            // Rows are stamped by the world's clock, so the sweep's hour can pass
            host = new TestHost(clock: world.Clock);
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        private ClientGalleryMedia Row(Guid mediaId) => host.Context.ClientGalleryMedia.Single(m => m.MediaId == mediaId);
        private ClientGallery Gallery(Guid id) => host.Context.ClientGalleries.Single(g => g.GalleryId == id);

        /// <summary>Two galleries of this site: one with two ready photos, one with a set to take them</summary>
        private async Task<(Guid From, Guid FromSet, ClientGalleryMedia A, ClientGalleryMedia B, Guid To, Guid ToSet)> TwoGalleries()
        {
            var (from, a) = await kit.Published(title: "Smith Wedding");
            var b = await kit.AddReadyPhoto(from.Id, from.Sets[0].Id, "DSC_0043.jpg");
            var to = await kit.Create("Smith Album");
            return (from.Id, from.Sets[0].Id, a, b, to.Id, to.Sets[0].Id);
        }

        // ---- Inside one gallery

        [Fact]
        public async Task A_move_inside_a_gallery_changes_the_set_puts_them_at_its_end_in_their_order_and_touches_no_file()
        {
            var gallery = await kit.Create();
            var first = gallery.Sets[0].Id;
            var second = (await kit.AddSet(gallery.Id, "Party")).Id;
            var a = await kit.AddReadyPhoto(gallery.Id, first, "a.jpg");
            var b = await kit.AddReadyPhoto(gallery.Id, first, "b.jpg");
            var already = await kit.AddReadyPhoto(gallery.Id, second, "c.jpg");
            var files = (world.Storage.Media.Count, world.Storage.Originals.Count);
            var version = Gallery(gallery.Id).ContentVersion;

            // Named out of order, and one already there
            Assert.Equal(2, (await kit.Move(gallery.Id, second, b.MediaId, already.MediaId, a.MediaId)).Moved);

            Assert.Equal([already.MediaId, a.MediaId, b.MediaId],
                host.Context.ClientGalleryMedia.Where(m => m.SetId == second).OrderBy(m => m.SortOrder).Select(m => m.MediaId));
            Assert.Equal(version + 1, Gallery(gallery.Id).ContentVersion);
            Assert.Equal(files, (world.Storage.Media.Count, world.Storage.Originals.Count));
            Assert.Empty(world.Storage.ServerCopies);
            Assert.Equal(0, (await kit.Move(gallery.Id, second, a.MediaId)).Moved);
        }

        [Fact]
        public async Task A_move_inside_a_gallery_naming_a_photo_or_set_from_elsewhere_changes_nothing()
        {
            var (from, fromSet, a, _, to, toSet) = await TwoGalleries();
            var elsewhere = await kit.AddReadyPhoto(to, toSet);

            await Assert.ThrowsAsync<NotFoundException>(() => kit.Move(from, fromSet, a.MediaId, elsewhere.MediaId));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Move(from, toSet, a.MediaId));
            Assert.Equal((fromSet, toSet), (Row(a.MediaId).SetId, Row(elsewhere.MediaId).SetId));
        }

        // ---- Copy

        [Fact]
        public async Task A_copy_saves_a_processing_row_per_photo_then_the_job_copies_the_files_inside_storage_and_makes_it_a_photo()
        {
            var (from, _, a, b, to, toSet) = await TwoGalleries();
            var before = (Gallery(from).StoredBytes, Gallery(to).StoredBytes, Gallery(to).ContentVersion);
            world.Queue.Sent.Clear();

            Assert.Equal(2, (await kit.Copy(from, to, toSet, false, b.MediaId, a.MediaId)).Queued);

            // In the order they were in, at the end of the set, holding their size against the allowance
            var copies = host.Context.ClientGalleryMedia.Where(m => m.GalleryId == to).OrderBy(m => m.SortOrder).ToList();
            Assert.Equal([a.MediaId, b.MediaId], copies.Select(c => c.CopyOfMediaId!.Value));
            Assert.All(copies, c =>
            {
                Assert.Equal((ClientGalleryMediaStatus.Processing, false, toSet), (c.Status, c.MovesSource, c.SetId));
                Assert.Equal(Row(c.CopyOfMediaId!.Value).OriginalSize + Row(c.CopyOfMediaId!.Value).DerivedSize, c.DeclaredSize);
                Assert.Equal(ClientGalleryPaths.Original("test", to, c.MediaId, "x.jpg"), c.OriginalBlobName);
            });
            var listed = (await kit.AdminMedia(to)).Media;
            Assert.All(listed, m => Assert.True(m.Copying));
            Assert.All((await kit.AdminMedia(from)).Media, m => Assert.Equal((false, (string?)null), (m.Copying, m.Moving)));
            Assert.Equal(copies.Select(c => c.MediaId).Order(), world.Queue.Of(ClientGalleryJobNames.CopyMedia).Select(m => m.MediaId!.Value).Order());
            Assert.All(world.Queue.Of(ClientGalleryJobNames.CopyMedia), m => Assert.Equal((to, "test"), (m.GalleryId, m.Tenant)));

            Assert.Equal(2, await kit.Drain(ClientGalleryJobNames.CopyMedia));

            var made = host.Context.ClientGalleryMedia.Where(m => m.GalleryId == to).OrderBy(m => m.SortOrder).ToList();
            Assert.All(made, m => Assert.Equal((ClientGalleryMediaStatus.Ready, (Guid?)null), (m.Status, m.CopyOfMediaId)));
            Assert.Equal([(a.OriginalSize, a.DerivedSize, a.Width, a.Version), (b.OriginalSize, b.DerivedSize, b.Width, b.Version)],
                made.Select(m => (m.OriginalSize, m.DerivedSize, m.Width, m.Version)));
            Assert.Equal([a.OriginalFileName, b.OriginalFileName], made.Select(m => m.OriginalFileName));

            // Every file, under the new photo, copied inside the account, and every name this site's
            Assert.True(world.Storage.Originals.ContainsKey(made[0].OriginalBlobName));
            Assert.Equal(world.Storage.Media.Keys.Count(k => k.StartsWith(ClientGalleryPaths.MediaFolder("test", from, a.MediaId))),
                world.Storage.Media.Keys.Count(k => k.StartsWith(ClientGalleryPaths.MediaFolder("test", to, made[0].MediaId))));
            Assert.True(world.Storage.Media.ContainsKey(ClientGalleryPaths.Variant("test", to, made[0].MediaId, a.Version, 400)));
            Assert.All(world.Storage.ServerCopies, c => Assert.True(c.From.StartsWith("test/") && c.To.StartsWith("test/")));

            // The destination grows and its content moves on; the source keeps everything
            Assert.Equal(before.Item1, Gallery(from).StoredBytes);
            Assert.Equal(before.Item2 + a.OriginalSize + a.DerivedSize + b.OriginalSize + b.DerivedSize, Gallery(to).StoredBytes);
            Assert.Equal(before.Item3 + 2, Gallery(to).ContentVersion);
            Assert.Equal(2, host.Context.ClientGalleryMedia.Count(m => m.GalleryId == from));
            Assert.Empty(world.Queue.Of(ClientGalleryJobNames.DeleteMedia));
            Assert.All((await kit.AdminMedia(to)).Media, m => Assert.Equal(("ready", false), (m.Status, m.Copying)));
        }

        [Fact]
        public async Task A_copy_into_another_set_of_the_same_gallery_is_a_copy()
        {
            var gallery = await kit.Create();
            var party = (await kit.AddSet(gallery.Id, "Party")).Id;
            var photo = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id);

            await kit.Copy(gallery.Id, gallery.Id, party, false, photo.MediaId);
            await kit.Drain(ClientGalleryJobNames.CopyMedia);

            Assert.Equal(2, host.Context.ClientGalleryMedia.Count(m => m.GalleryId == gallery.Id && m.Status == ClientGalleryMediaStatus.Ready));
            Assert.Single(host.Context.ClientGalleryMedia.Where(m => m.SetId == party));
        }

        [Fact]
        public async Task The_job_run_twice_copies_once()
        {
            var (from, _, a, _, to, toSet) = await TwoGalleries();
            await kit.Copy(from, to, toSet, false, a.MediaId);
            var copy = host.Context.ClientGalleryMedia.Single(m => m.GalleryId == to);
            var before = Gallery(to).StoredBytes;

            Assert.Equal(ProcessClientGalleryCopyCommandHandler.Copied, await kit.CopyJob(to, copy.MediaId));
            Assert.Equal(ProcessClientGalleryCopyCommandHandler.AlreadyDone, await kit.CopyJob(to, copy.MediaId));
            Assert.Equal(ProcessClientGalleryCopyCommandHandler.AlreadyDone, await kit.Run(new ClientGalleryJobMessage("test", ClientGalleryJobNames.CopyMedia, to, copy.MediaId)));

            Assert.Equal(before + a.OriginalSize + a.DerivedSize, Gallery(to).StoredBytes);
            Assert.Single(host.Context.ClientGalleryMedia.Where(m => m.GalleryId == to));
        }

        // ---- Move to another gallery

        [Fact]
        public async Task A_move_copies_then_deletes_the_source_in_the_same_save_and_its_files_go_later()
        {
            var (from, _, a, b, to, toSet) = await TwoGalleries();
            // The source's cover is one of the photos that moves
            await kit.Update(await kit.Current(from) with { CoverMediaId = a.MediaId });
            var head = world.Edge.Values[$"gallery:test:{Gallery(from).Slug}"];
            var before = (Gallery(from).StoredBytes, Gallery(from).ContentVersion, Gallery(from).HeadVersion);
            world.Queue.Sent.Clear();

            Assert.Equal(1, (await kit.Copy(from, to, toSet, true, a.MediaId)).Queued);
            Assert.Equal(["Smith Album", null], (await kit.AdminMedia(from)).Media.OrderBy(m => m.Id == a.MediaId ? 0 : 1).Select(m => m.Moving));

            Assert.Equal(1, await kit.Drain(ClientGalleryJobNames.CopyMedia));

            Assert.Null(host.Context.ClientGalleryMedia.SingleOrDefault(m => m.MediaId == a.MediaId));
            Assert.Equal([b.MediaId], host.Context.ClientGalleryMedia.Where(m => m.GalleryId == from).Select(m => m.MediaId));
            var moved = host.Context.ClientGalleryMedia.Single(m => m.GalleryId == to);
            Assert.Equal((ClientGalleryMediaStatus.Ready, false, (Guid?)null), (moved.Status, moved.MovesSource, moved.CopyOfMediaId));

            // The source gallery loses the photo's bytes and its cover, and the edge is told
            var source = Gallery(from);
            Assert.Equal(before.Item1 - a.OriginalSize - a.DerivedSize, source.StoredBytes);
            Assert.Equal(before.Item2 + 1, source.ContentVersion);
            Assert.Null(source.CoverMediaId);
            Assert.Equal(before.Item3 + 1, source.HeadVersion);
            Assert.NotEqual(head, world.Edge.Values[$"gallery:test:{source.Slug}"]);
            Assert.Single(world.Queue.Of(ClientGalleryJobNames.DeleteCovers));

            // Its files a while later, by the job that refuses while a row is there
            var removal = Assert.Single(world.Queue.Sent, s => s.Message.Job == ClientGalleryJobNames.DeleteMedia);
            Assert.Equal((from, a.MediaId), (removal.Message.GalleryId, removal.Message.MediaId!.Value));
            Assert.Equal(TimeSpan.FromMinutes(world.Settings.ReplacedFilesDelayMinutes), removal.Delay);
            Assert.Null((await kit.AdminMedia(from)).Media.Single().Moving);
        }

        [Fact]
        public async Task A_move_inside_one_gallery_is_refused_on_this_route()
        {
            var gallery = await kit.Create();
            var photo = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id);

            Assert.Equal(ClientGalleryCopies.MoveInside, Assert.Single(new CopyClientGalleryMediaCommandValidator()
                .Validate(new CopyClientGalleryMediaCommand(gallery.Id, [photo.MediaId], gallery.Id, gallery.Sets[0].Id, true)).Errors).ErrorMessage);
            await Assert.ThrowsAsync<CustomValidationException>(() => kit.Copy(gallery.Id, gallery.Id, gallery.Sets[0].Id, true, photo.MediaId));
            Assert.Single(host.Context.ClientGalleryMedia);
        }

        [Fact]
        public async Task Only_ready_photos_go_and_a_photo_being_moved_is_not_moved_or_copied_again()
        {
            var (from, fromSet, a, b, to, toSet) = await TwoGalleries();
            var arriving = (await kit.Uploads(from, fromSet, new ClientGalleryUploadFile("new.jpg", 5000))).Uploads.Single();

            Assert.Equal(ClientGalleryCopies.NotReady,
                (await Assert.ThrowsAsync<ConflictException>(() => kit.Copy(from, to, toSet, false, a.MediaId, arriving.MediaId))).Message);

            await kit.Copy(from, to, toSet, true, a.MediaId);
            Assert.Equal(ClientGalleryCopies.BeingMoved, (await Assert.ThrowsAsync<ConflictException>(() => kit.Copy(from, to, toSet, true, a.MediaId))).Message);
            Assert.Equal(ClientGalleryCopies.BeingMoved, (await Assert.ThrowsAsync<ConflictException>(() => kit.Copy(from, to, toSet, false, b.MediaId, a.MediaId))).Message);

            // A copy row on its way is not a photo to copy
            var copyRow = host.Context.ClientGalleryMedia.Single(m => m.GalleryId == to);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Copy(to, from, fromSet, false, copyRow.MediaId));
            Assert.Single(host.Context.ClientGalleryMedia.Where(m => m.GalleryId == to));
        }

        [Fact]
        public async Task A_copy_must_fit_in_the_allowance_and_a_move_is_not_checked()
        {
            var (from, _, a, _, to, toSet) = await TwoGalleries();
            var limited = kit.With(TestHost.Tenant with { Runtime = RuntimeNames.Cloud, DeliveryQuotaGb = 1 });
            Gallery(from).StoredBytes = 1024L * 1024 * 1024 - 10;
            await host.Context.SaveChangesAsync();

            await Assert.ThrowsAsync<ConflictException>(() => limited.Copy(from, to, toSet, false, a.MediaId));
            Assert.Empty(host.Context.ClientGalleryMedia.Where(m => m.GalleryId == to));

            Assert.Equal(1, (await limited.Copy(from, to, toSet, true, a.MediaId)).Queued);
        }

        [Fact]
        public async Task A_source_deleted_before_the_job_leaves_the_copy_failed_and_nothing_else_happens()
        {
            var (from, _, a, _, to, toSet) = await TwoGalleries();
            await kit.Copy(from, to, toSet, true, a.MediaId);
            await kit.DeleteMedia(from, a.MediaId);
            var copy = host.Context.ClientGalleryMedia.Single(m => m.GalleryId == to);
            var storedBefore = Gallery(to).StoredBytes;
            world.Queue.Sent.Clear();

            Assert.StartsWith("Failed", await kit.CopyJob(to, copy.MediaId));

            Assert.Equal((ClientGalleryMediaStatus.Failed, ClientGalleryCopies.SourceGone), (Row(copy.MediaId).Status, Row(copy.MediaId).ProcessingError));
            Assert.Empty(world.Storage.ServerCopies);
            Assert.Empty(world.Queue.Sent);
            Assert.Equal(storedBefore, Gallery(to).StoredBytes);
        }

        [Fact]
        public async Task A_copy_that_fails_on_storage_is_marked_failed_thrown_for_the_queue_and_retry_copies_it()
        {
            var (from, _, a, _, to, toSet) = await TwoGalleries();
            await kit.Copy(from, to, toSet, false, a.MediaId);
            var copy = host.Context.ClientGalleryMedia.Single(m => m.GalleryId == to);
            world.Storage.Broken = true;

            await Assert.ThrowsAsync<IOException>(() => kit.CopyJob(to, copy.MediaId));
            Assert.Equal((ClientGalleryMediaStatus.Failed, ClientGalleryCopies.Unexpected), (Row(copy.MediaId).Status, Row(copy.MediaId).ProcessingError));

            world.Storage.Broken = false;
            world.Queue.Sent.Clear();
            Assert.Equal(1, await kit.Reprocess(to, copy.MediaId));
            Assert.Equal(ClientGalleryJobNames.CopyMedia, Assert.Single(world.Queue.Sent).Message.Job);
            await kit.Drain(ClientGalleryJobNames.CopyMedia);
            Assert.Equal(ClientGalleryMediaStatus.Ready, Row(copy.MediaId).Status);
        }

        [Fact]
        public async Task The_sweep_queues_again_a_copy_still_processing_after_an_hour_and_processing_leaves_copies_alone()
        {
            var (from, _, a, b, to, toSet) = await TwoGalleries();
            await kit.Copy(from, to, toSet, false, a.MediaId, b.MediaId);
            var copies = host.Context.ClientGalleryMedia.Where(m => m.GalleryId == to).OrderBy(m => m.SortOrder).ToList();
            // Two hours on, the second was retried ten minutes ago; the first has heard nothing
            world.Clock.Now = world.Clock.Now.AddHours(2).AddMinutes(-10);
            await kit.Reprocess(to, copies[1].MediaId);
            world.Clock.Now = world.Clock.Now.AddMinutes(10);
            world.Queue.Sent.Clear();

            Assert.Contains("copies queued again 1,", await kit.Sweep());
            var queued = Assert.Single(world.Queue.Sent).Message;
            Assert.Equal((ClientGalleryJobNames.CopyMedia, copies[0].MediaId), (queued.Job, queued.MediaId!.Value));
            // Touched: not again until another hour has passed
            world.Queue.Sent.Clear();
            world.Clock.Now = world.Clock.Now.AddMinutes(30);
            Assert.DoesNotContain("copies", await kit.Sweep());
            Assert.Empty(world.Queue.Sent);

            Assert.Equal(ProcessClientGalleryMediaCommandHandler.NotAnUpload, await kit.Process(to, copies[1].MediaId));
            Assert.Equal(ClientGalleryMediaStatus.Processing, Row(copies[1].MediaId).Status);
        }

        // ---- Another site

        [Fact]
        public async Task A_copy_or_move_to_a_gallery_or_set_of_another_site_is_refused_and_nothing_is_saved_or_queued()
        {
            var (from, fromSet, a, _, _, _) = await TwoGalleries();
            var other = GalleryKit.For(host, world, Other);
            var theirs = await other.Create("Theirs");
            world.Queue.Sent.Clear();

            await Assert.ThrowsAsync<NotFoundException>(() => kit.Copy(from, theirs.Id, theirs.Sets[0].Id, false, a.MediaId));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Copy(from, theirs.Id, theirs.Sets[0].Id, true, a.MediaId));
            // Their set, named against this site's own gallery
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Copy(from, from, theirs.Sets[0].Id, false, a.MediaId));
            // Their site, naming this site's photos
            await Assert.ThrowsAsync<NotFoundException>(() => other.Copy(theirs.Id, theirs.Id, theirs.Sets[0].Id, false, a.MediaId));
            await Assert.ThrowsAsync<NotFoundException>(() => other.Copy(from, theirs.Id, theirs.Sets[0].Id, true, a.MediaId));
            await Assert.ThrowsAsync<NotFoundException>(() => other.Move(from, fromSet, a.MediaId));

            Assert.Equal(2, host.Context.ClientGalleryMedia.Count());
            Assert.Empty(other.Context.ClientGalleryMedia);
            Assert.Empty(world.Queue.Sent);
        }

        [Fact]
        public async Task A_copy_row_of_another_site_naming_this_sites_photo_finds_nothing_to_copy()
        {
            var (_, _, a, _, _, _) = await TwoGalleries();
            var other = GalleryKit.For(host, world, Other);
            var theirs = await other.Create("Theirs");
            // A row that could only be made by hand: their copy pointing at this site's photo
            var forged = new ClientGalleryMedia
            {
                MediaId = Guid.NewGuid(), GalleryId = theirs.Id, SetId = theirs.Sets[0].Id, OriginalFileName = "x.jpg",
                OriginalBlobName = $"other/{theirs.Id:N}/x/original.jpg", Status = ClientGalleryMediaStatus.Processing,
                CopyOfMediaId = a.MediaId, MovesSource = true,
            };
            other.Context.ClientGalleryMedia.Add(forged);
            await other.Context.SaveChangesAsync();

            Assert.StartsWith("Failed", await other.CopyJob(theirs.Id, forged.MediaId));
            // A message for one site never runs in another
            await Assert.ThrowsAsync<InvalidOperationException>(() => other.Run(new ClientGalleryJobMessage("test", ClientGalleryJobNames.CopyMedia, theirs.Id, forged.MediaId)));
            // This site's job for their row finds no such row
            Assert.Equal(ProcessClientGalleryCopyCommandHandler.Gone, await kit.CopyJob(theirs.Id, forged.MediaId));

            Assert.Empty(world.Storage.ServerCopies);
            Assert.Equal(ClientGalleryMediaStatus.Ready, Row(a.MediaId).Status);
            Assert.False(Row(a.MediaId).IsDeleted);
        }
    }
}
