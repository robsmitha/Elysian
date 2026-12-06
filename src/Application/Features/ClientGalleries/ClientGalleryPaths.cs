using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Elysian.Application.Features.Photos;

namespace Elysian.Application.Features.ClientGalleries
{
    /// <summary>
    /// Blob naming for client galleries. The tenant is the first segment of every name, the gallery the
    /// second, and ids are lower-case GUIDs with hyphens. The images Worker serves exactly these names, so
    /// a change here is a change there.
    /// </summary>
    public static class ClientGalleryPaths
    {
        /// <summary>
        /// What can be uploaded. A GIF is shown as a still.
        /// </summary>
        public static readonly string[] AllowedExtensions = [.. PhotoPaths.AllowedExtensions, ".gif"];

        public const string WebJpegName = "web.jpg";

        public static string GalleryFolder(string tenantIdentifier, Guid galleryId) => $"{tenantIdentifier}/{Id(galleryId)}/";

        public static string MediaFolder(string tenantIdentifier, Guid galleryId, Guid mediaId) =>
            $"{GalleryFolder(tenantIdentifier, galleryId)}{Id(mediaId)}/";

        /// <summary>In the originals container: "{tenant}/{galleryId}/{mediaId}/original{.ext}"</summary>
        public static string Original(string tenantIdentifier, Guid galleryId, Guid mediaId, string fileName) =>
            $"{MediaFolder(tenantIdentifier, galleryId, mediaId)}original{Path.GetExtension(fileName).ToLowerInvariant()}";

        /// <summary>In the media container: "{tenant}/{galleryId}/{mediaId}/v{n}/{width}.webp"</summary>
        public static string Variant(string tenantIdentifier, Guid galleryId, Guid mediaId, int version, int width) =>
            $"{MediaFolder(tenantIdentifier, galleryId, mediaId)}v{version}/{width}.webp";

        /// <summary>In the media container: "{tenant}/{galleryId}/{mediaId}/v{n}/web.jpg"</summary>
        public static string WebJpeg(string tenantIdentifier, Guid galleryId, Guid mediaId, int version) =>
            $"{MediaFolder(tenantIdentifier, galleryId, mediaId)}v{version}/{WebJpegName}";

        /// <summary>
        /// In the media container: "{tenant}/{galleryId}/m{k}/", every photo's files marked with watermark
        /// version k. "m" is not a hex digit, so it is never read as a photo's folder.
        /// </summary>
        public static string MarkFolder(string tenantIdentifier, Guid galleryId, int markVersion) =>
            $"{GalleryFolder(tenantIdentifier, galleryId)}m{markVersion}/";

        /// <summary>What every marked folder of a gallery starts with, whatever its version: "{tenant}/{galleryId}/m"</summary>
        public static string MarkPrefix(string tenantIdentifier, Guid galleryId) => $"{GalleryFolder(tenantIdentifier, galleryId)}m";

        /// <summary>In the media container: "{tenant}/{galleryId}/m{k}/{mediaId}/", one photo's marked files</summary>
        public static string MarkedMediaFolder(string tenantIdentifier, Guid galleryId, int markVersion, Guid mediaId) =>
            $"{MarkFolder(tenantIdentifier, galleryId, markVersion)}{Id(mediaId)}/";

        /// <summary>In the media container: "{tenant}/{galleryId}/m{k}/{mediaId}/v{n}/{width}.webp"</summary>
        public static string MarkedVariant(string tenantIdentifier, Guid galleryId, int markVersion, Guid mediaId, int version, int width) =>
            $"{MarkedMediaFolder(tenantIdentifier, galleryId, markVersion, mediaId)}v{version}/{width}.webp";

        /// <summary>In the media container: "{tenant}/{galleryId}/m{k}/{mediaId}/v{n}/web.jpg"</summary>
        public static string MarkedWebJpeg(string tenantIdentifier, Guid galleryId, int markVersion, Guid mediaId, int version) =>
            $"{MarkedMediaFolder(tenantIdentifier, galleryId, markVersion, mediaId)}v{version}/{WebJpegName}";

