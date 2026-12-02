namespace Elysian.Application.Features.Assistant.Models
{
    // ---- views (docs/agent-first-plan.md §8) ----

    /// <summary>
    /// One block of a view. Type is "total", "trend", "breakdown", "transactions", "payoff", "cards" or "budget"; the
    /// rest are its filters, and each type uses the ones that apply to it. Range is a named period ("this_year",
    /// "last_3_months") so a saved view stays current.
    /// </summary>
    public class ViewBlockSpec
    {
        public string Type { get; set; } = "";
        public string? Title { get; set; }
        public string? Range { get; set; }
        public List<int>? CategoryIds { get; set; }
        public List<int>? AccountIds { get; set; }
        public string? Merchant { get; set; }
        public string? GroupBy { get; set; }
        public int? Months { get; set; }
        public int? Limit { get; set; }
        public string? Sort { get; set; }
    }

    /// <summary>A view's layout: what's saved. No numbers.</summary>
    public class ViewSpec
    {
        public string Title { get; set; } = "";
        public List<ViewBlockSpec> Blocks { get; set; } = [];
    }

    /// <summary>Format is "money" or "count"</summary>
    public record ViewNumber(string Label, decimal Value, string Format);

    /// <summary>A block with its numbers filled in by the server. Error says why a block couldn't be built.</summary>
    public record ViewBlockModel(string Type, string Title, string? Subtitle, List<ViewNumber> Numbers, AssistantChart? Chart,
        List<string>? Columns, List<List<string>>? Rows, AssistantLink? Link, string? Error);

    public record ViewModel(Guid? Id, string Title, bool Pinned, ViewSpec Spec, List<ViewBlockModel> Blocks, DateTimeOffset? UpdatedAt);

    public record SavedViewSummary(Guid Id, string Title, bool Pinned, int Blocks, DateTimeOffset UpdatedAt);

    public record SaveViewModel(Guid? Id, ViewSpec Spec, bool Pinned);

    // ---- notices (docs/agent-first-plan.md §7) ----

    /// <summary>
    /// Something worth knowing on the Plan page: a transfer that posted, a 0% rate about to end, a planned payment due.
    /// Ask is a request to hand the planner with one tap; nothing changes because of a notice.
    /// Kind is "watch", "promo", "payment_due", "payment_missed", "card" or "behind". Tone is "info" or "warning".
    /// </summary>
    public record PlannerNoticeModel(string Key, string Kind, string Tone, string Title, string Text, string? Ask, AssistantLink? Link);
}
