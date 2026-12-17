using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using MediatR;

namespace Elysian.Application.Features.Briefings.Queries
{
    /// <summary>
    /// What an alert check reads (robsmitha.com docs/market-briefings-review.md, Part 2 §5), for a briefing run as the
    /// person (<see cref="IPersonScope"/>), so the policy is checked again each time. Lighter than the digest's facts:
    /// only the person's own holdings and SPY are priced, as a job (a page someone has open goes first), and the 8-Ks
    /// and insider trades are what the jobs saved.
    /// </summary>
    /// <param name="Kinds">The person's alert kinds: filings and insiders are read only when on</param>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetBriefingAlertFactsQuery(DateOnly Today, IReadOnlyCollection<string> Kinds) : IRequest<BriefingAlertFacts>;

    public class GetBriefingAlertFactsQueryHandler(ElysianContext context, IMarketData market, IFilingData filings, IClaimsPrincipalAccessor principal,
        TimeProvider clock) : IRequestHandler<GetBriefingAlertFactsQuery, BriefingAlertFacts>
    {
        public async Task<BriefingAlertFacts> Handle(GetBriefingAlertFactsQuery request, CancellationToken cancellationToken)
        {
            var userId = principal.UserId!;
            var gatheredAt = clock.GetUtcNow();
            var lots = await HoldingLots.ForUserAsync(context, userId, cancellationToken);
            var state = await market.GetMarketStateAsync(MarketCaller.Job, cancellationToken);
            var priced = InvestmentMath.SymbolsFor(lots);
            var quotes = await market.GetQuotesAsync(priced, state, MarketCaller.Job, cancellationToken);
            var ranged = priced.Where(s => s != InvestmentMath.MarketSymbol).ToList();
            var splits = ranged.Count == 0 ? new HashSet<string>() : await market.SplitOnAsync(ranged, state.NewYorkDate, cancellationToken);
            var investments = InvestmentMath.Build(lots, quotes, state, new MarketExtras([], null, null, splits));
            var stocks = HoldingLots.StockSymbols(lots);

            var filed = request.Kinds.Contains(BriefingAlertKinds.Filings) && stocks.Count > 0
                ? (await filings.GetAsync(stocks, MarketCaller.Job, cancellationToken)).Values.ToDictionary(v => v.Key, v => v.Value)
                : [];
            var insiders = request.Kinds.Contains(BriefingAlertKinds.Insiders) && stocks.Count > 0
                ? (await market.GetInsiderTradesAsync(stocks, request.Today, MarketCaller.Job, cancellationToken)).Values.ToDictionary(v => v.Key, v => v.Value)
                : [];

            return new BriefingAlertFacts
            {
                Today = request.Today,
                GatheredAt = gatheredAt,
                Investments = investments,
                SplitToday = splits,
                Filings = filed,
                Insiders = insiders,
            };
        }
    }
}
