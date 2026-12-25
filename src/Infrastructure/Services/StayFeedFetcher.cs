using System.Net;
using System.Net.Sockets;
using System.Text;
using Elysian.Application.Features.Stays;
using Elysian.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Services
{
    /// <summary>
    /// <see cref="IStayFeedFetcher"/> over HTTP. The checks that matter are made where they can't be got
    /// round: the handler connects only to addresses <see cref="StayFeedAddresses.IsPublic"/> passes, looked
    /// up at the moment of connecting, so a name that points somewhere private, or starts to between one
    /// read and the next, is refused whatever the address looked like. Redirects are followed by hand, a few
    /// at most, each judged like the first. No cookies, no credentials, no proxy.
    /// </summary>
    public sealed class StayFeedFetcher(HttpClient http, ILogger<StayFeedFetcher> logger) : IStayFeedFetcher
    {
        public const int MaxBytes = 1024 * 1024;
        public const int MaxRedirects = 3;
        public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(12);

        public const string Slow = "That address didn't answer in time.";
        public const string Unreachable = "That address couldn't be reached.";
        public const string TooLarge = "That calendar is too large to read.";
        public const string TooManyRedirects = "That address sends us on to another too many times.";

        public static string Refused(HttpStatusCode status) => $"That address answered with an error ({(int)status}). Check it is the calendar address the other site gives you.";

        /// <summary>The handler every feed is read through. Public so a host and the tests use the very same one.</summary>
        public static SocketsHttpHandler NewHandler() => new()
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(6),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
            ConnectCallback = ConnectAsync,
        };

        /// <summary>
        /// The addresses a name points at, when every one of them is public. A name that points anywhere
        /// private is refused whole, even if it points somewhere public too: which one gets used is not ours to say.
        /// </summary>
        public static IPAddress[] PublicOnly(IPAddress[] addresses) =>
            addresses.Length > 0 && addresses.All(StayFeedAddresses.IsPublic) ? addresses : throw new HttpRequestException(StayFeedAddresses.NotPublic);

        /// <summary>Connects to where the name points only if every address it points at is a public one</summary>
        public static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken cancellationToken)
        {
            var addresses = PublicOnly(await Dns.GetHostAddressesAsync(context.DnsEndPoint.Host, cancellationToken));
            var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(addresses, context.DnsEndPoint.Port, cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public async Task<StayFeedFetch> FetchAsync(string url, CancellationToken cancellationToken = default)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(Timeout);
            var address = url;
            try
            {
                for (var hop = 0; hop <= MaxRedirects; hop++)
                {
                    if (StayFeedAddresses.Problem(address) is { } problem)
                    {
                        return new StayFeedFetch(null, problem);
                    }

                    using var request = new HttpRequestMessage(HttpMethod.Get, address);
                    request.Headers.TryAddWithoutValidation("Accept", "text/calendar, text/plain;q=0.8, */*;q=0.1");
                    request.Headers.TryAddWithoutValidation("User-Agent", "calendar-sync/1.0");
                    using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token);

                    if ((int)response.StatusCode is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
                    {
                        address = (location.IsAbsoluteUri ? location : new Uri(new Uri(address), location)).ToString();
                        continue;
                    }
                    if (response.StatusCode != HttpStatusCode.OK)
                    {
                        return new StayFeedFetch(null, Refused(response.StatusCode));
                    }
                    if (response.Content.Headers.ContentLength > MaxBytes)
                    {
                        return new StayFeedFetch(null, TooLarge);
                    }

                    await using var body = await response.Content.ReadAsStreamAsync(limit.Token);
                    using var kept = new MemoryStream();
                    var buffer = new byte[16 * 1024];
                    int read;
                    while ((read = await body.ReadAsync(buffer, limit.Token)) > 0)
                    {
                        if (kept.Length + read > MaxBytes)
                        {
                            return new StayFeedFetch(null, TooLarge);
                        }
                        kept.Write(buffer, 0, read);
                    }
                    // Some files start with a byte-order mark, which is not part of the calendar
                    return new StayFeedFetch(Encoding.UTF8.GetString(kept.GetBuffer(), 0, (int)kept.Length).TrimStart((char)0xFEFF), null);
                }
                return new StayFeedFetch(null, TooManyRedirects);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new StayFeedFetch(null, Slow);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or SocketException)
            {
                // The host and nothing more: the rest of the address is the other site's secret
                logger.LogInformation("A calendar at {Host} couldn't be read: {Kind}", StayFeedAddresses.HostOf(address), ex.GetType().Name);
                return new StayFeedFetch(null, ex.Message == StayFeedAddresses.NotPublic ? StayFeedAddresses.NotPublic : Unreachable);
            }
        }
    }
}
