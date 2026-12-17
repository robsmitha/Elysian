using System.Globalization;
using System.Text.Json;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Responses.Finnhub;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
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
        ILogger<MarketDataService> logger, IMemoryCache? memoryCache = null) : IMarketData
    {
        public const string QuoteEndpoint = "quote";
        public const string MarketStatusEndpoint = "market-status";
        public const string MetricEndpoint = "metric";
        public const string CalendarEndpoint = "calendar";

        /// <summary>The 52-week range and returns are to the last close, so a day's answer holds; the close job refreshes them</summary>
        public static readonly TimeSpan MetricFresh = TimeSpan.FromHours(24);
        public static readonly TimeSpan CalendarFresh = TimeSpan.FromHours(24);
        public const int CalendarDaysBack = 7;
        public const int CalendarDaysAhead = 90;

        public const string ProfileEndpoint = "profile";
        public const string EpsEndpoint = "eps";
        public const string RatingsEndpoint = "ratings";
        public const string InsidersEndpoint = "insiders";
        public const string NewsEndpoint = "news";

        public static readonly TimeSpan ProfileFresh = TimeSpan.FromDays(30);
        public const string PeersEndpoint = "peers";
        public static readonly TimeSpan PeersFresh = TimeSpan.FromDays(7);
        public static readonly TimeSpan EpsFresh = TimeSpan.FromHours(24);
        public static readonly TimeSpan RatingsFresh = TimeSpan.FromDays(7);
        public static readonly TimeSpan InsidersFresh = TimeSpan.FromHours(12);
        public const int InsiderDaysBack = 90;
        public static readonly TimeSpan NewsFreshWhileOpen = TimeSpan.FromMinutes(30);
        public static readonly TimeSpan NewsFreshWhileClosed = TimeSpan.FromHours(2);
        public const int NewsDaysBack = 3;

        /// <summary>Headlines kept per symbol, newest first: a busy stock has hundreds in 3 days</summary>
        public const int NewsPerSymbol = 30;

        /// <summary>A metric saved before key numbers were kept has none of their fields; seen by this one</summary>
        private const string KeyNumbersMarker = "\"peTTM\"";


        /// <summary>Searches are kept in memory only: what someone typed isn't saved anywhere</summary>
        public static readonly TimeSpan SearchFresh = TimeSpan.FromDays(1);
        public const int SearchResults = 10;

        private readonly IMemoryCache memory = memoryCache ?? new MemoryCache(new MemoryCacheOptions());

        /// <summary>When this request first asked for data, for its one deadline (this service is per request)</summary>
        private DateTimeOffset? pageStarted;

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
        private static readonly TimeSpan NewRequestAfter = TimeSpan.FromSeconds(60);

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

            var (stale, fetched, failed, retryAfter) = await RefreshAsync<FinnhubQuote, FinnhubQuote>(QuoteEndpoint, wanted, saved, IsFresh,
                (symbol, token) => finnhub.GetQuoteAsync(symbol, token),
                quote => quote,
                quote => quote.IsUnknown ? now + UnknownSymbolFresh : market.IsOpen ? now + freshFor : now + QuoteFreshWhileClosed,
                caller, cancellationToken);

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
            return new QuoteBatch(quotes, unknown, waiting, failed, waiting.Count == 0 ? null : retryAfter);
        }

        public async Task<DataBatch<MarketMetric>> GetMetricsAsync(IReadOnlyCollection<string> symbols, MarketCaller caller,
            CancellationToken cancellationToken, TimeSpan? freshFor = null, bool withKeyNumbers = false)
        {
            var now = clock.GetUtcNow();
            var wanted = Normalize(symbols);
            var saved = await context.MarketData.Where(e => e.Endpoint == MetricEndpoint && wanted.Contains(e.Key)).ToDictionaryAsync(e => e.Key, cancellationToken);
            var fresh = freshFor ?? MetricFresh;

            var (stale, fetched, failed, retryAfter) = await RefreshAsync<FinnhubMetricResponse, FinnhubMetric>(MetricEndpoint, wanted, saved,
                // A stock page needs the key numbers, which a metric saved before they were kept doesn't have
                entry => entry.FetchedAt > now - fresh && !(withKeyNumbers && !entry.Json.Contains(KeyNumbersMarker, StringComparison.Ordinal)),
                (symbol, token) => finnhub.GetMetricAsync(symbol, token),
                response => response.Metric ?? new FinnhubMetric(),
                _ => now + MetricFresh,
                caller, cancellationToken);

            var values = new Dictionary<string, MarketMetric>();
            foreach (var symbol in wanted)
            {
                if (saved.TryGetValue(symbol, out var entry) && Read<FinnhubMetric>(entry) is { } metric) values[symbol] = ToMetric(metric);
            }
            var waiting = stale.Where(s => !fetched.Contains(s)).ToHashSet();
            return new DataBatch<MarketMetric>(values, waiting, waiting.Count == 0 ? null : retryAfter, failed, fetched.Count);
        }

        public async Task<DataBatch<IReadOnlyList<EarningsDate>>> GetEarningsAsync(IReadOnlyCollection<string> symbols, DateOnly today,
            MarketCaller caller, CancellationToken cancellationToken, TimeSpan? freshFor = null)
        {
            var now = clock.GetUtcNow();
            var wanted = Normalize(symbols);
            var saved = await context.MarketData.Where(e => e.Endpoint == CalendarEndpoint && wanted.Contains(e.Key)).ToDictionaryAsync(e => e.Key, cancellationToken);
            var fresh = freshFor ?? CalendarFresh;

            var (stale, fetched, failed, retryAfter) = await RefreshAsync<FinnhubEarningsCalendar, FinnhubEarningsCalendar>(CalendarEndpoint, wanted, saved,
                entry => entry.FetchedAt > now - fresh,
                (symbol, token) => finnhub.GetEarningsCalendarAsync(symbol, today.AddDays(-CalendarDaysBack), today.AddDays(CalendarDaysAhead), token),
                calendar => calendar,
                _ => now + CalendarFresh,
                caller, cancellationToken);

            var values = new Dictionary<string, IReadOnlyList<EarningsDate>>();
            foreach (var symbol in wanted)
            {
                if (!saved.TryGetValue(symbol, out var entry) || Read<FinnhubEarningsCalendar>(entry) is not { } calendar) continue;
                values[symbol] = [.. calendar.EarningsCalendar
                    .Where(e => e.Symbol == null || string.Equals(e.Symbol, symbol, StringComparison.OrdinalIgnoreCase))
                    .Select(e => DateOnly.TryParseExact(e.Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
                        ? new EarningsDate(date, Hour(e.Hour), e.EpsEstimate, e.EpsActual, Positive(e.RevenueEstimate), Positive(e.RevenueActual)) : null)
                    .OfType<EarningsDate>()
                    .OrderBy(e => e.Date)];
            }
            var waiting = stale.Where(s => !fetched.Contains(s)).ToHashSet();
            return new DataBatch<IReadOnlyList<EarningsDate>>(values, waiting, waiting.Count == 0 ? null : retryAfter, failed, fetched.Count);
        }

        /// <summary>A revenue figure is dollars above zero; Finnhub's 0 means it isn't known</summary>
        private static decimal? Positive(decimal? value) => value > 0 ? value : null;

        public async Task<SymbolSearch> SearchAsync(string query, CancellationToken cancellationToken)
        {
            var text = query.Trim();
            var key = "finnhub-search:" + text.ToUpperInvariant();
            if (memory.TryGetValue(key, out List<SymbolMatch>? cached) && cached != null) return new SymbolSearch(cached, null, false);

            if (await limiter.TakeAsync(1, MarketCaller.Page, cancellationToken) != 1)
            {
                return new SymbolSearch([], await limiter.TimeUntilRoomAsync(MarketCaller.Page, cancellationToken), false);
            }
            var result = await finnhub.SearchAsync(text, cancellationToken);
            await NoteLimitAsync(result.Outcome, result.RetryAfter, result.RemainingThisMinute, cancellationToken);
            switch (result)
            {
                case { Outcome: FinnhubOutcome.Ok, Value: { } found }:
                    var matches = Matches(found);
                    memory.Set(key, matches, SearchFresh);
                    return new SymbolSearch(matches, null, false);
                case { Outcome: FinnhubOutcome.RateLimited }:
                    return new SymbolSearch([], result.RetryAfter ?? TimeSpan.FromMinutes(1), false);
                default:
                    return new SymbolSearch([], null, true);
            }
        }

        public Task<DataBatch<CompanyProfile>> GetProfilesAsync(IReadOnlyCollection<string> symbols, MarketCaller caller,
            CancellationToken cancellationToken) =>
            BatchAsync<FinnhubProfile, FinnhubProfile, CompanyProfile>(ProfileEndpoint, symbols, ProfileFresh,
                (symbol, token) => finnhub.GetProfileAsync(symbol, token),
                profile => profile,
                (_, p) => new CompanyProfile(Text(p.Name), Text(p.Exchange), Text(p.Industry)),
                caller, cancellationToken);

        /// <summary>Peers shown for a company: Finnhub's grouping, at most this many</summary>
        public const int MaxPeers = 5;

        public Task<DataBatch<IReadOnlyList<string>>> GetPeersAsync(IReadOnlyCollection<string> symbols, MarketCaller caller,
            CancellationToken cancellationToken) =>
            BatchAsync<List<string>, List<string>, IReadOnlyList<string>>(PeersEndpoint, symbols, PeersFresh,
                (symbol, token) => finnhub.GetPeersAsync(symbol, token),
                peers => peers,
                (symbol, peers) => [.. peers.Where(p => p != null).Select(InvestmentMath.Normalize)
                    .Where(p => InvestmentMath.IsSymbol(p) && p != symbol).Distinct().Take(MaxPeers)],
                caller, cancellationToken);

        public Task<DataBatch<IReadOnlyList<EpsQuarter>>> GetEpsAsync(IReadOnlyCollection<string> symbols, MarketCaller caller,
            CancellationToken cancellationToken) =>
            BatchAsync<List<FinnhubEpsQuarter>, List<FinnhubEpsQuarter>, IReadOnlyList<EpsQuarter>>(EpsEndpoint, symbols, EpsFresh,
                (symbol, token) => finnhub.GetEpsAsync(symbol, token),
                quarters => quarters,
                (_, quarters) => [.. quarters
                    .Select(q => Date(q.Period) is DateOnly period ? new EpsQuarter(period, q.Estimate, q.Actual, q.SurprisePercent) : null)
                    .OfType<EpsQuarter>()
                    .OrderByDescending(q => q.Period)
                    .Take(4)],
                caller, cancellationToken);

        public Task<DataBatch<IReadOnlyList<AnalystRatings>>> GetRatingsAsync(IReadOnlyCollection<string> symbols, MarketCaller caller,
            CancellationToken cancellationToken) =>
            BatchAsync<List<FinnhubRecommendation>, List<FinnhubRecommendation>, IReadOnlyList<AnalystRatings>>(RatingsEndpoint, symbols, RatingsFresh,
                (symbol, token) => finnhub.GetRecommendationsAsync(symbol, token),
                months => months,
                (_, months) => [.. months
                    .Select(m => Date(m.Period) is DateOnly period ? new AnalystRatings(period, m.StrongBuy, m.Buy, m.Hold, m.Sell, m.StrongSell) : null)
                    .OfType<AnalystRatings>()
                    .OrderByDescending(m => m.Period)],
                caller, cancellationToken);

        public Task<DataBatch<IReadOnlyList<InsiderTrade>>> GetInsiderTradesAsync(IReadOnlyCollection<string> symbols, DateOnly today,
            MarketCaller caller, CancellationToken cancellationToken, TimeSpan? freshFor = null) =>
            BatchAsync<FinnhubInsiderTransactions, List<FinnhubInsiderTrade>, IReadOnlyList<InsiderTrade>>(InsidersEndpoint, symbols,
                Shorter(InsidersFresh, freshFor),
                (symbol, token) => finnhub.GetInsiderTradesAsync(symbol, today.AddDays(-InsiderDaysBack), today, token),
                response => response.Data,
                (_, trades) => [.. trades
                    .Select(t => Date(t.TransactionDate) is DateOnly date && t.Change is decimal change && !string.IsNullOrWhiteSpace(t.Name)
                        ? new InsiderTrade(t.Name.Trim(), change, date, Text(t.TransactionCode)?.ToUpperInvariant(), t.TransactionPrice is > 0 ? t.TransactionPrice : null,
                            t.IsDerivative == true, t.Share is >= 0 ? t.Share : null, Date(t.FilingDate))
                        : null)
                    .OfType<InsiderTrade>()
                    .OrderByDescending(t => t.Date)],
                caller, cancellationToken);

        public Task<DataBatch<IReadOnlyList<NewsHeadline>>> GetNewsAsync(IReadOnlyCollection<string> symbols, DateOnly today, bool marketOpen,
            MarketCaller caller, CancellationToken cancellationToken, TimeSpan? freshFor = null)
        {
            var fresh = Shorter(marketOpen ? NewsFreshWhileOpen : NewsFreshWhileClosed, freshFor);
            // Trimmed before saving: the headline, where it's from, when, its link and its symbols, and nothing else
            return BatchAsync<List<FinnhubNewsItem>, List<FinnhubNewsItem>, IReadOnlyList<NewsHeadline>>(NewsEndpoint, symbols, fresh,
                (symbol, token) => finnhub.GetCompanyNewsAsync(symbol, today.AddDays(-NewsDaysBack), today, token),
                items => [.. items
                    .Where(n => n.Id != 0 && !string.IsNullOrWhiteSpace(n.Headline) && SafeLink(n.Url) != null)
                    .OrderByDescending(n => n.Datetime)
                    .Take(NewsPerSymbol)
                    .Select(n => new FinnhubNewsItem { Id = n.Id, Datetime = n.Datetime, Headline = n.Headline!.Trim(), Source = Text(n.Source),
                        Url = SafeLink(n.Url), Related = n.Related })],
                (_, items) => [.. items
                    .Where(n => SafeLink(n.Url) != null && !string.IsNullOrWhiteSpace(n.Headline))
                    .Select(n => new NewsHeadline(n.Id, n.Headline!, n.Source ?? "", MarketTime.FromUnixSeconds(n.Datetime), n.Url!,
                        [.. (n.Related ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                            .Select(s => s.ToUpperInvariant()).Where(InvestmentMath.IsSymbol).Distinct()]))
                    .OrderByDescending(n => n.At)],
                caller, cancellationToken);
        }

        public async Task<PriceHistory> GetClosesAsync(string symbol, DateOnly from, CancellationToken cancellationToken)
        {
            var wanted = InvestmentMath.Normalize(symbol);
            var closes = await context.MarketCloses.AsNoTracking().Where(c => c.Symbol == wanted && c.TradingDate >= from)
                .OrderBy(c => c.TradingDate).Select(c => new SavedClose(c.TradingDate, c.Close, c.Source)).ToListAsync(cancellationToken);
            var splits = await context.MarketSplits.AsNoTracking().Where(s => s.Symbol == wanted && s.EffectiveDate >= from)
                .OrderBy(s => s.EffectiveDate).Select(s => new SplitFound(s.EffectiveDate, s.Factor)).ToListAsync(cancellationToken);
            return new PriceHistory(closes, splits);
        }

        /// <summary>
        /// One kind of saved answer for many symbols: what is saved, refreshed where it is older than
        /// <paramref name="fresh"/> as far as the limit allows, read into what the pages use
        /// </summary>
        private async Task<DataBatch<TOut>> BatchAsync<TResponse, TSaved, TOut>(string endpoint, IReadOnlyCollection<string> symbols, TimeSpan fresh,
            Func<string, CancellationToken, Task<FinnhubResult<TResponse>>> fetch, Func<TResponse, TSaved> toSave, Func<string, TSaved, TOut> read,
            MarketCaller caller, CancellationToken cancellationToken, Func<MarketDataEntry, bool>? alsoStale = null)
            where TResponse : class
            where TSaved : class
        {
            var now = clock.GetUtcNow();
            var wanted = Normalize(symbols);
            var saved = await context.MarketData.Where(e => e.Endpoint == endpoint && wanted.Contains(e.Key)).ToDictionaryAsync(e => e.Key, cancellationToken);

            var (stale, fetched, failed, retryAfter) = await RefreshAsync(endpoint, wanted, saved,
                entry => entry.FetchedAt > now - fresh && alsoStale?.Invoke(entry) != true,
                fetch, toSave, _ => now + fresh, caller, cancellationToken);

            var values = new Dictionary<string, TOut>();
            foreach (var symbol in wanted)
            {
                if (saved.TryGetValue(symbol, out var entry) && Read<TSaved>(entry) is { } value) values[symbol] = read(symbol, value);
            }
            var waiting = stale.Where(s => !fetched.Contains(s)).ToHashSet();
            return new DataBatch<TOut>(values, waiting, waiting.Count == 0 ? null : retryAfter, failed, fetched.Count);
        }

        /// <summary>A job's own freshness, which may only ask for newer than the usual, never older</summary>
        private static TimeSpan Shorter(TimeSpan usual, TimeSpan? asked) => asked is TimeSpan wanted && wanted < usual ? wanted : usual;

        /// <summary>A link that is safe to open: http or https only, so a javascript: or data: link never reaches a page</summary>
        public static string? SafeLink(string? url) =>
            Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == Uri.UriSchemeHttp)
                ? uri.AbsoluteUri : null;

        private static string? Text(string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

        private sealed record SavedAnnouncement(DateOnly D, decimal F, decimal? From, decimal? To);

        public async Task<IReadOnlyDictionary<string, IReadOnlyList<CorporateSplit>>> GetAnnouncedSplitsAsync(IReadOnlyCollection<string> symbols,
            DateOnly from, CancellationToken cancellationToken)
        {
            var wanted = Normalize(symbols);
            var entries = await context.MarketData.AsNoTracking()
                .Where(e => e.Endpoint == MarketHistoryService.AnnouncedSplitsEndpoint && wanted.Contains(e.Key)).ToListAsync(cancellationToken);
            var found = new Dictionary<string, IReadOnlyList<CorporateSplit>>(StringComparer.Ordinal);
            foreach (var entry in entries)
            {
                if (Read<List<SavedAnnouncement>>(entry) is not { } saved) continue;
                var coming = saved.Where(s => s.D >= from).Select(s => new CorporateSplit(entry.Key, s.D, s.F, s.From, s.To)).ToList();
                if (coming.Count > 0) found[entry.Key] = coming;
            }
            return found;
        }

        public async Task<IReadOnlySet<string>> SplitOnAsync(IReadOnlyCollection<string> symbols, DateOnly day, CancellationToken cancellationToken)
        {
            var wanted = Normalize(symbols);
            var split = await context.MarketSplits.AsNoTracking().Where(s => s.EffectiveDate == day && wanted.Contains(s.Symbol))
                .Select(s => s.Symbol).ToListAsync(cancellationToken);
            return split.ToHashSet();
        }

        /// <summary>
        /// Asks the provider for what is missing or out of date, as far as the rate limit allows, and saves every
        /// answer in <paramref name="saved"/>. Missing first, then the oldest, so a limit that cuts the list short
        /// still spreads refreshes around.
        /// </summary>
        /// <returns>What was stale, what was fetched, whether the provider failed, and when to try the rest</returns>
        private async Task<(List<string> Stale, HashSet<string> Fetched, bool Failed, TimeSpan? RetryAfter)> RefreshAsync<TResponse, TSaved>(
            string endpoint, List<string> wanted, Dictionary<string, MarketDataEntry> saved, Func<MarketDataEntry, bool> isFresh,
            Func<string, CancellationToken, Task<FinnhubResult<TResponse>>> fetch, Func<TResponse, TSaved> toSave,
            Func<TResponse, DateTimeOffset> freshUntil, MarketCaller caller, CancellationToken cancellationToken)
            where TResponse : class
        {
            var now = clock.GetUtcNow();
            var stale = wanted.Where(s => !saved.TryGetValue(s, out var entry) || !isFresh(entry))
                .OrderBy(s => saved.TryGetValue(s, out var entry) ? entry.FetchedAt : DateTimeOffset.MinValue)
                .ToList();
            if (stale.Count == 0) return (stale, [], false, null);

            var timeLeft = TimeLeft(caller, now);
            var granted = timeLeft > TimeSpan.Zero ? await limiter.TakeAsync(stale.Count, caller, cancellationToken) : 0;
            var answers = await FetchAsync(stale.Take(granted).ToList(), fetch, timeLeft, cancellationToken);

            var failed = false;
            TimeSpan? blockFor = null;
            int? remaining = null;
            var fetched = new HashSet<string>();
            foreach (var (symbol, result) in answers)
            {
                if (result.RemainingThisMinute is int left) remaining = Math.Min(remaining ?? left, left);
                switch (result)
                {
                    case { Outcome: FinnhubOutcome.Ok, Value: { } value }:
                        Save(saved.GetValueOrDefault(symbol), endpoint, symbol, toSave(value), now, freshUntil(value), added => saved[symbol] = added);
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

            TimeSpan? retryAfter = fetched.Count == stale.Count ? null
                : blockFor ?? await limiter.TimeUntilRoomAsync(caller, cancellationToken);
            return (stale, fetched, failed, retryAfter);
        }

        /// <summary>
        /// A page request has one deadline for everything it asks, however many kinds of data it needs, so it
        /// always answers well inside the edge's 60 seconds. A job's passes each get their own.
        /// </summary>
        private TimeSpan TimeLeft(MarketCaller caller, DateTimeOffset now)
        {
            if (caller == MarketCaller.Job) return JobDeadline;
            // A request never runs past the edge's minute, so a longer gap is a new request on a reused service
            if (pageStarted == null || now - pageStarted.Value > NewRequestAfter) pageStarted = now;
            return PageDeadline - (now - pageStarted.Value);
        }

        private async Task<List<(string Symbol, FinnhubResult<T> Result)>> FetchAsync<T>(List<string> symbols,
            Func<string, CancellationToken, Task<FinnhubResult<T>>> fetch, TimeSpan timeLeft, CancellationToken cancellationToken)
            where T : class
        {
            if (symbols.Count == 0) return [];
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(timeLeft);
            using var gate = new SemaphoreSlim(ConcurrentCalls);

            var tasks = symbols.Select(async symbol =>
            {
                try
                {
                    await gate.WaitAsync(deadline.Token);
                    try
                    {
                        return (symbol, await fetch(symbol, deadline.Token));
                    }
                    finally
                    {
                        gate.Release();
                    }
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    return (symbol, new FinnhubResult<T>(FinnhubOutcome.Failed));
                }
            });
            return [.. await Task.WhenAll(tasks)];
        }

        private static List<string> Normalize(IEnumerable<string> symbols) =>
            [.. symbols.Select(s => s.Trim().ToUpperInvariant()).Where(s => s.Length > 0).Distinct()];

        private static MarketMetric ToMetric(FinnhubMetric m) =>
            new(m.High52, m.Low52, Date(m.High52Date), Date(m.Low52Date), m.Return52Weeks, m.ReturnYearToDate, m.Return5Days,
                m.Return13Weeks, m.Return26Weeks,
                new KeyNumbers(m.MarketCapitalization, m.PeTtm, m.DividendYield, m.Beta, m.GrossMargin, m.OperatingMargin, m.ProfitMargin,
                    m.ReturnOnEquity, m.DebtToEquity, m.CurrentRatio));

        private static DateOnly? Date(string? text) =>
            DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null;

        private static string? Hour(string? hour) => hour?.Trim().ToLowerInvariant() switch
        {
            "bmo" => EarningsHours.BeforeOpen,
            "amc" => EarningsHours.AfterClose,
            _ => null
        };

        /// <summary>
        /// US-listed stocks and funds only: no foreign listing (a suffix such as .MX or .TO, while BRK.B's one
        /// letter is a share class), and only symbols the pages accept
        /// </summary>
        public static List<SymbolMatch> Matches(FinnhubSearch search) =>
            [.. search.Result
                .Select(r => (Symbol: (r.Symbol ?? r.DisplaySymbol ?? "").Trim().ToUpperInvariant(), Name: r.Description?.Trim(), Kind: SearchKind(r.Type)))
                .Where(r => r.Kind != null && InvestmentMath.IsSymbol(r.Symbol) && !ForeignListing(r.Symbol))
                .DistinctBy(r => r.Symbol)
                .Take(SearchResults)
                .Select(r => new SymbolMatch(r.Symbol, string.IsNullOrWhiteSpace(r.Name) ? r.Symbol : r.Name, r.Kind!))];

        private static bool ForeignListing(string symbol)
        {
            var dot = symbol.IndexOf('.');
            return dot >= 0 && symbol.Length - dot - 1 >= 2;
        }

        /// <summary>Common stock, depositary receipts and REITs trade as stocks; ETP is Finnhub's word for an ETF</summary>
        private static string? SearchKind(string? type) => type?.Trim() switch
        {
            "Common Stock" or "ADR" or "REIT" => HoldingKinds.Stock,
            "ETP" => HoldingKinds.Fund,
            _ => null
        };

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