        /// <summary>
        /// The watermark version a marked file's name is under ("{tenant}/{galleryId}/m{k}/..."), or null when
        /// the name is not one of the gallery's marked files
        /// </summary>
        public static int? MarkVersionOf(string tenantIdentifier, Guid galleryId, string blobName)
        {
            var prefix = MarkPrefix(tenantIdentifier, galleryId);
            if (!blobName.StartsWith(prefix, StringComparison.Ordinal))
            {
                return null;
            }
            var slash = blobName.IndexOf('/', prefix.Length);
            return slash > prefix.Length
                && int.TryParse(blobName[prefix.Length..slash], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var k) && k > 0
                    ? k
                    : null;
        }

        /// <summary>In the originals container: "{tenant}/watermarks/", the site's watermark images</summary>
        public static string WatermarkFolder(string tenantIdentifier) => $"{tenantIdentifier}/watermarks/";

        /// <summary>In the originals container: "{tenant}/watermarks/{imageId}.png", a PNG the server made itself</summary>
        public static string WatermarkImage(string tenantIdentifier, Guid imageId) => $"{WatermarkFolder(tenantIdentifier)}{Id(imageId)}.png";

        /// <summary>In the media container: "{tenant}/{galleryId}/cover-v{n}-{width}.webp"</summary>
        public static string Cover(string tenantIdentifier, Guid galleryId, int coverVersion, int width) =>
            $"{GalleryFolder(tenantIdentifier, galleryId)}cover-v{coverVersion}-{width}.webp";

        /// <summary>In the archives container: "{tenant}/{galleryId}/{archiveId}/", one ZIP's folder</summary>
        public static string ArchiveFolder(string tenantIdentifier, Guid galleryId, Guid archiveId) =>
            $"{GalleryFolder(tenantIdentifier, galleryId)}{Id(archiveId)}/";

        /// <summary>In the archives container: ".../{archiveId}/part-{n}.zip", n from 1</summary>
        public static string ArchivePart(string tenantIdentifier, Guid galleryId, Guid archiveId, int part) =>
            $"{ArchiveFolder(tenantIdentifier, galleryId, archiveId)}part-{part}.zip";

        /// <summary>In the archives container: ".../{archiveId}/manifest.json", the ZIP's plan</summary>
        public static string ArchiveManifest(string tenantIdentifier, Guid galleryId, Guid archiveId) =>
            $"{ArchiveFolder(tenantIdentifier, galleryId, archiveId)}manifest.json";

        /// <summary>The number of a part from its file's name, or null when the file is not a part</summary>
        public static int? ArchivePartNumber(string blobName)
        {
            var file = blobName[(blobName.LastIndexOf('/') + 1)..];
            return file.StartsWith("part-", StringComparison.Ordinal) && file.EndsWith(".zip", StringComparison.Ordinal)
                && int.TryParse(file[5..^4], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0
                    ? n
                    : null;
        }

        /// <summary>What every cover of a gallery starts with, whatever its version</summary>
        public static string CoverPrefix(string tenantIdentifier, Guid galleryId) => $"{GalleryFolder(tenantIdentifier, galleryId)}cover-v";

        /// <summary>
        /// The widths that exist for an image: each configured width, or the image's own when it is narrower,
        /// without repeats. A 1,500-wide photo at 400/800/1280/2048 has 400, 800, 1280 and 1500. Nothing is upscaled.
        /// </summary>
        public static IReadOnlyList<int> WidthsFor(IEnumerable<int> configured, int imageWidth) =>
            [.. configured.Where(w => w > 0).Select(w => Math.Min(w, imageWidth)).Distinct().Order()];

        /// <summary>
        /// When an image signature made at <paramref name="now"/> stops working, in Unix seconds: the end of
        /// the next UTC day. The same for everyone all day, so what it signs can be cached.
        /// </summary>
        public static long SignatureExpiry(DateTimeOffset now) => now.ToUnixTimeSeconds() / 86400 * 86400 + 172800;

        private static string Id(Guid id) => id.ToString("D");
    }

    /// <summary>
    /// The end of a gallery's public address, /g/{slug}
    /// </summary>
    public static partial class ClientGallerySlugs
    {
        public const int GeneratedLength = 10;
        public const int MaxLength = 64;

