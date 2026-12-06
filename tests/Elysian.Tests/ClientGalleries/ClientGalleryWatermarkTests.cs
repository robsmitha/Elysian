using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.Photos;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Microsoft.EntityFrameworkCore;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// The site's watermark and a gallery's two switches (Phase 6 contract): saving versions, drawing a
    /// gallery's marked set in batches and switching over at once, switching off and removing, what visitors
    /// are served and handed, the allowance, new photos and copies, deletion, presets, the nightly tidy, and
    /// that no site reaches another's watermark
    /// </summary>
    public sealed class ClientGalleryWatermarkTests : IDisposable
    {
        private static readonly ElysianTenantInfo Other = new() { Id = "tenant-2", Identifier = "other", Name = "Other Site" };

        private readonly GalleryWorld world = new();
        private readonly TestHost host;
        private readonly GalleryKit kit;

        public ClientGalleryWatermarkTests()
        {
            host = new TestHost(clock: world.Clock);
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        private static byte[] Jpeg(int width = 600, int height = 400)
        {
            using var image = new Image<Rgb24>(width, height, new Rgb24(40, 90, 160));
            using var stream = new MemoryStream();
            image.Save(stream, new JpegEncoder { Quality = 85 });
            return stream.ToArray();
        }

        private static ClientGalleryDownloadsModel NoPin(ClientGalleryDownloadsModel d) => d with { RequirePin = false };

        private ClientGallery Gallery(Guid id) => host.Context.ClientGalleries.IgnoreQueryFilters().Single(g => g.GalleryId == id);
        private ClientGalleryMedia Row(Guid id) => host.Context.ClientGalleryMedia.IgnoreQueryFilters().Single(m => m.MediaId == id);
        private ClientGalleryWatermark Version(int version) => host.Context.ClientGalleryWatermarks.Single(w => w.Version == version);

        private Task<ClientGalleryWatermarkPageModel> SaveLogo(int? baseVersion, string position = "bottom-right", int size = 20, int opacity = 60,
            byte[]? image = null, GalleryKit? of = null) =>
            (of ?? kit).SaveWatermark(new SaveClientGalleryWatermarkCommand(baseVersion, "logo", null, null, image ?? ClientGalleryWatermarkDrawingTests.Logo(),
                position, size, opacity));

        /// <summary>A published gallery with this many ready photos whose originals can be drawn on</summary>
        private async Task<(ClientGalleryDetailModel Gallery, List<ClientGalleryMedia> Photos)> Open(int photos = 3, string title = "Smith Wedding")
        {
            var (gallery, first) = await kit.Published(NoPin, title: title);
            var all = new List<ClientGalleryMedia> { first };
            for (var i = 2; i <= photos; i++)
            {
                all.Add(await kit.AddReadyPhoto(gallery.Id, gallery.Sets[0].Id, $"DSC_{i:0000}.jpg"));
            }
            foreach (var photo in all)
            {
                world.Storage.Originals[photo.OriginalBlobName] = Jpeg();
            }
            return (await kit.Get(gallery.Id), all);
        }

        private async Task<ClientGalleryDetailModel> Switch(Guid id, bool on = true, bool? downloads = null, GalleryKit? of = null)
        {
            of ??= kit;
            var current = await of.Current(id);
            return await of.Update(current with
            {
                Privacy = current.Privacy! with { Watermark = on },
                Downloads = downloads is bool carry ? current.Downloads! with { Watermark = carry } : current.Downloads,
            });
        }

        private List<string> MarkedFiles(Guid galleryId, int? version = null) =>
            [.. world.Storage.Media.Keys.Where(k => version is int v
                ? k.StartsWith(ClientGalleryPaths.MarkFolder("test", galleryId, v), StringComparison.Ordinal)
                : k.StartsWith(ClientGalleryPaths.MarkPrefix("test", galleryId), StringComparison.Ordinal))];

        private async Task<string> Base(string slug) => (await kit.Media(slug)).List!.Base;

        /// <summary>Forgets what was queued and run so far, so the next messages are the only ones</summary>
        private void Forget()
        {
            world.Queue.Sent.Clear();
            world.Queue.Ran.Clear();
        }

        private static string Clean(Guid galleryId) => $"{GalleryWorld.MediaBaseUrl}/test/{galleryId:D}";

        // ---- The watermark

        [Fact]
        public async Task A_saved_logo_is_version_1_kept_as_the_servers_own_png_and_read_back_by_its_version()
        {
            var page = await SaveLogo(0);

            Assert.Equal(new ClientGalleryWatermarkModel(1, "logo", null, null, "bottom-right", 20, 60, new ClientGalleryWatermarkImageModel(400, 400, false), null),
                page.Watermark);
            Assert.Empty(page.Galleries);
            var row = Version(1);
            Assert.StartsWith("test/watermarks/", row.ImageName);
            Assert.EndsWith(".png", row.ImageName);
            Assert.True(world.Storage.Originals.ContainsKey(row.ImageName!));

            var png = await kit.WatermarkImage(1);
            Assert.Equal(new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' }, png[..4]);
            await Assert.ThrowsAsync<NotFoundException>(() => kit.WatermarkImage(2));
            Assert.Equal(page.Watermark, (await kit.Watermark()).Watermark);
        }

        [Fact]
        public async Task A_site_with_no_watermark_reads_null_and_its_first_save_is_made_from_version_0()
        {
            Assert.Null((await kit.Watermark()).Watermark);
            Assert.Equal(ClientGalleryWatermarkRules.Changed, (await Assert.ThrowsAsync<ConflictException>(() => SaveLogo(3))).Message);

            await SaveLogo(0);

            // Made from what is no longer current, whether nothing or an older version
            Assert.Equal(ClientGalleryWatermarkRules.Changed, (await Assert.ThrowsAsync<ConflictException>(() => SaveLogo(0))).Message);
            Assert.Equal(ClientGalleryWatermarkRules.Changed, (await Assert.ThrowsAsync<ConflictException>(() => SaveLogo(null))).Message);
            Assert.Equal(2, (await SaveLogo(1, "tiled")).Watermark!.Version);
            Assert.Equal(2, host.Context.ClientGalleryWatermarks.Count());
        }

        [Fact]
        public async Task A_change_of_position_size_or_opacity_keeps_the_image_and_anything_that_changes_the_picture_needs_a_new_one()
        {
            await SaveLogo(0);
            var logo = Version(1).ImageName;

            var moved = await kit.SaveWatermark(new SaveClientGalleryWatermarkCommand(1, "logo", null, null, null, "tiled", 30, 50));
            Assert.Equal((2, "tiled", 30, 50), (moved.Watermark!.Version, moved.Watermark.Position, moved.Watermark.Size, moved.Watermark.Opacity));
            Assert.Equal(logo, Version(2).ImageName);

            // Text needs its own picture, and so does the logo once the text has replaced it
            var noText = await Assert.ThrowsAsync<CustomValidationException>(() =>
                kit.SaveWatermark(new SaveClientGalleryWatermarkCommand(2, "text", "© Smith", "white", null, "center", 30, 50)));
            Assert.Equal([ClientGalleryWatermarkRules.Text], noText.Errors["text"]);
            var text = await kit.SaveWatermark(new SaveClientGalleryWatermarkCommand(2, "text", " © Smith ", "white",
                ClientGalleryWatermarkDrawingTests.Logo(900, 220), "center", 30, 50));
            Assert.Equal(("text", "© Smith", "white", 900, 220), (text.Watermark!.Kind, text.Watermark.Text, text.Watermark.TextColor,
                text.Watermark.Image!.Width, text.Watermark.Image.Height));

            Assert.Equal(Version(3).ImageName,
                (await kit.SaveWatermark(new SaveClientGalleryWatermarkCommand(3, "text", "© Smith", "white", null, "top-left", 10, 100))).Watermark is { } kept
                    ? Version(kept.Version).ImageName : null);
            await Assert.ThrowsAsync<CustomValidationException>(() =>
                kit.SaveWatermark(new SaveClientGalleryWatermarkCommand(4, "text", "© Jones", "white", null, "top-left", 10, 100)));
            await Assert.ThrowsAsync<CustomValidationException>(() =>
                kit.SaveWatermark(new SaveClientGalleryWatermarkCommand(4, "text", "© Smith", "black", null, "top-left", 10, 100)));
            var noLogo = await Assert.ThrowsAsync<CustomValidationException>(() =>
                kit.SaveWatermark(new SaveClientGalleryWatermarkCommand(4, "logo", null, null, null, "top-left", 10, 100)));
            Assert.Equal([ClientGalleryWatermarkRules.NoImage], noLogo.Errors["image"]);
            Assert.Equal(4, host.Context.ClientGalleryWatermarks.Count());
        }

        [Theory]
        [InlineData("stamp", null, null, "bottom-right", 20, 60, "Kind", "Choose your logo or a line of text.")]
        [InlineData("logo", null, null, "middle", 20, 60, "Position", "Choose where the watermark goes.")]
        [InlineData("logo", null, null, "bottom-right", 4, 60, "Size", "Choose a size from 5% to 80%.")]
        [InlineData("logo", null, null, "bottom-right", 81, 60, "Size", "Choose a size from 5% to 80%.")]
        [InlineData("logo", null, null, "bottom-right", 20, 9, "Opacity", "Choose an opacity from 10% to 100%.")]
        [InlineData("logo", null, null, "bottom-right", 20, 101, "Opacity", "Choose an opacity from 10% to 100%.")]
        [InlineData("text", "  ", "white", "bottom-right", 20, 60, "Text", "Type the text for your watermark (up to 60 characters).")]
        [InlineData("text", "0123456789012345678901234567890123456789012345678901234567890", "white", "bottom-right", 20, 60, "Text",
            "Type the text for your watermark (up to 60 characters).")]
        [InlineData("text", "© Smith", "red", "bottom-right", 20, 60, "TextColor", "Choose white or black text.")]
        public void The_rules_say_what_is_wrong_in_the_photographers_words(string kind, string? text, string? color, string position, int size, int opacity,
            string field, string message)
        {
            var result = new SaveClientGalleryWatermarkCommandValidator().Validate(
                new SaveClientGalleryWatermarkCommand(0, kind, text, color, null, position, size, opacity));

            var error = Assert.Single(result.Errors);
            Assert.Equal((field, message), (error.PropertyName, error.ErrorMessage));
        }

        [Fact]
        public async Task An_image_that_cant_be_a_watermark_is_refused_with_its_reason_and_nothing_is_kept()
        {
            var jpeg = await Assert.ThrowsAsync<CustomValidationException>(() => SaveLogo(0, image: Jpeg(400, 400)));
            Assert.Equal(["Use a PNG with a transparent background, so only your logo shows on the photos."], jpeg.Errors["image"]);
            var small = await Assert.ThrowsAsync<CustomValidationException>(() => SaveLogo(0, image: ClientGalleryWatermarkDrawingTests.Logo(150, 150)));
            Assert.Equal(["This image is too small to use as a watermark."], small.Errors["image"]);
            var nothing = await Assert.ThrowsAsync<CustomValidationException>(() =>
                kit.SaveWatermark(new SaveClientGalleryWatermarkCommand(0, "logo", null, null, null, "bottom-right", 20, 60)));
            Assert.Equal([ClientGalleryWatermarkRules.NoImage], nothing.Errors["image"]);

            Assert.Empty(host.Context.ClientGalleryWatermarks);
            Assert.DoesNotContain(world.Storage.Originals.Keys, k => k.StartsWith("test/watermarks/"));
            Assert.DoesNotContain("Image", new SaveClientGalleryWatermarkCommand(0, "logo", null, null, [1, 2, 3], "center", 20, 60).ToString());
        }

        // ---- Drawing and switching over

        [Fact]
        public async Task Switching_on_draws_every_photo_then_shows_the_marked_set_at_once()
        {
            await SaveLogo(0);
            var (gallery, photos) = await Open();
            var before = (Gallery(gallery.Id).StoredBytes, Gallery(gallery.Id).ContentVersion);
            Forget();

            var on = await Switch(gallery.Id);

            Assert.True(on.Privacy.Watermark);
            Assert.Equal(new ClientGalleryWatermarkStateModel("adding", 0, 3), on.Watermark);
            Assert.Single(world.Queue.Of(ClientGalleryJobNames.MarkGallery));
            Assert.Equal(world.Clock.Now, Gallery(gallery.Id).MarkQueuedAt);
            // Clean until every photo has its marked copies
            Assert.Equal(Clean(gallery.Id), await Base(gallery.Slug));

            await kit.Drain(ClientGalleryJobNames.MarkGallery);

            Assert.Equal(1, Gallery(gallery.Id).MarkVersion);
            Assert.Equal(new ClientGalleryWatermarkStateModel("on", 3, 3), (await kit.Get(gallery.Id)).Watermark);
            Assert.Equal($"{Clean(gallery.Id)}/m1", await Base(gallery.Slug));
            Assert.Equal(before.ContentVersion + 1, Gallery(gallery.Id).ContentVersion);
            foreach (var photo in photos)
            {
                var row = Row(photo.MediaId);
                Assert.Equal(1, row.MarkedVersion);
                Assert.True(row.MarkedSize > 0);
                Assert.True(world.Storage.Media.ContainsKey(ClientGalleryPaths.MarkedVariant("test", gallery.Id, 1, photo.MediaId, 1, 400)));
                Assert.True(world.Storage.Media.ContainsKey(ClientGalleryPaths.MarkedWebJpeg("test", gallery.Id, 1, photo.MediaId, 1)));
            }
            Assert.Equal(before.StoredBytes + photos.Sum(p => Row(p.MediaId).MarkedSize), Gallery(gallery.Id).StoredBytes);
            Assert.Equal([new ClientGalleryWatermarkGalleryModel(gallery.Id, "Smith Wedding", "published", "on", 3, 3)], (await kit.Watermark()).Galleries);
        }

        [Fact]
        public async Task A_new_version_is_drawn_a_batch_at_a_time_while_the_old_one_is_shown_and_the_old_files_go_a_day_later()
        {
            world.Settings.WatermarkBatchSize = 2;
            await SaveLogo(0);
            var (gallery, photos) = await Open();
            await Switch(gallery.Id);
            await kit.Drain(ClientGalleryJobNames.MarkGallery);
            Forget();
            world.Queue.Ran.Clear();

            await SaveLogo(1, "tiled");

            var first = world.Queue.Of(ClientGalleryJobNames.MarkGallery).Single();
            Assert.Equal("Drew 2, 1 to go", await kit.Run(first));
            Assert.Equal(new ClientGalleryWatermarkStateModel("updating", 2, 3), (await kit.Get(gallery.Id)).Watermark);
            Assert.Equal($"{Clean(gallery.Id)}/m1", await Base(gallery.Slug));

            Assert.Equal("Showing version 2", await kit.Run(world.Queue.Of(ClientGalleryJobNames.MarkGallery)[1]));
            Assert.Equal($"{Clean(gallery.Id)}/m2", await Base(gallery.Slug));

            // The set no longer shown goes a day later, its addresses purged
            var cleanup = world.Queue.Sent.Single(s => s.Message.Job == ClientGalleryJobNames.DeleteMarks);
            Assert.Equal(TimeSpan.FromHours(24), cleanup.Delay);
            var old = MarkedFiles(gallery.Id, 1);
            Assert.NotEmpty(old);
            await kit.Run(cleanup.Message);
            Assert.Empty(MarkedFiles(gallery.Id, 1));
            Assert.NotEmpty(MarkedFiles(gallery.Id, 2));
            Assert.All(old, name => Assert.Contains($"{GalleryWorld.MediaBaseUrl}/{name}", world.Purger.Purged));
            Assert.All(photos, p => Assert.Equal(2, Row(p.MediaId).MarkedVersion));
        }

        [Fact]
        public async Task Switching_off_shows_the_clean_set_at_once_and_the_marked_files_and_their_bytes_go_a_day_later()
        {
            await SaveLogo(0);
            var (gallery, photos) = await Open();
            var clean = Gallery(gallery.Id).StoredBytes;
            await Switch(gallery.Id);
            await kit.Drain(ClientGalleryJobNames.MarkGallery);
            var version = Gallery(gallery.Id).ContentVersion;
            Forget();

            var off = await Switch(gallery.Id, on: false);

            Assert.Equal(("off", false), (off.Watermark!.State, off.Privacy.Watermark));
            Assert.Null(Gallery(gallery.Id).MarkVersion);
            Assert.Equal(version + 1, Gallery(gallery.Id).ContentVersion);
            Assert.Equal(Clean(gallery.Id), await Base(gallery.Slug));
            Assert.Equal(TimeSpan.FromHours(24), world.Queue.Sent.Single(s => s.Message.Job == ClientGalleryJobNames.DeleteMarks).Delay);
            Assert.Empty(world.Queue.Of(ClientGalleryJobNames.MarkGallery));

            await kit.Drain(ClientGalleryJobNames.DeleteMarks);

            Assert.Empty(MarkedFiles(gallery.Id));
            Assert.All(photos, p => Assert.Equal(((int?)null, 0L), (Row(p.MediaId).MarkedVersion, Row(p.MediaId).MarkedSize)));
            Assert.Equal(clean, Gallery(gallery.Id).StoredBytes);
            Assert.Empty((await kit.Watermark()).Galleries);
        }

        [Fact]
        public async Task Removing_the_watermark_shows_every_gallery_clean_and_keeps_the_switches_for_the_next_one()
        {
            await SaveLogo(0);
            var (gallery, _) = await Open();
            await Switch(gallery.Id);
            await kit.Drain(ClientGalleryJobNames.MarkGallery);
            Forget();

            var removed = await kit.RemoveWatermark(1);

            Assert.Equal((2, "none", null), (removed.Watermark!.Version, removed.Watermark.Kind, removed.Watermark.Image));
            Assert.Null(Gallery(gallery.Id).MarkVersion);
            Assert.Equal(Clean(gallery.Id), await Base(gallery.Slug));
            Assert.Equal([("waiting", 0)], removed.Galleries.Select(g => (g.State, g.Done)));
            Assert.True((await kit.Get(gallery.Id)).Privacy.Watermark);
            Assert.Single(world.Queue.Of(ClientGalleryJobNames.DeleteMarks));

            // Once is enough, and a page made before it is told
            Assert.Equal(2, (await kit.RemoveWatermark(2)).Watermark!.Version);
            Assert.Equal(ClientGalleryWatermarkRules.Changed, (await Assert.ThrowsAsync<ConflictException>(() => kit.RemoveWatermark(1))).Message);

            await kit.Drain(ClientGalleryJobNames.DeleteMarks);
            Assert.Empty(MarkedFiles(gallery.Id));

            await SaveLogo(2);
            await kit.Drain(ClientGalleryJobNames.MarkGallery);
            Assert.Equal($"{Clean(gallery.Id)}/m3", await Base(gallery.Slug));
        }

        [Fact]
        public async Task With_no_watermark_the_switch_waits_and_nothing_is_drawn_or_checked()
        {
            var (gallery, _) = await Open();
            var limited = kit.With(TestHost.Tenant with { Runtime = RuntimeNames.Cloud, DeliveryQuotaGb = 1 });
            Gallery(gallery.Id).StoredBytes = StorageQuota.Gigabyte;
            await host.Context.SaveChangesAsync();

            var on = await Switch(gallery.Id, of: limited);

            Assert.Equal(new ClientGalleryWatermarkStateModel("waiting", 0, 3), on.Watermark);
            Assert.Empty(world.Queue.Of(ClientGalleryJobNames.MarkGallery));
            Assert.Null(Gallery(gallery.Id).MarkVersion);
        }

        [Fact]
        public async Task There_must_be_room_for_the_marked_copies_before_the_switch_goes_on()
        {
            await SaveLogo(0);
            var (gallery, photos) = await Open();
            var limited = kit.With(TestHost.Tenant with { Runtime = RuntimeNames.Cloud, DeliveryQuotaGb = 1 });
            Gallery(gallery.Id).StoredBytes = StorageQuota.Gigabyte - 10;
            await host.Context.SaveChangesAsync();

            var refused = await Assert.ThrowsAsync<ConflictException>(() => Switch(gallery.Id, of: limited));

            var derived = photos.Sum(p => p.DerivedSize);
            Assert.Equal(ClientGalleryMarks.NoRoom(derived), refused.Message);
            Assert.StartsWith("There isn't room in your client gallery storage for watermarked copies of these photos (about ", refused.Message);
            Assert.False((await kit.Get(gallery.Id)).Privacy.Watermark);
            Assert.Empty(world.Queue.Of(ClientGalleryJobNames.MarkGallery));
        }

        [Fact]
        public async Task A_closed_gallery_is_not_drawn_until_it_is_opened_again()
        {
            await SaveLogo(0);
            var (gallery, _) = await Open();
            await kit.SetStatus(gallery.Id, "archived");
            Forget();

            var on = await Switch(gallery.Id);

            Assert.Equal("paused", on.Watermark!.State);
            Assert.Empty(world.Queue.Of(ClientGalleryJobNames.MarkGallery));
            await SaveLogo(1);
            Assert.Empty(world.Queue.Of(ClientGalleryJobNames.MarkGallery));

            await kit.SetStatus(gallery.Id, "published");
            Assert.Single(world.Queue.Of(ClientGalleryJobNames.MarkGallery));
            await kit.Drain(ClientGalleryJobNames.MarkGallery);
            Assert.Equal(2, Gallery(gallery.Id).MarkVersion);
        }

        [Fact]
        public async Task A_watermark_whose_image_is_gone_stops_the_drawing_says_so_and_leaves_the_photos_as_they_were()
        {
            await SaveLogo(0);
            var (gallery, _) = await Open();
            world.Storage.Originals.Remove(Version(1).ImageName!);

            await Switch(gallery.Id);
            await kit.Drain(ClientGalleryJobNames.MarkGallery);

            Assert.Null(Gallery(gallery.Id).MarkVersion);
            Assert.Equal(ClientGalleryMarks.ImageProblem, (await kit.Watermark()).Watermark!.Problem);
            Assert.Equal(Clean(gallery.Id), await Base(gallery.Slug));
            await Assert.ThrowsAsync<NotFoundException>(() => kit.WatermarkImage(1));
        }

        [Fact]
        public async Task A_photo_whose_original_is_missing_is_failed_and_hidden_and_the_rest_of_the_gallery_switches_over()
        {
            await SaveLogo(0);
            var (gallery, photos) = await Open(2);
            world.Storage.Originals.Remove(photos[0].OriginalBlobName);

            await Switch(gallery.Id);
            await kit.Drain(ClientGalleryJobNames.MarkGallery);

            Assert.Equal((ClientGalleryMediaStatus.Failed, ClientGalleryMarks.PhotoProblem), (Row(photos[0].MediaId).Status, Row(photos[0].MediaId).ProcessingError));
            Assert.Equal(1, Row(photos[1].MediaId).MarkedVersion);
            Assert.Equal(1, Gallery(gallery.Id).MarkVersion);
            Assert.Equal([photos[1].MediaId], (await kit.Media(gallery.Slug)).List!.Media.Select(m => m.Id));
        }

        [Fact]
        public async Task The_sweep_queues_a_stalled_gallery_again_and_leaves_one_queued_lately()
        {
            await SaveLogo(0);
            var (gallery, _) = await Open(1);
            await Switch(gallery.Id);
            Forget();

            await kit.Sweep();
            Assert.Empty(world.Queue.Of(ClientGalleryJobNames.MarkGallery));

            // The message was lost: half an hour on, the sweep queues it again
            world.Clock.Now = world.Clock.Now.AddMinutes(31);
            await kit.Sweep();
            Assert.Equal(gallery.Id, world.Queue.Of(ClientGalleryJobNames.MarkGallery).Single().GalleryId);
            await kit.Drain(ClientGalleryJobNames.MarkGallery);
            Assert.Equal(1, Gallery(gallery.Id).MarkVersion);

            // Up to date: nothing more to queue
            Forget();
            world.Clock.Now = world.Clock.Now.AddHours(1);
            await kit.Sweep();
            Assert.Empty(world.Queue.Of(ClientGalleryJobNames.MarkGallery));
        }

        [Fact]
        public async Task Jobs_say_why_they_did_nothing_and_delete_marks_run_twice_keeps_what_is_shown()
        {
            await SaveLogo(0);
            var (gallery, _) = await Open(1);
            var message = new ClientGalleryJobMessage("test", ClientGalleryJobNames.MarkGallery, gallery.Id);
            var cleanup = new ClientGalleryJobMessage("test", ClientGalleryJobNames.DeleteMarks, gallery.Id);

            Assert.Equal(ClientGalleryMarks.NotWanted, await kit.Run(message));

            await Switch(gallery.Id);
            await kit.Drain(ClientGalleryJobNames.MarkGallery);
            var shown = MarkedFiles(gallery.Id, 1);
            await kit.Run(cleanup);
            await kit.Run(cleanup);
            Assert.Equal(shown, MarkedFiles(gallery.Id, 1));
            Assert.Equal(1, Gallery(gallery.Id).MarkVersion);

            await kit.SetStatus(gallery.Id, "archived");
            await SaveLogo(1);
            Assert.Equal(ClientGalleryMarks.Paused, await kit.Run(message));
        }

        [Fact]
        public async Task A_job_naming_another_sites_gallery_finds_nothing_and_touches_no_file()
        {
            await SaveLogo(0);
            var (gallery, _) = await Open(1);
            await Switch(gallery.Id);
            await kit.Drain(ClientGalleryJobNames.MarkGallery);
            var other = GalleryKit.For(host, world, Other);
            await SaveLogo(0, of: other);
            var files = world.Storage.Media.Keys.Order().ToList();

            Assert.Equal(ClientGalleryMarks.Gone, await other.Run(new ClientGalleryJobMessage("other", ClientGalleryJobNames.MarkGallery, gallery.Id)));
            Assert.Equal(ClientGalleryMarks.Gone, await other.Run(new ClientGalleryJobMessage("other", ClientGalleryJobNames.DeleteMarks, gallery.Id)));

            Assert.Equal(files, world.Storage.Media.Keys.Order().ToList());
            Assert.Equal(1, Gallery(gallery.Id).MarkVersion);
        }

        // ---- What visitors are handed

        [Fact]
        public async Task Web_size_downloads_carry_the_watermark_only_when_asked_and_originals_never_do()
        {
            await SaveLogo(0);
            var (gallery, photos) = await Open(1);
            await Switch(gallery.Id, downloads: true);
            await kit.Drain(ClientGalleryJobNames.MarkGallery);
            var photo = photos[0];

            Assert.NotNull((await kit.Download(gallery.Slug, photo.MediaId, "web")).Link);
            Assert.Equal(ClientGalleryPaths.MarkedWebJpeg("test", gallery.Id, 1, photo.MediaId, 1), world.Storage.DownloadLinks.Last().BlobName);
            Assert.NotNull((await kit.Download(gallery.Slug, photo.MediaId)).Link);
            Assert.Equal(photo.OriginalBlobName, world.Storage.DownloadLinks.Last().BlobName);

            // A ZIP of web sizes is the marked JPEGs
            var jo = await kit.Register(gallery.Slug, "jo@example.com", "Jo");
            var zip = (await kit.Archive(gallery.Slug, size: "web", token: jo.Token)).Archive!;
            var manifest = ClientGalleryZipManifest.FromBytes(world.Storage.Archives[ClientGalleryPaths.ArchiveManifest("test", gallery.Id, zip.ArchiveId)].Content);
            Assert.Equal(ClientGalleryPaths.MarkedWebJpeg("test", gallery.Id, 1, photo.MediaId, 1), manifest.Parts[0].Files[0].Blob);

            // Switched off, the clean one, and a ZIP made before is not handed out again
            var version = Gallery(gallery.Id).ContentVersion;
            var off = await Switch(gallery.Id, downloads: false);
            Assert.False(off.Downloads.Watermark);
            Assert.True(Gallery(gallery.Id).ContentVersion > version);
            await kit.Download(gallery.Slug, photo.MediaId, "web");
            Assert.Equal(ClientGalleryPaths.WebJpeg("test", gallery.Id, photo.MediaId, 1), world.Storage.DownloadLinks.Last().BlobName);
        }

        [Fact]
        public async Task Web_size_downloads_are_clean_while_the_gallery_shows_no_watermark()
        {
            await SaveLogo(0);
            var (gallery, photos) = await Open(1);
            await Switch(gallery.Id, downloads: true);

            // Not drawn yet: the photos shown are clean, and so is what is handed over
            await kit.Download(gallery.Slug, photos[0].MediaId, "web");
            Assert.Equal(ClientGalleryPaths.WebJpeg("test", gallery.Id, photos[0].MediaId, 1), world.Storage.DownloadLinks.Last().BlobName);
        }

        // ---- New photos, copies and deletion

        [Fact]
        public async Task A_new_photo_in_a_watermarked_gallery_is_ready_only_with_its_marked_set()
        {
            await SaveLogo(0);
            var (gallery, _) = await Open(1);
            await Switch(gallery.Id);
            await kit.Drain(ClientGalleryJobNames.MarkGallery);
            var stored = Gallery(gallery.Id).StoredBytes;

            var upload = (await kit.Uploads(gallery.Id, gallery.Sets[0].Id, new ClientGalleryUploadFile("new.jpg", 9000))).Uploads.Single();
            world.Storage.Originals[Row(upload.MediaId).OriginalBlobName] = Jpeg();
            await kit.Finished(gallery.Id, upload.MediaId);
            await kit.Drain("process");

            var row = Row(upload.MediaId);
            Assert.Equal((ClientGalleryMediaStatus.Ready, 1), (row.Status, row.MarkedVersion));
            Assert.True(world.Storage.Media.ContainsKey(ClientGalleryPaths.MarkedVariant("test", gallery.Id, 1, row.MediaId, row.Version, 400)));
            Assert.Equal(stored + row.OriginalSize + row.DerivedSize + row.MarkedSize, Gallery(gallery.Id).StoredBytes);
            Assert.Equal(new ClientGalleryWatermarkStateModel("on", 2, 2), (await kit.Get(gallery.Id)).Watermark);
        }

        [Fact]
        public async Task A_photo_copied_into_a_watermarked_gallery_is_drawn_before_it_is_shown()
        {
            await SaveLogo(0);
            var (to, _) = await Open(1, "Smith Album");
            await Switch(to.Id);
            await kit.Drain(ClientGalleryJobNames.MarkGallery);
            var (from, photos) = await Open(1);
            var stored = Gallery(to.Id).StoredBytes;

            await kit.Copy(from.Id, to.Id, to.Sets[0].Id, false, photos[0].MediaId);
            await kit.Drain(ClientGalleryJobNames.CopyMedia);

            var copy = host.Context.ClientGalleryMedia.Where(m => m.GalleryId == to.Id).OrderBy(m => m.SortOrder).ToList().Last();
            Assert.Equal((ClientGalleryMediaStatus.Ready, 1), (copy.Status, copy.MarkedVersion));
            Assert.True(world.Storage.Media.ContainsKey(ClientGalleryPaths.MarkedWebJpeg("test", to.Id, 1, copy.MediaId, copy.Version)));
            Assert.Equal(stored + copy.OriginalSize + copy.DerivedSize + copy.MarkedSize, Gallery(to.Id).StoredBytes);
            // The source shows no watermark and draws none
            Assert.Empty(MarkedFiles(from.Id));
        }

        [Fact]
        public async Task A_deleted_photo_takes_its_marked_files_and_their_bytes_with_it()
        {
            await SaveLogo(0);
            var (gallery, photos) = await Open(2);
            await Switch(gallery.Id);
            await kit.Drain(ClientGalleryJobNames.MarkGallery);
            var gone = photos[0];
            var before = Gallery(gallery.Id).StoredBytes;
            var size = Row(gone.MediaId).MarkedSize;

            await kit.DeleteMedia(gallery.Id, gone.MediaId);
            await kit.Drain(ClientGalleryJobNames.DeleteMedia);

            Assert.DoesNotContain(world.Storage.Media.Keys, k => k.StartsWith(ClientGalleryPaths.MarkedMediaFolder("test", gallery.Id, 1, gone.MediaId)));
            Assert.Contains(world.Storage.Media.Keys, k => k.StartsWith(ClientGalleryPaths.MarkedMediaFolder("test", gallery.Id, 1, photos[1].MediaId)));
            Assert.Equal(before - gone.OriginalSize - gone.DerivedSize - size, Gallery(gallery.Id).StoredBytes);
        }

        // ---- Presets

        [Fact]
        public async Task A_preset_carries_both_switches_and_a_gallery_made_from_it_shows_the_watermark_from_the_start()
        {
            await SaveLogo(0);
            var (gallery, _) = await Open(1);
            await Switch(gallery.Id, downloads: true);

            var preset = await kit.CreatePreset("Watermarked", gallery.Id);
            Assert.Equal((true, true), (preset.Privacy.Watermark, preset.Downloads.Watermark));

            var made = await kit.Create("Jones Wedding", preset: preset.Id.ToString());

            Assert.Equal((true, true), (made.Privacy.Watermark, made.Downloads.Watermark));
            Assert.Equal(1, Gallery(made.Id).MarkVersion);
            Assert.Equal(new ClientGalleryWatermarkStateModel("on", 0, 0), made.Watermark);

            // Standard settings: both off, and said so
            var plain = await kit.Create("Plain", preset: "standard");
            Assert.Equal((false, false, (int?)null), (plain.Privacy.Watermark, plain.Downloads.Watermark, Gallery(plain.Id).MarkVersion));
        }

        // ---- Tidying

        [Fact]
        public async Task The_nightly_job_removes_images_no_version_in_use_names()
        {
            await SaveLogo(0);
            var (gallery, _) = await Open(1);
            await Switch(gallery.Id);
            await kit.Drain(ClientGalleryJobNames.MarkGallery);
            await kit.SetStatus(gallery.Id, "archived");
            await SaveLogo(1, image: ClientGalleryWatermarkDrawingTests.Logo(500, 500));
            await SaveLogo(2, image: ClientGalleryWatermarkDrawingTests.Logo(600, 600));
            var stray = $"test/watermarks/{Guid.NewGuid():D}.png";
            world.Storage.Originals[stray] = ClientGalleryWatermarkDrawingTests.Logo();

            await kit.Nightly();

            // Version 1 is still shown by the closed gallery and version 3 is current; version 2 and the stray file are named by nothing in use
            Assert.True(world.Storage.Originals.ContainsKey(Version(1).ImageName!));
            Assert.True(world.Storage.Originals.ContainsKey(Version(3).ImageName!));
            Assert.False(world.Storage.Originals.ContainsKey(Version(2).ImageName!));
            Assert.False(world.Storage.Originals.ContainsKey(stray));
        }

        // ---- Sites

        [Fact]
        public async Task Another_site_never_sees_this_sites_watermark_its_image_or_its_galleries()
        {
            await SaveLogo(0);
            var (gallery, _) = await Open(1);
            await Switch(gallery.Id);
            var other = GalleryKit.For(host, world, Other);
            Forget();

            Assert.Null((await other.Watermark()).Watermark);
            Assert.Empty((await other.Watermark()).Galleries);
            await Assert.ThrowsAsync<NotFoundException>(() => other.WatermarkImage(1));

            // Its own first version is its own version 1, under its own name, and draws only its own galleries
            var theirs = await SaveLogo(0, of: other);
            Assert.Equal(1, theirs.Watermark!.Version);
            Assert.StartsWith("other/watermarks/", other.Context.ClientGalleryWatermarks.Single().ImageName);
            Assert.Empty(world.Queue.Of(ClientGalleryJobNames.MarkGallery));
            Assert.Equal(1, (await kit.Watermark()).Watermark!.Version);
        }
    }
}
