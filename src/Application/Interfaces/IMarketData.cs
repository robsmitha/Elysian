using Elysian.Domain.Responses.Finnhub;

namespace Elysian.Application.Interfaces
{
    /// <summary>How a call to the market data provider went</summary>
    public enum FinnhubOutcome
    {
        Ok,

        /// <summary>429: over the plan's limit. Nobody should call again until <see cref="FinnhubResult{T}.RetryAfter"/>.</summary>
        RateLimited,

        /// <summary>401 or 403: the key is wrong, or the endpoint isn't on the plan</summary>
        Refused,

        /// <summary>A timeout, a 5xx, or an answer that couldn't be read</summary>
        Failed
    }

    public record FinnhubResult<T>(FinnhubOutcome Outcome, T? Value = null, TimeSpan? RetryAfter = null, int? RemainingThisMinute = null)
        where T : class
    {
        public static FinnhubResult<T> Ok(T value, int? remaining = null) => new(FinnhubOutcome.Ok, value, RemainingThisMinute: remaining);
    }

    /// <summary>
    /// Finnhub's API, one call per method. Implementations send the key in a header, never the URL, and log no
    /// symbol. Nothing here caches or limits: <see cref="IMarketData"/> does that.
    /// </summary>
    public interface IFinnhubClient
    {
        Task<FinnhubResult<FinnhubQuote>> GetQuoteAsync(string symbol, CancellationToken cancellationToken);

        Task<FinnhubResult<FinnhubMarketStatus>> GetMarketStatusAsync(CancellationToken cancellationToken);
    }

    /// <summary>
    /// Who is asking for market data. A page gets the whole rate limit; a job only takes calls while a page would
    /// still have room, so someone looking at the page is never kept waiting by it.
    /// </summary>
    public enum MarketCaller
    {
        Page,
        Job
    }

    /// <summary>Whether the US market is open, and the New York trading day it is</summary>
    /// <param name="Session">The provider's session: "pre-market", "regular", "post-market", "overnight", or null</param>
    /// <param name="Holiday">The holiday the market is closed for today, if any</param>
    /// <param name="FromProvider">False when the provider couldn't be asked and this was worked out from the clock</param>
    public record MarketState(bool IsOpen, string? Session, string? Holiday, DateOnly NewYorkDate, bool FromProvider);

    /// <param name="QuotedAt">When the price is from (the provider's own time)</param>
    /// <param name="FetchedAt">When it was asked for</param>
    /// <param name="IsFresh">False when this is the last price saved, because a newer one couldn't be had</param>
    public record MarketQuote(string Symbol, decimal Price, decimal PreviousClose, decimal? High, decimal? Low,
        DateTimeOffset QuotedAt, DateTimeOffset FetchedAt, bool IsFresh)
    {
        /// <summary>Today's change in percent, from the price and the previous close</summary>
        public decimal? ChangePercent => PreviousClose == 0 ? null : (Price - PreviousClose) / PreviousClose * 100m;
    }

    /// <param name="Quotes">A price for each symbol that has one, fresh or the last one saved</param>
    /// <param name="Unknown">Symbols the provider doesn't have</param>
    /// <param name="Waiting">Symbols whose fresh price couldn't be asked for yet, because of the rate limit</param>
    /// <param name="ProviderFailed">The provider was asked and didn't answer properly</param>
    /// <param name="RetryAfter">When asking again should get the waiting ones</param>
    public record QuoteBatch(IReadOnlyDictionary<string, MarketQuote> Quotes, IReadOnlySet<string> Unknown,
        IReadOnlySet<string> Waiting, bool ProviderFailed, TimeSpan? RetryAfter);

    /// <summary>
    /// Market data, saved and shared by every instance of the host, asking the provider only for what is missing
    /// or out of date and never more often than the plan's rate limit allows.
    /// </summary>
    public interface IMarketData
    {
        Task<MarketState> GetMarketStateAsync(MarketCaller caller, CancellationToken cancellationToken);

        Task<QuoteBatch> GetQuotesAsync(IReadOnlyCollection<string> symbols, MarketState market, MarketCaller caller,
            CancellationToken cancellationToken);
    }

    /// <summary>How a job waits for the rate limit to free up; a test replaces it so nothing really waits</summary>
    public class MarketJobPacing
    {
        public virtual Task WaitAsync(TimeSpan wait, CancellationToken cancellationToken) => Task.Delay(wait, cancellationToken);
    }
}
