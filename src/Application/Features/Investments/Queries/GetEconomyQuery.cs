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
    /// <param name="Extras">Also the market briefings' own series (payrolls, PCE, GDP, GDPNow and the rest); the panel doesn't ask for them</param>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetEconomyQuery(bool Extras = false) : IRequest<EconomyModel>;

    public class GetEconomyQueryHandler(IEconomyData economy, TimeProvider clock) : IRequestHandler<GetEconomyQuery, EconomyModel>
    {
        public async Task<EconomyModel> Handle(GetEconomyQuery request, CancellationToken cancellationToken)
        {
            var data = await economy.GetAsync(MarketCaller.Page, cancellationToken, request.Extras);
            return EconomyFigures.Build(data, clock.GetUtcNow());
        }
    }
}
