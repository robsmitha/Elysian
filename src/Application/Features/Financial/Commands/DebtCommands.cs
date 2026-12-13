using Elysian.Application.Features.Financial.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using MediatR;

namespace Elysian.Application.Features.Financial.Commands
{
    /// <summary>Debts, both strategies, the chosen schedule and plan vs. actual. Extra adds a what-if amount per month.</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetDebtPlanQuery(decimal Extra = 0, DateOnly? Today = null,
        // On the payday plan: what if this debt's monthly payment were this instead
        int? TryDebtId = null, decimal? TryPayment = null) : IRequest<DebtPlanModel>;

    public class GetDebtPlanQueryHandler(IDebtService debts, IClaimsPrincipalAccessor principal) : IRequestHandler<GetDebtPlanQuery, DebtPlanModel>
    {
        public Task<DebtPlanModel> Handle(GetDebtPlanQuery request, CancellationToken cancellationToken) =>
            debts.GetPlanAsync(principal.UserId!, Math.Clamp(request.Extra, 0, 1_000_000), request.Today, cancellationToken, request.TryDebtId, request.TryPayment);
    }

    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveDebtCommand(DebtModel Debt) : IRequest<DebtModel>;

    public class SaveDebtCommandHandler(IDebtService debts, IClaimsPrincipalAccessor principal) : IRequestHandler<SaveDebtCommand, DebtModel>
    {
        public Task<DebtModel> Handle(SaveDebtCommand request, CancellationToken cancellationToken) =>
            debts.SaveDebtAsync(principal.UserId!, request.Debt, cancellationToken);
    }

    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record RemoveDebtCommand(int DebtId) : IRequest<Unit>;

    public class RemoveDebtCommandHandler(IDebtService debts, IClaimsPrincipalAccessor principal) : IRequestHandler<RemoveDebtCommand, Unit>
    {
        public async Task<Unit> Handle(RemoveDebtCommand request, CancellationToken cancellationToken)
        {
            await debts.RemoveDebtAsync(principal.UserId!, request.DebtId, cancellationToken);
            return Unit.Value;
        }
    }

    /// <summary>A debt's start month, deadline, planned payment and expected charges (the payoff planner's settings)</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveDebtPayoffSettingsCommand(DebtPayoffSettingsModel Settings, DateOnly? Today = null) : IRequest<DebtModel>;

    public class SaveDebtPayoffSettingsCommandHandler(IDebtService debts, IClaimsPrincipalAccessor principal) : IRequestHandler<SaveDebtPayoffSettingsCommand, DebtModel>
    {
        public Task<DebtModel> Handle(SaveDebtPayoffSettingsCommand request, CancellationToken cancellationToken) =>
            debts.SavePayoffSettingsAsync(principal.UserId!, request.Settings, request.Today, cancellationToken);
    }

    /// <summary>Adds or changes a dated one-off payment</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveDebtPaymentCommand(DebtPaymentModel Payment, DateOnly? Today = null) : IRequest<DebtPaymentModel>;

    public class SaveDebtPaymentCommandHandler(IDebtService debts, IClaimsPrincipalAccessor principal) : IRequestHandler<SaveDebtPaymentCommand, DebtPaymentModel>
    {
        public Task<DebtPaymentModel> Handle(SaveDebtPaymentCommand request, CancellationToken cancellationToken) =>
            debts.SavePaymentAsync(principal.UserId!, request.Payment, request.Today, cancellationToken);
    }

    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record RemoveDebtPaymentCommand(int DebtPlanPaymentId, DateOnly? Today = null) : IRequest<Unit>;

    public class RemoveDebtPaymentCommandHandler(IDebtService debts, IClaimsPrincipalAccessor principal) : IRequestHandler<RemoveDebtPaymentCommand, Unit>
    {
        public async Task<Unit> Handle(RemoveDebtPaymentCommand request, CancellationToken cancellationToken)
        {
            await debts.RemovePaymentAsync(principal.UserId!, request.DebtPlanPaymentId, request.Today, cancellationToken);
            return Unit.Value;
        }
    }

    /// <summary>A what-if on the payoff plan: other amounts, dates, payments or debts. Pure math; nothing is saved.</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record SimulateDebtPlanQuery(SimulateDebtPlanModel Plan, DateOnly? Today = null) : IRequest<SimulateDebtPlanResult>;

    public class SimulateDebtPlanQueryHandler(IDebtService debts, IClaimsPrincipalAccessor principal) : IRequestHandler<SimulateDebtPlanQuery, SimulateDebtPlanResult>
    {
        public Task<SimulateDebtPlanResult> Handle(SimulateDebtPlanQuery request, CancellationToken cancellationToken) =>
            debts.SimulateAsync(principal.UserId!, request.Plan, request.Today, cancellationToken);
    }

    /// <summary>Saves the monthly amount and strategy, and freezes a new baseline</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveDebtPlanCommand(SaveDebtPlanModel Plan, DateOnly? Today = null) : IRequest<Unit>;

    public class SaveDebtPlanCommandHandler(IDebtService debts, IClaimsPrincipalAccessor principal) : IRequestHandler<SaveDebtPlanCommand, Unit>
    {
        public async Task<Unit> Handle(SaveDebtPlanCommand request, CancellationToken cancellationToken)
        {
            await debts.SavePlanAsync(principal.UserId!, request.Plan, request.Today, cancellationToken);
            return Unit.Value;
        }
    }
}
