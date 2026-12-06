using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;
using SixLabors.ImageSharp;
using System.Globalization;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Elysian.Infrastructure.Services
{
    public class ImageSharpPhotoProcessor(IOptions<PhotoStorageSettings> photoStorageSettings) : IPhotoProcessor, IPhotoRenditionProcessor, IClientGalleryWatermarkImages
    {
        private const string WebpContentType = "image/webp";
        private const string JpegContentType = "image/jpeg";

        private readonly PhotoStorageSettings _settings = photoStorageSettings.Value;

        public async Task<ProcessedPhoto> ProcessAsync(Stream original, IReadOnlyCollection<int> widths, CancellationToken cancellationToken = default)
        {
            // Identify and decode both need to read from the start
            var stream = original.CanSeek ? original : await CopyToMemoryAsync(original, cancellationToken);

            ImageInfo info;
            try
            {
                info = await Image.IdentifyAsync(stream, cancellationToken);
            }
            catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException or NotSupportedException)
            {
                throw new PhotoProcessingException("The file is not a supported image.", ex);
            }

            if ((long)info.Width * info.Height > _settings.MaxPixels)
            {
                throw new PhotoProcessingException($"The image is {info.Width}x{info.Height}, which exceeds the {_settings.MaxPixels:N0} pixel limit.");
            }

            stream.Position = 0;

            Image<Rgb24> image;
            try
            {
                image = await Image.LoadAsync<Rgb24>(new DecoderOptions { MaxFrames = 1 }, stream, cancellationToken);
            }
            catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException or NotSupportedException)
            {
                throw new PhotoProcessingException("The image could not be decoded.", ex);
            }

            using (image)
            {
                image.Mutate(x => x.AutoOrient());
                StripPrivateMetadata(image);

                var encoder = new WebpEncoder
                {
                    FileFormat = WebpFileFormatType.Lossy,
                    Quality = _settings.WebpQuality,
                    Method = WebpEncodingMethod.BestQuality
                };

                // Never upscale: widths past the source collapse into one native-width variant
                var targets = widths
                    .Select(w => Math.Min(w, image.Width))
                    .Distinct()
                    .OrderByDescending(w => w)
                    .ToList();

                var variants = new List<PhotoVariant>(targets.Count);

                // Step down from the largest variant rather than resampling the full original every time
                Image<Rgb24> source = image;
                foreach (var width in targets)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var resized = width == source.Width ? source : source.Clone(x => Resize(x, width));
                    variants.Add(new PhotoVariant(resized.Width, resized.Height, await EncodeAsync(resized, encoder, cancellationToken), WebpContentType));

                    if (!ReferenceEquals(source, image) && !ReferenceEquals(source, resized))
                    {
                        source.Dispose();
                    }
                    source = resized;
                }

                var placeholder = await CreatePlaceholderAsync(source, cancellationToken);

                if (!ReferenceEquals(source, image))
                {
                    source.Dispose();
                }

                return new ProcessedPhoto(image.Width, image.Height, placeholder, variants);
            }
        }

        public async Task<PhotoRenditions> RenderAsync(Stream original, PhotoRenditionRequest request, CancellationToken cancellationToken = default)
        {
            using var image = await LoadAsync(original, cancellationToken);

            // What the file says about itself, read before the metadata is dropped
            var mimeType = image.Metadata.DecodedImageFormat?.DefaultMimeType;
            var capturedAt = ReadCapturedAt(image.Metadata.ExifProfile);

            image.Mutate(x => x.AutoOrient());
            StripPrivateMetadata(image);

            var webp = new WebpEncoder
            {
                FileFormat = WebpFileFormatType.Lossy,
                Quality = _settings.WebpQuality,
                Method = WebpEncodingMethod.BestQuality
            };

            // Never upscale: widths past the source collapse into one native-width file
            var webpWidths = request.Widths.Where(w => w > 0).Select(w => Math.Min(w, image.Width)).ToHashSet();
            int? jpegWidth = request.JpegWidth is > 0 ? Math.Min(request.JpegWidth.Value, image.Width) : null;
            var targets = webpWidths.Concat(jpegWidth is int j ? [j] : []).Distinct().OrderByDescending(w => w).ToList();

            var variants = new List<PhotoVariant>(webpWidths.Count);
            PhotoVariant? jpeg = null;
            var jpegEncoder = new JpegEncoder { Quality = Math.Clamp(request.JpegQuality, 1, 100) };

            // Every mark is decoded once and drawn on each size at that size's own scale
            var marks = LoadMarks(request.Marks);
            var markedVariants = marks.Select(_ => new List<PhotoVariant>(webpWidths.Count)).ToArray();
            var markedJpegs = new PhotoVariant?[marks.Count];
            try
            {
                // Step down from the largest size rather than resampling the full original every time
                Image<Rgb24> source = image;
                foreach (var width in targets)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var resized = width == source.Width ? source : source.Clone(x => Resize(x, width));
                    if (request.Clean && webpWidths.Contains(width))
                    {
                        variants.Add(new PhotoVariant(resized.Width, resized.Height, await EncodeAsync(resized, webp, cancellationToken), WebpContentType));
                    }
                    if (request.Clean && jpegWidth == width)
                    {
                        jpeg = new PhotoVariant(resized.Width, resized.Height, await EncodeAsync(resized, jpegEncoder, cancellationToken), JpegContentType);
                    }

                    for (var k = 0; k < marks.Count; k++)
                    {
                        using var marked = resized.Clone(x => DrawMark(x, marks[k].Settings, marks[k].Image, resized.Width, resized.Height));
                        if (webpWidths.Contains(width))
                        {
                            markedVariants[k].Add(new PhotoVariant(marked.Width, marked.Height, await EncodeAsync(marked, webp, cancellationToken), WebpContentType));
                        }
                        if (jpegWidth == width)
                        {
                            markedJpegs[k] = new PhotoVariant(marked.Width, marked.Height, await EncodeAsync(marked, jpegEncoder, cancellationToken), JpegContentType);
                        }
                    }

                    if (!ReferenceEquals(source, image) && !ReferenceEquals(source, resized))
                    {
                        source.Dispose();
                    }
                    source = resized;
                }

                var color = AverageColor(source);
                if (!ReferenceEquals(source, image))
                {
                    source.Dispose();
                }

                return new PhotoRenditions(image.Width, image.Height, mimeType, variants, jpeg, capturedAt, color)
                {
                    Marked = [.. marks.Select((m, k) => new PhotoMarkedSet(m.Settings.Version, markedVariants[k], markedJpegs[k]))],
                };
            }
            finally
            {
                foreach (var mark in marks)
                {
                    mark.Image.Dispose();
                }
            }
        }

        /// <exception cref="WatermarkImageException">A mark's image can't be decoded</exception>
        private static List<(PhotoMark Settings, Image<Rgba32> Image)> LoadMarks(IReadOnlyList<PhotoMark> marks)
        {
            var loaded = new List<(PhotoMark, Image<Rgba32>)>(marks.Count);
            try
            {
                foreach (var mark in marks)
                {
                    try
                    {
                        loaded.Add((mark, Image.Load<Rgba32>(new DecoderOptions { MaxFrames = 1 }, mark.Png)));
                    }
                    catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException or NotSupportedException or ArgumentException)
                    {
                        throw new WatermarkImageException($"Watermark version {mark.Version}'s image could not be decoded.", ex);
                    }
                }
                return loaded;
            }
            catch
            {
                foreach (var (_, image) in loaded)
                {
                    image.Dispose();
                }
                throw;
            }
        }

        /// <summary>
        /// Lays the mark over the image where <see cref="ClientGalleryWatermarkLayout"/> says, resized with
        /// Lanczos3 (alpha premultiplied), every pixel's alpha multiplied by the opacity, source over
        /// </summary>
        private static void DrawMark(IImageProcessingContext context, PhotoMark settings, Image<Rgba32> mark, int width, int height)
        {
            var placed = ClientGalleryWatermarkLayout.Place(width, height, mark.Width, mark.Height, settings.Position, settings.SizePercent);
            using var sized = mark.Clone(x => x.Resize(new ResizeOptions
            {
                Size = new Size(placed.Width, placed.Height),
                Mode = ResizeMode.Stretch,
                Sampler = KnownResamplers.Lanczos3,
            }));
            var opacity = Math.Clamp(settings.OpacityPercent, 0, 100) / 100f;
            foreach (var (x, y) in placed.Tiles)
            {
                context.DrawImage(sized, new Point(x, y), opacity);
            }
        }

        // ---- The site's watermark image

        /// <summary>The most bytes a watermark upload may have</summary>
        public const int MaxWatermarkBytes = 2 * 1024 * 1024;

        /// <summary>The fewest and most pixels a watermark upload may have on each side</summary>
        public const int MinWatermarkSide = 200;
        public const int MaxWatermarkSide = 4000;

        /// <summary>The longest side of the PNG the server keeps</summary>
        public const int KeptWatermarkSide = 2048;

        public const string WatermarkWrongFile = "Use a PNG or WebP file of 2 MB or less.";
        public const string WatermarkTooSmall = "This image is too small to use as a watermark.";
        public const string WatermarkTooLarge = "This image is too large. Use one at most 4,000 pixels wide.";
        public const string WatermarkJpeg = "Use a PNG with a transparent background, so only your logo shows on the photos.";

        public async Task<(ClientGalleryWatermarkImage? Image, string? Refusal)> PrepareAsync(byte[] upload, CancellationToken cancellationToken = default)
        {
            if (upload == null || upload.Length == 0 || upload.Length > MaxWatermarkBytes)
            {
                return (null, WatermarkWrongFile);
            }

            ImageInfo info;
            try
            {
                info = Image.Identify(upload);
            }
            catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException or NotSupportedException)
            {
                return (null, WatermarkWrongFile);
            }

            var format = info.Metadata.DecodedImageFormat;
            if (format is JpegFormat)
            {
                return (null, WatermarkJpeg);
            }
            if (format is not (PngFormat or WebpFormat))
            {
                return (null, WatermarkWrongFile);
            }
            if (info.Width < MinWatermarkSide || info.Height < MinWatermarkSide)
            {
                return (null, WatermarkTooSmall);
            }
            if (info.Width > MaxWatermarkSide || info.Height > MaxWatermarkSide || (long)info.Width * info.Height > _settings.MaxPixels)
            {
                return (null, WatermarkTooLarge);
            }

            Image<Rgba32> image;
            try
            {
                image = Image.Load<Rgba32>(new DecoderOptions { MaxFrames = 1 }, upload);
            }
            catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException or NotSupportedException)
            {
                return (null, WatermarkWrongFile);
            }

            using (image)
            {
                // Nothing of the upload is kept but its pixels
                image.Metadata.ExifProfile = null;
                image.Metadata.XmpProfile = null;
                image.Metadata.IptcProfile = null;
                image.Metadata.IccProfile = null;

                var longer = Math.Max(image.Width, image.Height);
                if (longer > KeptWatermarkSide)
                {
                    var scaled = image.Width >= image.Height
                        ? new Size(KeptWatermarkSide, Math.Max(1, (int)Math.Round((double)image.Height * KeptWatermarkSide / image.Width, MidpointRounding.AwayFromZero)))
                        : new Size(Math.Max(1, (int)Math.Round((double)image.Width * KeptWatermarkSide / image.Height, MidpointRounding.AwayFromZero)), KeptWatermarkSide);
                    image.Mutate(x => x.Resize(new ResizeOptions { Size = scaled, Mode = ResizeMode.Stretch, Sampler = KnownResamplers.Lanczos3 }));
                }

                var opaque = true;
                image.ProcessPixelRows(rows =>
                {
                    for (var y = 0; y < rows.Height && opaque; y++)
                    {
                        foreach (var pixel in rows.GetRowSpan(y))
                        {
                            if (pixel.A < 255)
                            {
                                opaque = false;
                                break;
                            }
                        }
                    }
                });

                var png = await EncodeAsync(image, new PngEncoder
                {
                    ColorType = PngColorType.RgbWithAlpha,
                    BitDepth = PngBitDepth.Bit8,
                    SkipMetadata = true,
                }, cancellationToken);
                return (new ClientGalleryWatermarkImage(png, image.Width, image.Height, opaque), null);
            }
        }

        /// <summary>
        /// Checks the stream really is an image of a sane size, then decodes its first frame (a GIF becomes a still)
        /// </summary>
        private async Task<Image<Rgb24>> LoadAsync(Stream original, CancellationToken cancellationToken)
        {
            // Identify and decode both need to read from the start
            var stream = original.CanSeek ? original : await CopyToMemoryAsync(original, cancellationToken);

            ImageInfo info;
            try
            {
                info = await Image.IdentifyAsync(stream, cancellationToken);
            }
            catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException or NotSupportedException)
            {
                throw new PhotoProcessingException("The file is not a supported image.", ex);
            }

            if ((long)info.Width * info.Height > _settings.MaxPixels)
            {
                throw new PhotoProcessingException($"The image is {info.Width}x{info.Height}, which exceeds the {_settings.MaxPixels:N0} pixel limit.");
            }

            stream.Position = 0;
            try
            {
                return await Image.LoadAsync<Rgb24>(new DecoderOptions { MaxFrames = 1 }, stream, cancellationToken);
            }
            catch (Exception ex) when (ex is UnknownImageFormatException or InvalidImageContentException or NotSupportedException)
            {
                throw new PhotoProcessingException("The image could not be decoded.", ex);
            }
        }

        /// <summary>
        /// EXIF DateTimeOriginal ("2026:10:03 16:42:07"), with OffsetTimeOriginal ("-04:00") when the camera
        /// recorded its time zone. Without one the camera's clock time is kept as if it were UTC, which still
        /// puts one camera's photos in the order they were taken.
        /// </summary>
        private static DateTimeOffset? ReadCapturedAt(ExifProfile? exif)
        {
            if (exif == null || !exif.TryGetValue(ExifTag.DateTimeOriginal, out var taken)
                || !DateTime.TryParseExact(taken.Value?.Trim('\0', ' '), "yyyy:MM:dd HH:mm:ss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            {
                return null;
            }

            var offset = TimeSpan.Zero;
            if (exif.TryGetValue(ExifTag.OffsetTimeOriginal, out var zone) && zone.Value?.Trim('\0', ' ') is { Length: > 0 } text
                && TimeSpan.TryParseExact(text.TrimStart('+', '-'), @"hh\:mm", CultureInfo.InvariantCulture, out var parsed)
                && parsed <= TimeSpan.FromHours(14))
            {
                offset = text.StartsWith('-') ? -parsed : parsed;
            }
            return new DateTimeOffset(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), offset);
        }

        /// <summary>
        /// The whole image averaged down to one pixel, as "#rrggbb"
        /// </summary>
        private static string AverageColor(Image<Rgb24> source)
        {
            using var pixel = source.Clone(x => x.Resize(new ResizeOptions { Size = new Size(1, 1), Mode = ResizeMode.Stretch, Sampler = KnownResamplers.Box }));
            var color = pixel[0, 0];
            return $"#{color.R:x2}{color.G:x2}{color.B:x2}";
        }

        private async Task<string> CreatePlaceholderAsync(Image<Rgb24> source, CancellationToken cancellationToken)
        {
            using var tiny = source.Clone(x => Resize(x, Math.Min(_settings.PlaceholderWidth, source.Width)));

            // A few hundred bytes inlined in JSON; the color profile would be bigger than the pixels
            tiny.Metadata.IccProfile = null;

            var bytes = await EncodeAsync(tiny, new WebpEncoder { FileFormat = WebpFileFormatType.Lossy, Quality = 40 }, cancellationToken);
            return $"data:{WebpContentType};base64,{Convert.ToBase64String(bytes)}";
        }

        private static IImageProcessingContext Resize(IImageProcessingContext context, int width) =>
            context.Resize(new ResizeOptions
            {
                // Height 0 preserves aspect ratio
                Size = new Size(width, 0),
                Sampler = KnownResamplers.Lanczos3
            });

        /// <summary>
        /// Drops EXIF (GPS, camera serials), XMP and IPTC. The ICC profile is kept on purpose so
        /// wide-gamut exports (Adobe RGB, Display P3) render with correct color in the browser.
        /// </summary>
        private static void StripPrivateMetadata(Image image)
        {
            image.Metadata.ExifProfile = null;
            image.Metadata.XmpProfile = null;
            image.Metadata.IptcProfile = null;

            foreach (var frame in image.Frames)
            {
                frame.Metadata.ExifProfile = null;
                frame.Metadata.XmpProfile = null;
                frame.Metadata.IptcProfile = null;
            }
        }

        private static async Task<byte[]> EncodeAsync(Image image, IImageEncoder encoder, CancellationToken cancellationToken)
        {
            using var output = new MemoryStream();
            await image.SaveAsync(output, encoder, cancellationToken);
            return output.ToArray();
        }

        private static async Task<MemoryStream> CopyToMemoryAsync(Stream stream, CancellationToken cancellationToken)
        {
            var memory = new MemoryStream();
            await stream.CopyToAsync(memory, cancellationToken);
            memory.Position = 0;
            return memory;
        }
    }
}
