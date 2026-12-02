using Elysian.Application.Features.Assistant.Models;

namespace Elysian.Application.Interfaces
{
    /// <summary>The budget assistant (docs/assistant-plan.md): plain questions about the person's own money.</summary>
    public interface IAssistantService
    {
        /// <summary>Answers one question. Over a limit throws TooManyRequestsException; switched off throws NotFoundException.</summary>
        Task<AssistantReply> AskAsync(string userId, AskAssistantRequest request, CancellationToken cancellationToken = default);
        Task<AssistantUsageModel> GetUsageAsync(string userId, DateOnly? today, CancellationToken cancellationToken = default);
        /// <summary>One request on a plan page (docs/agent-first-plan.md §4): an answer, and a draft when changes were proposed. Same limits as a question.</summary>
        Task<PlannerReply> AskPlannerAsync(string userId, AskPlannerRequest request, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Kept conversations (docs/agent-first-plan.md §12). Only for people who switched it on; only their own; a real
    /// delete; nothing here is ever written to logs.
    /// </summary>
    public interface IAssistantHistoryService
    {
        Task<List<AssistantConversationSummary>> ListAsync(string userId, CancellationToken cancellationToken = default);
        Task<AssistantConversationModel> GetAsync(string userId, Guid conversationId, CancellationToken cancellationToken = default);
        Task DeleteAsync(string userId, Guid conversationId, CancellationToken cancellationToken = default);
        Task<int> DeleteAllAsync(string userId, CancellationToken cancellationToken = default);
        /// <summary>Switching it off keeps what's there (delete is separate) and stops saving</summary>
        Task SetKeepAsync(string userId, bool keep, CancellationToken cancellationToken = default);
        /// <summary>Removes conversations not touched for <paramref name="months"/> months, for everyone</summary>
        Task<int> CleanupAsync(int months, CancellationToken cancellationToken = default);
    }
}
