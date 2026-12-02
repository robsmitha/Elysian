using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Features.Financial.Models;

namespace Elysian.Application.Interfaces
{
    /// <summary>Build a plan (robsmitha.com docs/paycheck-plan.md): the plan paycheck by paycheck, previewed and saved</summary>
    public interface IPaycheckPlanService
    {
        /// <summary>The saved plan to edit, its preview, bills found in recurring charges, and the categories a bill can be</summary>
        Task<PaycheckPlanModel> GetAsync(string userId, DateOnly? today = null, CancellationToken cancellationToken = default);
        /// <summary>An edited plan worked out paycheck by paycheck. Writes nothing.</summary>
        Task<PaycheckPreviewModel> PreviewAsync(string userId, PaycheckPlanInput input, DateOnly? today = null, CancellationToken cancellationToken = default);
        /// <summary>Saves the plan as one draft, applied at once and undone as one (UndoAssistantDraft). The paycheck is saved as the budget's income.</summary>
        Task<AssistantDraftResult> SaveAsync(string userId, PaycheckPlanInput input, DateOnly? today = null, CancellationToken cancellationToken = default);
    }
}