        /// <summary>
        /// Lower-case letters and digits, without the ones that look alike (0 o, 1 l i), so an address read
        /// aloud or copied by hand arrives whole
        /// </summary>
        public const string Alphabet = "abcdefghjkmnpqrstuvwxyz23456789";

        public const string Rule = "Use 3 to 64 lower-case letters, digits and dashes, starting and ending with a letter or digit.";

        [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{1,62})[a-z0-9]$")]
        private static partial Regex Pattern();

        /// <summary>
        /// Ten random characters: about 8 x 10^14 addresses, so one can't be found by guessing
        /// </summary>
        public static string Generate() => RandomNumberGenerator.GetString(Alphabet, GeneratedLength);

        public static string Normalize(string? slug) => (slug ?? string.Empty).Trim().ToLowerInvariant();

        /// <summary>Expects a normalized slug</summary>
        public static bool IsValid(string? slug) => slug != null && Pattern().IsMatch(slug);
    }

    /// <summary>
    /// A gallery's access code: what a visitor types to get in
    /// </summary>
    public static partial class ClientGalleryCodes
    {
        public const int GeneratedLength = 6;
        public const int MinLength = 4;
        public const int MaxLength = 32;

        /// <summary>
        /// Capitals and digits without the ones that look alike (0 O, 1 I L), easy to read out over the phone
        /// </summary>
        public const string Alphabet = "ABCDEFGHJKMNPQRSTUVWXYZ23456789";

        public const string Rule = "Use 4 to 32 letters and digits. Dashes are allowed between them.";

        [GeneratedRegex("^[A-Z0-9](?:[A-Z0-9-]{2,30})[A-Z0-9]$")]
        private static partial Regex Pattern();

        public static string Generate() => RandomNumberGenerator.GetString(Alphabet, GeneratedLength);

        /// <summary>
        /// How a code is stored and compared: without the spaces around it and in capitals, so "abc234 " opens
        /// a gallery whose code is "ABC234"
        /// </summary>
        public static string Normalize(string? code) => (code ?? string.Empty).Trim().ToUpperInvariant();

        /// <summary>Expects a normalized code</summary>
        public static bool IsValid(string? code) => code != null && Pattern().IsMatch(code);

        /// <summary>
        /// Whether what was typed is the gallery's code. Both are hashed first and the hashes compared in
        /// constant time, so neither the code's length nor how much of a guess was right shows in the time taken.
        /// </summary>
        public static bool Matches(string? expected, string? typed)
        {
            var given = SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(typed)));
            var wanted = SHA256.HashData(Encoding.UTF8.GetBytes(Normalize(expected)));
            var same = CryptographicOperations.FixedTimeEquals(given, wanted);

