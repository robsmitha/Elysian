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
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetInvestmentsQuery : IRequest<InvestmentsModel>;

    public class GetInvestmentsQueryHandler(ElysianContext context, IMarketData market, IClaimsPrincipalAccessor principal)
        : IRequestHandler<GetInvestmentsQuery, InvestmentsModel>
    {
        public async Task<InvestmentsModel> Handle(GetInvestmentsQuery request, CancellationToken cancellationToken)
        {
            var lots = await HoldingLots.ForUserAsync(context, principal.UserId!, cancellationToken);
            var state = await market.GetMarketStateAsync(MarketCaller.Page, cancellationToken);
            var quotes = await market.GetQuotesAsync(InvestmentMath.SymbolsFor(lots), state, MarketCaller.Page, cancellationToken);
            return InvestmentMath.Build(lots, quotes, state);
        }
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

        /// <summary>Every ticker anyone in this tenant holds that can be priced live, for the close job</summary>
        public static async Task<List<string>> TenantSymbolsAsync(ElysianContext context, CancellationToken cancellationToken)
        {
            var rows = await context.InvestmentHoldings.AsNoTracking()
                .Where(h => h.TickerSymbol != null && h.FinancialAccount.InstitutionAccessItem.RemovedAt == null
                    && h.FinancialAccount.InstitutionAccessItem.SyncsHoldings)
                .Select(h => new { h.PlaidSecurityId, h.TickerSymbol, h.SecurityType, h.IsCashEquivalent, h.Quantity, h.IsoCurrencyCode })
                .ToListAsync(cancellationToken);
            var lots = rows.Select(h => new HoldingLot(h.PlaidSecurityId, h.TickerSymbol, null, h.SecurityType, h.IsCashEquivalent, h.Quantity,
                null, null, 0, null, h.IsoCurrencyCode, "", null, "", default));
            return InvestmentMath.SymbolsFor(lots);
        }
    }
}
