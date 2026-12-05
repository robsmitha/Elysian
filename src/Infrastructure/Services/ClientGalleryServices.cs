using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Identity;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Queues;
using Azure.Storage.Sas;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;

namespace Elysian.Infrastructure.Services
{
    /// <summary>
    /// Client galleries' two containers on the platform's storage account. Both are private: created with no
    /// anonymous access, whatever the account allows. Originals are reached only by this backend and by
    /// links it signs for one blob; display files only by this backend and the images Worker.
    /// </summary>
    public class AzureClientGalleryStorage(BlobServiceClient blobServiceClient, IOptions<AzureStorageSettings> azureStorageSettings,
        IOptions<ClientGallerySettings> gallerySettings) : IClientGalleryStorage
    {
        /// <summary>
        /// Private: only the browser of a visitor who was let in may keep a copy. The edge has its own rule.
        /// </summary>
        public const string MediaCacheControl = "private, max-age=31536000, immutable";

        private static volatile bool containersEnsured;

        private readonly ClientGallerySettings _settings = gallerySettings.Value;
        private readonly BlobContainerClient _originals = blobServiceClient.GetBlobContainerClient(gallerySettings.Value.OriginalsContainer);
        private readonly BlobContainerClient _media = blobServiceClient.GetBlobContainerClient(gallerySettings.Value.MediaContainer);

        public async Task<Uri> CreateUploadUriAsync(string blobName, CancellationToken cancellationToken = default)
        {
            await EnsureContainersAsync(cancellationToken);
            return OriginalSas(blobName, BlobSasPermissions.Create | BlobSasPermissions.Write, TimeSpan.FromMinutes(_settings.UploadUrlLifetimeMinutes));
        }

        public Task<Uri> CreateOriginalDownloadUriAsync(string blobName, TimeSpan lifetime, string fileName, string contentType, CancellationToken cancellationToken = default) =>
            Task.FromResult(DownloadSas(_originals, blobName, lifetime, fileName, contentType));

        public Task<Uri> CreateMediaDownloadUriAsync(string blobName, TimeSpan lifetime, string fileName, string contentType, CancellationToken cancellationToken = default) =>
            Task.FromResult(DownloadSas(_media, blobName, lifetime, fileName, contentType));

        public async Task<ClientGalleryOriginal?> GetOriginalPropertiesAsync(string blobName, CancellationToken cancellationToken = default)
        {
            try
            {
                var properties = await _originals.GetBlobClient(blobName).GetPropertiesAsync(cancellationToken: cancellationToken);
                return new ClientGalleryOriginal(properties.Value.ContentLength);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }
        }

        public async Task<Stream> OpenOriginalAsync(string blobName, CancellationToken cancellationToken = default) =>
            await _originals.GetBlobClient(blobName).OpenReadAsync(cancellationToken: cancellationToken);

        public async Task DeleteOriginalAsync(string blobName, CancellationToken cancellationToken = default) =>
            await _originals.GetBlobClient(blobName).DeleteIfExistsAsync(cancellationToken: cancellationToken);

        public async Task UploadMediaAsync(string blobName, byte[] content, string contentType, CancellationToken cancellationToken = default)
        {
            await EnsureContainersAsync(cancellationToken);

            await _media.GetBlobClient(blobName).UploadAsync(new BinaryData(content), new BlobUploadOptions
            {
                HttpHeaders = new BlobHttpHeaders { ContentType = contentType, CacheControl = MediaCacheControl }
            }, cancellationToken);
        }

        public async Task CopyMediaAsync(string sourceBlobName, string destinationBlobName, CancellationToken cancellationToken = default)
        {
            // Through this backend rather than a server-side copy: a display file is small, and this works the
            // same on the emulator and needs no link to a private blob
            var source = await _media.GetBlobClient(sourceBlobName).DownloadContentAsync(cancellationToken);
            await UploadMediaAsync(destinationBlobName, source.Value.Content.ToArray(), source.Value.Details.ContentType ?? "image/webp", cancellationToken);
        }

        public async Task<IReadOnlyList<string>> ListMediaAsync(string prefix, CancellationToken cancellationToken = default)
        {
            RequireInsideGallery(prefix);
            var names = new List<string>();
            await foreach (var blob in _media.GetBlobsAsync(prefix: prefix, cancellationToken: cancellationToken))
            {
                names.Add(blob.Name);
            }
            return names;
        }

        public async Task DeleteMediaAsync(IReadOnlyCollection<string> blobNames, CancellationToken cancellationToken = default)
        {
            foreach (var name in blobNames)
            {
                await _media.DeleteBlobIfExistsAsync(name, cancellationToken: cancellationToken);
            }
        }

        public async Task<ClientGalleryDeletedFiles> DeleteFolderAsync(string folder, CancellationToken cancellationToken = default)
        {
            RequireFolder(folder);

            var media = new List<string>();
            await foreach (var blob in _media.GetBlobsAsync(prefix: folder, cancellationToken: cancellationToken))
            {
                await _media.DeleteBlobIfExistsAsync(blob.Name, cancellationToken: cancellationToken);
                media.Add(blob.Name);
            }

            var originals = 0;
            await foreach (var blob in _originals.GetBlobsAsync(prefix: folder, cancellationToken: cancellationToken))
            {
                await _originals.DeleteBlobIfExistsAsync(blob.Name, cancellationToken: cancellationToken);
                originals++;
            }
            return new ClientGalleryDeletedFiles(originals, media);
        }

        /// <summary>
        /// A delete by prefix is only ever a whole folder: an empty prefix would be the whole container
        /// </summary>
        public static void RequireFolder(string prefix)
        {
            if (string.IsNullOrWhiteSpace(prefix) || !prefix.EndsWith('/') || prefix.Trim('/').Length == 0)
            {
                throw new ArgumentException("Files are deleted a folder at a time: the prefix must name one and end with a slash.", nameof(prefix));
            }
        }

        /// <summary>
        /// A listing by prefix stays inside one gallery: "{tenant}/{galleryId}/" and whatever follows
        /// </summary>
        public static void RequireInsideGallery(string prefix)
        {
            var parts = (prefix ?? string.Empty).Split('/');
            if (parts.Length < 3 || parts[0].Trim().Length == 0 || parts[1].Trim().Length == 0)
            {
                throw new ArgumentException("Gallery files are listed one gallery at a time: the prefix must start with a tenant and a gallery.", nameof(prefix));
            }
        }

        private Uri OriginalSas(string blobName, BlobSasPermissions permissions, TimeSpan lifetime)
        {
            var now = DateTimeOffset.UtcNow;
            var sasBuilder = new BlobSasBuilder
            {
                BlobContainerName = _originals.Name,
                BlobName = blobName,
                Resource = "b",
                StartsOn = now.AddMinutes(-5),
                ExpiresOn = now.Add(lifetime)
            };
            sasBuilder.SetPermissions(permissions);

            var sasToken = sasBuilder.ToSasQueryParameters(
                new StorageSharedKeyCredential(blobServiceClient.AccountName, azureStorageSettings.Value.AccountKey));

            return new BlobUriBuilder(_originals.GetBlobClient(blobName).Uri) { Sas = sasToken }.ToUri();
        }

        /// <summary>
        /// A link that reads one blob and nothing else, and answers as an attachment under the given name.
        /// https only, except against the storage emulator on this machine, which has no https.
        /// </summary>
        private Uri DownloadSas(BlobContainerClient container, string blobName, TimeSpan lifetime, string fileName, string contentType)
        {
            var blob = container.GetBlobClient(blobName);
            var now = DateTimeOffset.UtcNow;
            var sasBuilder = new BlobSasBuilder
            {
                BlobContainerName = container.Name,
                BlobName = blobName,
                Resource = "b",
                StartsOn = now.AddMinutes(-5),
                ExpiresOn = now.Add(lifetime),
                Protocol = blob.Uri is { Scheme: "http", IsLoopback: true } ? SasProtocol.HttpsAndHttp : SasProtocol.Https,
                ContentDisposition = ClientGalleryFileNames.ContentDisposition(fileName),
                ContentType = SafeContentType(contentType),
            };
            sasBuilder.SetPermissions(BlobSasPermissions.Read);

            var sasToken = sasBuilder.ToSasQueryParameters(
                new StorageSharedKeyCredential(blobServiceClient.AccountName, azureStorageSettings.Value.AccountKey));

            return new BlobUriBuilder(blob.Uri) { Sas = sasToken }.ToUri();
        }

        /// <summary>
        /// A mime type as a response header: "type/subtype" in plain characters, or a download of unknown kind
        /// </summary>
        public static string SafeContentType(string? contentType) =>
            contentType is { Length: > 0 and <= 100 } && contentType.Count(c => c == '/') == 1
            && contentType.All(c => char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '+' or '.')
                ? contentType
                : "application/octet-stream";

        private async Task EnsureContainersAsync(CancellationToken cancellationToken)
        {
            if (containersEnsured)
            {
                return;
            }

            // The account allows public containers, for the portfolio. These two must never be one.
            await _originals.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: cancellationToken);
            await _media.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: cancellationToken);

