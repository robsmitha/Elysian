using Elysian.Application.Interfaces;
using MediatR;

namespace Elysian.Application.Features.Assistant.Commands
{
    /// <summary>
    /// Removes the current tenant's old assistant proposals, drafts and finished changes, which are kept a week, and
    /// kept conversations older than a year (docs/agent-first-plan.md §12).
    /// Run as a tenant job, so it is only ever queued for tenants with the assistant module.
    /// </summary>
    /// <returns>What was done, in a line for the log</returns>
    public record CleanUpAssistantActionsCommand : IRequest<string>;

    public class CleanUpAssistantActionsCommandHandler(IAssistantActionService actions, IAssistantHistoryService? history = null) : IRequestHandler<CleanUpAssistantActionsCommand, string>
    {
        public const int KeepDays = 7;
        public const int KeepHistoryMonths = 12;

        public async Task<string> Handle(CleanUpAssistantActionsCommand request, CancellationToken cancellationToken)
        {
            var removed = await actions.CleanupAsync(KeepDays, cancellationToken);
            if (history == null) return $"Removed {removed} old assistant action(s)";
            var conversations = await history.CleanupAsync(KeepHistoryMonths, cancellationToken);
            return $"Removed {removed} old assistant action(s) and {conversations} old conversation(s)";
        }
    }
}
