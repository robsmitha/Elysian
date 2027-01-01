using Elysian.Domain.Data;

namespace Elysian.Application.Interfaces
{
    /// <summary>
    /// Facts a provider gives once and then replaces, kept from the day they are first seen (robsmitha.com
    /// docs/market-daily-plan.md, Release 1): estimates before a report, when results came out, and short interest.
    /// Saving never asks a provider for anything except <see cref="BackfillResultsAsync"/>, which asks the SEC once a company.
    /// </summary>
    public interface IMarketFacts
    {
        /// <summary>Estimates that changed, and figures for reports that are out, from calendars already read</summary>
        /// <returns>Rows added</returns>
        Task<int> SaveCalendarsAsync(IReadOnlyDictionary<string, IReadOnlyList<EarningsDate>> calendars, DateOnly today, CancellationToken cancellationToken);

        /// <summary>Results dates from 8-Ks already read</summary>
        /// <returns>Rows added</returns>
        Task<int> SaveFilingsAsync(IReadOnlyDictionary<string, IReadOnlyList<CompanyFiling>> filings, CancellationToken cancellationToken);

        /// <summary>A year or more of results dates for stocks not asked about yet: one SEC call a company, a few companies a run</summary>
        Task<ResultsBackfill> BackfillResultsAsync(IReadOnlyCollection<string> stocks, CancellationToken cancellationToken);

        /// <summary>Each stock's results that came out from <paramref name="since"/>, oldest first</summary>
        Task<IReadOnlyDictionary<string, IReadOnlyList<MarketEarningsResult>>> GetResultsAsync(IReadOnlyCollection<string> symbols, DateOnly since,
            CancellationToken cancellationToken);

        /// <summary>What was expected of one stock's reports dated from <paramref name="since"/>, in the order it was seen</summary>
        Task<IReadOnlyList<MarketEarningsEstimate>> GetEstimatesAsync(string symbol, DateOnly since, CancellationToken cancellationToken);

        /// <summary>Each stock's short interest settled from <paramref name="since"/>, oldest first</summary>
        Task<IReadOnlyDictionary<string, IReadOnlyList<MarketShortInterest>>> GetShortInterestAsync(IReadOnlyCollection<string> symbols, DateOnly since,
            CancellationToken cancellationToken);
    }

    /// <param name="Companies">Companies asked about in this run</param>
    /// <param name="Added">Results dates added</param>
    /// <param name="Waiting">Stocks still to ask about</param>
    public sealed record ResultsBackfill(int Companies, int Added, int Waiting);
}
