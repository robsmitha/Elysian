using Elysian.Application.Features.Assistant.Models;

namespace Elysian.Application.Interfaces
{
    /// <summary>Views on demand (docs/agent-first-plan.md §8): saved layouts, filled with live numbers when opened.</summary>
    public interface IViewService
    {
        Task<List<SavedViewSummary>> ListAsync(string userId, CancellationToken cancellationToken = default);
        Task<ViewModel> GetAsync(string userId, Guid viewId, DateOnly? today = null, CancellationToken cancellationToken = default);
        /// <summary>Fills a layout that isn't saved (yet)</summary>
        Task<ViewModel> RenderAsync(string userId, ViewSpec spec, DateOnly? today = null, CancellationToken cancellationToken = default);
        Task<SavedViewSummary> SaveAsync(string userId, SaveViewModel model, CancellationToken cancellationToken = default);
        Task DeleteAsync(string userId, Guid viewId, CancellationToken cancellationToken = default);
    }

    /// <summary>The Plan page's notices (docs/agent-first-plan.md §7), worked out from current balances whenever they're asked for.</summary>
    public interface IPlannerNoticeService
    {
        Task<List<PlannerNoticeModel>> GetAsync(string userId, DateOnly? today = null, CancellationToken cancellationToken = default);
        /// <summary>The person closed a notice: it doesn't come back</summary>
        Task DismissAsync(string userId, string key, CancellationToken cancellationToken = default);
    }
}
