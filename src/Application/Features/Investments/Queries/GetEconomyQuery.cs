using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using MediatR;

namespace Elysian.Application.Features.Investments.Queries
{
    /// <summary>
    /// The economy panel on the Investments page: the Fed's rate, the 10-year Treasury, inflation and unemployment
    /// from FRED, and the next dates of the reports that move markets. Its own request, so FRED being slow or down
    /// never holds up prices.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetEconomyQuery : IRequest<EconomyModel>;

    public class GetEconomyQueryHandler(IEconomyData economy, TimeProvider clock) : IRequestHandler<GetEconomyQuery, EconomyModel>
    {
        public async Task<EconomyModel> Handle(GetEconomyQuery request, CancellationToken cancellationToken)
        {
            var data = await economy.GetAsync(MarketCaller.Page, cancellationToken);
            return EconomyFigures.Build(data, clock.GetUtcNow());
        }
    }
}
