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

        /// <summary>/stock/metric?metric=all: the 52-week range and returns</summary>
        Task<FinnhubResult<FinnhubMetricResponse>> GetMetricAsync(string symbol, CancellationToken cancellationToken);

        /// <summary>/calendar/earnings for one symbol, from and to inclusive</summary>
        Task<FinnhubResult<FinnhubEarningsCalendar>> GetEarningsCalendarAsync(string symbol, DateOnly from, DateOnly to, CancellationToken cancellationToken);

        /// <summary>/search on US exchanges</summary>
        Task<FinnhubResult<FinnhubSearch>> SearchAsync(string query, CancellationToken cancellationToken);

        /// <summary>/stock/profile2: name, exchange and industry. Empty for a fund on the free plan.</summary>
        Task<FinnhubResult<FinnhubProfile>> GetProfileAsync(string symbol, CancellationToken cancellationToken);

        /// <summary>/stock/earnings: the last four quarters' EPS against what was expected</summary>
        Task<FinnhubResult<List<FinnhubEpsQuarter>>> GetEpsAsync(string symbol, CancellationToken cancellationToken);

        /// <summary>/stock/recommendation: analysts' counts by month, newest first</summary>
        Task<FinnhubResult<List<FinnhubRecommendation>>> GetRecommendationsAsync(string symbol, CancellationToken cancellationToken);

        /// <summary>/stock/insider-transactions, from and to inclusive</summary>
        Task<FinnhubResult<FinnhubInsiderTransactions>> GetInsiderTradesAsync(string symbol, DateOnly from, DateOnly to, CancellationToken cancellationToken);

        /// <summary>/company-news, from and to inclusive</summary>
        Task<FinnhubResult<List<FinnhubNewsItem>>> GetCompanyNewsAsync(string symbol, DateOnly from, DateOnly to, CancellationToken cancellationToken);

        /// <summary>/stock/peers: companies in the same industry, by Finnhub's grouping, usually with the symbol itself</summary>
        Task<FinnhubResult<List<string>>> GetPeersAsync(string symbol, CancellationToken cancellationToken);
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

    /// <summary>Each provider has its own rate limit, counted apart, so one being busy or blocked never holds up another</summary>
    public enum MarketProvider
    {
        Finnhub,
        Massive,
        Fred,
        Edgar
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

        /// <summary>The 52-week range and returns, fresh for a day unless <paramref name="freshFor"/> asks for newer</summary>
        Task<DataBatch<MarketMetric>> GetMetricsAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken,
            TimeSpan? freshFor = null, bool withKeyNumbers = false);

        /// <summary>Each stock's earnings reports from a week before <paramref name="today"/> to 90 days after, fresh for a day</summary>
        Task<DataBatch<IReadOnlyList<EarningsDate>>> GetEarningsAsync(IReadOnlyCollection<string> symbols, DateOnly today, MarketCaller caller,
            CancellationToken cancellationToken, TimeSpan? freshFor = null);

        /// <summary>US stocks and funds matching a name or symbol. Kept a day in this instance's memory only.</summary>
        Task<SymbolSearch> SearchAsync(string query, CancellationToken cancellationToken);

        /// <summary>Which of <paramref name="symbols"/> the close job found split on <paramref name="day"/></summary>
        Task<IReadOnlySet<string>> SplitOnAsync(IReadOnlyCollection<string> symbols, DateOnly day, CancellationToken cancellationToken);

        /// <summary>
        /// Splits still to come, as the daily actions job last saw them (Massive): from <paramref name="from"/> on, by
        /// symbol. Read only; never fetched here.
        /// </summary>
        Task<IReadOnlyDictionary<string, IReadOnlyList<CorporateSplit>>> GetAnnouncedSplitsAsync(IReadOnlyCollection<string> symbols, DateOnly from,
            CancellationToken cancellationToken) => Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<CorporateSplit>>>(
                new Dictionary<string, IReadOnlyList<CorporateSplit>>());

        Task<QuoteBatch> GetQuotesAsync(IReadOnlyCollection<string> symbols, MarketState market, MarketCaller caller,
            CancellationToken cancellationToken);

        /// <summary>Name, exchange and industry, kept 30 days. A profile with no name is a fund's.</summary>
        Task<DataBatch<CompanyProfile>> GetProfilesAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken);

        /// <summary>The last four quarters' EPS, kept a day</summary>
        Task<DataBatch<IReadOnlyList<EpsQuarter>>> GetEpsAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken);

        /// <summary>Analysts' counts by month, newest first, kept a week</summary>
        Task<DataBatch<IReadOnlyList<AnalystRatings>>> GetRatingsAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken);

        /// <summary>Insiders' trades in the 90 days to <paramref name="today"/>, newest first, kept 12 hours unless <paramref name="freshFor"/> asks for newer</summary>
        Task<DataBatch<IReadOnlyList<InsiderTrade>>> GetInsiderTradesAsync(IReadOnlyCollection<string> symbols, DateOnly today, MarketCaller caller,
            CancellationToken cancellationToken, TimeSpan? freshFor = null);

        /// <summary>
        /// Headlines from the 3 days to <paramref name="today"/>, newest first: kept 30 minutes while the market is
        /// open and 2 hours otherwise, unless <paramref name="freshFor"/> asks for newer. Only http and https links are kept.
        /// </summary>
        Task<DataBatch<IReadOnlyList<NewsHeadline>>> GetNewsAsync(IReadOnlyCollection<string> symbols, DateOnly today, bool marketOpen,
            MarketCaller caller, CancellationToken cancellationToken, TimeSpan? freshFor = null);

        /// <summary>The closes saved for a symbol from <paramref name="from"/>, as the market reported them, and the splits found</summary>
        Task<PriceHistory> GetClosesAsync(string symbol, DateOnly from, CancellationToken cancellationToken);

        /// <summary>Up to 5 similar companies by Finnhub's grouping, not the symbol itself, kept a week</summary>
        Task<DataBatch<IReadOnlyList<string>>> GetPeersAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken);
    }

    /// <param name="High52">The 52-week high to the last close</param>
    /// <param name="Return52Weeks">Percent change over 52 weeks to the last close</param>
    public record MarketMetric(decimal? High52, decimal? Low52, DateOnly? High52Date, DateOnly? Low52Date, decimal? Return52Weeks,
        decimal? ReturnYearToDate, decimal? Return5Days, decimal? Return13Weeks, decimal? Return26Weeks, KeyNumbers? Key = null);

    /// <param name="Hour">"before-open", "after-close", or null when not given</param>
    /// <param name="EpsActual">Set once the report is out</param>
    /// <param name="RevenueEstimate">Dollars, when Finnhub's answer has it; null on a calendar saved before it was kept</param>
    public record EarningsDate(DateOnly Date, string? Hour, decimal? EpsEstimate, decimal? EpsActual, decimal? RevenueEstimate = null,
        decimal? RevenueActual = null);

    /// <param name="Values">What is known for each symbol, fresh or the last saved</param>
    /// <param name="Waiting">Symbols with nothing fresh yet because of the rate limit or a failure</param>
    /// <param name="RetryAfter">When asking again should get the waiting ones</param>
    /// <param name="Fetched">How many were asked of the provider and answered in this call</param>
    public record DataBatch<T>(IReadOnlyDictionary<string, T> Values, IReadOnlySet<string> Waiting, TimeSpan? RetryAfter, bool ProviderFailed,
        int Fetched = 0);

    /// <param name="Kind">"stock" or "fund"</param>
    public record SymbolMatch(string Symbol, string Name, string Kind);

    /// <param name="RetryAfter">Set when the search couldn't be made because of the rate limit</param>
    public record SymbolSearch(IReadOnlyList<SymbolMatch> Matches, TimeSpan? RetryAfter, bool ProviderFailed);


    /// <summary>A company's numbers from the same metric answer, for its page. Margins and yields are in percent.</summary>
    /// <param name="MarketCapitalization">In millions of dollars, as Finnhub gives it</param>
    public record KeyNumbers(decimal? MarketCapitalization, decimal? PriceToEarnings, decimal? DividendYield, decimal? Beta,
        decimal? GrossMargin, decimal? OperatingMargin, decimal? ProfitMargin, decimal? ReturnOnEquity, decimal? DebtToEquity,
        decimal? CurrentRatio);

    /// <param name="Name">Null for a fund: Finnhub's free plan has no fund profiles</param>
    public record CompanyProfile(string? Name, string? Exchange, string? Industry);

    /// <param name="Period">The quarter's end</param>
    public record EpsQuarter(DateOnly Period, decimal? Expected, decimal? Actual, decimal? SurprisePercent);

    /// <param name="Period">The month the counts are for</param>
    public record AnalystRatings(DateOnly Period, int StrongBuy, int Buy, int Hold, int Sell, int StrongSell);

    /// <param name="Change">Shares bought (positive) or sold (negative)</param>
    /// <param name="Code">The SEC's transaction code: P, S, A, M, F, G and others</param>
    /// <param name="SharesAfter">Shares the insider held after the filing's trades, when Finnhub gives it (saved since Dec 2026)</param>
    /// <param name="FiledOn">The day the Form 4 was filed, when Finnhub gives it</param>
    public record InsiderTrade(string Name, decimal Change, DateOnly Date, string? Code, decimal? Price, bool IsDerivative,
        decimal? SharesAfter = null, DateOnly? FiledOn = null);

    /// <param name="Related">The symbols Finnhub relates it to</param>
    public record NewsHeadline(long Id, string Headline, string Source, DateTimeOffset At, string Url, IReadOnlyList<string> Related);

    /// <param name="Source">Where the close came from (a MarketClose source: quote, previous-close or massive), when known</param>
    public record SavedClose(DateOnly Date, decimal Close, string? Source = null);

    /// <param name="Factor">Old price ÷ new price: 4 for a 4-for-1 split</param>
    public record SplitFound(DateOnly Date, decimal Factor);

    /// <param name="Closes">Oldest first, as the market reported them (not adjusted for splits)</param>
    public record PriceHistory(IReadOnlyList<SavedClose> Closes, IReadOnlyList<SplitFound> Splits);

    /// <summary>How a job waits for the rate limit to free up; a test replaces it so nothing really waits</summary>
    public class MarketJobPacing
    {
        public virtual Task WaitAsync(TimeSpan wait, CancellationToken cancellationToken) => Task.Delay(wait, cancellationToken);
    }
}
