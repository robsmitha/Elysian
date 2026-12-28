using System.Buffers.Binary;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Interfaces;
using FluentValidation.Results;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Elysian.Infrastructure.Services
{
    /// <summary>
    /// Draws an uploaded picture again as a site's icon: square PNG files in each of
    /// <see cref="SiteIconPaths.Sizes"/> the upload is large enough for, with its transparency kept. PNG, JPEG
    /// and WebP are read, and the largest picture inside an .ico file when it is stored there as a PNG, which
    /// is how every icon made in the last fifteen years is. An SVG is not: it can carry script.
    /// </summary>
    public class ImageSharpSiteIconRenderer : ISiteIconRenderer
    {
        /// <summary>Larger than any icon; keeps a small file that claims to be enormous from being decoded</summary>
        private const int MaxSourceSide = 6000;

        private static readonly DecoderOptions Decoder = new()
        {
            MaxFrames = 1,
            Configuration = new Configuration(new PngConfigurationModule(), new JpegConfigurationModule(), new WebpConfigurationModule()),
        };

        private static CustomValidationException Refused(string message) => new([new ValidationFailure("icon", message)]);

        public async Task<SiteIconFiles> RenderAsync(byte[] upload, CancellationToken cancellationToken = default)
        {
            var source = IcoFile.Is(upload)
                ? IcoFile.LargestPng(upload) ?? throw Refused("That .ico file is in an older format. Save the picture as a PNG and upload that.")
                : upload;

            ImageInfo info;
            try
            {
                info = Image.Identify(Decoder, source);
            }
            catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException or NotSupportedException)
            {
                throw Refused("Upload a PNG, JPEG or WebP image, or an .ico file.");
            }
            if (info.Width > MaxSourceSide || info.Height > MaxSourceSide)
            {
                throw Refused($"That image is too large. Upload one no more than {MaxSourceSide} pixels on its longest side.");
            }

            var shorter = Math.Min(info.Width, info.Height);
            var longer = Math.Max(info.Width, info.Height);
            if (shorter < SiteIconPaths.MinSide)
            {
                throw Refused($"That image is too small. Upload one at least {SiteIconPaths.MinSide} pixels wide and tall.");
            }
            if (longer > shorter * SiteIconPaths.MaxStretch)
            {
                throw Refused("An icon is square. Upload an image that is as wide as it is tall, or close to it.");
            }

            Image<Rgba32> image;
            try
            {
                image = Image.Load<Rgba32>(Decoder, source);
            }
            catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException or NotSupportedException)
            {
                throw Refused("That image couldn't be read. Save it again as a PNG and upload that.");
            }

            using (image)
            {
                image.Mutate(x => x.AutoOrient());
                // Nothing of the upload but its pixels
                image.Metadata.ExifProfile = null;
                image.Metadata.XmpProfile = null;
                image.Metadata.IptcProfile = null;
                image.Metadata.IccProfile = null;

                // One that isn't quite square keeps its shape, centred, with nothing drawn beside it
                var side = Math.Max(image.Width, image.Height);
                if (image.Width != image.Height)
                {
                    image.Mutate(x => x.Pad(side, side, Color.Transparent));
                }

                var files = new SortedDictionary<int, byte[]>();
                foreach (var size in SiteIconPaths.SizesUpTo(side))
                {
                    using var sized = size == side ? image.Clone() : image.Clone(x => x.Resize(size, size, KnownResamplers.Lanczos3));
                    files[size] = await EncodeAsync(sized, cancellationToken);
                }
                return new SiteIconFiles(files.Keys.Max(), files);
            }
        }

        private static async Task<byte[]> EncodeAsync(Image image, CancellationToken cancellationToken)
        {
            using var output = new MemoryStream();
            await image.SaveAsync(output, new PngEncoder
            {
                ColorType = PngColorType.RgbWithAlpha,
                BitDepth = PngBitDepth.Bit8,
                CompressionLevel = PngCompressionLevel.BestCompression,
                SkipMetadata = true,
            }, cancellationToken);
            return output.ToArray();
        }

        /// <summary>
        /// An .ico file: a short list of pictures of one thing at several sizes. Only the list is read here;
        /// the picture chosen from it goes through the same decoder as any other upload.
        /// </summary>
        public static class IcoFile
        {
            private const int HeaderLength = 6;
            private const int EntryLength = 16;
            /// <summary>Far more than any real file lists</summary>
            private const int MaxEntries = 64;
            private static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

            /// <summary>Whether the bytes begin as an .ico file does: reserved 0, type 1 (an icon), then how many pictures</summary>
            public static bool Is(ReadOnlySpan<byte> file) =>
                file.Length >= HeaderLength + EntryLength && file[0] == 0 && file[1] == 0 && file[2] == 1 && file[3] == 0;

            /// <summary>
            /// The largest picture in the file that is stored as a PNG, or null when it has none: an older
            /// file keeps its pictures as bitmaps, which nothing here reads. Every offset and length is checked
            /// against the file before it is used.
            /// </summary>
            public static byte[]? LargestPng(ReadOnlySpan<byte> file)
            {
                if (!Is(file))
                {
                    return null;
                }
                var count = BinaryPrimitives.ReadUInt16LittleEndian(file[4..]);
                if (count is 0 or > MaxEntries || file.Length < HeaderLength + count * EntryLength)
                {
                    return null;
                }

                byte[]? best = null;
                var bestSide = 0;
                for (var i = 0; i < count; i++)
                {
                    var entry = file.Slice(HeaderLength + i * EntryLength, EntryLength);
                    // A side of 0 means 256
                    var side = Math.Max(entry[0] == 0 ? 256 : entry[0], entry[1] == 0 ? 256 : entry[1]);
                    var length = BinaryPrimitives.ReadUInt32LittleEndian(entry[8..]);
                    var offset = BinaryPrimitives.ReadUInt32LittleEndian(entry[12..]);
                    if (length < PngSignature.Length || offset > (uint)file.Length || length > (uint)file.Length - offset)
                    {
                        continue;
                    }
                    var picture = file.Slice((int)offset, (int)length);
                    if (side > bestSide && picture.StartsWith(PngSignature))
                    {
                        best = picture.ToArray();
                        bestSide = side;
                    }
                }
                return best;
            }
        }
    }
}
