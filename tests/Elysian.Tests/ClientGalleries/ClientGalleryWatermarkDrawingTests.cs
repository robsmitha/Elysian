using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Services;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// Drawing the watermark and keeping its image (Phase 6 contract, "Drawing" and "The image"), against
    /// small real images
    /// </summary>
    public class ClientGalleryWatermarkDrawingTests
    {
        private static ImageSharpPhotoProcessor Processor => GalleryKit.RealProcessor;

        private static byte[] Jpeg(int width, int height, Rgb24 color)
        {
            using var image = new Image<Rgb24>(width, height, color);
            using var output = new MemoryStream();
            image.SaveAsJpeg(output, new JpegEncoder { Quality = 95 });
            return output.ToArray();
        }

        /// <summary>A white square with a transparent border, or all white when <paramref name="opaque"/></summary>
        internal static byte[] Logo(int width = 400, int height = 400, bool opaque = false, Rgba32? color = null)
        {
            using var image = new Image<Rgba32>(width, height, opaque ? (color ?? Color.White) : Color.Transparent);
            if (!opaque)
            {
                image.ProcessPixelRows(rows =>
                {
                    for (var y = height / 4; y < height * 3 / 4; y++)
                    {
                        var row = rows.GetRowSpan(y);
                        for (var x = width / 4; x < width * 3 / 4; x++)
                        {
                            row[x] = color ?? Color.White;
                        }
                    }
                });
            }
            using var output = new MemoryStream();
            image.SaveAsPng(output);
            return output.ToArray();
        }

        private static Image<Rgb24> Decode(PhotoVariant variant) => Image.Load<Rgb24>(variant.Content);

        private static PhotoMark Mark(byte[] png, string position = "center", int size = 50, int opacity = 100, int version = 1) =>
            new(version, png, position, size, opacity);

        [Fact]
        public async Task A_pixel_under_the_mark_changes_and_one_outside_it_does_not()
        {
            var black = new Rgb24(0, 0, 0);
            var rendered = await Processor.RenderAsync(new MemoryStream(Jpeg(800, 600, black)),
                new PhotoRenditionRequest([400, 800], JpegWidth: 800) { Marks = [Mark(Logo(opaque: true), opacity: 100)] });

            var marked = Assert.Single(rendered.Marked);
            using var image = Decode(marked.Variants.Single(v => v.Width == 800));
            // Centre, 50% of 600 = 300 square at (250, 150)
            var placed = ClientGalleryWatermarkLayout.Place(800, 600, 400, 400, "center", 50);
            Assert.Equal((250, 150, 300), (placed.Tiles[0].X, placed.Tiles[0].Y, placed.Width));
            Assert.True(image[400, 300].R > 240, "under the mark");
            Assert.True(image[100, 100].R < 15, "outside the mark");
            Assert.True(image[240, 300].R < 15, "just left of the mark");

            // And the clean set is untouched
            using var clean = Decode(rendered.Variants.Single(v => v.Width == 800));
            Assert.True(clean[400, 300].R < 15);
        }

        [Fact]
        public async Task At_full_opacity_a_white_mark_makes_white_pixels_and_half_opacity_makes_grey()
        {
            var black = new Rgb24(0, 0, 0);
            var rendered = await Processor.RenderAsync(new MemoryStream(Jpeg(800, 600, black)),
                new PhotoRenditionRequest([800]) { Marks = [Mark(Logo(), opacity: 100, version: 1), Mark(Logo(), opacity: 50, version: 2)] });

            Assert.Equal([1, 2], rendered.Marked.Select(m => m.Version));
            using var full = Decode(rendered.Marked[0].Variants.Single());
            using var half = Decode(rendered.Marked[1].Variants.Single());
            // The logo's white middle: the mark's middle half, at the photo's centre
            Assert.True(full[400, 300].R > 240);
            Assert.InRange(half[400, 300].R, 110, 145);
            // Its transparent border leaves the photo as it was
            var placed = ClientGalleryWatermarkLayout.Place(800, 600, 400, 400, "center", 50);
            Assert.True(full[placed.Tiles[0].X + 10, placed.Tiles[0].Y + 10].R < 15);
        }

        [Fact]
        public async Task Marked_files_have_the_clean_files_sizes_and_a_marked_web_jpeg()
        {
            var rendered = await Processor.RenderAsync(new MemoryStream(Jpeg(1500, 1000, new Rgb24(40, 90, 160))),
                new PhotoRenditionRequest([400, 800, 1280, 2048], JpegWidth: 2048) { Marks = [Mark(Logo(1000, 400), "bottom-right", 20, 50)] });

            var marked = Assert.Single(rendered.Marked);
            Assert.Equal(rendered.Variants.Select(v => (v.Width, v.Height)), marked.Variants.Select(v => (v.Width, v.Height)));
            Assert.Equal([400, 800, 1280, 1500], marked.Variants.Select(v => v.Width).Order());
            Assert.All(marked.Variants, v => Assert.Equal("image/webp", v.ContentType));
            Assert.NotNull(marked.Jpeg);
            Assert.Equal((rendered.Jpeg!.Width, rendered.Jpeg.Height), (marked.Jpeg!.Width, marked.Jpeg.Height));
            Assert.Equal("image/jpeg", marked.Jpeg.ContentType);
            Assert.Equal(marked.Variants.Sum(v => (long)v.Content.Length) + marked.Jpeg.Content.Length, marked.Size);
            Assert.All(marked.Variants, v => Assert.IsType<WebpFormat>(Image.DetectFormat(v.Content)));
        }

        [Fact]
        public async Task A_redraw_makes_no_clean_file()
        {
            var rendered = await Processor.RenderAsync(new MemoryStream(Jpeg(900, 600, new Rgb24(0, 0, 0))),
                new PhotoRenditionRequest([400, 800], JpegWidth: 2048) { Clean = false, Marks = [Mark(Logo())] });

            Assert.Empty(rendered.Variants);
            Assert.Null(rendered.Jpeg);
            var marked = Assert.Single(rendered.Marked);
            Assert.Equal([800, 400], marked.Variants.Select(v => v.Width));
            Assert.Equal(900, marked.Jpeg!.Width);
            // What the photo says about itself is still read from the one decode
            Assert.Equal((900, 600), (rendered.Width, rendered.Height));
        }

        [Fact]
        public async Task With_no_mark_nothing_changes()
        {
            var rendered = await Processor.RenderAsync(new MemoryStream(Jpeg(600, 400, new Rgb24(0, 0, 0))), new PhotoRenditionRequest([400]));
            Assert.Empty(rendered.Marked);
            Assert.Single(rendered.Variants);
        }

        [Fact]
        public async Task Repeated_tiles_cut_by_the_edge_are_drawn_and_a_tiny_photo_is_marked()
        {
            var rendered = await Processor.RenderAsync(new MemoryStream(Jpeg(800, 533, new Rgb24(0, 0, 0))),
                new PhotoRenditionRequest([800]) { Marks = [Mark(Logo(500, 500, opaque: true), "tiled", 15, 100)] });
            using var image = Decode(rendered.Marked[0].Variants.Single());
            // The tile at (-9, -20) reaches into the top left corner
            Assert.True(image[2, 2].R > 240);
            // The centre tile at (360, 226), and the gap beside it
            Assert.True(image[400, 266].R > 240);
            Assert.True(image[460, 266].R < 15);

            var tiny = await Processor.RenderAsync(new MemoryStream(Jpeg(16, 16, new Rgb24(0, 0, 0))),
                new PhotoRenditionRequest([400]) { Marks = [Mark(Logo(), "bottom-right", 80)] });
            Assert.Equal(16, tiny.Marked[0].Variants.Single().Width);
        }

        [Fact]
        public async Task A_mark_that_cant_be_decoded_is_the_watermarks_problem_not_the_photos()
        {
            await Assert.ThrowsAsync<WatermarkImageException>(() => Processor.RenderAsync(new MemoryStream(Jpeg(600, 400, new Rgb24(0, 0, 0))),
                new PhotoRenditionRequest([400]) { Marks = [Mark([1, 2, 3, 4])] }));
        }

        // ---- The image the server keeps

        [Fact]
        public async Task A_png_is_kept_as_the_servers_own_png_with_nothing_of_the_upload_but_its_pixels()
        {
            using var upload = new Image<Rgba32>(600, 300, Color.Transparent);
            var exif = new ExifProfile();
            exif.SetValue(ExifTag.Artist, "Someone");
            upload.Metadata.ExifProfile = exif;
            using var bytes = new MemoryStream();
            upload.SaveAsPng(bytes);

            var (image, refusal) = await Processor.PrepareAsync(bytes.ToArray());
            Assert.Null(refusal);
            Assert.Equal((600, 300, false), (image!.Width, image.Height, image.Opaque));
            Assert.IsType<PngFormat>(Image.DetectFormat(image.Png));
            using var kept = Image.Load<Rgba32>(image.Png);
            Assert.Null(kept.Metadata.ExifProfile);
            Assert.NotEqual(bytes.ToArray(), image.Png);
        }

        [Fact]
        public async Task A_webp_becomes_a_png_and_a_large_one_is_scaled_down_never_up()
        {
            using var upload = new Image<Rgba32>(4000, 1000, Color.White);
            using var bytes = new MemoryStream();
            upload.SaveAsWebp(bytes, new WebpEncoder { FileFormat = WebpFileFormatType.Lossless });

            var (large, _) = await Processor.PrepareAsync(bytes.ToArray());
            Assert.Equal((2048, 512, true), (large!.Width, large.Height, large.Opaque));
            Assert.IsType<PngFormat>(Image.DetectFormat(large.Png));

            var (small, _) = await Processor.PrepareAsync(Logo(250, 200));
            Assert.Equal((250, 200, false), (small!.Width, small.Height, small.Opaque));
        }

        [Fact]
        public async Task Opaque_is_said_both_ways()
        {
            Assert.True((await Processor.PrepareAsync(Logo(opaque: true))).Image!.Opaque);
            Assert.False((await Processor.PrepareAsync(Logo())).Image!.Opaque);
        }

        [Fact]
        public async Task Each_upload_that_cant_be_used_is_refused_with_its_own_words()
        {
            Assert.Equal("Use a PNG with a transparent background, so only your logo shows on the photos.",
                (await Processor.PrepareAsync(Jpeg(400, 400, new Rgb24(0, 0, 0)))).Refusal);
            Assert.Equal("Use a PNG or WebP file of 2 MB or less.", (await Processor.PrepareAsync([1, 2, 3])).Refusal);
            Assert.Equal("Use a PNG or WebP file of 2 MB or less.", (await Processor.PrepareAsync([])).Refusal);
            Assert.Equal("Use a PNG or WebP file of 2 MB or less.", (await Processor.PrepareAsync(new byte[2 * 1024 * 1024 + 1])).Refusal);
            Assert.Equal("This image is too small to use as a watermark.", (await Processor.PrepareAsync(Logo(199, 400))).Refusal);
            Assert.Equal("This image is too small to use as a watermark.", (await Processor.PrepareAsync(Logo(400, 199))).Refusal);
            Assert.Equal("This image is too large. Use one at most 4,000 pixels wide.", (await Processor.PrepareAsync(Logo(4001, 200, opaque: true))).Refusal);

            using var gif = new Image<Rgba32>(300, 300, Color.White);
            using var gifBytes = new MemoryStream();
            gif.SaveAsGif(gifBytes);
            Assert.Equal("Use a PNG or WebP file of 2 MB or less.", (await Processor.PrepareAsync(gifBytes.ToArray())).Refusal);
        }
    }
}
