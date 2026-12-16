using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Elysian.Application.Interfaces;
using Elysian.Domain.Responses.Finnhub;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Services.Market
{
    /// <summary>
    /// Finnhub's REST API on the platform's key (see <see cref="FinnhubTokenHandler"/>). Each call is logged with
    /// the endpoint's name, the status and the time it took, and nothing else: a symbol in a log would say what
    /// someone holds.
    /// </summary>
    public class FinnhubClient(IHttpClientFactory httpClientFactory, ILogger<FinnhubClient> logger) : IFinnhubClient
    {
        public const string HttpClientName = "Finnhub";

        public Task<FinnhubResult<FinnhubQuote>> GetQuoteAsync(string symbol, CancellationToken cancellationToken) =>
            GetAsync<FinnhubQuote>("quote", $"quote?symbol={Uri.EscapeDataString(symbol)}", cancellationToken);

        public Task<FinnhubResult<FinnhubMarketStatus>> GetMarketStatusAsync(CancellationToken cancellationToken) =>
            GetAsync<FinnhubMarketStatus>("market-status", "stock/market-status?exchange=US", cancellationToken);

        public Task<FinnhubResult<FinnhubMetricResponse>> GetMetricAsync(string symbol, CancellationToken cancellationToken) =>
            GetAsync<FinnhubMetricResponse>("metric", $"stock/metric?symbol={Uri.EscapeDataString(symbol)}&metric=all", cancellationToken);

        public Task<FinnhubResult<FinnhubEarningsCalendar>> GetEarningsCalendarAsync(string symbol, DateOnly from, DateOnly to, CancellationToken cancellationToken) =>
            GetAsync<FinnhubEarningsCalendar>("calendar", $"calendar/earnings?symbol={Uri.EscapeDataString(symbol)}&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}", cancellationToken);

        public Task<FinnhubResult<FinnhubSearch>> SearchAsync(string query, CancellationToken cancellationToken) =>
            GetAsync<FinnhubSearch>("search", $"search?q={Uri.EscapeDataString(query)}&exchange=US", cancellationToken);

        public Task<FinnhubResult<FinnhubProfile>> GetProfileAsync(string symbol, CancellationToken cancellationToken) =>
            GetAsync<FinnhubProfile>("profile", $"stock/profile2?symbol={Uri.EscapeDataString(symbol)}", cancellationToken);

        public Task<FinnhubResult<List<FinnhubEpsQuarter>>> GetEpsAsync(string symbol, CancellationToken cancellationToken) =>
            GetAsync<List<FinnhubEpsQuarter>>("eps", $"stock/earnings?symbol={Uri.EscapeDataString(symbol)}", cancellationToken);

        public Task<FinnhubResult<List<FinnhubRecommendation>>> GetRecommendationsAsync(string symbol, CancellationToken cancellationToken) =>
            GetAsync<List<FinnhubRecommendation>>("ratings", $"stock/recommendation?symbol={Uri.EscapeDataString(symbol)}", cancellationToken);

        public Task<FinnhubResult<FinnhubInsiderTransactions>> GetInsiderTradesAsync(string symbol, DateOnly from, DateOnly to, CancellationToken cancellationToken) =>
            GetAsync<FinnhubInsiderTransactions>("insiders", $"stock/insider-transactions?symbol={Uri.EscapeDataString(symbol)}&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}", cancellationToken);

        public Task<FinnhubResult<List<string>>> GetPeersAsync(string symbol, CancellationToken cancellationToken) =>
            GetAsync<List<string>>("peers", $"stock/peers?symbol={Uri.EscapeDataString(symbol)}", cancellationToken);

        public Task<FinnhubResult<List<FinnhubNewsItem>>> GetCompanyNewsAsync(string symbol, DateOnly from, DateOnly to, CancellationToken cancellationToken) =>
            GetAsync<List<FinnhubNewsItem>>("news", $"company-news?symbol={Uri.EscapeDataString(symbol)}&from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}", cancellationToken);

        private async Task<FinnhubResult<T>> GetAsync<T>(string endpoint, string path, CancellationToken cancellationToken) where T : class
        {
            var started = Stopwatch.GetTimestamp();
            try
            {
                using var response = await httpClientFactory.CreateClient(HttpClientName).GetAsync(path, cancellationToken);
                var remaining = Header(response, "X-Ratelimit-Remaining");
                logger.LogInformation("Finnhub {Endpoint} answered {Status} in {Milliseconds} ms", endpoint, (int)response.StatusCode,
                    (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    return new(FinnhubOutcome.RateLimited, RetryAfter: RetryAfter(response), RemainingThisMinute: 0);
                }
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    return new(FinnhubOutcome.Refused, RemainingThisMinute: remaining);
                }
                if (!response.IsSuccessStatusCode)
                {
                    return new(FinnhubOutcome.Failed, RemainingThisMinute: remaining);
                }

                var value = await response.Content.ReadFromJsonAsync<T>(cancellationToken);
                return value == null ? new(FinnhubOutcome.Failed) : FinnhubResult<T>.Ok(value, remaining);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Finnhub {Endpoint} timed out after {Milliseconds} ms", endpoint, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return new(FinnhubOutcome.Failed);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException)
            {
                // The type only: a message can carry the request's address, and with it the symbol
                logger.LogWarning("Finnhub {Endpoint} failed: {Error}", endpoint, ex.GetType().Name);
                return new(FinnhubOutcome.Failed);
            }
            catch (InvalidOperationException ex)
            {
                // Our own handler's refusals (no key, a key in the URL): the message is ours and names no symbol
                logger.LogError("Finnhub {Endpoint} wasn't called: {Reason}", endpoint, ex.Message);
                return new(FinnhubOutcome.Failed);
            }
        }

        private static int? Header(HttpResponseMessage response, string name) =>
            response.Headers.TryGetValues(name, out var values)
            && int.TryParse(values.FirstOrDefault(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

        /// <summary>Retry-After when Finnhub sends it, then its X-Ratelimit-Reset (Unix seconds), else a minute</summary>
        private static TimeSpan RetryAfter(HttpResponseMessage response)
        {
            if (response.Headers.RetryAfter?.Delta is { } delta) return delta;
            if (Header(response, "X-Ratelimit-Reset") is int reset)
            {
                var wait = DateTimeOffset.FromUnixTimeSeconds(reset) - DateTimeOffset.UtcNow;
                if (wait > TimeSpan.Zero && wait <= TimeSpan.FromMinutes(5)) return wait;
            }
            return TimeSpan.FromMinutes(1);
        }
    }
}
