using System.Text.Json;
using Elysian.Application.Features.Assistant.Models;

namespace Elysian.Application.Interfaces
{
    /// <summary>
    /// The plan pages' buttons on a draft (docs/agent-first-plan.md §4). Claude can't reach any of these: it can only
    /// propose the changes a draft holds.
    /// </summary>
    public interface IAssistantDraftService
    {
        Task<AssistantDraftModel> GetDraftAsync(string userId, Guid draftId, bool canChange, DateOnly? today = null, CancellationToken cancellationToken = default);
        /// <summary>The last week's drafts, newest first</summary>
        Task<List<AssistantDraftSummary>> ListDraftsAsync(string userId, CancellationToken cancellationToken = default);
        /// <summary>Applies every open change except <paramref name="without"/>, in one transaction. A draft that moved since it was made comes back "stale" to check again.</summary>
        Task<AssistantDraftResult> ConfirmDraftAsync(string userId, Guid draftId, IReadOnlyCollection<Guid>? without, DateOnly? today = null, CancellationToken cancellationToken = default);
        Task<AssistantDraftResult> CancelDraftAsync(string userId, Guid draftId, CancellationToken cancellationToken = default);
        /// <summary>Puts back every change the draft made, skipping anything changed since</summary>
        Task<AssistantDraftResult> UndoDraftAsync(string userId, Guid draftId, CancellationToken cancellationToken = default);
        /// <summary>The person edited one change on the page (an amount, a date): it's checked and worked out again</summary>
        Task<AssistantDraftModel> ReviseDraftAsync(string userId, Guid draftId, Guid actionId, JsonElement patch, DateOnly? today = null, CancellationToken cancellationToken = default);
    }
}
