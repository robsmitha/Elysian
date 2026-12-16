using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elysian.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Services.CongressTrades
{
    /// <summary>
    /// Bargo's free congressional trades API (https://www.bargo.ai/free-apis/congress). With a key: 100 calls and
    /// 1,000 rows a day, 250 rows a call, the last 3 months of trades, and no query deeper than 1,000 rows.
    ///
    /// Builds every URL without the key (<see cref="BargoKeyHandler"/> adds the header), and reads only the fields
    /// this platform keeps: the provider's prices, performance and "outcome" are never deserialized. Each call logs
    /// its status and how many rows came back, never a URL, a member or a ticker, and an error body is never read
    /// except to tell a too-deep page from other refusals.
    /// </summary>
    public class BargoTradeSource(IHttpClientFactory httpClientFactory, ILogger<BargoTradeSource> logger) : ICongressTradeSource
    {
        public const string HttpClientName = "Bargo";

        public int PageSize => 250;

        /// <summary>A query is capped at 1,000 rows: pages 0 to 3 of 250</summary>
        public int MaxPage => 3;

        private static readonly JsonSerializerOptions Json = new()
        {
            PropertyNameCaseInsensitive = false,
            NumberHandling = JsonNumberHandling.AllowReadingFromString,
        };

        public async Task<TradeSourceResult> GetTradesAsync(DateOnly from, DateOnly to, int page, CancellationToken cancellationToken)
        {
            var path = $"trades?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}&limit={PageSize}&page={page}";
            var started = Stopwatch.GetTimestamp();
            try
            {
                using var response = await httpClientFactory.CreateClient(HttpClientName).GetAsync(path, cancellationToken);
                var milliseconds = (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds;

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    logger.LogWarning("Bargo trades answered 429 in {Milliseconds} ms", milliseconds);
                    return TradeSourceResult.Failed(TradeSourceOutcome.RateLimited, RetryAfter(response));
                }
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                {
                    logger.LogError("Bargo trades answered {Status}: the key was refused", (int)response.StatusCode);
                    return TradeSourceResult.Failed(TradeSourceOutcome.Refused);
                }
                if (response.StatusCode == HttpStatusCode.BadRequest)
                {
                    // Only to tell a page past the 1,000-row cap from a bad query; the text itself is never logged
                    var error = await response.Content.ReadAsStringAsync(cancellationToken);
                    var tooDeep = error.Contains("pagination", StringComparison.OrdinalIgnoreCase);
                    logger.LogWarning("Bargo trades answered 400 ({Reason})", tooDeep ? "too deep" : "bad query");
                    return TradeSourceResult.Failed(tooDeep ? TradeSourceOutcome.TooDeep : TradeSourceOutcome.Failed);
                }
                if (!response.IsSuccessStatusCode)
                {
                    logger.LogWarning("Bargo trades answered {Status} in {Milliseconds} ms", (int)response.StatusCode, milliseconds);
                    return TradeSourceResult.Failed(TradeSourceOutcome.Failed);
                }

                await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
                var body = await JsonSerializer.DeserializeAsync<BargoTrades>(stream, Json, cancellationToken);
                if (body?.Trades == null)
                {
                    logger.LogWarning("Bargo trades answered 200 with no trades list");
                    return TradeSourceResult.Failed(TradeSourceOutcome.Failed);
                }

                // Each row is read on its own: one row in a shape this client doesn't expect is skipped and counted,
                // rather than failing its whole week, which the sweep would then ask for again every run
                var rows = new List<CongressTradeRow>(body.Trades.Count);
                foreach (var element in body.Trades)
                {
                    if (Read(element) is { } trade && Map(trade) is { } row) rows.Add(row);
                }
                var skipped = body.Trades.Count - rows.Count;

                // Bargo's request count already includes this call; its row count doesn't include this call's rows yet
                var requestsLeft = Header(response, "X-RateLimit-Remaining");
                var rowsLeft = Header(response, "X-RateLimit-Rows-Remaining") is int rowsBefore ? Math.Max(0, rowsBefore - body.Trades.Count) : (int?)null;

                logger.LogInformation("Bargo trades answered 200 with {Rows} rows ({Skipped} skipped) in {Milliseconds} ms; {RequestsLeft} calls and {RowsLeft} rows left today",
                    rows.Count, skipped, milliseconds, requestsLeft, rowsLeft);
                return new TradeSourceResult(TradeSourceOutcome.Ok, rows, skipped, requestsLeft, rowsLeft);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Bargo trades timed out after {Milliseconds} ms", (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return TradeSourceResult.Failed(TradeSourceOutcome.Failed);
            }
            catch (BargoKeyException ex)
            {
                logger.LogError("Bargo trades weren't asked for: {Reason}", ex.Message);
                return TradeSourceResult.Failed(TradeSourceOutcome.Refused);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or InvalidOperationException)
            {
                // The type only, never the message or the exception itself
                logger.LogWarning("Bargo trades failed: {Error}", ex.GetType().Name);
                return TradeSourceResult.Failed(TradeSourceOutcome.Failed);
            }
        }

        private static BargoTrade? Read(JsonElement element)
        {
            try
            {
                return element.ValueKind == JsonValueKind.Object ? element.Deserialize<BargoTrade>(Json) : null;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// Whole dollars, as a range's ends are kept. An exact amount with cents ("$512.37 - $512.37") keeps its
        /// reported text and no ends: rounding would make an amount nobody reported.
        /// </summary>
        public static (long? Low, long? High) Ends(decimal? low, decimal? high) =>
            Whole(low) is var l && Whole(high) is var h && (low == null || l != null) && (high == null || h != null) ? (l, h) : (null, null);

        private static long? Whole(decimal? value) =>
            value is decimal v && v >= 0 && v <= long.MaxValue && decimal.Truncate(v) == v ? (long)v : null;

        /// <summary>A row in this platform's words, or null when it lacks something a trade can't do without</summary>
        public static CongressTradeRow? Map(BargoTrade trade)
        {
            var slug = trade.MemberSlug?.Trim();
            var ticker = trade.Ticker?.Trim().ToUpperInvariant();
            var chamber = trade.Chamber?.Trim().ToLowerInvariant();
            var type = trade.Type?.Trim().ToLowerInvariant();
            var (state, district) = Seat(trade.State);
            if (string.IsNullOrEmpty(slug) || string.IsNullOrEmpty(ticker) || ticker.Length > 16
                || chamber is not ("house" or "senate") || string.IsNullOrEmpty(type) || state == null
                || Date(trade.TransactionDate) is not DateOnly traded || Date(trade.DisclosureDate) is not DateOnly disclosed)
            {
                return null;
            }

            var (low, high) = Ends(trade.AmountLow, trade.AmountHigh);
            return new CongressTradeRow(
                Clip(trade.Member?.Trim() is { Length: > 0 } name ? name : slug, 200),
                Clip(slug, 100), chamber, state, chamber == "senate" ? null : district, ticker,
                Clip(trade.Asset?.Trim() ?? "", 300), Clip(type, 16), low, high,
                Clip(trade.AmountRange?.Trim() ?? "", 64), traded, disclosed);
        }

        /// <summary>Bargo writes the seat as "CA11" (a district, two digits, 00 at large) or "AL" (a senator)</summary>
        public static (string? State, int? District) Seat(string? value)
        {
            var seat = value?.Trim().ToUpperInvariant() ?? "";
            if (seat.Length < 2 || !char.IsAsciiLetterUpper(seat[0]) || !char.IsAsciiLetterUpper(seat[1])) return (null, null);
            var state = seat[..2];
            if (seat.Length == 2) return (state, null);
            return int.TryParse(seat[2..], NumberStyles.None, CultureInfo.InvariantCulture, out var district) && district < 100
                ? (state, district) : (null, null);
        }

        private static DateOnly? Date(string? value) =>
            DateOnly.TryParseExact(value?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

        private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];

        private static int? Header(HttpResponseMessage response, string name) =>
            response.Headers.TryGetValues(name, out var values)
                && int.TryParse(values.FirstOrDefault(), NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;

        private static TimeSpan? RetryAfter(HttpResponseMessage response) =>
            response.Headers.RetryAfter?.Delta
            ?? (response.Headers.RetryAfter?.Date is DateTimeOffset at ? at - DateTimeOffset.UtcNow : null);
    }

    /// <summary>The answer to GET /trades: only what is kept</summary>
    public class BargoTrades
    {
        [JsonPropertyName("trades")] public List<JsonElement>? Trades { get; set; }
    }

    /// <summary>
    /// One row of Bargo's answer, with only the fields this platform keeps. est_price, recent_price, perf_pct,
    /// realized_return_pct, outcome and filing_portal are deliberately absent.
    /// </summary>
    public class BargoTrade
    {
        [JsonPropertyName("member")] public string? Member { get; set; }
        [JsonPropertyName("member_slug")] public string? MemberSlug { get; set; }
        [JsonPropertyName("chamber")] public string? Chamber { get; set; }
        [JsonPropertyName("state")] public string? State { get; set; }
        [JsonPropertyName("ticker")] public string? Ticker { get; set; }
        [JsonPropertyName("asset")] public string? Asset { get; set; }
        [JsonPropertyName("type")] public string? Type { get; set; }
        [JsonPropertyName("amount_low")] public decimal? AmountLow { get; set; }
        [JsonPropertyName("amount_high")] public decimal? AmountHigh { get; set; }
        [JsonPropertyName("amount_range")] public string? AmountRange { get; set; }
        [JsonPropertyName("transaction_date")] public string? TransactionDate { get; set; }
        [JsonPropertyName("disclosure_date")] public string? DisclosureDate { get; set; }
    }
}
