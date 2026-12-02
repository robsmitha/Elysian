using Elysian.Application.Features.Financial.Models;

namespace Elysian.Application.Features.Assistant.Models
{
    /// <summary>One thing the planner took the request to mean: "Thursday" = "Thu Dec 3, your payday"</summary>
    public record AssistantUnderstood(string Label, string Value);

    /// <summary>A question the planner needs answered before the draft is right, with up to four answers to tap</summary>
    public record PlannerQuestion(string Question, List<string> Options);

    /// <summary>One option in a comparison: a schedule the simulator worked out, in the numbers a plan is judged by</summary>
    public record PlannerOption(
        string Label,
        string? DebtFreeMonth,
        int Months,
        decimal TotalInterest,
        /// <summary>The most paid in any one month, and the least in a month with payments</summary>
        decimal HighestMonth,
        decimal LowestMonth,
        List<PlannerOptionMiss> Missed,
        List<string> Warnings);

    public record PlannerOptionMiss(string Name, DateOnly PayoffBy, decimal StillOwed);

    /// <summary>
    /// A draft as a plan page shows it (docs/agent-first-plan.md §2): every change as a card, and, when it touches debts,
    /// the saved plan with the draft laid over it as a what-if the page sends to the simulator. Status is "proposed",
    /// "confirmed", "cancelled", "expired", "undone" or "failed".
    /// </summary>
    public record AssistantDraftModel(
        Guid Id,
        string Status,
        string Title,
        List<AssistantUnderstood> Understood,
        List<AssistantActionModel> Actions,
        SimulateDebtPlanModel? Simulation,
        DateTimeOffset CreatedAt,
        DateTimeOffset ExpiresAt,
        /// <summary>False when the person can see budgets but not change them</summary>
        bool CanApply,
        bool CanUndo,
        DateTimeOffset? UndoUntil,
        string? Result,
        /// <summary>Pages whose data the draft changes: "budget", "debt", "transactions", "cards"…</summary>
        List<string> Refresh,
        /// <summary>The budget targets the draft sets, for a page that lays them over its own copy</summary>
        List<DraftTargetModel>? Targets = null);

    public record DraftTargetModel(int Year, int Month, int CategoryId, string Name, decimal Amount);

    /// <summary>Outcome is "done", "stale" (it changed since it was drafted: check and apply again), "cancelled" or "undone"</summary>
    public record AssistantDraftResult(string Outcome, string Message, AssistantDraftModel Draft);

    public record AssistantDraftSummary(Guid Id, string Status, string Title, int Changes, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, bool CanUndo, string? Result);

    /// <summary>
    /// A request on a plan page. <paramref name="DraftId"/> continues an open draft (answering its question, or asking
    /// for a change to it). <paramref name="ConversationId"/> continues a kept conversation.
    /// </summary>
    public record AskPlannerRequest(string Request, List<AssistantTurn>? History, DateOnly? Today, string? Page, string? PageMonth,
        Guid? DraftId, Guid? ConversationId, bool CanChange = true);

    /// <summary>
    /// The planner's reply. Status is "drafted" (a draft is ready to review), "answered" (a question answered, nothing
    /// to apply), "needs_clarification" (see Questions), "no_data", "out_of_scope" or "fallback".
    /// </summary>
    public record PlannerReply(
        string Status,
        string Answer,
        List<AssistantHighlight> Highlights,
        List<AssistantUnderstood> Understood,
        List<PlannerQuestion> Questions,
        List<PlannerOption> Options,
        AssistantChart? Chart,
        List<AssistantLink> Links,
        List<string> FollowUps,
        List<string> Steps,
        AssistantUsageModel Usage,
        AssistantDraftModel? Draft = null,
        Guid? ConversationId = null,
        /// <summary>A view the planner built for this request (docs/agent-first-plan.md §8), ready to show and to save</summary>
        ViewModel? View = null);
}
