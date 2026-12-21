using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Investments.Commands
{
    /// <summary>
    /// Keeps the market data that changes slowly up to date for every symbol this tenant holds or watches, and SPY.
    /// Run as a tenant job every 10 minutes:
    /// - First each stock's 8-Ks from SEC EDGAR, refreshed 15 minutes before they'd go stale, so the Investments
    ///   page finds them saved (a few seconds; nothing when they're fresh).
    /// - Then two years of daily closes, splits and dividends from Massive: each run tracks new symbols, saves the
    ///   newest day's closes once they're out (8:30 PM ET), mends missed days, checks splits and dividends once a
    ///   day and fills in waiting symbols, within Massive's 5 calls a minute.
    /// A run with nothing to do makes no calls.
    ///
    /// Both are shared market data (no tenant), so a second tenant's run finds the work done.
    /// </summary>
    /// <returns>What was done, counts only, for the log</returns>
    public record SaveMarketHistoryCommand : IRequest<string>;

    public class SaveMarketHistoryCommandHandler(ElysianContext context, IMarketHistory history, IFilingData filings,
        ILogger<SaveMarketHistoryCommandHandler> logger) : IRequestHandler<SaveMarketHistoryCommand, string>
    {
        public const string NothingToDo = "Nothing to do";

        /// <summary>The job runs every 10 minutes, so this keeps filings from ever going stale for a page</summary>
        public static readonly TimeSpan FilingsAhead = TimeSpan.FromMinutes(15);

        public async Task<string> Handle(SaveMarketHistoryCommand request, CancellationToken cancellationToken)
        {
            var (symbols, stocks) = await HoldingLots.TenantSymbolsAsync(context, cancellationToken);

            var filed = await filings.GetAsync(stocks, MarketCaller.Job, cancellationToken, FilingsAhead);
            var parts = new List<string>();
            if (filed.Fetched > 0) parts.Add($"filings {filed.Fetched} calls");
            if (filed.ProviderFailed) parts.Add("the SEC didn't answer");
            if (filed.Waiting.Count > 0) parts.Add($"{filed.Waiting.Count} filings waiting");

            // The 11 sector funds are tracked for everyone, as SPY is: a stock's move is read beside its sector's, and
            // the market's state is told from them (robsmitha.com docs/market-scanners-plan.md, Phase 1)
            var line = await history.RunAsync([.. symbols.Concat(SectorFunds.Names.Keys).Distinct()], cancellationToken);
            if (line != NothingToDo) parts.Add(line);
            var all = parts.Count == 0 ? NothingToDo : string.Join("; ", parts);
            // Counts only: a symbol in a log would say what someone holds
            if (all != NothingToDo) logger.LogInformation("Market history: {Line}", all);
            return all;
        }
    }
}
