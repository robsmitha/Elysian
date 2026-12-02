using Elysian.Application.Features.Financial.Models;
using Elysian.Domain.Constants;

namespace Elysian.Application.Interfaces
{
    /// <summary>Credit cards month by month: charges, interest, payments and the real change (docs/agent-first-plan.md §3).</summary>
    public interface ICardService
    {
        /// <summary>One month for every linked credit card, with up to <paramref name="historyMonths"/> earlier months of totals</summary>
        Task<CardFlowModel> GetFlowAsync(string userId, DateOnly? month = null, int historyMonths = 5, DateOnly? today = null, CancellationToken cancellationToken = default);
        /// <summary>Pay in full, paying down, or null for no job</summary>
        Task SetJobAsync(string userId, int financialAccountId, CardJob? job, CancellationToken cancellationToken = default);
    }
}