            containersEnsured = true;
        }
    }

    /// <summary>
    /// Sends client gallery jobs to the Function App's own storage queue, the way <see cref="AzureTenantJobQueue"/>
    /// sends tenant jobs: a connection string locally (Azurite) or when set, otherwise the app's managed
    /// identity. The host already has rights there, so the new queue needs no new role assignment.
    /// </summary>
    public sealed class AzureClientGalleryQueue(IConfiguration configuration) : IClientGalleryQueue
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        private QueueClient? client;

        public async Task EnqueueAsync(ClientGalleryJobMessage message, TimeSpan? delay = null, CancellationToken cancellationToken = default)
        {
            var queue = await GetClientAsync(cancellationToken);
            await queue.SendMessageAsync(message.Serialize(), visibilityTimeout: delay, cancellationToken: cancellationToken);
        }

        // Built on first use; a failure (storage briefly unreachable) is retried on the next call rather than cached
        private async Task<QueueClient> GetClientAsync(CancellationToken cancellationToken)
        {
            if (client != null)
            {
                return client;
            }

            await gate.WaitAsync(cancellationToken);
            try
            {
                return client ??= await CreateAsync(cancellationToken);
            }
            finally
            {
                gate.Release();
            }
        }

        private async Task<QueueClient> CreateAsync(CancellationToken cancellationToken)
        {
            const string connectionName = AzureTenantJobQueue.ConnectionName;
            var options = new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 };

            var connectionString = configuration[connectionName];
            QueueClient created;
            if (!string.IsNullOrWhiteSpace(connectionString))
            {
                created = new QueueClient(connectionString, ClientGalleryJobMessage.QueueName, options);
            }
            else
            {
                var serviceUri = configuration[$"{connectionName}:queueServiceUri"];
                var accountName = configuration[$"{connectionName}:accountName"];
                var baseUri = !string.IsNullOrWhiteSpace(serviceUri) ? serviceUri.TrimEnd('/')
                    : !string.IsNullOrWhiteSpace(accountName) ? $"https://{accountName}.queue.core.windows.net"
                    : throw new InvalidOperationException($"{connectionName} (or {connectionName}__queueServiceUri / __accountName) is not configured.");

                created = new QueueClient(new Uri($"{baseUri}/{ClientGalleryJobMessage.QueueName}"), new DefaultAzureCredential(), options);
            }

            await created.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
            return created;
        }
    }

    internal static class ClientGalleryKeys
    {
        public const int MinimumKeyBytes = 32;

        /// <summary>
        /// A signing key from settings: standard base64, at least 32 bytes. Fails naming the setting, never its value.
        /// </summary>
        public static byte[] Read(string? value, string settingName, string consequence)
        {
            var name = $"{ClientGallerySettings.SectionName}:{settingName}";
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidOperationException($"{name} is not configured, so {consequence}.");
            }

            byte[] key;
            try
            {
                key = Convert.FromBase64String(value.Trim());
            }
            catch (FormatException)
            {
                throw new InvalidOperationException($"{name} must be base64.");
            }

            return key.Length >= MinimumKeyBytes
                ? key
                : throw new InvalidOperationException($"{name} must be at least {MinimumKeyBytes} bytes.");
        }
    }

    /// <summary>
    /// Visitor tokens signed with HMAC-SHA256, in the style of <see cref="HmacStoryPreviewTokens"/>. A token is
    /// "{payload}.{signature}", both base64url. The payload is the gallery id, the gallery's access version,
    /// the visitor's id, what they have proven and the expiry; the signature also covers the tenant, so a
    /// token for one tenant's gallery is not valid for another's. Nothing is stored.
    /// </summary>
    public class HmacClientGalleryVisitorTokens(IOptions<ClientGallerySettings> options, TimeProvider timeProvider) : IClientGalleryVisitorTokens
    {
        private const int PayloadBytes = 16 + sizeof(int) + 16 + 1 + sizeof(long);
        private static readonly byte[] Purpose = Encoding.UTF8.GetBytes("elysian.gallery-visitor.v1\n");

        public (string Token, DateTimeOffset ExpiresAt) Issue(string tenantIdentifier, Guid galleryId, int accessVersion, Guid visitorId, ClientGalleryGrants grants)
        {
            var settings = options.Value;
            var key = Key(settings);

            // Whole seconds, because that is all the token carries
            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(
                timeProvider.GetUtcNow().AddDays(Math.Max(1, settings.VisitorDays)).ToUnixTimeSeconds());

            var payload = new byte[PayloadBytes];
            galleryId.TryWriteBytes(payload);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(16), accessVersion);
            visitorId.TryWriteBytes(payload.AsSpan(20));
            payload[36] = (byte)grants;
            BinaryPrimitives.WriteInt64BigEndian(payload.AsSpan(37), expiresAt.ToUnixTimeSeconds());

            return ($"{Base64UrlEncoder.Encode(payload)}.{Base64UrlEncoder.Encode(Sign(key, tenantIdentifier, payload))}", expiresAt);
        }

        public ClientGalleryVisitorClaims? Read(string tenantIdentifier, string? token)
        {
            var key = Key(options.Value);

            var parts = token?.Split('.');
            if (parts is not { Length: 2 } || !TryDecode(parts[0], out var payload) || !TryDecode(parts[1], out var signature)
                || payload.Length != PayloadBytes)
            {
                return null;
            }

            if (!CryptographicOperations.FixedTimeEquals(signature, Sign(key, tenantIdentifier, payload)))
            {
                return null;
            }

            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(BinaryPrimitives.ReadInt64BigEndian(payload.AsSpan(37)));
            if (timeProvider.GetUtcNow() >= expiresAt)
            {
                return null;
            }

            return new ClientGalleryVisitorClaims(tenantIdentifier, new Guid(payload.AsSpan(0, 16)), BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(16)),
                new Guid(payload.AsSpan(20, 16)), (ClientGalleryGrants)payload[36], expiresAt);
        }

        private static byte[] Sign(byte[] key, string tenantIdentifier, byte[] payload)
        {
            using var hmac = IncrementalHash.CreateHMAC(HashAlgorithmName.SHA256, key);
            hmac.AppendData(Purpose);
            hmac.AppendData(Encoding.UTF8.GetBytes(tenantIdentifier));
            // A tenant identifier never contains a line break, so this keeps tenant and payload apart
            hmac.AppendData("\n"u8);
            hmac.AppendData(payload);
            return hmac.GetHashAndReset();
        }

        private static bool TryDecode(string value, out byte[] bytes)
        {
            try
            {
                bytes = Base64UrlEncoder.DecodeBytes(value);
                return true;
            }
            catch (Exception ex) when (ex is FormatException or ArgumentException)
            {
                bytes = [];
                return false;
            }
        }

        private static byte[] Key(ClientGallerySettings settings) =>
            ClientGalleryKeys.Read(settings.VisitorTokenKey, nameof(ClientGallerySettings.VisitorTokenKey), "visitors can't be let in to client galleries");
    }


    /// <summary>
    /// HMAC-SHA256 with the visitor-token key, hex. The first line of what is signed names the purpose.
    /// </summary>
    public class HmacClientGalleryHashes(IOptions<ClientGallerySettings> options) : IClientGalleryHashes
    {
        public const string VisitorKeyPurpose = "elysian.gallery-visitor-key.v1";
        public const string ContactCodePurpose = "elysian.gallery-contact-code.v1";

        /// <summary>A browser's name is cut to this before it is hashed, as the host cuts it</summary>
        public const int MaxUserAgent = 256;

        public string? VisitorKey(string tenantIdentifier, Guid galleryId, string? address, string? userAgent)
        {
            if (string.IsNullOrWhiteSpace(address))
            {
                return null;
            }
            var agent = (userAgent ?? string.Empty).ReplaceLineEndings(" ");
            return Hash($"{VisitorKeyPurpose}\n{tenantIdentifier}\n{galleryId:D}\n{address.Trim().ReplaceLineEndings(" ")}\n{(agent.Length > MaxUserAgent ? agent[..MaxUserAgent] : agent)}");
        }

        public string ContactCode(string tenantIdentifier, Guid galleryId, string email, string code) =>
            Hash($"{ContactCodePurpose}\n{tenantIdentifier}\n{galleryId:D}\n{email}\n{code}");

        private string Hash(string text)
        {
            var key = ClientGalleryKeys.Read(options.Value.VisitorTokenKey, nameof(ClientGallerySettings.VisitorTokenKey), "visitors can't be let in to client galleries");
            return Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
        }
    }
    /// <summary>
    /// Gallery image addresses, and the signature the images Worker checks before it serves one. The Worker
    /// computes exactly this, so a change here is a change there:
    /// s = base64url, no padding, of HMAC-SHA256(key, "elysian.gallery-media.v1\n" + tenant + "/" + galleryId + "\n" + e).
    /// </summary>
    public class HmacClientGalleryMediaUrls(IOptions<ClientGallerySettings> options) : IClientGalleryMediaUrls
    {
        private const string Purpose = "elysian.gallery-media.v1\n";

        public bool HasBaseUrl => !string.IsNullOrWhiteSpace(options.Value.MediaBaseUrl);

        public string Base(string tenantIdentifier, Guid galleryId) => $"{BaseUrl()}/{tenantIdentifier}/{galleryId:D}";

        public string CoverBase(string tenantIdentifier, Guid galleryId, int coverVersion) => $"{Base(tenantIdentifier, galleryId)}/cover-v{coverVersion}";

        public string Address(string blobName) => $"{BaseUrl()}/{blobName.TrimStart('/')}";

        public string Sign(string tenantIdentifier, Guid galleryId, DateTimeOffset now)
        {
            var key = ClientGalleryKeys.Read(options.Value.MediaUrlSigningKey, nameof(ClientGallerySettings.MediaUrlSigningKey), "gallery images can't be linked to");
            var expiry = ClientGalleryPaths.SignatureExpiry(now);

            var signature = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{Purpose}{tenantIdentifier}/{galleryId:D}\n{expiry}"));
            return $"e={expiry}&s={Base64UrlEncoder.Encode(signature)}";
        }

        private string BaseUrl() => HasBaseUrl
            ? options.Value.MediaBaseUrl!.Trim().TrimEnd('/')
            : throw new InvalidOperationException(
                $"{ClientGallerySettings.SectionName}:{nameof(ClientGallerySettings.MediaBaseUrl)} is not configured, so gallery images have no address.");
    }

    /// <summary>
    /// A gallery's head in the edge store, under <see cref="EdgeKeys.Gallery"/>. Reads the gallery as it is
    /// now, so writing it twice, or late, always leaves the edge agreeing with the database.
    /// </summary>
    public class EdgeClientGalleryHeads(ElysianContext context, ClientGalleryHeadBuilder heads,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, IEdgeConfigStore? store = null) : IClientGalleryHeadPublisher
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        public async Task PublishAsync(Guid galleryId, CancellationToken cancellationToken = default)
        {
            if (store is not { IsConfigured: true })
            {
                return;
            }

            var gallery = await context.ClientGalleries.AsNoTracking().FirstOrDefaultAsync(g => g.GalleryId == galleryId, cancellationToken);
            if (gallery == null)
            {
                // Deleted since this was asked for; the delete removed its head
                return;
            }

            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
            if (gallery.Status == ClientGalleryStatus.Draft)
            {
                await store.DeleteAsync(EdgeKeys.Gallery(tenant, gallery.Slug), cancellationToken);
                return;
            }

            var head = await heads.BuildAsync(gallery, cancellationToken);
            await store.PutAsync(EdgeKeys.Gallery(tenant, gallery.Slug), JsonSerializer.Serialize(head, JsonOptions), cancellationToken);
        }

        public async Task RemoveAsync(string tenantIdentifier, string slug, CancellationToken cancellationToken = default)
        {
            if (store is not { IsConfigured: true })
            {
                return;
            }
            await store.DeleteAsync(EdgeKeys.Gallery(tenantIdentifier, slug), cancellationToken);
        }
    }
}
