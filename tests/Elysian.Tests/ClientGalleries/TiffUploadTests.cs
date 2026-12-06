using Elysian.Application.Exceptions;
using Elysian.Application.Interfaces;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Tiff;
using SixLabors.ImageSharp.Formats.Tiff.Constants;
using SixLabors.ImageSharp.PixelFormats;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// TIFF is an upload photographers are allowed (ClientGalleryPaths.AllowedExtensions), and ImageSharp picks its
    /// decoder from a file's contents, not its name, so any upload can reach the TIFF decoder. These run the real
    /// processor's two decode paths (the portfolio's and the gallery's) on TIFFs as cameras and editors write them,
    /// and on a malformed one that ImageSharp before 3.2.0 looped on without end (GHSA-wmxv-xphr-5c9g).
    /// </summary>
    public sealed class TiffUploadTests
    {
        private static readonly TimeSpan Promptly = TimeSpan.FromSeconds(10);

        public static TheoryData<string> Exports => new() { "8-bit LZW", "8-bit Deflate", "8-bit uncompressed", "16-bit LZW" };

        [Theory]
        [MemberData(nameof(Exports))]
        public async Task A_tiff_as_an_editor_exports_it_becomes_webp_at_each_width(string kind)
        {
            var tiff = Tiff(kind, 600, 400);

            var portfolio = await ((IPhotoProcessor)GalleryKit.RealProcessor).ProcessAsync(new MemoryStream(tiff), [200, 2400]);
            Assert.Equal((600, 400), (portfolio.Width, portfolio.Height));
            Assert.Equal([600, 200], portfolio.Variants.Select(v => v.Width));
            Assert.All(portfolio.Variants, v => Assert.True(IsWebp(v.Content), $"{kind}: {v.Width}"));

            var gallery = await ((IPhotoRenditionProcessor)GalleryKit.RealProcessor).RenderAsync(new MemoryStream(tiff), new PhotoRenditionRequest([200, 400]));
            Assert.Equal((600, 400), (gallery.Width, gallery.Height));
            Assert.Equal([400, 200], gallery.Variants.Select(v => v.Width));
            Assert.All(gallery.Variants, v => Assert.True(IsWebp(v.Content), $"{kind}: {v.Width}"));
        }

        [Fact]
        public async Task A_bigtiff_that_claims_endless_entries_is_refused_promptly_by_both_paths()
        {
            // 24 bytes: the BigTIFF header, its first directory at byte 16, and a directory that says it holds
            // 2^56 - 1 entries when not one entry's bytes follow
            var bytes = new byte[24];
            "II"u8.CopyTo(bytes);
            BitConverter.TryWriteBytes(bytes.AsSpan(2), (ushort)43);
            BitConverter.TryWriteBytes(bytes.AsSpan(4), (ushort)8);
            BitConverter.TryWriteBytes(bytes.AsSpan(8), 16L);
            BitConverter.TryWriteBytes(bytes.AsSpan(16), 0x00FF_FFFF_FFFF_FFFFL);

            // On a thread of its own, so a decoder that loops fails this test instead of hanging the run
            var portfolio = Task.Run(() => ((IPhotoProcessor)GalleryKit.RealProcessor).ProcessAsync(new MemoryStream(bytes), [200]));
            await Assert.ThrowsAsync<PhotoProcessingException>(() => portfolio.WaitAsync(Promptly));

            var gallery = Task.Run(() => ((IPhotoRenditionProcessor)GalleryKit.RealProcessor).RenderAsync(new MemoryStream(bytes), new PhotoRenditionRequest([200])));
            await Assert.ThrowsAsync<PhotoProcessingException>(() => gallery.WaitAsync(Promptly));
        }

        private static byte[] Tiff(string kind, int width, int height)
        {
            var encoder = new TiffEncoder
            {
                Compression = kind.Contains("LZW") ? TiffCompression.Lzw : kind.Contains("Deflate") ? TiffCompression.Deflate : TiffCompression.None,
                BitsPerPixel = kind.StartsWith("16") ? TiffBitsPerPixel.Bit48 : TiffBitsPerPixel.Bit24,
            };
            using var stream = new MemoryStream();
            if (kind.StartsWith("16"))
            {
                using var image = new Image<Rgb48>(width, height, new Rgb48(40000, 20000, 9000));
                image.SaveAsTiff(stream, encoder);
            }
            else
            {
                using var image = new Image<Rgb24>(width, height, new Rgb24(160, 80, 35));
                image.SaveAsTiff(stream, encoder);
            }
            return stream.ToArray();
        }

        private static bool IsWebp(byte[] content) =>
            content.Length > 12 && content.AsSpan(0, 4).SequenceEqual("RIFF"u8) && content.AsSpan(8, 4).SequenceEqual("WEBP"u8);
    }
}
