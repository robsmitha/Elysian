namespace Elysian.Application.Interfaces
{
    /// <summary>
    /// Where congressional stock trades come from (robsmitha.com docs/congress-trades-plan.md). Only the job calls
    /// it; pages read the saved trades. The one implementation today is Bargo's free API, behind this so the
    /// provider can change without touching anything else.
    /// </summary>
    public interface ICongressTradeSource
    {
        /// <summary>The most rows one call returns</summary>
        int PageSize { get; }

        /// <summary>The deepest page the provider serves for one query (it caps a query at 1,000 rows)</summary>
        int MaxPage { get; }

        /// <summary>One page (zero-based) of the trades made from <paramref name="from"/> to <paramref name="to"/>, inclusive</summary>
        Task<TradeSourceResult> GetTradesAsync(DateOnly from, DateOnly to, int page, CancellationToken cancellationToken);
    }

    public enum TradeSourceOutcome
    {
        Ok,

        /// <summary>The day's allowance is used up (429)</summary>
        RateLimited,

        /// <summary>The key was refused or isn't set: retrying won't help</summary>
        Refused,

        /// <summary>The query reached deeper than the provider serves</summary>
        TooDeep,

        /// <summary>Anything else: a timeout, a 5xx, an answer that couldn't be read</summary>
        Failed,
    }

    /// <param name="Rows">The trades in the order the provider gave them; rows missing a member, ticker or date are left out</param>
    /// <param name="Skipped">Rows left out for missing a member, ticker or date</param>
    /// <param name="RequestsLeft">The provider's remaining calls for the day after this one, when it said</param>
    /// <param name="RowsLeft">The provider's remaining rows for the day after this one, when it said</param>
    /// <param name="RetryAfter">How long the provider asked to wait, after a 429</param>
    public record TradeSourceResult(TradeSourceOutcome Outcome, IReadOnlyList<CongressTradeRow> Rows, int Skipped = 0,
        int? RequestsLeft = null, int? RowsLeft = null, TimeSpan? RetryAfter = null)
    {
        public static TradeSourceResult Failed(TradeSourceOutcome outcome, TimeSpan? retryAfter = null) => new(outcome, [], RetryAfter: retryAfter);
    }

    /// <summary>One reported trade, in this platform's words</summary>
    /// <param name="Chamber">"house" or "senate", at the time of the trade</param>
    /// <param name="District">The House district (0 at large); null for a senator</param>
    /// <param name="Type">"purchase", "sale" or "exchange"</param>
    public record CongressTradeRow(string MemberName, string MemberSlug, string Chamber, string State, int? District, string Ticker,
        string Asset, string Type, long? AmountLow, long? AmountHigh, string AmountRange, DateOnly TransactionDate, DateOnly DisclosureDate);
}
