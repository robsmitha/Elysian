using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Services.Edgar
{
    /// <summary>A document's text as kept: its sections once, and each paragraph with its section's index</summary>
    /// <param name="Url">The document on sec.gov ("" for an 8-K with no results release)</param>
    /// <param name="Name">The file read: the exhibit's name for a results release</param>
    public sealed record SavedFilingText(string Url, string Name, List<string> Sections, List<SavedParagraph> Paragraphs, bool Cut);

    public sealed record SavedParagraph(int S, string T);

    /// <summary>
    /// Filing text kept by its accession number, for every site: filings are public and never change once filed (an
    /// amendment is a filing of its own). A key holds the reader's version, so a change to how text is read reads
    /// each document again.
    /// </summary>
    public interface IFilingTextStore
    {
        Task<SavedFilingText?> GetAsync(string key, CancellationToken cancellationToken);
        Task SaveAsync(string key, SavedFilingText text, CancellationToken cancellationToken);
    }

    /// <summary>
    /// The host's storage account, in a private container of its own ("edgar-filing-text"), made the first time it's
    /// used. Each document is gzipped JSON, a few hundred KB of text for a 10-K. A failure to read or save is only
    /// logged by its type: the document is read from the SEC again.
    /// </summary>
    public class BlobFilingTextStore(BlobServiceClient blobs, ILogger<BlobFilingTextStore> logger) : IFilingTextStore
    {
        public const string Container = "edgar-filing-text";
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
        private BlobContainerClient? container;

        private async Task<BlobContainerClient> ContainerAsync(CancellationToken cancellationToken)
        {
            if (container != null) return container;
            var client = blobs.GetBlobContainerClient(Container);
            await client.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: cancellationToken);
            return container = client;
        }

        public async Task<SavedFilingText?> GetAsync(string key, CancellationToken cancellationToken)
        {
            try
            {
                var blob = (await ContainerAsync(cancellationToken)).GetBlobClient(key + ".json.gz");
                var download = await blob.DownloadStreamingAsync(cancellationToken: cancellationToken);
                await using var gzip = new GZipStream(download.Value.Content, CompressionMode.Decompress);
                return await JsonSerializer.DeserializeAsync<SavedFilingText>(gzip, Json, cancellationToken);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }
            catch (Exception ex) when (ex is RequestFailedException or JsonException or InvalidDataException or IOException)
            {
                logger.LogWarning("Filing text wasn't read from storage: {Error}", ex.GetType().Name);
                return null;
            }
        }

        public async Task SaveAsync(string key, SavedFilingText text, CancellationToken cancellationToken)
        {
            try
            {
                using var buffer = new MemoryStream();
                await using (var gzip = new GZipStream(buffer, CompressionLevel.Optimal, leaveOpen: true))
                {
                    await JsonSerializer.SerializeAsync(gzip, text, Json, cancellationToken);
                }
                buffer.Position = 0;
                var blob = (await ContainerAsync(cancellationToken)).GetBlobClient(key + ".json.gz");
                await blob.UploadAsync(buffer, new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = "application/gzip" } },
                    cancellationToken);
            }
            catch (Exception ex) when (ex is RequestFailedException or IOException)
            {
                logger.LogWarning("Filing text wasn't saved to storage: {Error}", ex.GetType().Name);
            }
        }
    }

    /// <summary>For a host without a storage account: nothing is kept, so each question reads its filings from the SEC</summary>
    public class NoFilingTextStore : IFilingTextStore
    {
        public Task<SavedFilingText?> GetAsync(string key, CancellationToken cancellationToken) => Task.FromResult<SavedFilingText?>(null);
        public Task SaveAsync(string key, SavedFilingText text, CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>Kept in this process only: for tests</summary>
    public class MemoryFilingTextStore : IFilingTextStore
    {
        public ConcurrentDictionary<string, SavedFilingText> Saved { get; } = new(StringComparer.Ordinal);

        public Task<SavedFilingText?> GetAsync(string key, CancellationToken cancellationToken) =>
            Task.FromResult(Saved.TryGetValue(key, out var text) ? text : null);

        public Task SaveAsync(string key, SavedFilingText text, CancellationToken cancellationToken)
        {
            Saved[key] = text;
            return Task.CompletedTask;
        }
    }
}