            // A gallery with no code has nothing that matches, not even nothing
            return same & !string.IsNullOrWhiteSpace(expected) & !string.IsNullOrWhiteSpace(typed);
        }
    }


    /// <summary>
    /// A gallery's download PIN: a short number a client types before their first download
    /// </summary>
    public static partial class ClientGalleryPins
    {
        public const int GeneratedLength = 4;
        public const int MinLength = 4;
        public const int MaxLength = 8;

        public const string Rule = "Use 4 to 8 digits.";

        [GeneratedRegex("^[0-9]{4,8}$")]
        private static partial Regex Pattern();

        /// <summary>Four random digits. Only safe because wrong tries are counted per visitor and per gallery.</summary>
        public static string Generate() => RandomNumberGenerator.GetInt32(0, 10_000).ToString("D4");

        public static string Normalize(string? pin) => (pin ?? string.Empty).Trim();

        /// <summary>Expects a normalized PIN</summary>
        public static bool IsValid(string? pin) => pin != null && Pattern().IsMatch(pin);

        /// <summary>
        /// Whether what was typed is the gallery's PIN, compared the way access codes are: hashed first, in
        /// constant time
        /// </summary>
        public static bool Matches(string? expected, string? typed) => ClientGalleryCodes.Matches(expected, typed);
    }

    /// <summary>
    /// Email addresses as client galleries keep and compare them: trimmed and in lower case
    /// </summary>
    public static class ClientGalleryEmailAddresses
    {
        public const int MaxLength = 320;
        public const string Invalid = "Please enter a valid email address.";

        public static string Normalize(string? email) => (email ?? string.Empty).Trim().ToLowerInvariant();

        /// <summary>
        /// Exactly one plain address: no display name, no list, nothing that could start another header.
        /// The test <see cref="Contact.RequestContactEmailCommandHandler"/> uses. Expects a normalized address.
        /// </summary>
        public static bool IsValid(string? email) =>
            email is { Length: > 0 and <= MaxLength }
            && !email.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is ',' or ';' or '<' or '>' or '"')
            && System.Net.Mail.MailAddress.TryCreate(email, out var parsed) && parsed.Address == email;
    }

    /// <summary>
    /// The names downloads are saved under: a photo's own file name made safe for any computer, and for the
    /// header that tells the browser to save it
    /// </summary>
    public static class ClientGalleryFileNames
    {
        /// <summary>The most characters kept before the extension</summary>
        public const int MaxStem = 120;

        private const string Forbidden = "<>:\"/\\|?*";

        /// <summary>
        /// A file name without control characters or the characters Windows refuses, without dots or spaces
        /// at its ends, and cut to <see cref="MaxStem"/> characters before the extension. A name with nothing
        /// left is "photo-{number}".
        /// </summary>
        /// <param name="extension">Replaces the name's own, e.g. ".jpg" for the web size; null keeps it</param>
        public static string Safe(string? fileName, int number = 1, string? extension = null)
        {
            var cleaned = new string((fileName ?? string.Empty).Where(c => !char.IsControl(c) && !Forbidden.Contains(c)).ToArray()).Trim(' ', '.');

            var dot = cleaned.LastIndexOf('.');
            var own = dot > 0 && cleaned.Length - dot <= 10 && !cleaned[dot..].Contains(' ') ? cleaned[dot..] : string.Empty;
            var stem = cleaned[..(cleaned.Length - own.Length)].Trim(' ', '.');

            if (stem.Length > MaxStem)
            {
                // Never half of a character that takes two
                stem = stem[..(char.IsHighSurrogate(stem[MaxStem - 1]) ? MaxStem - 1 : MaxStem)].Trim(' ', '.');
            }
            if (stem.Length == 0)
            {
                stem = $"photo-{number}";
            }
            return stem + (extension ?? own);
        }

        /// <summary>
        /// The Content-Disposition that makes a browser save a file under <paramref name="fileName"/>: a plain
        /// ASCII name for old browsers and the real one, percent-encoded, for the rest. Whatever the name
        /// holds (quotes, line breaks, other alphabets), it can't end the header early or start another.
        /// </summary>
        public static string ContentDisposition(string? fileName)
        {
            var safe = Safe(fileName);
            var ascii = new string(safe.Select(c => c is >= ' ' and <= '~' and not ('"' or '\\' or '%' or ';') ? c : '_').ToArray());
            return $"attachment; filename=\"{ascii}\"; filename*=UTF-8''{Uri.EscapeDataString(safe)}";
        }
    }
    /// <summary>
    /// CRC-32 as ZIP files use it (IEEE 802.3, reflected, polynomial 0xEDB88320). Small enough to keep here
    /// rather than take a package for.
    /// </summary>
    public static class Crc32
    {
        private static readonly uint[] Table = BuildTable();

        public static uint Compute(ReadOnlySpan<byte> bytes) => Append(0, bytes);

        /// <summary>
        /// Carries a checksum on over more bytes, for a file read in pieces. Start from 0.
        /// </summary>
        public static uint Append(uint crc, ReadOnlySpan<byte> bytes)
        {
            crc = ~crc;
            foreach (var value in bytes)
            {
                crc = Table[(crc ^ value) & 0xFF] ^ (crc >> 8);
            }
            return ~crc;
        }

        private static uint[] BuildTable()
        {
            var table = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                var entry = i;
                for (var bit = 0; bit < 8; bit++)
                {
                    entry = (entry & 1) != 0 ? 0xEDB88320u ^ (entry >> 1) : entry >> 1;
                }
                table[i] = entry;
            }
            return table;
        }
    }
}
