using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using MediatR;

namespace Elysian.Application.Features.Investments.Queries
{
    /// <summary>
    /// The 8-Ks of every stock someone holds or watches, for the Markets News page (docs/investments-data-plan.md,
    /// Phase 7): the last 90 days, newest first, in plain words. Funds don't file them. Read from what the
    /// market-history job saved, so a page rarely calls the SEC.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetInvestmentFilingsQuery : IRequest<FilingListModel>;

    public class GetInvestmentFilingsQueryHandler(ElysianContext context, IMarketData market, IFilingData filingData, IClaimsPrincipalAccessor principal)
        : IRequestHandler<GetInvestmentFilingsQuery, FilingListModel>
    {
        public async Task<FilingListModel> Handle(GetInvestmentFilingsQuery request, CancellationToken cancellationToken)
        {
            var userId = principal.UserId!;
            var lots = await HoldingLots.ForUserAsync(context, userId, cancellationToken);
            var watch = await WatchList.ForUserAsync(context, userId, cancellationToken);
            var held = HoldingLots.StockSymbols(lots).ToHashSet(StringComparer.Ordinal);
            var stocks = held.Concat(watch.Where(w => w.Kind == HoldingKinds.Stock).Select(w => w.Symbol)).Distinct().ToList();
            if (stocks.Count == 0) return new FilingListModel();

            var state = await market.GetMarketStateAsync(MarketCaller.Page, cancellationToken);
            var filings = await filingData.GetAsync(stocks, MarketCaller.Page, cancellationToken);
            var waiting = stocks.Any(filings.Waiting.Contains);

            return new FilingListModel
            {
                Items = CompanyFilings.ForList(filings.Values, held, state.NewYorkDate),
                Pending = waiting,
                RetryAfterSeconds = waiting && filings.RetryAfter is TimeSpan wait ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)) : null,
                ProviderDown = filings.ProviderFailed,
            };
        }
    }
}
