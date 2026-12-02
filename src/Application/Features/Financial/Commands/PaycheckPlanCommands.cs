using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Features.Financial.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using FluentValidation;
using MediatR;

namespace Elysian.Application.Features.Financial.Commands
{
    // Build a plan (robsmitha.com docs/paycheck-plan.md). Reading and previewing need budget read; saving needs budget
    // write and goes through a draft, so it's applied in one transaction and can be undone for 24 hours.

    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetPaycheckPlanQuery(DateOnly? Today = null) : IRequest<PaycheckPlanModel>;

    public class GetPaycheckPlanQueryHandler(IPaycheckPlanService plans, IClaimsPrincipalAccessor principal) : IRequestHandler<GetPaycheckPlanQuery, PaycheckPlanModel>
    {
        public Task<PaycheckPlanModel> Handle(GetPaycheckPlanQuery request, CancellationToken cancellationToken) =>
            plans.GetAsync(principal.UserId!, request.Today, cancellationToken);
    }

    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record PreviewPaycheckPlanCommand(PaycheckPlanInput Plan, DateOnly? Today = null) : IRequest<PaycheckPreviewModel>;

    public class PreviewPaycheckPlanCommandValidator : AbstractValidator<PreviewPaycheckPlanCommand>
    {
        public PreviewPaycheckPlanCommandValidator() => RuleFor(c => c.Plan).NotNull().WithMessage("Nothing to preview.");
    }

    public class PreviewPaycheckPlanCommandHandler(IPaycheckPlanService plans, IClaimsPrincipalAccessor principal) : IRequestHandler<PreviewPaycheckPlanCommand, PaycheckPreviewModel>
    {
        public Task<PaycheckPreviewModel> Handle(PreviewPaycheckPlanCommand request, CancellationToken cancellationToken) =>
            plans.PreviewAsync(principal.UserId!, request.Plan, request.Today, cancellationToken);
    }

    /// <summary>The person tapped Plan complete. Claude never calls this; only the page does.</summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SavePaycheckPlanCommand(PaycheckPlanInput Plan, DateOnly? Today = null) : IRequest<AssistantDraftResult>;

    public class SavePaycheckPlanCommandValidator : AbstractValidator<SavePaycheckPlanCommand>
    {
        public SavePaycheckPlanCommandValidator() => RuleFor(c => c.Plan).NotNull().WithMessage("Nothing to save.");
    }

    public class SavePaycheckPlanCommandHandler(IPaycheckPlanService plans, IClaimsPrincipalAccessor principal) : IRequestHandler<SavePaycheckPlanCommand, AssistantDraftResult>
    {
        public Task<AssistantDraftResult> Handle(SavePaycheckPlanCommand request, CancellationToken cancellationToken) =>
            plans.SaveAsync(principal.UserId!, request.Plan, request.Today, cancellationToken);
    }
}
