using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Investments.Queries
{
    /// <summary>
    /// The Investments page: what the signed-in person's brokerage accounts are worth now, what moved them today,
    /// and gain since bought. Asked again every minute while the page is open and the market is open; each time
    /// only prices that went out of date are asked of the provider.
    /// </summary>
    /// <param name="EveryMatch">Alerts holds every rule each stock matches rather than the page's five: a market briefing's
    /// view, run as the person (robsmitha.com docs/market-briefings-review.md)</param>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetInvestmentsQuery(bool EveryMatch = false) : IRequest<InvestmentsModel>;

    public class GetInvestmentsQueryHandler(ElysianContext context, IMarketData market, IFilingData filings, IClaimsPrincipalAccessor principal)
        : IRequestHandler<GetInvestmentsQuery, InvestmentsModel>
    {
        public async Task<InvestmentsModel> Handle(GetInvestmentsQuery request, CancellationToken cancellationToken)
        {
            var userId = principal.UserId!;
            var lots = await HoldingLots.ForUserAsync(context, userId, cancellationToken);
            var watch = await WatchList.ForUserAsync(context, userId, cancellationToken);
            var state = await market.GetMarketStateAsync(MarketCaller.Page, cancellationToken);

            // In the plan's order of importance, each taking what is left of the rate limit: prices first, then
            // the 52-week ranges, then earnings dates (stocks only: a fund doesn't report), then filings
            var priced = InvestmentMath.SymbolsFor(lots).Concat(watch.Select(w => w.Symbol)).Distinct().ToList();
            var quotes = await market.GetQuotesAsync(priced, state, MarketCaller.Page, cancellationToken);
            var ranged = priced.Where(s => s != InvestmentMath.MarketSymbol).ToList();
            var metrics = await market.GetMetricsAsync(ranged, MarketCaller.Page, cancellationToken);
            var stocks = HoldingLots.StockSymbols(lots).Concat(watch.Where(w => w.Kind == HoldingKinds.Stock).Select(w => w.Symbol)).Distinct().ToList();
            var earnings = await market.GetEarningsAsync(stocks, state.NewYorkDate, MarketCaller.Page, cancellationToken);
            var splits = await market.SplitOnAsync(ranged, state.NewYorkDate, cancellationToken);
            // Each stock's recent 8-Ks from the SEC, usually saved by the market-history job a few minutes before
            var filed = await filings.GetAsync(stocks, MarketCaller.Page, cancellationToken);

            return InvestmentMath.Build(lots, quotes, state, new MarketExtras(watch, metrics, earnings, splits, filed), request.EveryMatch) with
            {
                ReasonsWritten = await StockNotes.WrittenAsync(context, userId, cancellationToken),
            };
        }
    }

    public static class WatchList
    {
        public static async Task<List<WatchItem>> ForUserAsync(ElysianContext context, string userId, CancellationToken cancellationToken) =>
            await context.WatchListItems.AsNoTracking()
                .Where(w => w.UserId == userId)
                .OrderBy(w => w.AddedAt).ThenBy(w => w.WatchListItemId)
                .Select(w => new WatchItem(w.Symbol, w.Name, w.Kind))
                .ToListAsync(cancellationToken);
    }

    public static class HoldingLots
    {
        /// <summary>
        /// What a person's linked brokerages hold. Holdings belong to the people on the bank link, not to everyone
        /// in the tenant, the same as on the accounts page.
        /// </summary>
        public static async Task<List<HoldingLot>> ForUserAsync(ElysianContext context, string userId, CancellationToken cancellationToken)
        {
            var rows = await context.InvestmentHoldings.AsNoTracking()
                .Where(h => h.FinancialAccount.InstitutionAccessItem.RemovedAt == null
                    && h.FinancialAccount.InstitutionAccessItem.SyncsHoldings
                    && h.FinancialAccount.InstitutionAccessItem.AccessUsers.Any(u => u.User.ExternalUserId == userId))
                .Select(h => new
                {
                    h.PlaidSecurityId, h.TickerSymbol, h.Name, h.SecurityType, h.IsCashEquivalent, h.Quantity, h.InstitutionPrice,
                    h.InstitutionPriceAsOf, h.InstitutionValue, h.CostBasis, h.IsoCurrencyCode, h.SyncedAt,
                    AccountName = h.FinancialAccount.Name,
                    h.FinancialAccount.Mask,
                    Institution = h.FinancialAccount.InstitutionAccessItem.InstitutionName,
                })
                .ToListAsync(cancellationToken);

            return [.. rows.Select(h => new HoldingLot(h.PlaidSecurityId, h.TickerSymbol, h.Name, h.SecurityType, h.IsCashEquivalent,
                h.Quantity, h.InstitutionPrice, h.InstitutionPriceAsOf, h.InstitutionValue, h.CostBasis, h.IsoCurrencyCode,
                h.AccountName, h.Mask, h.Institution ?? "Your brokerage", h.SyncedAt))];
        }

        /// <summary>Stocks (not funds) that can be priced live: the ones with earnings dates</summary>
        public static List<string> StockSymbols(IEnumerable<HoldingLot> lots) =>
            [.. lots.Where(l => InvestmentMath.CanPriceLive(l) && InvestmentMath.Kind(l) == HoldingKinds.Stock)
                .Select(l => InvestmentMath.Normalize(l.Ticker!)).Distinct()];

        /// <summary>
        /// Every ticker anyone in this tenant holds that can be priced live, and every watch list's, for the close
        /// job. Stocks is the ones with earnings dates.
        /// </summary>
        public static async Task<(List<string> All, List<string> Stocks)> TenantSymbolsAsync(ElysianContext context, CancellationToken cancellationToken)
        {
            var rows = await context.InvestmentHoldings.AsNoTracking()
                .Where(h => h.TickerSymbol != null && h.FinancialAccount.InstitutionAccessItem.RemovedAt == null
                    && h.FinancialAccount.InstitutionAccessItem.SyncsHoldings)
                .Select(h => new { h.PlaidSecurityId, h.TickerSymbol, h.SecurityType, h.IsCashEquivalent, h.Quantity, h.IsoCurrencyCode })
                .ToListAsync(cancellationToken);
            var lots = rows.Select(h => new HoldingLot(h.PlaidSecurityId, h.TickerSymbol, null, h.SecurityType, h.IsCashEquivalent, h.Quantity,
                null, null, 0, null, h.IsoCurrencyCode, "", null, "", default)).ToList();
            var watched = await context.WatchListItems.AsNoTracking().Select(w => new { w.Symbol, w.Kind }).Distinct().ToListAsync(cancellationToken);

            // A person's own scanner lists: bars are kept for them like any watched stock. Their filings and results dates
            // are read only when a scanner asks, so they aren't among the stocks.
            var listed = await context.ScanListSymbols.AsNoTracking().Select(s => s.Symbol).Distinct().ToListAsync(cancellationToken);

            var all = InvestmentMath.SymbolsFor(lots).Concat(watched.Select(w => w.Symbol)).Concat(listed).Distinct().ToList();
            var stocks = StockSymbols(lots).Concat(watched.Where(w => w.Kind == HoldingKinds.Stock).Select(w => w.Symbol)).Distinct().ToList();
            return (all, stocks);
        }
    }
}
