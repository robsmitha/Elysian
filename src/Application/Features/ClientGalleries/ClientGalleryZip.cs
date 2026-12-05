using System.Buffers;
using System.IO.Compression;
using System.Text.Json;
using Elysian.Domain.Constants;

namespace Elysian.Application.Features.ClientGalleries
{
    /// <summary>
    /// One file of a ZIP, as its plan names it
    /// </summary>
    /// <param name="Container">"originals" or "media": which of the two containers the file is read from</param>
    /// <param name="Blob">The file's name in that container; it starts with the tenant</param>
    /// <param name="Name">Its name inside the ZIP, with its folder when the ZIP has folders</param>
    /// <param name="Bytes">The file's size, or 0 when it was never measured (a web-size JPEG)</param>
    /// <param name="Crc">CRC-32 of the file as it was uploaded; null when none was kept</param>
    /// <param name="At">The time the ZIP gives the file: when the photo was taken, or uploaded</param>
    public sealed record ClientGalleryZipFile(Guid MediaId, string Container, string Blob, string Name, long Bytes, long? Crc, DateTimeOffset At);

    /// <param name="N">From 1</param>
    public sealed record ClientGalleryZipPart(int N, IReadOnlyList<ClientGalleryZipFile> Files);

    /// <summary>
    /// The plan of a ZIP, written to storage when it is asked for. Each part is built from this alone, so a
    /// part written again after a failure is the same part even if the gallery has changed since.
    /// </summary>
    public sealed record ClientGalleryZipManifest(Guid ArchiveId, string Size, IReadOnlyList<ClientGalleryZipPart> Parts)
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public byte[] ToBytes() => JsonSerializer.SerializeToUtf8Bytes(this, Json);

