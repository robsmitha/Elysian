using Elysian.Application.Features.Financial.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using MediatR;

namespace Elysian.Application.Features.Financial.Commands
{
    /// <summary>What to pay this payday, the next one so far, the spending cards and checking</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetPaydayQuery(DateOnly? Today = null) : IRequest<PaydayModel>;

    public class GetPaydayQueryHandler(IPaydayService paydays, IClaimsPrincipalAccessor principal) : IRequestHandler<GetPaydayQuery, PaydayModel>
    {
        public Task<PaydayModel> Handle(GetPaydayQuery request, CancellationToken cancellationToken) =>
            paydays.GetAsync(principal.UserId!, request.Today, cancellationToken);
    }

    /// <summary>Marks a step done or not done, and returns the payday as it is now</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SetPaydayStepCommand(PaydayStepSave Step, DateOnly? Today = null) : IRequest<PaydayModel>;

    public class SetPaydayStepCommandHandler(IPaydayService paydays, IClaimsPrincipalAccessor principal) : IRequestHandler<SetPaydayStepCommand, PaydayModel>
    {
        public Task<PaydayModel> Handle(SetPaydayStepCommand request, CancellationToken cancellationToken) =>
            paydays.SetStepAsync(principal.UserId!, request.Step, request.Today, cancellationToken);
    }

    /// <summary>The Plan settings page: accounts, categories with how each is paid, the cushion, and what's left to set up</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetPaydaySettingsQuery(int Year, int Month, DateOnly? Today = null) : IRequest<PaydaySettingsModel>;

    public class GetPaydaySettingsQueryHandler(IPaydayService paydays, IClaimsPrincipalAccessor principal) : IRequestHandler<GetPaydaySettingsQuery, PaydaySettingsModel>
    {
        public Task<PaydaySettingsModel> Handle(GetPaydaySettingsQuery request, CancellationToken cancellationToken) =>
            paydays.GetSettingsAsync(principal.UserId!, request.Year, request.Month, request.Today, cancellationToken);
    }

    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SavePaydaySettingsCommand(SavePaydaySettingsModel Settings, DateOnly? Today = null) : IRequest<Unit>;

    public class SavePaydaySettingsCommandHandler(IPaydayService paydays, IClaimsPrincipalAccessor principal) : IRequestHandler<SavePaydaySettingsCommand, Unit>
    {
        public async Task<Unit> Handle(SavePaydaySettingsCommand request, CancellationToken cancellationToken)
        {
            await paydays.SaveSettingsAsync(principal.UserId!, request.Settings, request.Today, cancellationToken);
            return Unit.Value;
        }
    }

    /// <summary>Which account pays for a category, its due day and its hard limit</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveCategoryPlanCommand(CategoryPlanModel Category) : IRequest<Unit>;

    public class SaveCategoryPlanCommandHandler(IPaydayService paydays, IClaimsPrincipalAccessor principal) : IRequestHandler<SaveCategoryPlanCommand, Unit>
    {
        public async Task<Unit> Handle(SaveCategoryPlanCommand request, CancellationToken cancellationToken)
        {
            await paydays.SaveCategoryPlanAsync(principal.UserId!, request.Category, cancellationToken);
            return Unit.Value;
        }
    }

    /// <summary>A debt entered by hand now follows a linked card or loan</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record LinkDebtCommand(int DebtId, int FinancialAccountId) : IRequest<Unit>;

    public class LinkDebtCommandHandler(IPaydayService paydays, IClaimsPrincipalAccessor principal) : IRequestHandler<LinkDebtCommand, Unit>
    {
        public async Task<Unit> Handle(LinkDebtCommand request, CancellationToken cancellationToken)
        {
            await paydays.LinkDebtAsync(principal.UserId!, request.DebtId, request.FinancialAccountId, cancellationToken);
            return Unit.Value;
        }
    }

    /// <summary>Income, spending, debt payments and what was left, month by month</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetMoneyMonthsQuery(int Months = 12, DateOnly? Today = null) : IRequest<List<MoneyMonthModel>>;

    public class GetMoneyMonthsQueryHandler(IPaydayService paydays, IClaimsPrincipalAccessor principal) : IRequestHandler<GetMoneyMonthsQuery, List<MoneyMonthModel>>
    {
        public Task<List<MoneyMonthModel>> Handle(GetMoneyMonthsQuery request, CancellationToken cancellationToken) =>
            paydays.GetMonthsAsync(principal.UserId!, request.Months, request.Today, cancellationToken);
    }
}
