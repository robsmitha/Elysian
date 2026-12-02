using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using MediatR;

namespace Elysian.Application.Features.Assistant.Commands
{
    // ---- notices (docs/agent-first-plan.md §7) ----

    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetPlannerNoticesQuery(DateOnly? Today = null) : IRequest<List<PlannerNoticeModel>>;

    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record DismissPlannerNoticeCommand(string Key) : IRequest<Unit>;

    public class PlannerNoticeHandlers(IPlannerNoticeService notices, IClaimsPrincipalAccessor principal) :
        IRequestHandler<GetPlannerNoticesQuery, List<PlannerNoticeModel>>,
        IRequestHandler<DismissPlannerNoticeCommand, Unit>
    {
        public Task<List<PlannerNoticeModel>> Handle(GetPlannerNoticesQuery request, CancellationToken cancellationToken) =>
            notices.GetAsync(principal.UserId!, request.Today, cancellationToken);

        public async Task<Unit> Handle(DismissPlannerNoticeCommand request, CancellationToken cancellationToken)
        {
            await notices.DismissAsync(principal.UserId!, request.Key, cancellationToken);
            return Unit.Value;
        }
    }

    // ---- views (docs/agent-first-plan.md §8) ----

    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record ListSavedViewsQuery : IRequest<List<SavedViewSummary>>;

    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetSavedViewQuery(Guid ViewId, DateOnly? Today = null) : IRequest<ViewModel>;

    /// <summary>Fills a layout with today's numbers without saving it</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record RenderViewQuery(ViewSpec Spec, DateOnly? Today = null) : IRequest<ViewModel>;

    /// <summary>A view is the person's own layout, not budget data, so reading budgets is enough to keep one</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record SaveViewCommand(SaveViewModel View) : IRequest<SavedViewSummary>;

    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record DeleteSavedViewCommand(Guid ViewId) : IRequest<Unit>;

    public class ViewHandlers(IViewService views, IClaimsPrincipalAccessor principal) :
        IRequestHandler<ListSavedViewsQuery, List<SavedViewSummary>>,
        IRequestHandler<GetSavedViewQuery, ViewModel>,
        IRequestHandler<RenderViewQuery, ViewModel>,
        IRequestHandler<SaveViewCommand, SavedViewSummary>,
        IRequestHandler<DeleteSavedViewCommand, Unit>
    {
        public Task<List<SavedViewSummary>> Handle(ListSavedViewsQuery request, CancellationToken cancellationToken) => views.ListAsync(principal.UserId!, cancellationToken);

        public Task<ViewModel> Handle(GetSavedViewQuery request, CancellationToken cancellationToken) => views.GetAsync(principal.UserId!, request.ViewId, request.Today, cancellationToken);

        public Task<ViewModel> Handle(RenderViewQuery request, CancellationToken cancellationToken) => views.RenderAsync(principal.UserId!, request.Spec, request.Today, cancellationToken);

        public Task<SavedViewSummary> Handle(SaveViewCommand request, CancellationToken cancellationToken) => views.SaveAsync(principal.UserId!, request.View, cancellationToken);

        public async Task<Unit> Handle(DeleteSavedViewCommand request, CancellationToken cancellationToken)
        {
            await views.DeleteAsync(principal.UserId!, request.ViewId, cancellationToken);
            return Unit.Value;
        }
    }
}
