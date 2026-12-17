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
        Guid? ConversationId = null,
        /// <summary>The stock page's symbol, when the drawer was opened on one</summary>
        string? Symbol = null,
        /// <summary>The member page's Bioguide id, when the drawer was opened on one</summary>
        string? Bioguide = null,
        /// <summary>The market briefing the question was asked from (its public id), and the item, when asked about one</summary>
        string? Briefing = null,
        int? BriefingItem = null);

    /// <param name="Provider">Where a market figure came from (finnhub, massive, sec, fred, bank), set by the server from the tool's fact</param>
    /// <param name="AsOf">The day or period that fact is for</param>
    /// <param name="Briefing">The date of the briefing the figure is from, as the briefing said it; null for a figure from now</param>
    public record AssistantHighlight(string Label, string Value, string? Provider = null, string? AsOf = null, string? Briefing = null)
    {
        /// <summary>The tool call the model says the value came from. Used to find its source; never sent to the page.</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string? CallId { get; init; }
    }

    /// <summary>A page on another site that a market tool returned and the allow-list accepts. Site is set by the server.</summary>
    public record AssistantSource(string Label, string Url, string? Site = null);

    /// <summary>
    /// Words the answer quotes from a page a web search returned, kept only when they appear in that page's cited text
    /// word for word. The site, title, link and date are the server's, from the search.
    /// </summary>
    public record AssistantQuote(string Text, string Site, string Title, string Url, string? Date);

    /// <summary>A page a web search returned, listed under the answer ("From the web") with its site and date</summary>
    public record AssistantWebPage(string Title, string Url, string Site, string? Date);

    /// <summary>A notice a data provider's terms ask for, set by the server from the tools that ran ("fred", "bargo", "lda")</summary>
    public record AssistantCredit(string Kind, string Text, string? Url = null);

    public record AssistantLink(string Label, string To);

    /// <summary>Chart data copied from a tool result by the server; the model never writes these numbers</summary>
    /// <param name="Series">The first series' name, when there are two</param>
    /// <param name="SecondValues">A second series on the same labels and scale (a stock and SPY, both from 100); null for one</param>
    public record AssistantChart(string Kind, string Title, List<string> Labels, List<decimal> Values, bool LastIsPartial, decimal? Average,
        string? Series = null, string? SecondSeries = null, List<decimal?>? SecondValues = null);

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
        Guid? ConversationId = null,
        /// <summary>Outside pages the answer points to, each from a tool result; null or empty for none</summary>
        List<AssistantSource>? Sources = null,
        /// <summary>Notices the data's providers ask for, beside any answer that used their data</summary>
        List<AssistantCredit>? Credits = null,
        /// <summary>Words quoted from web pages, each checked against the page's cited text; null for none</summary>
        List<AssistantQuote>? Quotes = null,
        /// <summary>The pages a web search returned for this answer; null when the web wasn't searched</summary>
        List<AssistantWebPage>? Web = null);

    /// <summary>Questions left today. ResetsOn is the person's next date.</summary>
    public record AssistantUsageModel(bool Enabled, int DailyLimit, int UsedToday, int RemainingToday, DateOnly ResetsOn,
        /// <summary>The person has "Keep my history" switched on</summary>
        bool KeepsHistory = false);

    public record AssistantConversationSummary(Guid Id, string Surface, string Title, DateTimeOffset StartedAt, DateTimeOffset LastAt, int Exchanges);

    /// <summary>One kept message. Reply is an answer as the page showed it (an AssistantReply or a PlannerReply), for answers only.</summary>
    public record AssistantMessageModel(string Role, string Text, System.Text.Json.JsonElement? Reply, DateTimeOffset At);

    public record AssistantConversationModel(Guid Id, string Surface, string Title, DateTimeOffset StartedAt, DateTimeOffset LastAt, List<AssistantMessageModel> Messages);
}
