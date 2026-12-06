using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// Replacing a photo: a new row and a new id for the file, the swap when its display sizes are made, what
    /// follows the photo across, what happens when anything gets there first, and that no site can reach
    /// another's photos
    /// </summary>
    public sealed class ClientGalleryReplaceTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };

        private readonly GalleryWorld world = new();
        private readonly TestHost host;
        private readonly GalleryKit kit;

        public ClientGalleryReplaceTests()
        {
            host = new TestHost(clock: world.Clock);
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        private static byte[] Jpeg(int width = 1200, int height = 800)
        {
            using var image = new Image<Rgb24>(width, height, new Rgb24(40, 90, 160));
            using var stream = new MemoryStream();
            image.Save(stream, new JpegEncoder { Quality = 85 });
            return stream.ToArray();
        }

        private ClientGalleryMedia Row(Guid mediaId) => host.Context.ClientGalleryMedia.IgnoreQueryFilters().Single(m => m.MediaId == mediaId);
        private ClientGallery Gallery(Guid id) => host.Context.ClientGalleries.Single(g => g.GalleryId == id);

        /// <summary>Asks to replace a photo with a file, and uploads the file to the link it was given</summary>
        private async Task<ClientGalleryReplaceUploadModel> Replacing(Guid galleryId, Guid photoId, string fileName = "DSC_0042-edit.jpg", byte[]? file = null,
            GalleryKit? of = null)
        {
            file ??= Jpeg();
            var upload = Assert.Single((await (of ?? kit).Replace(galleryId, new ClientGalleryReplaceFile(photoId, fileName, file.LongLength))).Uploads);
            world.Storage.Originals[Row(upload.MediaId).OriginalBlobName] = file;
            return upload;
        }

        private List<(ClientGalleryJobMessage Message, TimeSpan? Delay)> Queued(string job, Guid mediaId) =>
            [.. world.Queue.Sent.Where(s => s.Message.Job == job && s.Message.MediaId == mediaId)];

        // ---- Asking

        [Fact]
        public async Task A_replacement_is_a_new_row_with_its_own_id_and_link_and_the_old_photo_is_shown_until_the_swap()
        {
            var (gallery, photo) = await kit.Published();
            var stored = Gallery(gallery.Id).StoredBytes;

            var upload = (await kit.Replace(gallery.Id, new ClientGalleryReplaceFile(photo.MediaId, "folder/DSC_0042-edit.JPG", 4000))).Uploads.Single();

            Assert.NotEqual(photo.MediaId, upload.MediaId);
            Assert.Equal(photo.MediaId, upload.Replaces);
            var row = Row(upload.MediaId);
            Assert.Equal(row.OriginalBlobName, world.Storage.UploadLinks[^1]);
            Assert.Contains(row.OriginalBlobName, upload.UploadUrl);
            Assert.Equal((photo.MediaId, ClientGalleryMediaStatus.Uploading, "DSC_0042-edit.JPG", 4000L, photo.SetId, photo.SortOrder),
                (row.ReplacesMediaId!.Value, row.Status, row.OriginalFileName, row.DeclaredSize, row.SetId, row.SortOrder));
            Assert.Equal(ClientGalleryPaths.Original("test", gallery.Id, upload.MediaId, "DSC_0042-edit.JPG"), row.OriginalBlobName);
            Assert.StartsWith($"test/{gallery.Id:D}/{upload.MediaId:D}/", row.OriginalBlobName);

            // Not a photo yet: listed nowhere, counted nowhere, and the old photo carries it
            var media = (await kit.AdminMedia(gallery.Id)).Media;
            var item = Assert.Single(media);
            Assert.Equal(photo.MediaId, item.Id);
            Assert.Equal(new ClientGalleryReplacingModel("uploading", "DSC_0042-edit.JPG", null), item.Replacing);
            Assert.Equal(1, (await kit.Get(gallery.Id)).Photos);
            Assert.Equal(1, (await kit.Get(gallery.Id)).Sets[0].Photos);
            Assert.Equal(1, (await kit.List()).Single().Photos);
            Assert.Equal([photo.MediaId], (await kit.Media(gallery.Slug)).List!.Media.Select(m => m.Id));
            Assert.Equal(stored, Gallery(gallery.Id).StoredBytes);
        }

        [Fact]
        public async Task Only_a_ready_photo_of_this_gallery_can_be_replaced_and_a_list_with_one_that_isnt_changes_nothing()
        {
            var (gallery, photo) = await kit.Published();
            var other = await kit.Create("Other gallery");
            var theirs = await kit.AddReadyPhoto(other.Id, other.Sets[0].Id);
            var uploading = (await kit.Uploads(gallery.Id, gallery.Sets[0].Id, new ClientGalleryUploadFile("new.jpg", 100))).Uploads.Single();
            var pending = await Replacing(gallery.Id, photo.MediaId);
            var before = host.Context.ClientGalleryMedia.Count();

            ClientGalleryReplaceFile File(Guid id) => new(id, "x.jpg", 100);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Replace(gallery.Id, File(Guid.NewGuid())));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Replace(gallery.Id, File(theirs.MediaId)));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Replace(gallery.Id, File(photo.MediaId), File(theirs.MediaId)));
            // A replacement is not a photo that can itself be replaced
            await Assert.ThrowsAsync<NotFoundException>(() => kit.Replace(gallery.Id, File(pending.MediaId)));
            var notReady = await Assert.ThrowsAsync<ConflictException>(() => kit.Replace(gallery.Id, File(uploading.MediaId)));
            Assert.Equal("Only a photo that has finished processing can be replaced.", notReady.Message);
            await Assert.ThrowsAsync<ConflictException>(() => kit.Replace(gallery.Id, File(photo.MediaId), File(uploading.MediaId)));
            await Assert.ThrowsAsync<CustomValidationException>(() => kit.Replace(gallery.Id, File(photo.MediaId), File(photo.MediaId)));

            Assert.Equal(before, host.Context.ClientGalleryMedia.Count());
            Assert.Equal(pending.MediaId, Assert.Single(host.Context.ClientGalleryMedia, m => m.ReplacesMediaId != null).MediaId);
        }

        [Fact]
        public void A_replacement_file_follows_the_upload_rules_with_the_same_words()
        {
            var settings = Options.Create(new ClientGallerySettings());
            string[] Errors(params ClientGalleryReplaceFile[] files) =>
                [.. new ReplaceClientGalleryMediaCommandValidator(settings).Validate(new ReplaceClientGalleryMediaCommand(Guid.NewGuid(), [.. files])).Errors.Select(e => e.ErrorMessage)];
            string[] UploadErrors(params ClientGalleryUploadFile[] files) =>
                [.. new CreateClientGalleryUploadsCommandValidator(settings).Validate(new CreateClientGalleryUploadsCommand(Guid.NewGuid(), Guid.NewGuid(), [.. files])).Errors.Select(e => e.ErrorMessage)];
            var id = Guid.NewGuid();

            Assert.Empty(Errors(new ClientGalleryReplaceFile(id, "DSC_0042.jpg", 100)));
            Assert.Equal(["Choose at least one photo to replace."], Errors());
            Assert.Equal(["Up to 50 photos can be replaced at a time."], Errors([.. Enumerable.Range(0, 51).Select(_ => new ClientGalleryReplaceFile(Guid.NewGuid(), "a.jpg", 1))]));
            Assert.Equal(["Each photo can only be replaced by one file at a time."], Errors(new(id, "a.jpg", 1), new(id, "b.jpg", 1)));
            foreach (var (name, size) in new[] { ("notes.pdf", 100L), ("DSC_0042.jpg", 0L), ("DSC_0042.jpg", 999L * 1024 * 1024 * 1024), ("", 100L) })
            {
                Assert.Equal(UploadErrors(new ClientGalleryUploadFile(name, size)), Errors(new ClientGalleryReplaceFile(id, name, size)));
                Assert.NotEmpty(Errors(new ClientGalleryReplaceFile(id, name, size)));
            }
        }

        [Fact]
        public async Task The_new_files_must_fit_in_the_allowance_and_a_replacement_dropped_gives_its_room_back()
        {
            var limited = kit.With(TestHost.Tenant with { Runtime = RuntimeNames.Cloud, DeliveryQuotaGb = 1 });
            var (gallery, photo) = await limited.Published();
            const long file = 300L * 1024 * 1024;
            Gallery(gallery.Id).StoredBytes = 512L * 1024 * 1024;
            await host.Context.SaveChangesAsync();

            await limited.Replace(gallery.Id, new ClientGalleryReplaceFile(photo.MediaId, "a.jpg", file));
            // The one on its way is dropped by this one, so its room is this one's
            await limited.Replace(gallery.Id, new ClientGalleryReplaceFile(photo.MediaId, "b.jpg", file));

            var second = await limited.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, "second.jpg");
            await Assert.ThrowsAsync<ConflictException>(() => limited.Replace(gallery.Id, new ClientGalleryReplaceFile(second.MediaId, "c.jpg", file)));
            Assert.Single(host.Context.ClientGalleryMedia, m => m.ReplacesMediaId != null);
        }

        // ---- The swap

        [Fact]
        public async Task The_swap_puts_the_new_photo_in_the_old_ones_place_with_its_favorites_comments_and_downloads()
        {
            var (gallery, photo) = await kit.Published();
            await kit.Update(await kit.Current(gallery.Id) with { Favorites = ClientGalleryFavorites.ForNewGallery with { Comments = true } });
            var neighbour = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, "DSC_0043.jpg");
            var jo = (await kit.Register(gallery.Slug, "jo@example.com", "Jo")).Token!;
            await kit.Favorite(gallery.Slug, jo, add: [photo.MediaId, neighbour.MediaId]);
            await kit.Comment(gallery.Slug, jo, photo.MediaId, "Brighter, please");
            host.Context.ClientGalleryDownloads.Add(new ClientGalleryDownload
            {
                GalleryId = gallery.Id, Email = "jo@example.com", Kind = ClientGalleryDownloadKinds.Photo, Size = "original", MediaId = photo.MediaId, Photos = 1, Bytes = 5000,
            });
            await host.Context.SaveChangesAsync();

            var upload = await Replacing(gallery.Id, photo.MediaId);
            // Moved and hidden after the replace was asked for: the swap takes the photo as it is then
            var party = await kit.AddSet(gallery.Id, "Party");
            await kit.ReorderMedia(gallery.Id, party.Id, photo.MediaId);
            await kit.MediaVisibility(gallery.Id, ClientGalleryMediaVisibilities.Contacts, photo.MediaId);
            var old = Row(photo.MediaId);
            var before = Gallery(gallery.Id);
            var (stored, content, head) = (before.StoredBytes, before.ContentVersion, before.HeadVersion);
            var oldBytes = old.OriginalSize + old.DerivedSize;

            Assert.Equal(1, await kit.Finished(gallery.Id, upload.MediaId));
            Assert.Equal(ProcessClientGalleryMediaCommandHandler.Swapped, await kit.Process(gallery.Id, upload.MediaId));

            var swapped = Row(upload.MediaId);
            Assert.Equal((ClientGalleryMediaStatus.Ready, (Guid?)null, party.Id, old.SortOrder, true, false, "DSC_0042-edit.jpg", 1),
                (swapped.Status, swapped.ReplacesMediaId, swapped.SetId, swapped.SortOrder, swapped.IsClientPrivate, swapped.IsHidden, swapped.OriginalFileName, swapped.Version));
            Assert.True(Row(photo.MediaId).IsDeleted);

            // The total gains the new photo and loses the old; the content moves once; the head is untouched
            var after = Gallery(gallery.Id);
            Assert.Equal(stored - oldBytes + swapped.OriginalSize + swapped.DerivedSize, after.StoredBytes);
            Assert.Equal((content + 1, head), (after.ContentVersion, after.HeadVersion));

            // What visitors chose, wrote and downloaded is of the new photo
            Assert.Equal(new[] { neighbour.MediaId, upload.MediaId }.Order(), host.Context.ClientGalleryFavorites.Select(f => f.MediaId).ToList().Order());
            Assert.Equal(upload.MediaId, host.Context.ClientGalleryComments.Single().MediaId);
            Assert.Equal(upload.MediaId, host.Context.ClientGalleryDownloads.Single().MediaId);

            // Listed where the old one was, with nothing on its way
            var item = (await kit.AdminMedia(gallery.Id)).Media.Single(m => m.Id == upload.MediaId);
            Assert.Null(item.Replacing);
            Assert.DoesNotContain((await kit.AdminMedia(gallery.Id)).Media, m => m.Id == photo.MediaId);
            Assert.Equal(2, (await kit.Get(gallery.Id)).Photos);

            // The old photo's files go ten minutes later, and not before the row has gone
            var (message, delay) = Assert.Single(Queued(ClientGalleryJobNames.DeleteMedia, photo.MediaId));
            Assert.Equal(TimeSpan.FromMinutes(10), delay);
            var oldFolder = ClientGalleryPaths.MediaFolder("test", gallery.Id, photo.MediaId);
            Assert.Contains(world.Storage.Media.Keys, k => k.StartsWith(oldFolder));
            await kit.Run(message);
            Assert.DoesNotContain(world.Storage.Media.Keys, k => k.StartsWith(oldFolder));
            Assert.Contains(world.Storage.Media.Keys, k => k.StartsWith(ClientGalleryPaths.MediaFolder("test", gallery.Id, upload.MediaId)));
            // ... and the favorites and comment, now of the new photo, stay
            Assert.Equal(2, host.Context.ClientGalleryFavorites.Count());
            Assert.Single(host.Context.ClientGalleryComments);
        }

        [Fact]
        public async Task A_cover_follows_its_photo_to_a_new_cover_address_and_keeps_its_focal_point()
        {
            var (gallery, photo) = await kit.Published();
            await kit.Update(await kit.Current(gallery.Id) with { CoverMediaId = photo.MediaId, CoverFocusX = 0.2, CoverFocusY = 0.7 });
            var coverVersion = Gallery(gallery.Id).CoverVersion;
            var head = Gallery(gallery.Id).HeadVersion;
            var upload = await Replacing(gallery.Id, photo.MediaId, file: Jpeg(2400, 1600));
            world.Queue.Sent.Clear();

            Assert.Equal(ProcessClientGalleryMediaCommandHandler.Swapped, await kit.Process(gallery.Id, upload.MediaId));

            var row = Gallery(gallery.Id);
            Assert.Equal((upload.MediaId, coverVersion + 1, head + 1, 0.2, 0.7), (row.CoverMediaId!.Value, row.CoverVersion, row.HeadVersion, row.CoverFocusX, row.CoverFocusY));
            Assert.Contains(world.Storage.Media.Keys, k => k.StartsWith($"test/{gallery.Id:D}/cover-v{coverVersion + 1}-"));
            // The head says so, and the old cover's files are queued to go
            Assert.Contains(upload.MediaId.ToString(), System.Text.Json.JsonSerializer.Serialize(await kit.Get(gallery.Id)));
            Assert.Contains($"cover-v{coverVersion + 1}", world.Edge.Values.Single().Value);
            Assert.Contains(world.Queue.Sent, s => s.Message.Job == ClientGalleryJobNames.DeleteCovers);
        }

        [Fact]
        public async Task A_replacement_processed_twice_swaps_once()
        {
            var (gallery, photo) = await kit.Published();
            var upload = await Replacing(gallery.Id, photo.MediaId);

            await kit.Process(gallery.Id, upload.MediaId);
            var once = (Gallery(gallery.Id).StoredBytes, Gallery(gallery.Id).ContentVersion, world.Queue.Sent.Count);

            Assert.Equal(ProcessClientGalleryMediaCommandHandler.AlreadyDone, await kit.Process(gallery.Id, upload.MediaId));
            Assert.Equal(once, (Gallery(gallery.Id).StoredBytes, Gallery(gallery.Id).ContentVersion, world.Queue.Sent.Count));
        }

        [Fact]
        public async Task A_photo_deleted_while_its_replacement_was_prepared_takes_the_replacement_with_it()
        {
            var (gallery, photo) = await kit.Published();
            var upload = await Replacing(gallery.Id, photo.MediaId);
            await kit.DeleteMedia(gallery.Id, photo.MediaId);
            var stored = Gallery(gallery.Id).StoredBytes;

            Assert.Equal($"Dropped: {ClientGalleryReplacements.OldGone}", await kit.Process(gallery.Id, upload.MediaId));

            Assert.True(Row(upload.MediaId).IsDeleted);
            Assert.Equal(ClientGalleryReplacements.OldGone, Row(upload.MediaId).ProcessingError);
            Assert.Single(Queued(ClientGalleryJobNames.DeleteMedia, upload.MediaId));
            Assert.Empty((await kit.AdminMedia(gallery.Id)).Media);
            Assert.Equal(stored, Gallery(gallery.Id).StoredBytes);

            // Its files go when the job runs
            await kit.Run(Queued(ClientGalleryJobNames.DeleteMedia, upload.MediaId).Single().Message);
            Assert.DoesNotContain(world.Storage.Originals.Keys, k => k.Contains(upload.MediaId.ToString()));
        }

        [Fact]
        public async Task A_file_that_is_not_a_photo_leaves_the_old_photo_as_it_was_and_says_why_on_its_tile()
        {
            var (gallery, photo) = await kit.Published();
            var upload = await Replacing(gallery.Id, photo.MediaId, file: [1, 2, 3, 4, 5, 6, 7, 8]);
            var stored = Gallery(gallery.Id).StoredBytes;
            var oldFiles = world.Storage.Media.Keys.Where(k => k.Contains(photo.MediaId.ToString())).ToList();

            Assert.StartsWith("Failed: ", await kit.Process(gallery.Id, upload.MediaId));

            Assert.Equal(ClientGalleryMediaStatus.Ready, Row(photo.MediaId).Status);
            Assert.False(Row(photo.MediaId).IsDeleted);
            Assert.True(world.Storage.Originals.ContainsKey(Row(photo.MediaId).OriginalBlobName));
            Assert.False(world.Storage.Originals.ContainsKey(Row(upload.MediaId).OriginalBlobName));
            Assert.Equal(oldFiles, world.Storage.Media.Keys.Where(k => k.Contains(photo.MediaId.ToString())).ToList());
            Assert.Equal(stored, Gallery(gallery.Id).StoredBytes);
            Assert.Empty(Queued(ClientGalleryJobNames.DeleteMedia, photo.MediaId));

            var item = Assert.Single((await kit.AdminMedia(gallery.Id)).Media);
            Assert.Equal(("failed", "DSC_0042-edit.jpg"), (item.Replacing!.Status, item.Replacing.FileName));
            Assert.NotNull(item.Replacing.Error);
        }

        [Fact]
        public async Task A_second_replace_drops_the_first_and_the_first_never_swaps()
        {
            var (gallery, photo) = await kit.Published();
            var first = await Replacing(gallery.Id, photo.MediaId, "first.jpg");
            var second = await Replacing(gallery.Id, photo.MediaId, "second.jpg");

            Assert.True(Row(first.MediaId).IsDeleted);
            Assert.Single(Queued(ClientGalleryJobNames.DeleteMedia, first.MediaId));
            Assert.Equal("second.jpg", Assert.Single((await kit.AdminMedia(gallery.Id)).Media).Replacing!.FileName);

            Assert.Equal(ProcessClientGalleryMediaCommandHandler.Gone, await kit.Process(gallery.Id, first.MediaId));
            Assert.Equal(ProcessClientGalleryMediaCommandHandler.Swapped, await kit.Process(gallery.Id, second.MediaId));
            Assert.Equal("second.jpg", Assert.Single((await kit.AdminMedia(gallery.Id)).Media).FileName);
        }

        [Fact]
        public async Task The_old_photos_removal_is_queued_before_the_save_so_a_queue_that_fails_swaps_nothing()
        {
            var (gallery, photo) = await kit.Published();
            var upload = await Replacing(gallery.Id, photo.MediaId);
            world.Queue.Broken = true;

            await Assert.ThrowsAsync<IOException>(() => kit.Process(gallery.Id, upload.MediaId));

            Assert.False(Row(photo.MediaId).IsDeleted);
            Assert.Equal(photo.MediaId, Assert.Single((await kit.AdminMedia(gallery.Id)).Media).Id);
            Assert.NotEqual(ClientGalleryMediaStatus.Ready, Row(upload.MediaId).Status);

            // And the removal, run while the old photo is still there, refuses
            var early = new ClientGalleryJobMessage("test", ClientGalleryJobNames.DeleteMedia, gallery.Id, photo.MediaId);
            Assert.Equal(RunClientGalleryJobCommandHandler.StillInUse, await kit.Run(early));

            // The queue's retry swaps it
            world.Queue.Broken = false;
            Assert.Equal(ProcessClientGalleryMediaCommandHandler.Swapped, await kit.Process(gallery.Id, upload.MediaId));
        }

        // ---- Cancelling

        [Fact]
        public async Task A_replacement_on_its_way_can_be_dropped_and_the_photo_stays()
        {
            var (gallery, photo) = await kit.Published();
            var second = await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, "DSC_0043.jpg");
            var upload = await Replacing(gallery.Id, photo.MediaId);

            Assert.Equal(1, (await kit.CancelReplace(gallery.Id, photo.MediaId, second.MediaId)).Cancelled);

            Assert.True(Row(upload.MediaId).IsDeleted);
            Assert.Single(Queued(ClientGalleryJobNames.DeleteMedia, upload.MediaId));
            Assert.All((await kit.AdminMedia(gallery.Id)).Media, m => Assert.Null(m.Replacing));
            Assert.Equal(0, (await kit.CancelReplace(gallery.Id, photo.MediaId)).Cancelled);
            Assert.Equal(ProcessClientGalleryMediaCommandHandler.Gone, await kit.Process(gallery.Id, upload.MediaId));

            // An id that is not a photo of this gallery, even beside one that is: nothing is dropped
            var again = await Replacing(gallery.Id, photo.MediaId);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.CancelReplace(gallery.Id, photo.MediaId, Guid.NewGuid()));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.CancelReplace(gallery.Id, again.MediaId));
            Assert.False(Row(again.MediaId).IsDeleted);
        }

        // ---- One site's photos

        [Fact]
        public async Task Another_site_can_neither_replace_nor_cancel_nor_swap_a_sites_photos()
        {
            var (gallery, photo) = await kit.Published();
            var upload = await Replacing(gallery.Id, photo.MediaId);
            var other = GalleryKit.For(host, world, Other);
            var theirs = await other.Create("Theirs");
            var count = host.Context.ClientGalleryMedia.IgnoreQueryFilters().Count();

            var refused = new Func<Task>[]
            {
                () => other.Replace(gallery.Id, new ClientGalleryReplaceFile(photo.MediaId, "x.jpg", 100)),
                () => other.Replace(theirs.Id, new ClientGalleryReplaceFile(photo.MediaId, "x.jpg", 100)),
                () => other.CancelReplace(gallery.Id, photo.MediaId),
                () => other.CancelReplace(theirs.Id, photo.MediaId),
                () => other.AdminMedia(gallery.Id),
            };
            foreach (var request in refused)
            {
                await Assert.ThrowsAsync<NotFoundException>(request);
            }

            // A process message for another site's photo finds nothing
            Assert.Equal(ProcessClientGalleryMediaCommandHandler.Gone, await other.Process(gallery.Id, upload.MediaId));

            Assert.Equal(count, host.Context.ClientGalleryMedia.IgnoreQueryFilters().Count());
            Assert.False(Row(upload.MediaId).IsDeleted);
            Assert.Equal(ClientGalleryMediaStatus.Uploading, Row(upload.MediaId).Status);
            Assert.False(Row(photo.MediaId).IsDeleted);
            Assert.DoesNotContain(world.Queue.Sent, s => s.Message.Tenant == "other");
        }
    }
}
