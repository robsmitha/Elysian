using Azure.Storage.Blobs;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.Photos;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.ClientGalleries
{
    /// <summary>
    /// The server-side copies a move, a copy and "copy to portfolio" make, against real blob storage: the bytes
    /// and the headers arrive, nothing is read back through the host, and a name outside a gallery is refused.
    /// Set ELYSIAN_TEST_STORAGE as for ClientGalleryArchiveStorageTests; each run makes and removes its own
    /// containers. Without the variable these tests pass without doing anything.
    /// </summary>
    public sealed class ClientGalleryCopyStorageTests : IDisposable
    {
        private static readonly string? Connection = Environment.GetEnvironmentVariable("ELYSIAN_TEST_STORAGE");

        private const string EmulatorKey = "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==";

        private readonly string run = Guid.NewGuid().ToString("N")[..12];
        private readonly BlobServiceClient? service;
        private readonly ClientGallerySettings settings;
        private readonly PhotoStorageSettings photos;
        private readonly AzureClientGalleryStorage? storage;

        public ClientGalleryCopyStorageTests()
        {
            settings = new ClientGallerySettings
            {
                OriginalsContainer = $"test-originals-{run}",
                MediaContainer = $"test-media-{run}",
                ArchivesContainer = $"test-archives-{run}",
            };
            photos = new PhotoStorageSettings { OriginalsContainer = $"test-photo-originals-{run}" };
            if (Connection == null)
            {
                return;
            }

            service = new BlobServiceClient(Connection);
            var key = Connection.Split(';').FirstOrDefault(p => p.StartsWith("AccountKey=", StringComparison.OrdinalIgnoreCase))?["AccountKey=".Length..] ?? EmulatorKey;
            storage = new AzureClientGalleryStorage(service, Options.Create(new AzureStorageSettings { AccountKey = key, ConnectionString = Connection }),
                Options.Create(settings), Options.Create(photos));
        }

        public void Dispose()
        {
            if (service == null)
            {
                return;
            }
            foreach (var name in new[] { settings.OriginalsContainer, settings.MediaContainer, settings.ArchivesContainer, photos.OriginalsContainer })
            {
                service.GetBlobContainerClient(name).DeleteIfExists();
            }
        }

        [Fact]
        public async Task An_original_and_a_display_file_are_copied_inside_storage_with_their_headers()
        {
            if (storage == null) return;

            var (from, to) = (Guid.NewGuid(), Guid.NewGuid());
            var (photo, copy) = (Guid.NewGuid(), Guid.NewGuid());
            // Asking for an upload link is what makes the containers
            await storage.CreateUploadUriAsync(ClientGalleryPaths.Original("test", from, photo, "a.jpg"));
            var original = new byte[300_000];
            Random.Shared.NextBytes(original);
            await service!.GetBlobContainerClient(settings.OriginalsContainer).GetBlobClient(ClientGalleryPaths.Original("test", from, photo, "a.jpg"))
                .UploadAsync(new BinaryData(original));
            await storage.UploadMediaAsync(ClientGalleryPaths.Variant("test", from, photo, 1, 400), [1, 2, 3], "image/webp");

            await storage.CopyOnServerAsync(ClientGalleryZip.Originals, ClientGalleryPaths.Original("test", from, photo, "a.jpg"),
                ClientGalleryPaths.Original("test", to, copy, "a.jpg"));
            await storage.CopyOnServerAsync(ClientGalleryZip.Media, ClientGalleryPaths.Variant("test", from, photo, 1, 400),
                ClientGalleryPaths.Variant("test", to, copy, 1, 400));
            // Twice is harmless
            await storage.CopyOnServerAsync(ClientGalleryZip.Media, ClientGalleryPaths.Variant("test", from, photo, 1, 400),
                ClientGalleryPaths.Variant("test", to, copy, 1, 400));

            await using (var read = await storage.OpenOriginalAsync(ClientGalleryPaths.Original("test", to, copy, "a.jpg")))
            {
                using var bytes = new MemoryStream();
                await read.CopyToAsync(bytes);
                Assert.Equal(original, bytes.ToArray());
            }
            var display = service.GetBlobContainerClient(settings.MediaContainer).GetBlobClient(ClientGalleryPaths.Variant("test", to, copy, 1, 400));
            var properties = (await display.GetPropertiesAsync()).Value;
            Assert.Equal(("image/webp", AzureClientGalleryStorage.MediaCacheControl), (properties.ContentType, properties.CacheControl));
            Assert.Equal(new byte[] { 1, 2, 3 }, (await display.DownloadContentAsync()).Value.Content.ToArray());

            await Assert.ThrowsAnyAsync<ArgumentException>(() => storage.CopyOnServerAsync(ClientGalleryZip.Media, "a.webp", ClientGalleryPaths.Variant("test", to, copy, 1, 800)));
            await Assert.ThrowsAnyAsync<ArgumentException>(() => storage.CopyOnServerAsync("archives", ClientGalleryPaths.Variant("test", from, photo, 1, 400),
                ClientGalleryPaths.Variant("test", to, copy, 1, 800)));
        }

        [Fact]
        public async Task An_original_is_copied_into_the_websites_originals_at_the_portfolios_own_path()
        {
            if (storage == null) return;

            var (gallery, photo, photoId) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
            var source = ClientGalleryPaths.Original("test", gallery, photo, "a.jpg");
            await storage.CreateUploadUriAsync(source);
            await service!.GetBlobContainerClient(settings.OriginalsContainer).GetBlobClient(source).UploadAsync(new BinaryData(new byte[] { 9, 8, 7 }));

            var target = PhotoPaths.Original("test", photoId, "a.jpg");
            await storage.CopyOriginalToPortfolioAsync(source, target);

            var copied = service.GetBlobContainerClient(photos.OriginalsContainer).GetBlobClient(target);
            Assert.Equal(new byte[] { 9, 8, 7 }, (await copied.DownloadContentAsync()).Value.Content.ToArray());
        }
    }
}
