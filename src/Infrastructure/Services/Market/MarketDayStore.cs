using System.Collections.Concurrent;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Elysian.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Services.Market
{
    /// <summary>
    /// A whole-market day as it is kept: one short entry a symbol, gzipped JSON, about a third of a megabyte a night.
    /// The format has a number so a later change can still read old nights.
    /// </summary>
    public static class MarketDayFile
    {
        public const int Format = 1;

        private sealed record Kept(int F, string D, List<KeptBar> B);

        /// <summary>Symbol, close, open, high, low, volume, volume-weighted price, trades</summary>
        private sealed record KeptBar(string S, decimal C, decimal? O, decimal? H, decimal? L, long? V, decimal? W, int? N);

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        public static async Task WriteAsync(Stream stream, DateOnly day, IReadOnlyList<MarketDayBar> bars, CancellationToken cancellationToken)
        {
            await using var gzip = new GZipStream(stream, CompressionLevel.Optimal, leaveOpen: true);
            var kept = new Kept(Format, day.ToString("yyyy-MM-dd"),
                [.. bars.Select(b => new KeptBar(b.Symbol, b.Bar.Close, b.Bar.Open, b.Bar.High, b.Bar.Low, b.Bar.Volume, b.Bar.Vwap, b.Bar.Trades))]);
            await JsonSerializer.SerializeAsync(gzip, kept, Json, cancellationToken);
        }

        /// <summary>Null when the file is for another day or in a format this code doesn't know</summary>
        public static async Task<IReadOnlyList<MarketDayBar>?> ReadAsync(Stream stream, DateOnly day, CancellationToken cancellationToken)
        {
            await using var gzip = new GZipStream(stream, CompressionMode.Decompress, leaveOpen: true);
            var kept = await JsonSerializer.DeserializeAsync<Kept>(gzip, Json, cancellationToken);
            if (kept is not { F: Format, B: not null } || kept.D != day.ToString("yyyy-MM-dd")) return null;
            return [.. kept.B.Where(b => b.S is { Length: > 0 } && b.C > 0)
                .Select(b => new MarketDayBar(b.S, new DailyBar(day, b.C, b.O, b.H, b.L, b.V, b.W, b.N)))];
        }
    }

    /// <summary>
    /// The host's storage account, in a private container of its own ("market-grouped-days"), made the first time it's
    /// used: one blob a trading day, under its year. A failure to read or save is only logged by its type, and the
    /// job goes on: the day's bars for tracked symbols are in the database either way.
    /// </summary>
    public class BlobMarketDayStore(BlobServiceClient blobs, ILogger<BlobMarketDayStore> logger) : IMarketDayStore
    {
        public const string Container = "market-grouped-days";
        private BlobContainerClient? container;

        public static string BlobName(DateOnly day) => $"{day:yyyy}/{day:yyyy-MM-dd}.json.gz";

        private async Task<BlobContainerClient> ContainerAsync(CancellationToken cancellationToken)
        {
            if (container != null) return container;
            var client = blobs.GetBlobContainerClient(Container);
            await client.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: cancellationToken);
            return container = client;
        }

        public async Task<IReadOnlyList<MarketDayBar>?> GetAsync(DateOnly day, CancellationToken cancellationToken)
        {
            try
            {
                var blob = (await ContainerAsync(cancellationToken)).GetBlobClient(BlobName(day));
                var download = await blob.DownloadStreamingAsync(cancellationToken: cancellationToken);
                await using var content = download.Value.Content;
                return await MarketDayFile.ReadAsync(content, day, cancellationToken);
            }
            catch (RequestFailedException ex) when (ex.Status == 404)
            {
                return null;
            }
            catch (Exception ex) when (ex is RequestFailedException or JsonException or InvalidDataException or IOException)
            {
                logger.LogWarning("A whole-market day wasn't read from storage: {Error}", ex.GetType().Name);
                return null;
            }
        }

        public async Task<bool> SaveAsync(DateOnly day, IReadOnlyList<MarketDayBar> bars, CancellationToken cancellationToken)
        {
            try
            {
                using var buffer = new MemoryStream();
                await MarketDayFile.WriteAsync(buffer, day, bars, cancellationToken);
                buffer.Position = 0;
                var blob = (await ContainerAsync(cancellationToken)).GetBlobClient(BlobName(day));
                await blob.UploadAsync(buffer, new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = "application/gzip" } },
                    cancellationToken);
                return true;
            }
            catch (Exception ex) when (ex is RequestFailedException or IOException)
            {
                logger.LogWarning("A whole-market day wasn't saved to storage: {Error}", ex.GetType().Name);
                return false;
            }
        }
    }

    /// <summary>For a host without a storage account: no night is kept, and breadth isn't worked out</summary>
    public class NoMarketDayStore : IMarketDayStore
    {
        public Task<IReadOnlyList<MarketDayBar>?> GetAsync(DateOnly day, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<MarketDayBar>?>(null);

        public Task<bool> SaveAsync(DateOnly day, IReadOnlyList<MarketDayBar> bars, CancellationToken cancellationToken) => Task.FromResult(false);
    }

    /// <summary>Kept in this process only, through the same file format as the real one: for tests</summary>
    public class MemoryMarketDayStore : IMarketDayStore
    {
        public ConcurrentDictionary<DateOnly, byte[]> Saved { get; } = new();

        public async Task<IReadOnlyList<MarketDayBar>?> GetAsync(DateOnly day, CancellationToken cancellationToken)
        {
            if (!Saved.TryGetValue(day, out var bytes)) return null;
            using var stream = new MemoryStream(bytes);
            return await MarketDayFile.ReadAsync(stream, day, cancellationToken);
        }

        public async Task<bool> SaveAsync(DateOnly day, IReadOnlyList<MarketDayBar> bars, CancellationToken cancellationToken)
        {
            using var buffer = new MemoryStream();
            await MarketDayFile.WriteAsync(buffer, day, bars, cancellationToken);
            Saved[day] = buffer.ToArray();
            return true;
        }
    }
}
