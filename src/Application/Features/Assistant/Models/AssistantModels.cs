namespace Elysian.Application.Features.Assistant.Models
{
    /// <summary>An earlier exchange, sent back as plain text: "user" or "assistant"</summary>
    public record AssistantTurn(string Role, string Text);

    /// <summary>
    /// A question from the drawer. <paramref name="Today"/> is the person's own date (time zone); <paramref name="Page"/>
    /// is where the drawer was opened, e.g. "budget" with "2026-11". <paramref name="CanChange"/> is whether they may
    /// confirm changes (budget write); without it, proposal cards are view only.
    /// </summary>
    public record AskAssistantRequest(string Question, List<AssistantTurn>? History, DateOnly? Today, string? Page, string? PageMonth, bool CanChange = true,
        /// <summary>A kept conversation this question continues (docs/agent-first-plan.md §12)</summary>
        Guid? ConversationId = null);

    public record AssistantHighlight(string Label, string Value);

    public record AssistantLink(string Label, string To);

    /// <summary>Chart data copied from a tool result by the server; the model never writes these numbers</summary>
    public record AssistantChart(string Kind, string Title, List<string> Labels, List<decimal> Values, bool LastIsPartial, decimal? Average);

    /// <summary>
    /// The reply. Status is "answered", "needs_clarification", "no_data", "out_of_scope" or "fallback" (couldn't
    /// answer reliably). Steps are plain labels for each lookup, for "How I got this". Action is a proposed change
    /// waiting for the person's Confirm (docs/assistant-actions-plan.md), or null.
    /// </summary>
    public record AssistantReply(
        string Status,
        string Answer,
        List<AssistantHighlight> Highlights,
        AssistantChart? Chart,
        List<AssistantLink> Links,
        List<string> FollowUps,
        List<string> Steps,
        AssistantUsageModel Usage,
        AssistantActionModel? Action = null,
        /// <summary>The kept conversation this exchange was saved to; null when history is off</summary>
        Guid? ConversationId = null);

    /// <summary>Questions left today. ResetsOn is the person's next date.</summary>
    public record AssistantUsageModel(bool Enabled, int DailyLimit, int UsedToday, int RemainingToday, DateOnly ResetsOn,
        /// <summary>The person has "Keep my history" switched on</summary>
        bool KeepsHistory = false);

    public record AssistantConversationSummary(Guid Id, string Surface, string Title, DateTimeOffset StartedAt, DateTimeOffset LastAt, int Exchanges);

    /// <summary>One kept message. Reply is an answer as the page showed it (an AssistantReply or a PlannerReply), for answers only.</summary>
    public record AssistantMessageModel(string Role, string Text, System.Text.Json.JsonElement? Reply, DateTimeOffset At);

    public record AssistantConversationModel(Guid Id, string Surface, string Title, DateTimeOffset StartedAt, DateTimeOffset LastAt, List<AssistantMessageModel> Messages);
}
