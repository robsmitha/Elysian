using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text.Json;
using Elysian.Application.Features.Investments;
using Elysian.Application.Interfaces;
using Elysian.Domain.Responses.Massive;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Services.Market
{
    /// <summary>
    /// Massive's REST API on the platform's key (see <see cref="MassiveTokenHandler"/>). Each call is logged with the
    /// endpoint's name, the status and the time it took, and nothing else: no symbol, no URL.
    /// </summary>
    public class MassiveClient(IHttpClientFactory httpClientFactory, ILogger<MassiveClient> logger) : IMassiveClient
    {
        public const string HttpClientName = "Massive";

        /// <summary>A grouped day is every US stock (12,714 bars, 1.4 MB on Dec 14, 2026), each with its open, high, low, close and volume</summary>
        public static readonly TimeSpan GroupedTimeout = TimeSpan.FromSeconds(60);
        public static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(15);

        /// <summary>Most records a splits or dividends page asks for</summary>
        public const int PageSize = 1000;

        /// <summary>Case-sensitive on purpose: a grouped bar's "T" (ticker) and "t" (time) are different fields</summary>
        public static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = false };

        public async Task<MassiveResult<DailyBars>> GetDailyBarsAsync(string symbol, DateOnly from, DateOnly to, CancellationToken cancellationToken)
        {
            var path = $"v2/aggs/ticker/{Uri.EscapeDataString(symbol)}/range/1/day/{from:yyyy-MM-dd}/{to:yyyy-MM-dd}?adjusted=false&sort=asc&limit=50000";
            var (outcome, body) = await GetAsync<MassiveAggregates>("range", path, CallTimeout, cancellationToken);
            if (outcome != MassiveOutcome.Ok) return new(outcome);

            var bars = new List<DailyBar>();
            var weekend = 0;
            foreach (var bar in body!.Results ?? [])
            {
                var date = BarDate(bar.Time);
                if (Bar(bar, date) is not DailyBar read) continue;
                if (!MarketTime.IsWeekday(date))
                {
                    weekend++;
                    continue;
                }
                bars.Add(read);
            }
            return MassiveResult<DailyBars>.Ok(new DailyBars([.. bars.OrderBy(b => b.Date)], weekend));
        }

        /// <summary>
        /// A range bar's trading day is the UTC date of its time: Massive sent 05:00 UTC for Dec 16, 2024 and 02:00 UTC
        /// for Dec 14, 2026 (9 PM on Dec 13 in New York), so New York's date would be a day early for the newer bars.
        /// </summary>
        public static DateOnly BarDate(long unixMilliseconds) =>
            DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(unixMilliseconds).UtcDateTime);

        /// <summary>
        /// A bar as we keep it, or null when it has no close. Volume and the trade count come as numbers that can be
        /// in exponent form or carry a fraction, so they are rounded to whole numbers; one that is negative, not a
        /// number or too big to be shares is dropped, which leaves the bar a close only.
        /// </summary>
        public static DailyBar? Bar(MassiveBar bar, DateOnly date)
        {
            if (bar.Close is not > 0) return null;
            return new DailyBar(date, bar.Close.Value, bar.Open, bar.High, bar.Low, Whole(bar.Volume, long.MaxValue / 2) is double volume ? (long)volume : null,
                bar.Vwap is > 0 ? bar.Vwap : null, Whole(bar.Trades, int.MaxValue) is double trades ? (int)trades : null);
        }

        private static double? Whole(double? value, double most) =>
            value is double v && double.IsFinite(v) && v >= 0 && v <= most ? Math.Round(v, MidpointRounding.AwayFromZero) : null;

        public async Task<MassiveResult<GroupedDay>> GetGroupedDayAsync(DateOnly date, IReadOnlySet<string> wanted, CancellationToken cancellationToken)
        {
            var path = $"v2/aggs/grouped/locale/us/market/stocks/{date:yyyy-MM-dd}?adjusted=false";
            var (outcome, body) = await GetAsync<MassiveAggregates>("grouped", path, GroupedTimeout, cancellationToken, notYetOn403: true);
            if (outcome != MassiveOutcome.Ok) return new(outcome);

            var picked = new Dictionary<string, DailyBar>(StringComparer.OrdinalIgnoreCase);
            var results = body!.Results ?? [];
            var all = new List<MarketDayBar>(results.Count);
            foreach (var bar in results)
            {
                // A ticker longer than a symbol column, or with no close, isn't something anyone can track
                if (bar.Ticker is not { Length: > 0 and <= 16 } ticker || Bar(bar, date) is not DailyBar read) continue;
                var symbol = ticker.ToUpperInvariant();
                all.Add(new MarketDayBar(symbol, read));
                if (wanted.Contains(ticker)) picked[symbol] = read;
            }
            return MassiveResult<GroupedDay>.Ok(new GroupedDay(results.Count, picked, all));
        }

        public async Task<MassiveResult<Page<CorporateSplit>>> GetSplitsAsync(IReadOnlyCollection<string> symbols, DateOnly from, string? next,
            CancellationToken cancellationToken)
        {
            var path = next ?? $"stocks/v1/splits?ticker.any_of={AnyOf(symbols)}&execution_date.gte={from:yyyy-MM-dd}&limit={PageSize}";
            var (outcome, body) = await GetAsync<MassiveSplits>("splits", path, CallTimeout, cancellationToken);
            if (outcome != MassiveOutcome.Ok) return new(outcome);

            var splits = new List<CorporateSplit>();
            foreach (var r in body!.Results ?? [])
            {
                if (r.Ticker is not { Length: > 0 } ticker || Date(r.ExecutionDate) is not DateOnly day
                    || r.SplitFrom is not > 0 || r.SplitTo is not > 0) continue;
                splits.Add(new CorporateSplit(InvestmentMath.Normalize(ticker), day, Math.Round(r.SplitTo.Value / r.SplitFrom.Value, 8), r.SplitFrom, r.SplitTo));
            }
            return MassiveResult<Page<CorporateSplit>>.Ok(new Page<CorporateSplit>(splits, body.NextUrl));
        }

        public async Task<MassiveResult<Page<CorporateDividend>>> GetDividendsAsync(IReadOnlyCollection<string> symbols, DateOnly from, string? next,
            CancellationToken cancellationToken)
        {
            var path = next ?? $"stocks/v1/dividends?ticker.any_of={AnyOf(symbols)}&ex_dividend_date.gte={from:yyyy-MM-dd}&limit={PageSize}";
            var (outcome, body) = await GetAsync<MassiveDividends>("dividends", path, CallTimeout, cancellationToken);
            if (outcome != MassiveOutcome.Ok) return new(outcome);

            var dividends = new List<CorporateDividend>();
            foreach (var r in body!.Results ?? [])
            {
                if (r.Id is not { Length: > 0 and <= 64 } id || r.Ticker is not { Length: > 0 } ticker
                    || Date(r.ExDividendDate) is not DateOnly exDate || r.CashAmount is not > 0) continue;
                dividends.Add(new CorporateDividend(id, InvestmentMath.Normalize(ticker), exDate, Date(r.PayDate), Date(r.RecordDate),
                    Date(r.DeclarationDate), r.CashAmount.Value, r.Currency is { Length: 3 } c ? c.ToUpperInvariant() : "USD", r.Frequency ?? 0,
                    r.DistributionType is { Length: > 0 and <= 20 } t ? t : "recurring"));
            }
            return MassiveResult<Page<CorporateDividend>>.Ok(new Page<CorporateDividend>(dividends, body.NextUrl));
        }

        public async Task<MassiveResult<Page<ShortInterestReport>>> GetShortInterestAsync(IReadOnlyCollection<string> symbols, DateOnly from, string? next,
            CancellationToken cancellationToken)
        {
            var path = next ?? $"stocks/v1/short-interest?ticker.any_of={AnyOf(symbols)}&settlement_date.gte={from:yyyy-MM-dd}&limit={PageSize}";
            var (outcome, body) = await GetAsync<MassiveShortInterest>("short-interest", path, CallTimeout, cancellationToken);
            if (outcome != MassiveOutcome.Ok) return new(outcome);

            var reports = new List<ShortInterestReport>();
            foreach (var r in body!.Results ?? [])
            {
                if (r.Ticker is not { Length: > 0 } ticker || Date(r.SettlementDate) is not DateOnly day || r.ShortInterest is not (>= 0 and < 1e15m)) continue;
                reports.Add(new ShortInterestReport(InvestmentMath.Normalize(ticker), day, (long)r.ShortInterest.Value,
                    r.AverageDailyVolume is > 0 and < 1e15m ? (long)r.AverageDailyVolume.Value : null,
                    r.DaysToCover is >= 0 and < 1_000_000m ? Math.Round(r.DaysToCover.Value, 2, MidpointRounding.AwayFromZero) : null));
            }
            return MassiveResult<Page<ShortInterestReport>>.Ok(new Page<ShortInterestReport>(reports, body.NextUrl));
        }

        private static string AnyOf(IReadOnlyCollection<string> symbols) => string.Join(',', symbols.Select(Uri.EscapeDataString));

        private static DateOnly? Date(string? value) =>
            DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

        private async Task<(MassiveOutcome Outcome, T? Body)> GetAsync<T>(string endpoint, string path, TimeSpan timeout,
            CancellationToken cancellationToken, bool notYetOn403 = false) where T : class
        {
            var started = Stopwatch.GetTimestamp();
            using var timeoutSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutSource.CancelAfter(timeout);
            try
            {
                var client = httpClientFactory.CreateClient(HttpClientName);
                using var response = await client.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, timeoutSource.Token);
                logger.LogInformation("Massive {Endpoint} answered {Status} in {Milliseconds} ms", endpoint, (int)response.StatusCode,
                    (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);

                switch (response.StatusCode)
                {
                    case HttpStatusCode.TooManyRequests:
                        return (MassiveOutcome.RateLimited, null);
                    case HttpStatusCode.NotFound:
                        return (MassiveOutcome.NotFound, null);
                    case HttpStatusCode.Forbidden when notYetOn403:
                        // "Attempted to request today's data before end of day" is the day not being out yet; any
                        // other refusal is about the key or the plan. The message is read, never logged.
                        var text = await response.Content.ReadAsStringAsync(timeoutSource.Token);
                        return (text.Contains("before end of day", StringComparison.OrdinalIgnoreCase)
                            || text.Contains("today's data", StringComparison.OrdinalIgnoreCase) ? MassiveOutcome.NotYet : MassiveOutcome.Refused, null);
                    case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                        return (MassiveOutcome.Refused, null);
                }
                if (!response.IsSuccessStatusCode) return (MassiveOutcome.Failed, null);

                await using var stream = await response.Content.ReadAsStreamAsync(timeoutSource.Token);
                var body = await JsonSerializer.DeserializeAsync<T>(stream, Json, timeoutSource.Token);
                return body == null ? (MassiveOutcome.Failed, null) : (MassiveOutcome.Ok, body);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("Massive {Endpoint} timed out after {Milliseconds} ms", endpoint, (int)Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return (MassiveOutcome.Failed, null);
            }
            catch (MassiveKeyException ex)
            {
                // Our own handler's refusals (no key, a key in the URL, another host): nothing will work until it's fixed
                logger.LogError("Massive {Endpoint} wasn't called: {Reason}", endpoint, ex.Message);
                return (MassiveOutcome.Refused, null);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException or NotSupportedException or InvalidOperationException)
            {
                // The type only: a message can carry the request's address, and with it a symbol
                logger.LogWarning("Massive {Endpoint} failed: {Error}", endpoint, ex.GetType().Name);
                return (MassiveOutcome.Failed, null);
            }
        }
    }
}