        /// <exception cref="InvalidOperationException">Not a ZIP's plan</exception>
        public static ClientGalleryZipManifest FromBytes(byte[] bytes)
        {
            try
            {
                return JsonSerializer.Deserialize<ClientGalleryZipManifest>(bytes, Json) is { Parts: not null } manifest
                    ? manifest
                    : throw new InvalidOperationException("The ZIP's plan is empty.");
            }
            catch (JsonException ex)
            {
                throw new InvalidOperationException($"The ZIP's plan can't be read: {ex.Message}");
            }
        }
    }

    /// <summary>A photo that goes into a ZIP, before it has a name there</summary>
    /// <param name="Folder">The set's name when the ZIP holds more than one set; null for no folder</param>
    /// <param name="FolderKey">What tells one set from another, so two sets with the same name get folders of their own</param>
    public sealed record ClientGalleryZipSource(Guid MediaId, string? Folder, Guid FolderKey, string FileName, string Container, string Blob, long Bytes, long? Crc,
        DateTimeOffset At);

    /// <param name="Files">Files written</param>
    /// <param name="Skipped">Files the plan named that were no longer in storage</param>
    /// <param name="Bytes">Bytes of files written, before the ZIP's own bookkeeping</param>
    public sealed record ClientGalleryZipWritten(int Files, int Skipped, long Bytes);

    /// <summary>
    /// Thrown when a file read for a ZIP is not the file that was uploaded: its bytes don't match the checksum
    /// kept when it was processed. The part is not finished, and is tried again.
    /// </summary>
    public class ClientGalleryZipException(string message) : IOException(message);

    /// <summary>
    /// Planning and writing the ZIP of a set or a gallery. No database and no storage here: the plan is a
    /// pure function, and a part is written from one stream of bytes to another.
    ///
    /// A part is written with <see cref="ZipArchive"/> straight onto a stream that can't seek, each file
    /// stored without compression (JPEGs don't shrink) and copied across a piece at a time, so memory is two
    /// small buffers whatever the part's size. A part is kept under 4 GB so that it never needs ZIP64, which
    /// not every unzip tool opens.
    /// </summary>
    public static class ClientGalleryZip
    {
        public const string Originals = "originals";
        public const string Media = "media";

        /// <summary>
        /// The most file bytes one part may ever hold, whatever the setting says: comfortably under the 4 GB
        /// at which a ZIP needs ZIP64, with room for its own bookkeeping
        /// </summary>
        public const long HardPartLimit = 3_800_000_000L;

        /// <summary>The most characters of a ZIP's own name, before " (2 of 5).zip"</summary>
        public const int MaxArchiveName = 150;

        private const int CopyBuffer = 128 * 1024;

        // ZIP times are local times with no zone, from 1980 to 2107
        private static readonly DateTime EarliestTime = new(1980, 1, 1, 0, 0, 0, DateTimeKind.Unspecified);
        private static readonly DateTime LatestTime = new(2107, 12, 31, 23, 59, 58, DateTimeKind.Unspecified);

        /// <summary>
        /// Gives every photo its name inside the ZIP: the original file name made safe (for the web size,
        /// with ".jpg"), in a folder named after its set when there are folders. Names that would collide
        /// are told apart the way a file manager does it, without regard to case, inside one folder: the
        /// second "DSC_0042.jpg" becomes "DSC_0042 (2).jpg". Two sets with the same name get the same treatment.
        /// </summary>
        /// <param name="extension">Replaces each file's own, e.g. ".jpg" for the web size; null keeps it</param>
        public static IReadOnlyList<ClientGalleryZipFile> Name(IReadOnlyList<ClientGalleryZipSource> photos, string? extension = null)
        {
            var folders = new Dictionary<Guid, string>();
            var folderNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var taken = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var files = new List<ClientGalleryZipFile>(photos.Count);

            for (var i = 0; i < photos.Count; i++)
            {
                var photo = photos[i];
                var folder = string.Empty;
                if (photo.Folder != null && !folders.TryGetValue(photo.FolderKey, out folder!))
                {
                    folder = Distinct(SafeFolder(photo.Folder, folders.Count + 1), folderNames);
                    folders[photo.FolderKey] = folder;
                }

                if (!taken.TryGetValue(folder, out var names))
                {
                    taken[folder] = names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }
                var name = Distinct(ClientGalleryFileNames.Safe(photo.FileName, i + 1, extension), names);

                files.Add(new ClientGalleryZipFile(photo.MediaId, photo.Container, photo.Blob, folder.Length == 0 ? name : $"{folder}/{name}",
                    photo.Bytes, photo.Crc, photo.At));
            }
            return files;
        }

        /// <summary>
        /// A name nothing else in the folder has: the name itself, or with " (2)", " (3)" before its extension
        /// </summary>
        private static string Distinct(string name, HashSet<string> taken)
        {
            if (taken.Add(name))
            {
                return name;
            }

            var dot = name.LastIndexOf('.');
            var (stem, extension) = dot > 0 ? (name[..dot], name[dot..]) : (name, string.Empty);
            for (var n = 2; ; n++)
            {
                var candidate = $"{stem} ({n}){extension}";
                if (taken.Add(candidate))
                {
                    return candidate;
                }
            }
        }

        /// <summary>A set's name as a folder: made safe like a file name, with no extension to keep</summary>
        public static string SafeFolder(string? name, int number)
        {
            // Dots would read as an extension to cut at; a set's name is not a file name
            var safe = ClientGalleryFileNames.Safe((name ?? string.Empty).Replace('.', ' '), number);
            return safe == $"photo-{number}" ? $"Set {number}" : safe;
        }

        /// <summary>
        /// Cuts the files into parts, in order. A new part starts when adding the next file would pass
        /// <paramref name="maxBytes"/> of file bytes or <paramref name="maxFiles"/> files. A file bigger than
        /// a whole part still gets one, to itself. Sizes that were never measured (web-size JPEGs) count for
        /// nothing, so those are cut by count alone.
        /// </summary>
        public static IReadOnlyList<ClientGalleryZipPart> Plan(IReadOnlyList<ClientGalleryZipFile> files, long maxBytes, int maxFiles)
        {
            var bytesLimit = Math.Clamp(maxBytes, 1, HardPartLimit);
            var filesLimit = Math.Clamp(maxFiles, 1, 65_000);

            var parts = new List<ClientGalleryZipPart>();
            var current = new List<ClientGalleryZipFile>();
            long bytes = 0;
            foreach (var file in files)
            {
                var size = Math.Max(0, file.Bytes);
                if (current.Count > 0 && (current.Count >= filesLimit || bytes + size > bytesLimit))
                {
                    parts.Add(new ClientGalleryZipPart(parts.Count + 1, current));
                    current = [];
                    bytes = 0;
                }
                current.Add(file);
                bytes += size;
            }
            if (current.Count > 0)
            {
                parts.Add(new ClientGalleryZipPart(parts.Count + 1, current));
            }
            return parts;
        }

        /// <summary>
        /// A ZIP's own name, without ".zip" and without a part number: the gallery's title made safe, then
        /// " - {set}" for a set (" - {list}" for a list of favorites), then " (web size)" for the web size
        /// </summary>
        /// <param name="setName">The set's name, or the list's for the ZIP of a list of favorites</param>
        /// <param name="unnamed">What stands in for a set's or a list's name that has nothing a file name can hold</param>
        public static string ArchiveName(string galleryTitle, string? setName, string size, string unnamed = "Set")
        {
            var name = Stem(galleryTitle, "Photos");
            if (setName != null)
            {
                name = $"{name} - {Stem(setName, unnamed)}";
            }
            if (name.Length > MaxArchiveName)
            {
                name = name[..(char.IsHighSurrogate(name[MaxArchiveName - 1]) ? MaxArchiveName - 1 : MaxArchiveName)].Trim(' ', '.');
            }
            return size == ClientGalleryDownloadSizes.Web ? $"{name} (web size)" : name;

            // Dots would read as an extension to cut at; a title is not a file name
            static string Stem(string? text, string fallback)
            {
                var safe = ClientGalleryFileNames.Safe((text ?? string.Empty).Replace('.', ' '));
                return safe == "photo-1" ? fallback : safe;
            }
        }

        /// <summary>"{name}.zip" for a ZIP of one part, else "{name} ({n} of {parts}).zip"</summary>
        public static string PartFileName(string archiveName, int part, int parts) =>
            parts <= 1 ? $"{archiveName}.zip" : $"{archiveName} ({part} of {parts}).zip";

        /// <summary>
        /// Writes one part. Each file is opened, copied across in pieces and closed before the next is
        /// opened. A file whose checksum was kept is checked as it is copied: bytes that don't match throw,
        /// and the caller must then not keep what was written. A file that is no longer in storage is left
        /// out. When this returns, the ZIP is complete on <paramref name="destination"/>, which is left open
        /// for the caller to finish.
        /// </summary>
        /// <param name="destination">Written from start to end; it needn't be able to seek</param>
        /// <param name="open">Opens a file's bytes, or answers null when the file is gone</param>
        /// <exception cref="ClientGalleryZipException">A file's bytes are not the bytes that were uploaded</exception>
        public static async Task<ClientGalleryZipWritten> WritePartAsync(Stream destination, IReadOnlyList<ClientGalleryZipFile> files,
            Func<ClientGalleryZipFile, CancellationToken, Task<Stream?>> open, CancellationToken cancellationToken = default)
        {
            var written = 0;
            var skipped = 0;
            long bytes = 0;

            var buffer = ArrayPool<byte>.Shared.Rent(CopyBuffer);
            try
            {
                using var zip = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
                foreach (var file in files)
                {
                    await using var source = await open(file, cancellationToken);
                    if (source == null)
                    {
                        skipped++;
                        continue;
                    }

                    var entry = zip.CreateEntry(file.Name, CompressionLevel.NoCompression);
                    entry.LastWriteTime = EntryTime(file.At);

                    uint crc = 0;
                    long size = 0;
                    await using (var target = entry.Open())
                    {
                        int read;
                        while ((read = await source.ReadAsync(buffer.AsMemory(0, CopyBuffer), cancellationToken)) > 0)
                        {
                            if (file.Crc != null)
                            {
                                crc = Crc32.Append(crc, buffer.AsSpan(0, read));
                            }
                            await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                            size += read;
                        }
                    }

                    if (file.Crc is long expected && expected != crc)
                    {
                        // Named by its place in storage, which holds nothing anyone typed
                        throw new ClientGalleryZipException($"The file {file.Blob} is not the file that was uploaded: its checksum is different.");
                    }
                    written++;
                    bytes += size;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            return new ClientGalleryZipWritten(written, skipped, bytes);
        }

        private static DateTimeOffset EntryTime(DateTimeOffset at)
        {
            var utc = DateTime.SpecifyKind(at.UtcDateTime, DateTimeKind.Unspecified);
            return new DateTimeOffset(utc < EarliestTime ? EarliestTime : utc > LatestTime ? LatestTime : utc, TimeSpan.Zero);
        }
    }
}
