using System.Globalization;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.ClientGalleries.Commands;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// The processing command against a fake storage and the real image pipeline
    /// </summary>
    public sealed class ClientGalleryProcessingTests : IDisposable
    {
        private readonly TestHost host = new();
        private readonly GalleryWorld world = new();
        private readonly GalleryKit kit;

        public ClientGalleryProcessingTests()
        {
            kit = GalleryKit.For(host, world);
        }

        public void Dispose() => host.Dispose();

        /// <summary>
        /// A JPEG as a camera held on its side writes it: 1500x1000 pixels, marked to be turned a quarter
        /// turn, with the time it was taken, where, and by which camera
        /// </summary>
        private static byte[] CameraJpeg(int width = 1500, int height = 1000, bool withOffset = true, bool withTime = true)
        {
            using var image = new Image<Rgb24>(width, height, new Rgb24(120, 90, 60));
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Orientation, (ushort)6);
            exif.SetValue(ExifTag.Make, "TestCam");
            exif.SetValue(ExifTag.GPSLatitudeRef, "N");
            if (withTime)
            {
                exif.SetValue(ExifTag.DateTimeOriginal, "2026:10:03 16:42:07");
            }
            if (withOffset)
            {
                exif.SetValue(ExifTag.OffsetTimeOriginal, "-04:00");
            }
            image.Metadata.ExifProfile = exif;

            using var stream = new MemoryStream();
            image.Save(stream, new JpegEncoder { Quality = 90 });
            return stream.ToArray();
        }

        private async Task<(ClientGalleryDetailModel Gallery, ClientGalleryMedia Media)> Uploaded(byte[]? file, string name = "DSC_0042.jpg", long? declared = null,
            GalleryKit? with = null)
        {
            var gallery = await (with ?? kit).Create();
            var upload = (await (with ?? kit).Uploads(gallery.Id, gallery.Sets[0].Id, new ClientGalleryUploadFile(name, declared ?? file?.LongLength ?? 1000))).Uploads[0];
            var media = host.Context.ClientGalleryMedia.Single(m => m.MediaId == upload.MediaId);
            if (file != null)
            {
                world.Storage.Originals[media.OriginalBlobName] = file;
            }
            return (gallery, media);
        }

        [Fact]
        public async Task An_uploaded_photo_gets_its_display_sizes_and_everything_the_grid_needs()
        {
            var file = CameraJpeg();
            var (gallery, media) = await Uploaded(file);
            var before = host.Context.ClientGalleries.Single().ContentVersion;

            Assert.Equal("Ready", await kit.Process(gallery.Id, media.MediaId));

            // Turned upright: what was 1500 wide is 1000 wide
            Assert.Equal((ClientGalleryMediaStatus.Ready, 1000, 1500, 1, "image/jpeg"), (media.Status, media.Width!.Value, media.Height!.Value, media.Version, media.MimeType));
            Assert.Null(media.ProcessingError);

            // Never wider than the original: 400, 800 and its own 1000, not 1280 or 2048
            var folder = $"test/{gallery.Id:D}/{media.MediaId:D}/v1/";
            var files = world.Storage.Media.Keys.Where(k => k.StartsWith(folder)).Select(k => k[folder.Length..]).Order().ToList();
            Assert.Equal(["1000.webp", "400.webp", "800.webp", "web.jpg"], files);
            foreach (var width in new[] { 400, 800, 1000 })
            {
                var (content, contentType) = world.Storage.Media[$"{folder}{width}.webp"];
                Assert.Equal("image/webp", contentType);
                using var variant = Image.Load(content);
                Assert.Equal((width, width * 3 / 2), (variant.Width, variant.Height));
            }
            var (jpeg, jpegType) = world.Storage.Media[$"{folder}web.jpg"];
            Assert.Equal("image/jpeg", jpegType);
            using (var web = Image.Load(jpeg))
            {
                Assert.Equal((1000, 1500, "JPEG"), (web.Width, web.Height, web.Metadata.DecodedImageFormat!.Name));
            }

            // Taken at 16:42 in a time zone four hours behind UTC
            Assert.Equal(new DateTimeOffset(2026, 10, 3, 16, 42, 7, TimeSpan.FromHours(-4)), media.CapturedAt);
            Assert.Equal(TimeSpan.FromHours(-4), media.CapturedAt!.Value.Offset);

            // A flat brown photo averages to that brown, give or take what JPEG does to it
            Assert.Matches("^#[0-9a-f]{6}$", media.Color);
            var color = (R: Component(media.Color!, 1), G: Component(media.Color!, 3), B: Component(media.Color!, 5));
            Assert.InRange(color.R, 116, 124);
            Assert.InRange(color.G, 86, 94);
            Assert.InRange(color.B, 56, 64);

            Assert.Equal((long)Crc32.Compute(file), media.OriginalCrc32);

            // Measured, not declared
            var derived = world.Storage.Media.Where(m => m.Key.StartsWith(folder)).Sum(m => m.Value.Content.LongLength);
            Assert.Equal((file.LongLength, derived), (media.OriginalSize, media.DerivedSize));
            var stored = host.Context.ClientGalleries.Single();
            Assert.Equal(file.LongLength + derived, stored.StoredBytes);
            Assert.Equal(before + 1, stored.ContentVersion);

            // The original is kept byte for byte, and no cover is chosen on the photographer's behalf
            Assert.Equal(file, world.Storage.Originals[media.OriginalBlobName]);
            Assert.Null(stored.CoverMediaId);
        }

        [Fact]
        public async Task Nothing_made_for_display_carries_the_cameras_metadata()
        {
            var (gallery, media) = await Uploaded(CameraJpeg());

            await kit.Process(gallery.Id, media.MediaId);

            Assert.Equal(4, world.Storage.Media.Count);
            foreach (var (name, (content, _)) in world.Storage.Media)
            {
                using var image = Image.Load(content);
                Assert.True(image.Metadata.ExifProfile == null || image.Metadata.ExifProfile.Values.Count == 0, name);
                Assert.Null(image.Metadata.XmpProfile);
                Assert.Null(image.Metadata.IptcProfile);
                Assert.DoesNotContain("TestCam", System.Text.Encoding.Latin1.GetString(content));
            }
        }

        [Fact]
        public async Task A_camera_that_doesnt_say_its_time_zone_gives_its_clock_time_and_one_with_no_time_gives_none()
        {
            var (gallery, clock) = await Uploaded(CameraJpeg(withOffset: false));
            await kit.Process(gallery.Id, clock.MediaId);
            Assert.Equal(new DateTimeOffset(2026, 10, 3, 16, 42, 7, TimeSpan.Zero), clock.CapturedAt);

            var (other, none) = await Uploaded(CameraJpeg(withOffset: false, withTime: false));
            await kit.Process(other.Id, none.MediaId);
            Assert.Equal(ClientGalleryMediaStatus.Ready, none.Status);
            Assert.Null(none.CapturedAt);
        }

        [Fact]
        public async Task A_large_photo_gets_every_display_size_and_a_web_jpeg_at_2048()
        {
            var (gallery, media) = await Uploaded(CameraJpeg(3000, 2000));

            await kit.Process(gallery.Id, media.MediaId);

            // Turned upright it is 2000 wide: the 2048 size becomes its own 2000
            var folder = $"test/{gallery.Id:D}/{media.MediaId:D}/v1/";
            Assert.Equal(["1280.webp", "2000.webp", "400.webp", "800.webp", "web.jpg"],
                world.Storage.Media.Keys.Select(k => k[folder.Length..]).Order());
            Assert.Equal(ClientGalleryPaths.WidthsFor(world.Settings.VariantWidths, media.Width!.Value).Select(w => $"{w}.webp").Order(),
                world.Storage.Media.Keys.Where(k => k.EndsWith(".webp")).Select(k => k[folder.Length..]).Order());
        }

        [Fact]
        public async Task A_gif_is_processed_as_a_still()
        {
            using var gif = new Image<Rgba32>(300, 200, new Rgba32(10, 200, 30));
            gif.Frames.AddFrame(gif.Frames.RootFrame);
            using var stream = new MemoryStream();
            gif.Save(stream, new GifEncoder());
            var (gallery, media) = await Uploaded(stream.ToArray(), "still.gif");

            Assert.Equal("Ready", await kit.Process(gallery.Id, media.MediaId));

            Assert.Equal((300, 200, "image/gif"), (media.Width!.Value, media.Height!.Value, media.MimeType));
            Assert.Equal([$"test/{gallery.Id:D}/{media.MediaId:D}/v1/300.webp", $"test/{gallery.Id:D}/{media.MediaId:D}/v1/web.jpg"], world.Storage.Media.Keys.Order());
        }

        [Fact]
        public async Task Processing_twice_adds_the_photos_bytes_once()
        {
            var (gallery, media) = await Uploaded(CameraJpeg());

            await kit.Process(gallery.Id, media.MediaId);
            var stored = host.Context.ClientGalleries.Single();
            var (bytes, content, files) = (stored.StoredBytes, stored.ContentVersion, world.Storage.Media.Count);

            // The queue delivered the message a second time
            Assert.Equal(ProcessClientGalleryMediaCommandHandler.AlreadyDone, await kit.Process(gallery.Id, media.MediaId));
            Assert.Equal(ProcessClientGalleryMediaCommandHandler.AlreadyDone, await kit.Run(new ClientGalleryJobMessage("test", "process", gallery.Id, media.MediaId)));

            Assert.Equal((bytes, content, files, 1), (stored.StoredBytes, stored.ContentVersion, world.Storage.Media.Count, media.Version));
        }

        [Fact]
        public async Task A_run_that_died_partway_is_finished_by_the_next_without_counting_twice()
        {
            var file = CameraJpeg();
            var (gallery, media) = await Uploaded(file);

            // Storage went away mid-photo: recorded for the photographer, and thrown so the queue retries
            world.Storage.Broken = true;
            await Assert.ThrowsAsync<IOException>(() => kit.Process(gallery.Id, media.MediaId));
            Assert.Equal(ClientGalleryMediaStatus.Failed, media.Status);
            Assert.Contains("tried again automatically", media.ProcessingError);
            Assert.Equal((0L, 0), (host.Context.ClientGalleries.Single().StoredBytes, media.Version));
            Assert.Contains(media.OriginalBlobName, world.Storage.Originals.Keys);

            world.Storage.Broken = false;
            Assert.Equal("Ready", await kit.Process(gallery.Id, media.MediaId));

            Assert.Equal((ClientGalleryMediaStatus.Ready, 1, null), (media.Status, media.Version, media.ProcessingError));
            Assert.Equal(media.OriginalSize + media.DerivedSize, host.Context.ClientGalleries.Single().StoredBytes);
        }

        [Fact]
        public async Task A_file_that_is_not_really_an_image_fails_for_good_and_is_removed()
        {
            // Named like a photo; its bytes say otherwise
            var (gallery, media) = await Uploaded("%PDF-1.7 not a photo at all"u8.ToArray(), "invoice.jpg");

            var result = await kit.Process(gallery.Id, media.MediaId);

            Assert.Equal("Failed: The file is not a supported image.", result);
            Assert.Equal((ClientGalleryMediaStatus.Failed, "The file is not a supported image."), (media.Status, media.ProcessingError));
            Assert.Empty(world.Storage.Originals);
            Assert.Empty(world.Storage.Media);
            Assert.Equal(0, host.Context.ClientGalleries.Single().StoredBytes);

            // Shown to the photographer, never to a visitor
            var listed = (await kit.AdminMedia(gallery.Id)).Media.Single();
            Assert.Equal(("failed", "The file is not a supported image."), (listed.Status, listed.Error));
        }

        [Fact]
        public async Task A_file_bigger_than_the_browser_said_is_measured_and_refused_over_the_limit()
        {
            world.Settings.MaxUploadBytes = 2000;
            var file = CameraJpeg();
            Assert.True(file.Length > 2000);
            var (gallery, media) = await Uploaded(file, declared: 1500);

            var result = await kit.Process(gallery.Id, media.MediaId);

            Assert.StartsWith("Failed: The file is larger than", result);
            Assert.Equal(ClientGalleryMediaStatus.Failed, media.Status);
            Assert.Empty(world.Storage.Originals);
            Assert.Empty(world.Storage.Media);
            Assert.Equal(0, host.Context.ClientGalleries.Single().StoredBytes);
        }

        [Fact]
        public async Task A_file_bigger_than_the_browser_said_must_still_fit_in_the_allowance()
        {
            var limited = kit.With(TestHost.Tenant with { Runtime = RuntimeNames.Cloud, DeliveryQuotaGb = 1 });
            var file = CameraJpeg();
            var (gallery, media) = await Uploaded(file, declared: 10, with: limited);
            host.Context.ClientGalleries.Single().StoredBytes = 1024L * 1024 * 1024 - 100;
            await host.Context.SaveChangesAsync();

            var result = await limited.Process(gallery.Id, media.MediaId);

            Assert.Contains("doesn't fit", result);
            Assert.Equal(ClientGalleryMediaStatus.Failed, media.Status);
            Assert.Empty(world.Storage.Originals);
            Assert.Equal(1024L * 1024 * 1024 - 100, host.Context.ClientGalleries.Single().StoredBytes);
        }

        [Fact]
        public async Task A_file_that_never_arrived_fails_without_a_retry()
        {
            var (gallery, media) = await Uploaded(null);

            var result = await kit.Process(gallery.Id, media.MediaId);

            Assert.Equal("Failed: The file never arrived. Upload it again.", result);
            Assert.Equal(ClientGalleryMediaStatus.Failed, media.Status);
        }

        [Fact]
        public async Task A_photo_deleted_while_it_waited_is_skipped()
        {
            var (gallery, media) = await Uploaded(CameraJpeg());
            await kit.DeleteMedia(gallery.Id, media.MediaId);

            Assert.Equal(ProcessClientGalleryMediaCommandHandler.Gone, await kit.Process(gallery.Id, media.MediaId));
            Assert.Equal(ProcessClientGalleryMediaCommandHandler.Gone, await kit.Process(Guid.NewGuid(), media.MediaId));
            Assert.Empty(world.Storage.Media);
        }

        [Fact]
        public async Task The_wider_processor_call_returns_what_was_asked_for_and_never_upscales()
        {
            IPhotoRenditionProcessor processor = GalleryKit.RealProcessor;

            var all = await processor.RenderAsync(new MemoryStream(CameraJpeg(600, 400)), new PhotoRenditionRequest([200, 400, 1280, 2048], 2048));
            Assert.Equal((400, 600), (all.Width, all.Height));
            Assert.Equal([400, 200], all.Variants.Select(v => v.Width));
            Assert.Equal((400, 600, "image/jpeg"), (all.Jpeg!.Width, all.Jpeg.Height, all.Jpeg.ContentType));

            // No JPEG unless one is asked for, and a JPEG at a width of its own
            var none = await processor.RenderAsync(new MemoryStream(CameraJpeg(600, 400)), new PhotoRenditionRequest([200]));
            Assert.Null(none.Jpeg);
            var own = await processor.RenderAsync(new MemoryStream(CameraJpeg(600, 400)), new PhotoRenditionRequest([200], 300));
            Assert.Equal([200], own.Variants.Select(v => v.Width));
            Assert.Equal(300, own.Jpeg!.Width);

            // The portfolio's call is unchanged
            var portfolio = await ((IPhotoProcessor)GalleryKit.RealProcessor).ProcessAsync(new MemoryStream(CameraJpeg(600, 400)), [200, 2400]);
            Assert.Equal([400, 200], portfolio.Variants.Select(v => v.Width));
            Assert.StartsWith("data:image/webp;base64,", portfolio.Placeholder);
        }

        private static int Component(string color, int start) => int.Parse(color.AsSpan(start, 2), NumberStyles.HexNumber);
    }
}
