using System.Net;
using System.Net.Sockets;
using Azure.Identity;
using Azure.Storage.Queues;
using Elysian.Application.Features.Shop;
using Elysian.Application.Features.Stays;
using Elysian.Application.Interfaces;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Services
{
    /// <summary>Sends import messages to the Function App's own storage queue, reached the way <see cref="AzureTenantJobQueue"/> reaches it</summary>
    public sealed class AzureShopImportQueue(IConfiguration configuration) : IShopImportQueue
    {
        private readonly SemaphoreSlim gate = new(1, 1);
        private QueueClient? client;

        public async Task EnqueueAsync(ShopImportMessage message, TimeSpan? delay = null, CancellationToken cancellationToken = default)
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
            var (serviceUri, accountName) = (configuration[$"{connectionName}:queueServiceUri"], configuration[$"{connectionName}:accountName"]);
            QueueClient created;
            if (configuration[connectionName] is { } connectionString && !string.IsNullOrWhiteSpace(connectionString))
            {
                created = new QueueClient(connectionString, ShopImportMessage.QueueName, options);
            }
            else
            {
                var baseUri = !string.IsNullOrWhiteSpace(serviceUri) ? serviceUri.TrimEnd('/')
                    : !string.IsNullOrWhiteSpace(accountName) ? $"https://{accountName}.queue.core.windows.net"
                    : throw new InvalidOperationException($"{connectionName} (or {connectionName}__queueServiceUri / __accountName) is not configured.");
                created = new QueueClient(new Uri($"{baseUri}/{ShopImportMessage.QueueName}"), new DefaultAzureCredential(), options);
            }
            await created.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
            return created;
        }
    }

    /// <summary>
    /// <see cref="IShopPhotoFetcher"/> over HTTP. The address comes from a file somebody made, so it is held to
    /// what a calendar's is: https, a public name, and a connection only to public addresses, looked up at the moment
    /// of connecting (<see cref="StayFeedFetcher.NewHandler"/>). Redirects are followed by hand, each judged like the first.
    /// </summary>
    public sealed class ShopPhotoFetcher(HttpClient http, ILogger<ShopPhotoFetcher> logger) : IShopPhotoFetcher
    {
        /// <summary>More than any photo made for the web, and little enough to hold four of at once</summary>
        public const int MaxBytes = 25 * 1024 * 1024;
        public const int MaxRedirects = 3;
        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

        public const string NotPublic = "That address can't be read from here. It has to be one anybody can open, starting with https://.";
        public const string Slow = "The photo took too long to arrive.";
        public const string Unreachable = "That address couldn't be reached.";
        public const string TooLarge = "That photo is over 25 MB.";
        public const string TooManyRedirects = "That address sends us on to another too many times.";

        public async Task<ShopPhotoFetch> FetchAsync(string url, CancellationToken cancellationToken = default)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(Timeout);
            var address = url;
            try
            {
                for (var hop = 0; hop <= MaxRedirects; hop++)
                {
                    if (StayFeedAddresses.Problem(address) != null)
                    {
                        return new(null, NotPublic);
                    }
                    using var request = new HttpRequestMessage(HttpMethod.Get, address);
                    request.Headers.TryAddWithoutValidation("Accept", "image/webp, image/jpeg, image/png;q=0.9");
                    request.Headers.TryAddWithoutValidation("User-Agent", "photo-import/1.0");
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);

                    if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                    {
                        address = (location.IsAbsoluteUri ? location : new Uri(new Uri(address), location)).ToString();
                        continue;
                    }
                    if (response.StatusCode != HttpStatusCode.OK)
                    {
                        // Busy or broken for now is worth another try; not there, or not allowed, isn't
                        return new(null, $"That address answered with an error ({(int)response.StatusCode}).", (int)response.StatusCode is 408 or 429 or >= 500);
                    }
                    if (response.Content.Headers.ContentLength > MaxBytes)
                    {
                        return new(null, TooLarge);
                    }
                    await using var body = await response.Content.ReadAsStreamAsync(limit.Token);
                    using var kept = new MemoryStream();
                    var buffer = new byte[64 * 1024];
                    int read;
                    while ((read = await body.ReadAsync(buffer, limit.Token)) > 0)
                    {
                        if (kept.Length + read > MaxBytes)
                        {
                            return new(null, TooLarge);
                        }
                        kept.Write(buffer, 0, read);
                    }
                    return new(kept.ToArray());
                }
                return new(null, TooManyRedirects);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new(null, Slow, Again: true);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException)
            {
                logger.LogInformation("A photo at {Host} couldn't be fetched: {Kind}", StayFeedAddresses.HostOf(address), ex.GetType().Name);
                return ex.Message == StayFeedAddresses.NotPublic ? new(null, NotPublic) : new(null, Unreachable, Again: true);
            }
        }
    }
}
