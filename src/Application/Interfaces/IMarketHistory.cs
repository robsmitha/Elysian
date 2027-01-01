namespace Elysian.Application.Interfaces
{
    /// <summary>How a call to Massive went</summary>
    public enum MassiveOutcome
    {
        Ok,

        /// <summary>403 NOT_AUTHORIZED for a day: its bars aren't out yet (the free plan gets a day from 8:15 PM ET)</summary>
        NotYet,

        /// <summary>404: Massive doesn't have the symbol</summary>
        NotFound,

        /// <summary>429: over 5 a minute</summary>
        RateLimited,

        /// <summary>401, a 403 that isn't about a day, or no key set: nothing will work until the key is fixed</summary>
        Refused,

        /// <summary>A timeout, a 5xx, or an answer that couldn't be read</summary>
        Failed
    }

    public record MassiveResult<T>(MassiveOutcome Outcome, T? Value = null) where T : class
    {
        public static MassiveResult<T> Ok(T value) => new(MassiveOutcome.Ok, value);
    }

    /// <summary>
    /// A day of trading in one symbol, as the market reported it that day: nothing is adjusted for later splits.
    /// Every bar has a close. The rest are there when Massive sent a whole bar that makes sense (<see cref="IsFull"/>);
    /// a bar that isn't full still gives the day's close to a chart, and is never read by a scanner.
    /// </summary>
    /// <param name="Date">The trading day</param>
    /// <param name="Volume">Shares traded, rounded to whole shares</param>
    /// <param name="Vwap">The volume-weighted average price, when Massive sent one</param>
    /// <param name="Trades">How many trades, when Massive sent it</param>
    public record DailyBar(DateOnly Date, decimal Close, decimal? Open = null, decimal? High = null, decimal? Low = null, long? Volume = null,
        decimal? Vwap = null, int? Trades = null)
    {
        /// <summary>
        /// Open, high, low and volume are all there and agree with each other: the high is the highest of the four
        /// prices and the low the lowest. A bar that fails this was sent wrong, and is kept as a close only.
        /// </summary>
        public bool IsFull => Open is > 0 && High is > 0 && Low is > 0 && Volume is >= 0
            && High >= Open && High >= Close && High >= Low && Low <= Open && Low <= Close;
    }

    /// <summary>One symbol's bar in a day of the whole market</summary>
    public record MarketDayBar(string Symbol, DailyBar Bar);

    /// <param name="Bars">How many bars the day had, for every US stock: none on a holiday</param>
    /// <param name="Wanted">The wanted symbols' bars, by symbol in capitals</param>
    /// <param name="All">Every symbol's bar that day, for the copy of the whole market that is kept and for breadth</param>
    public record GroupedDay(int Bars, IReadOnlyDictionary<string, DailyBar> Wanted, IReadOnlyList<MarketDayBar> All);

    /// <summary>
    /// Each night's whole-market day, kept so a stock added later already has its bars and so breadth can be worked
    /// out. Public prices only: nothing here says who holds or watches anything.
    /// </summary>
    public interface IMarketDayStore
    {
        /// <summary>The day as it was saved, or null when it wasn't kept (or couldn't be read)</summary>
        Task<IReadOnlyList<MarketDayBar>?> GetAsync(DateOnly day, CancellationToken cancellationToken);

        /// <returns>False when it couldn't be saved; the job goes on without it</returns>
        Task<bool> SaveAsync(DateOnly day, IReadOnlyList<MarketDayBar> bars, CancellationToken cancellationToken);
    }

    /// <param name="WeekendBars">Bars that landed on a Saturday or Sunday and were dropped</param>
    public record DailyBars(IReadOnlyList<DailyBar> Bars, int WeekendBars);

    /// <param name="Factor">Old price ÷ new price: split_to ÷ split_from, 4 for a 4-for-1 split</param>
    /// <param name="From">split_from as Massive gives it: 1 in a 4-for-1 split, 10 in a 1-for-10 reverse split</param>
    /// <param name="To">split_to: 4 in a 4-for-1 split</param>
    public record CorporateSplit(string Symbol, DateOnly Date, decimal Factor, decimal? From = null, decimal? To = null);

    public record CorporateDividend(string Id, string Symbol, DateOnly ExDividendDate, DateOnly? PayDate, DateOnly? RecordDate,
        DateOnly? DeclarationDate, decimal CashAmount, string Currency, int Frequency, string DistributionType);

    /// <summary>Shares sold short in a stock on one settlement date</summary>
    public record ShortInterestReport(string Symbol, DateOnly SettlementDate, long SharesShort, long? AverageVolume, decimal? DaysToCover);

    /// <param name="Next">Set when there is another page; pass it back to get it (each page is a call)</param>
    public record Page<T>(IReadOnlyList<T> Items, string? Next);

    /// <summary>
    /// Massive's API, one call per method, on the platform's key in a header. Only the history job calls it: 5 calls
    /// a minute can't serve a page. Nothing here saves or limits; <see cref="IMarketHistory"/> does that.
    /// </summary>
    public interface IMassiveClient
    {
        /// <summary>Raw daily bars (adjusted=false) from and to inclusive, oldest first, with open, high, low and volume. Massive cuts the range at 2 years back.</summary>
        Task<MassiveResult<DailyBars>> GetDailyBarsAsync(string symbol, DateOnly from, DateOnly to, CancellationToken cancellationToken);

        /// <summary>Every US stock's raw bar for one day, with <paramref name="wanted"/> picked out. NotYet before it's out.</summary>
        Task<MassiveResult<GroupedDay>> GetGroupedDayAsync(DateOnly date, IReadOnlySet<string> wanted, CancellationToken cancellationToken);

        /// <summary>Splits of any of <paramref name="symbols"/> executed from <paramref name="from"/>, including announced ones</summary>
        Task<MassiveResult<Page<CorporateSplit>>> GetSplitsAsync(IReadOnlyCollection<string> symbols, DateOnly from, string? next, CancellationToken cancellationToken);

        /// <summary>Dividends of any of <paramref name="symbols"/> going ex-dividend from <paramref name="from"/>, declared future ones too</summary>
        Task<MassiveResult<Page<CorporateDividend>>> GetDividendsAsync(IReadOnlyCollection<string> symbols, DateOnly from, string? next, CancellationToken cancellationToken);

        /// <summary>Short interest of any of <paramref name="symbols"/> on settlement dates from <paramref name="from"/></summary>
        Task<MassiveResult<Page<ShortInterestReport>>> GetShortInterestAsync(IReadOnlyCollection<string> symbols, DateOnly from, string? next, CancellationToken cancellationToken);
    }

    public static class HistoryStates
    {
        /// <summary>Two years of closes are saved</summary>
        public const string Ready = "ready";

        /// <summary>The history job will fill them in shortly</summary>
        public const string Loading = "loading";

        /// <summary>Massive has no bars for it (a mutual fund): only the closes Finnhub saves</summary>
        public const string NotOnMassive = "not-on-massive";

        /// <summary>Neither held nor watched, so the job doesn't keep its history</summary>
        public const string NotTracked = "not-tracked";

        /// <summary>Massive kept failing for it; it's tried again later</summary>
        public const string Unavailable = "unavailable";
    }

    /// <param name="State">One of <see cref="HistoryStates"/></param>
    /// <param name="ReadyInMinutes">While loading, about how long until it's filled in</param>
    /// <param name="LastDividend">The newest that has gone ex-dividend</param>
    /// <param name="NextDividend">A declared one still to go ex-dividend</param>
    public record SymbolHistory(string State, int? ReadyInMinutes, CorporateDividend? LastDividend, CorporateDividend? NextDividend);

    /// <summary>
    /// Two years of daily closes, real splits and dividends from Massive, kept for every symbol a tenant holds or
    /// watches. Only the history job asks Massive for anything; a page reads what is saved.
    /// </summary>
    public interface IMarketHistory
    {
        /// <summary>
        /// One run of the job for these symbols (the tenant's holdings, watch lists and SPY): tracks them, saves the
        /// newest day's closes once it's out, mends missed days, checks splits and dividends once a day, and
        /// backfills waiting symbols, within the rate limit and a few minutes.
        /// </summary>
        /// <returns>What was done, counts only, for the log</returns>
        Task<string> RunAsync(IReadOnlyCollection<string> symbols, CancellationToken cancellationToken);

        /// <summary>Where a symbol's history stands, and its dividends, from what is saved (never calls Massive)</summary>
        /// <param name="tracked">The person holds or watches it, or it is SPY: the job will track it on its next run</param>
        Task<SymbolHistory> GetAsync(string symbol, bool tracked, DateOnly today, CancellationToken cancellationToken);

        /// <summary>
        /// A symbol nobody holds or watches, for a question about it: its two years from Massive now (splits and
        /// dividends first, 3 calls), if Massive's minute has room within a few seconds; otherwise it waits for the job
        /// and says "loading". Its closes are then kept up to date like a watched symbol's, and forgotten 90 days after
        /// it was asked for unless someone holds or watches it by then.
        /// </summary>
        Task<SymbolHistory> FillNowAsync(string symbol, DateOnly today, CancellationToken cancellationToken);

        /// <summary>
        /// Every dividend saved for these symbols that goes ex on or after <paramref name="exFrom"/>, oldest first: what a
        /// market briefing reads to find one declared, changed or about to go ex (never calls Massive)
        /// </summary>
        Task<IReadOnlyList<CorporateDividend>> GetDividendsForAsync(IReadOnlyCollection<string> symbols, DateOnly exFrom, CancellationToken cancellationToken);

        /// <summary>Cash dividends in US dollars that went ex after <paramref name="after"/> and on or before <paramref name="through"/>, oldest first</summary>
        Task<IReadOnlyList<(DateOnly ExDate, decimal Amount)>> GetDividendsAsync(string symbol, DateOnly after, DateOnly through, CancellationToken cancellationToken);
    }
}
