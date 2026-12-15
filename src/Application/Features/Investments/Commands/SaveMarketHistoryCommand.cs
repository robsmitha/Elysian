using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Investments.Commands
{
    /// <summary>
    /// Keeps two years of daily closes, splits and dividends from Massive for every symbol this tenant holds or
    /// watches, and SPY. Run as a tenant job every 10 minutes: each run tracks new symbols, saves the newest day's
    /// closes once they're out (8:30 PM ET), mends missed days, checks splits and dividends once a day and fills in
    /// waiting symbols, within Massive's 5 calls a minute. A run with nothing to do makes no calls.
    ///
    /// The history is shared market data (no tenant), so a second tenant's run finds the work done.
    /// </summary>
    /// <returns>What was done, counts only, for the log</returns>
    public record SaveMarketHistoryCommand : IRequest<string>;

    public class SaveMarketHistoryCommandHandler(ElysianContext context, IMarketHistory history, ILogger<SaveMarketHistoryCommandHandler> logger)
        : IRequestHandler<SaveMarketHistoryCommand, string>
    {
        public async Task<string> Handle(SaveMarketHistoryCommand request, CancellationToken cancellationToken)
        {
            var (symbols, _) = await HoldingLots.TenantSymbolsAsync(context, cancellationToken);
            var line = await history.RunAsync(symbols, cancellationToken);
            // Counts only: a symbol in a log would say what someone holds
            if (line != "Nothing to do") logger.LogInformation("Market history: {Line}", line);
            return line;
        }
    }
}
