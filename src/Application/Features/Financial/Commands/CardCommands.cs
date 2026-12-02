using System.Text.Json.Serialization;
using Elysian.Application.Features.Financial.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Security;
using MediatR;

namespace Elysian.Application.Features.Financial.Commands
{
    /// <summary>Each credit card's month: charges, interest, payments and the real change, with earlier months' totals</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetCardFlowQuery(DateOnly? Month = null, int HistoryMonths = 5, DateOnly? Today = null) : IRequest<CardFlowModel>;

    public class GetCardFlowQueryHandler(ICardService cards, IClaimsPrincipalAccessor principal) : IRequestHandler<GetCardFlowQuery, CardFlowModel>
    {
        public Task<CardFlowModel> Handle(GetCardFlowQuery request, CancellationToken cancellationToken) =>
            cards.GetFlowAsync(principal.UserId!, request.Month, request.HistoryMonths, request.Today, cancellationToken);
    }

    /// <summary>Gives a card its job: pay in full, paying down, or none</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SetCardJobCommand(int FinancialAccountId, [property: JsonConverter(typeof(JsonStringEnumConverter))] CardJob? Job) : IRequest<Unit>;

    public class SetCardJobCommandHandler(ICardService cards, IClaimsPrincipalAccessor principal) : IRequestHandler<SetCardJobCommand, Unit>
    {
        public async Task<Unit> Handle(SetCardJobCommand request, CancellationToken cancellationToken)
        {
            await cards.SetJobAsync(principal.UserId!, request.FinancialAccountId, request.Job, cancellationToken);
            return Unit.Value;
        }
    }
}
