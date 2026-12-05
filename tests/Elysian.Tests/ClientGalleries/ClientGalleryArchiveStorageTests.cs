using System.IO.Compression;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// ZIPs against real blob storage: that a part exists only once all of it has arrived, that it can be
    /// read back through a link and by nobody without one, and that deleting a gallery takes its ZIPs.
    /// None of this can be shown with a fake. Set ELYSIAN_TEST_STORAGE to a storage connection string
    /// ("UseDevelopmentStorage=true" for the emulator); each run makes and removes containers of its own.
    /// Without the variable these tests pass without doing anything.
    /// </summary>
    public sealed class ClientGalleryArchiveStorageTests : IDisposable
    {
        private static readonly string? Connection = Environment.GetEnvironmentVariable("ELYSIAN_TEST_STORAGE");

        // The storage emulator's account key, the same on every machine and printed in its documentation
        private const string EmulatorKey = "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==";

        private readonly string run = Guid.NewGuid().ToString("N")[..12];
        private readonly Guid gallery = Guid.NewGuid();
        private readonly Guid archive = Guid.NewGuid();
        private readonly BlobServiceClient? service;
        private readonly ClientGallerySettings settings;
        private readonly AzureClientGalleryStorage? storage;

        public ClientGalleryArchiveStorageTests()
        {
            settings = new ClientGallerySettings
            {
                OriginalsContainer = $"test-originals-{run}",
                MediaContainer = $"test-media-{run}",
                ArchivesContainer = $"test-archives-{run}",
            };
            if (Connection == null)
            {
                return;
            }

            service = new BlobServiceClient(Connection);
            var key = Connection.Split(';').FirstOrDefault(p => p.StartsWith("AccountKey=", StringComparison.OrdinalIgnoreCase))?["AccountKey=".Length..] ?? EmulatorKey;
            storage = new AzureClientGalleryStorage(service, Options.Create(new AzureStorageSettings { AccountKey = key, ConnectionString = Connection }), Options.Create(settings));
        }

        public void Dispose()
        {
            if (service == null)
            {
                return;
            }
            foreach (var name in new[] { settings.OriginalsContainer, settings.MediaContainer, settings.ArchivesContainer })
            {
                service.GetBlobContainerClient(name).DeleteIfExists();
            }
        }

        private string Part(int n) => ClientGalleryPaths.ArchivePart("test", gallery, archive, n);
        private string Folder => ClientGalleryPaths.ArchiveFolder("test", gallery, archive);

        private static byte[] Bytes(int length, int seed) => [.. Enumerable.Range(0, length).Select(i => (byte)(i * 7 + seed + (i >> 11)))];

        private async Task<IReadOnlyList<ClientGalleryZipFile>> Originals(params int[] sizes)
        {
            // Asking for an upload link is what makes the containers
            await storage!.CreateUploadUriAsync($"test/{gallery:D}/setup/original");
            var sources = new List<ClientGalleryZipSource>();
            for (var i = 0; i < sizes.Length; i++)
            {
                var name = ClientGalleryPaths.Original("test", gallery, Guid.NewGuid(), $"DSC_{i:0000}.jpg");
                var bytes = Bytes(sizes[i], i);
                await service!.GetBlobContainerClient(settings.OriginalsContainer).GetBlobClient(name).UploadAsync(new BinaryData(bytes));
                sources.Add(new ClientGalleryZipSource(Guid.NewGuid(), null, Guid.Empty, $"DSC_{i:0000}.jpg", ClientGalleryZip.Originals, name, sizes[i], Crc32.Compute(bytes), DateTimeOffset.UtcNow));
            }
            return ClientGalleryZip.Name(sources);
        }

        [Fact]
        public async Task A_part_is_nowhere_until_it_is_whole_and_then_reads_back_through_a_link_and_not_without_one()
        {
            if (storage == null)
            {
                return;
            }
            // Bigger than two of the blocks it is sent in, so blocks are really staged along the way
            var files = await Originals(9_000_000, 9_000_000, 1_234_567, 0);
            var archives = service!.GetBlobContainerClient(settings.ArchivesContainer);

            await using (var upload = await storage.BeginArchiveUploadAsync(Part(1)))
            {
                var written = await ClientGalleryZip.WritePartAsync(upload, files, (file, token) => storage.OpenForArchiveAsync(file.Container, file.Blob, token));
                Assert.Equal(new ClientGalleryZipWritten(4, 0, 19_234_567), written);
                Assert.True(((BlockBlobArchiveUpload)upload).Blocks >= 2);

                // All of it has been sent, and still there is no file: nothing to list, read or link to
                Assert.Empty(await storage.ListArchiveAsync(Folder));
                Assert.False((await archives.GetBlobClient(Part(1)).ExistsAsync()).Value);

                await upload.CommitAsync();
            }

            var listed = Assert.Single(await storage.ListArchiveAsync(Folder));
            Assert.Equal(Part(1), listed.Name);
            Assert.InRange(listed.Size, 19_234_567, 19_234_567 + 2000);
            var properties = (await archives.GetBlobClient(Part(1)).GetPropertiesAsync()).Value;
            Assert.Equal("application/zip", properties.ContentType);

            // The containers are private, whatever the account allows
            Assert.Equal(PublicAccessType.None, (await archives.GetAccessPolicyAsync()).Value.BlobPublicAccess);

            using var http = new HttpClient();
            var bare = await http.GetAsync(archives.GetBlobClient(Part(1)).Uri);
            Assert.False(bare.IsSuccessStatusCode);

            var link = await storage.CreateArchiveDownloadUriAsync(Part(1), TimeSpan.FromHours(24), "Smith \"Wedding\" (1 of 2).zip");
            using var response = await http.GetAsync(link);
            Assert.True(response.IsSuccessStatusCode);
            Assert.Equal("application/zip", response.Content.Headers.ContentType!.MediaType);
            var disposition = string.Join(" ", response.Content.Headers.GetValues("Content-Disposition"));
            Assert.StartsWith("attachment; filename=\"Smith Wedding (1 of 2).zip\"", disposition);

            var body = await response.Content.ReadAsByteArrayAsync();
            Assert.Equal(listed.Size, body.LongLength);
            using var zip = new ZipArchive(new MemoryStream(body), ZipArchiveMode.Read);
            Assert.Equal(["DSC_0000.jpg", "DSC_0001.jpg", "DSC_0002.jpg", "DSC_0003.jpg"], zip.Entries.Select(e => e.FullName));
            for (var i = 0; i < 4; i++)
            {
                using var entry = zip.Entries[i].Open();
                var bytes = new MemoryStream();
                await entry.CopyToAsync(bytes);
                Assert.True(bytes.ToArray().AsSpan().SequenceEqual(Bytes(new[] { 9_000_000, 9_000_000, 1_234_567, 0 }[i], i)), $"Entry {i} is not the bytes that were uploaded");
            }

            // The link reads that one file: the same signature on another file opens nothing
            var elsewhere = new UriBuilder(link) { Path = link.AbsolutePath.Replace("part-1.zip", "manifest.json") }.Uri;
            await storage.WriteArchiveFileAsync(ClientGalleryPaths.ArchiveManifest("test", gallery, archive), "{}"u8.ToArray(), "application/json");
            Assert.False((await http.GetAsync(elsewhere)).IsSuccessStatusCode);
            // And it can't write or delete
            Assert.False((await http.DeleteAsync(link)).IsSuccessStatusCode);
            Assert.True((await archives.GetBlobClient(Part(1)).ExistsAsync()).Value);
        }

        [Fact]
        public async Task A_part_that_stops_before_its_end_leaves_no_file_and_the_next_try_writes_it_whole()
        {
            if (storage == null)
            {
                return;
            }
            var files = await Originals(9_000_000, 2_000_000);
            var archives = service!.GetBlobContainerClient(settings.ArchivesContainer);

            // A file whose bytes are not the bytes that were uploaded: thrown after a block has already gone up
            var wrong = files.Select((f, i) => i == 1 ? f with { Crc = f.Crc + 1 } : f).ToList();
            await using (var upload = await storage.BeginArchiveUploadAsync(Part(1)))
            {
                await Assert.ThrowsAsync<ClientGalleryZipException>(() =>
                    ClientGalleryZip.WritePartAsync(upload, wrong, (file, token) => storage.OpenForArchiveAsync(file.Container, file.Blob, token)));
                Assert.True(((BlockBlobArchiveUpload)upload).Blocks >= 1);
            }
            Assert.Empty(await storage.ListArchiveAsync(Folder));
            Assert.False((await archives.GetBlobClient(Part(1)).ExistsAsync()).Value);

            // A host that stops mid-file: the stream is simply let go
            var abandoned = await storage.BeginArchiveUploadAsync(Part(1));
            await abandoned.WriteAsync(new byte[10_000_000]);
            await abandoned.DisposeAsync();
            Assert.Empty(await storage.ListArchiveAsync(Folder));
            Assert.False((await archives.GetBlobClient(Part(1)).ExistsAsync()).Value);

            // The next try is not disturbed by what the others left
            await using (var upload = await storage.BeginArchiveUploadAsync(Part(1)))
            {
                await ClientGalleryZip.WritePartAsync(upload, files, (file, token) => storage.OpenForArchiveAsync(file.Container, file.Blob, token));
                await upload.CommitAsync();
            }
            var body = (await archives.GetBlobClient(Part(1)).DownloadContentAsync()).Value.Content.ToArray();
            using var zip = new ZipArchive(new MemoryStream(body), ZipArchiveMode.Read);
            Assert.Equal([9_000_000L, 2_000_000L], zip.Entries.Select(e => e.Length));
            Assert.Equal(Part(1), Assert.Single(await storage.ListArchiveAsync(Folder)).Name);
        }

        [Fact]
        public async Task The_storage_librarys_own_write_stream_would_leave_a_part_that_looks_finished()
        {
            if (storage == null)
            {
                return;
            }
            // Why parts are not written with OpenWriteAsync: this is what it does when writing stops early
            await storage.CreateUploadUriAsync($"test/{gallery:D}/setup/original");
            var blob = service!.GetBlobContainerClient(settings.ArchivesContainer).GetBlockBlobClient(Part(9));

            var stream = await blob.OpenWriteAsync(overwrite: true);
            var existsOnceOpened = (await blob.ExistsAsync()).Value;
            await stream.WriteAsync(new byte[100_000]);
            await stream.DisposeAsync();

            Assert.True((await blob.ExistsAsync()).Value);
            Assert.Equal(100_000, (await blob.GetPropertiesAsync()).Value.ContentLength);
            Assert.True(existsOnceOpened);
        }

        [Fact]
        public async Task A_ZIPs_plan_reads_back_and_its_files_go_with_its_folder_or_with_its_gallery()
        {
            if (storage == null)
            {
                return;
            }
            // Before anything was ever written, there is simply nothing: no container is not an error
            Assert.Empty(await storage.ListArchiveAsync(Folder));
            Assert.Null(await storage.ReadArchiveFileAsync(ClientGalleryPaths.ArchiveManifest("test", gallery, archive)));
            Assert.Equal(0, await storage.DeleteArchiveFolderAsync(Folder));
            Assert.Equal(0, (await storage.DeleteFolderAsync(ClientGalleryPaths.GalleryFolder("test", gallery))).Archives);

            var other = Guid.NewGuid();
            var neighbour = Guid.NewGuid();
            async Task Make(string tenant, Guid galleryId, Guid archiveId)
            {
                await storage.WriteArchiveFileAsync(ClientGalleryPaths.ArchiveManifest(tenant, galleryId, archiveId), "{\"parts\":[]}"u8.ToArray(), "application/json");
                await using var upload = await storage.BeginArchiveUploadAsync(ClientGalleryPaths.ArchivePart(tenant, galleryId, archiveId, 1));
                await upload.WriteAsync(new byte[10]);
                await upload.CommitAsync();
            }
            await Make("test", gallery, archive);
            await Make("test", gallery, other);
            await Make("test", neighbour, archive);
            await Make("other", gallery, archive);

            Assert.Equal("{\"parts\":[]}", System.Text.Encoding.UTF8.GetString((await storage.ReadArchiveFileAsync(ClientGalleryPaths.ArchiveManifest("test", gallery, archive)))!));
            Assert.Equal([ClientGalleryPaths.ArchiveManifest("test", gallery, archive), Part(1)], (await storage.ListArchiveAsync(Folder)).Select(b => b.Name).Order());
            Assert.Equal(10, (await storage.ListArchiveAsync(Folder)).Single(b => b.Name == Part(1)).Size);

            // One ZIP's folder
            Assert.Equal(2, await storage.DeleteArchiveFolderAsync(Folder));
            Assert.Empty(await storage.ListArchiveAsync(Folder));
            Assert.Equal(2, (await storage.ListArchiveAsync(ClientGalleryPaths.ArchiveFolder("test", gallery, other))).Count);

            // The gallery's folder, as deleting a gallery or a site does it: its ZIPs, and nobody else's
            Assert.Equal(2, (await storage.DeleteFolderAsync(ClientGalleryPaths.GalleryFolder("test", gallery))).Archives);
            Assert.Empty(await storage.ListArchiveAsync(ClientGalleryPaths.ArchiveFolder("test", gallery, other)));
            Assert.Equal(2, (await storage.ListArchiveAsync(ClientGalleryPaths.ArchiveFolder("test", neighbour, archive))).Count);
            Assert.Equal(2, (await storage.ListArchiveAsync(ClientGalleryPaths.ArchiveFolder("other", gallery, archive))).Count);

            // A whole tenant
            Assert.Equal(2, (await storage.DeleteFolderAsync("other/")).Archives);
            Assert.Equal(2, (await storage.ListArchiveAsync(ClientGalleryPaths.ArchiveFolder("test", neighbour, archive))).Count);
        }

        [Fact]
        public async Task Storage_refuses_a_name_that_is_not_inside_a_gallery()
        {
            // These are refused before storage is asked, so they need none
            var unconfigured = new AzureClientGalleryStorage(new BlobServiceClient("UseDevelopmentStorage=true"),
                Options.Create(new AzureStorageSettings { AccountKey = EmulatorKey }), Options.Create(settings));

            await Assert.ThrowsAsync<ArgumentException>(() => unconfigured.ListArchiveAsync(""));
            await Assert.ThrowsAsync<ArgumentException>(() => unconfigured.ListArchiveAsync("test/"));
            await Assert.ThrowsAsync<ArgumentException>(() => unconfigured.ListArchiveAsync($"test/{gallery:D}"));
            await Assert.ThrowsAsync<ArgumentException>(() => unconfigured.DeleteArchiveFolderAsync("test/"));
            await Assert.ThrowsAsync<ArgumentException>(() => unconfigured.DeleteArchiveFolderAsync("/"));
            await Assert.ThrowsAsync<ArgumentException>(() => unconfigured.BeginArchiveUploadAsync("part-1.zip"));
            await Assert.ThrowsAsync<ArgumentException>(() => unconfigured.WriteArchiveFileAsync("test/manifest.json", [], "application/json"));
            await Assert.ThrowsAsync<ArgumentException>(() => unconfigured.CreateArchiveDownloadUriAsync("part-1.zip", TimeSpan.FromHours(1), "a.zip"));
            await Assert.ThrowsAsync<ArgumentException>(() => unconfigured.OpenForArchiveAsync("gallery-archives", $"test/{gallery:D}/x/original"));
            await Assert.ThrowsAsync<ArgumentException>(() => unconfigured.OpenForArchiveAsync(ClientGalleryZip.Originals, "original"));
        }
    }
}
