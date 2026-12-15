using System.Text.Json;
using Elysian.Application.Features.Investments;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Responses.Finnhub;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Services.Market
{
    /// <summary>
    /// Market data for the pages and the close job. Answers come from MarketDataCache when they are fresh enough;
    /// only what is missing or out of date is asked of Finnhub, as far as <see cref="MarketApiLimiter"/> allows,
    /// and every answer is saved for the next request, on any instance. A price that can't be refreshed is still
    /// returned, marked as not fresh, so a page shows the last one with its time rather than nothing.
    /// </summary>
    public class MarketDataService(PlatformContext context, IFinnhubClient finnhub, MarketApiLimiter limiter, TimeProvider clock,
        ILogger<MarketDataService> logger) : IMarketData
    {
        public const string QuoteEndpoint = "quote";
        public const string MarketStatusEndpoint = "market-status";

        /// <summary>A quote is asked for again after a minute while the market is open...</summary>
        public static readonly TimeSpan QuoteFreshWhileOpen = TimeSpan.FromSeconds(60);

        /// <summary>...or two, when the page has so many symbols that a minute's refresh would use the whole limit</summary>
        public static readonly TimeSpan QuoteFreshWhileOpenMany = TimeSpan.FromSeconds(120);
        public const int ManySymbols = 30;

        /// <summary>
        /// A quote asked for while the market is closed doesn't change until it opens; the market being open is
        /// checked separately, so this only has to outlast a night or a weekend's re-asks
        /// </summary>
        public static readonly TimeSpan QuoteFreshWhileClosed = TimeSpan.FromHours(6);

        /// <summary>A symbol Finnhub doesn't have isn't asked about again for a day</summary>
        public static readonly TimeSpan UnknownSymbolFresh = TimeSpan.FromHours(24);

        public static readonly TimeSpan MarketStatusFresh = TimeSpan.FromMinutes(15);

        /// <summary>A page request stops asking after this and returns what it has, well inside the edge's 60 seconds</summary>
        public static readonly TimeSpan PageDeadline = TimeSpan.FromSeconds(15);
        public static readonly TimeSpan JobDeadline = TimeSpan.FromSeconds(50);

        private const int ConcurrentCalls = 4;

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public async Task<MarketState> GetMarketStateAsync(MarketCaller caller, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var saved = await context.MarketData.FirstOrDefaultAsync(e => e.Endpoint == MarketStatusEndpoint && e.Key == "US", cancellationToken);
            if (saved != null && saved.FreshUntil > now && Read<FinnhubMarketStatus>(saved) is { } fresh)
            {
                return State(fresh, now);
            }

            if (await limiter.TakeAsync(1, caller, cancellationToken) == 1)
            {
                var result = await finnhub.GetMarketStatusAsync(cancellationToken);
                await NoteLimitAsync(result.Outcome, result.RetryAfter, result.RemainingThisMinute, cancellationToken);
                if (result is { Outcome: FinnhubOutcome.Ok, Value: { } status })
                {
                    Save(saved, MarketStatusEndpoint, "US", status, now, now + MarketStatusFresh);
                    await SaveQuietlyAsync(cancellationToken);
                    return State(status, now);
                }
            }

            // The session may have changed since an old answer, so the clock is a better guess than it
            return new MarketState(MarketTime.LooksOpen(now), Session: null, Holiday: null, MarketTime.NewYorkDate(now), FromProvider: false);
        }

        public async Task<QuoteBatch> GetQuotesAsync(IReadOnlyCollection<string> symbols, MarketState market, MarketCaller caller,
            CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var wanted = symbols.Select(s => s.Trim().ToUpperInvariant()).Where(s => s.Length > 0).Distinct().ToList();
            var saved = await context.MarketData
                .Where(e => e.Endpoint == QuoteEndpoint && wanted.Contains(e.Key))
                .ToDictionaryAsync(e => e.Key, cancellationToken);

            var freshFor = wanted.Count > ManySymbols ? QuoteFreshWhileOpenMany : QuoteFreshWhileOpen;
            bool IsFresh(MarketDataEntry entry) =>
                Read<FinnhubQuote>(entry)?.IsUnknown == true ? entry.FreshUntil > now
                : market.IsOpen ? entry.FetchedAt > now - freshFor
                : entry.FreshUntil > now;

            // Missing first, then the oldest, so a limit that cuts the list short still spreads refreshes around
            var stale = wanted.Where(s => !saved.TryGetValue(s, out var entry) || !IsFresh(entry))
                .OrderBy(s => saved.TryGetValue(s, out var entry) ? entry.FetchedAt : DateTimeOffset.MinValue)
                .ToList();

            var granted = await limiter.TakeAsync(stale.Count, caller, cancellationToken);
            var asked = stale.Take(granted).ToList();
            var answers = await FetchAsync(asked, caller, cancellationToken);

            var failed = false;
            TimeSpan? blockFor = null;
            int? remaining = null;
            var fetched = new HashSet<string>();
            foreach (var (symbol, result) in answers)
            {
                if (result.RemainingThisMinute is int left) remaining = Math.Min(remaining ?? left, left);
                switch (result)
                {
                    case { Outcome: FinnhubOutcome.Ok, Value: { } quote }:
                        var freshUntil = quote.IsUnknown ? now + UnknownSymbolFresh
                            : market.IsOpen ? now + freshFor
                            : now + QuoteFreshWhileClosed;
                        Save(saved.GetValueOrDefault(symbol), QuoteEndpoint, symbol, quote, now, freshUntil, added => saved[symbol] = added);
                        fetched.Add(symbol);
                        break;
                    case { Outcome: FinnhubOutcome.RateLimited }:
                        blockFor = result.RetryAfter ?? TimeSpan.FromMinutes(1);
                        break;
                    default:
                        failed = true;
                        break;
                }
            }
            await SaveQuietlyAsync(cancellationToken);
            if (blockFor is { } wait)
            {
                await limiter.BlockAsync(wait, cancellationToken);
            }
            else if (remaining == 0)
            {
                await limiter.BlockAsync(TimeSpan.FromMinutes(1), cancellationToken);
            }

            var quotes = new Dictionary<string, MarketQuote>();
            var unknown = new HashSet<string>();
            foreach (var symbol in wanted)
            {
                if (!saved.TryGetValue(symbol, out var entry) || Read<FinnhubQuote>(entry) is not { } quote) continue;
                if (quote.IsUnknown)
                {
                    unknown.Add(symbol);
                    continue;
                }
                if (quote.Current is not decimal price || price <= 0) continue;
                var isFresh = fetched.Contains(symbol) || (!stale.Contains(symbol));
                quotes[symbol] = new MarketQuote(symbol, price, quote.PreviousClose ?? 0, quote.High, quote.Low,
                    MarketTime.FromUnixSeconds(quote.Time), entry.FetchedAt, isFresh);
            }

            // Not asked for because of the limit, or asked and lost to a 429 or timeout
            var waiting = stale.Where(s => !fetched.Contains(s)).ToHashSet();
            TimeSpan? retryAfter = waiting.Count == 0 ? null
                : blockFor ?? await limiter.TimeUntilRoomAsync(caller, cancellationToken);
            return new QuoteBatch(quotes, unknown, waiting, failed, retryAfter);
        }

        private async Task<List<(string Symbol, FinnhubResult<FinnhubQuote> Result)>> FetchAsync(List<string> symbols, MarketCaller caller,
            CancellationToken cancellationToken)
        {
            if (symbols.Count == 0) return [];
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(caller == MarketCaller.Page ? PageDeadline : JobDeadline);
            using var gate = new SemaphoreSlim(ConcurrentCalls);

            var tasks = symbols.Select(async symbol =>
            {
                try
                {
                    await gate.WaitAsync(deadline.Token);
                    try
                    {
                        return (symbol, await finnhub.GetQuoteAsync(symbol, deadline.Token));
                    }
                    finally
                    {
                        gate.Release();
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return (symbol, new FinnhubResult<FinnhubQuote>(FinnhubOutcome.Failed));
                }
            });
            return [.. await Task.WhenAll(tasks)];
        }

        private async Task NoteLimitAsync(FinnhubOutcome outcome, TimeSpan? retryAfter, int? remaining, CancellationToken cancellationToken)
        {
            if (outcome == FinnhubOutcome.RateLimited)
            {
                await limiter.BlockAsync(retryAfter ?? TimeSpan.FromMinutes(1), cancellationToken);
            }
            else if (remaining == 0)
            {
                await limiter.BlockAsync(TimeSpan.FromMinutes(1), cancellationToken);
            }
        }

        private static MarketState State(FinnhubMarketStatus status, DateTimeOffset now) =>
            new(status.IsOpen, status.Session, string.IsNullOrWhiteSpace(status.Holiday) ? null : status.Holiday,
                MarketTime.NewYorkDate(now), FromProvider: true);

        private void Save<T>(MarketDataEntry? entry, string endpoint, string key, T value, DateTimeOffset now, DateTimeOffset freshUntil,
            Action<MarketDataEntry>? added = null)
        {
            var json = JsonSerializer.Serialize(value, Json);
            if (entry == null)
            {
                entry = new MarketDataEntry { Endpoint = endpoint, Key = key };
                context.MarketData.Add(entry);
                added?.Invoke(entry);
            }
            entry.Json = json;
            entry.FetchedAt = now;
            entry.FreshUntil = freshUntil;
        }

        /// <summary>
        /// Two instances can fetch the same symbol at once and both insert it. The loser's answer is just as good,
        /// so a conflict is let go rather than failing the page.
        /// </summary>
        private async Task SaveQuietlyAsync(CancellationToken cancellationToken)
        {
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                logger.LogInformation("Market data was saved by another request at the same time; keeping theirs.");
                foreach (var entry in context.ChangeTracker.Entries<MarketDataEntry>().ToList())
                {
                    entry.State = EntityState.Detached;
                }
            }
        }

        private static T? Read<T>(MarketDataEntry entry) where T : class
        {
            try
            {
                return JsonSerializer.Deserialize<T>(entry.Json, Json);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
