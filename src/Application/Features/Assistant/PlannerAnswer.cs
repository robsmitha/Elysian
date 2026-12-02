using System.Text.Json;
using System.Text.Json.Nodes;
using Elysian.Application.Features.Assistant.Models;

namespace Elysian.Application.Features.Assistant
{
    /// <summary>An option in a comparison as the model names it: a label and the simulate_debt_plan call it stands for</summary>
    public record PlannerOptionRef(string Label, string SimulateCallId);

    /// <summary>
    /// The planner's reply as it arrives (docs/agent-first-plan.md §4): the same core as a drawer answer
    /// (<see cref="AnswerDraft"/>), plus a title for the draft, how the request was read, questions and options.
    /// </summary>
    public record PlannerAnswer(string Status, string Title, AnswerDraft Draft, List<AssistantUnderstood> Understood,
        List<PlannerQuestion> Questions, List<PlannerOptionRef> Options)
    {
        public static readonly string[] Statuses = ["drafted", "answered", "needs_clarification", "no_data", "out_of_scope"];
        public const int MaxUnderstood = 8;
        public const int MaxQuestions = 2;
        public const int MaxOptions = 3;

        /// <summary>The reply JSON, or null when it isn't the agreed shape</summary>
        public static PlannerAnswer? Parse(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            try
            {
                if (JsonNode.Parse(text) is not JsonObject root) return null;
                var status = root["status"]?.GetValueKind() == JsonValueKind.String ? root["status"]!.GetValue<string>().Trim() : "";
                if (!Statuses.Contains(status)) return null;
                // The shared checks know the drawer's statuses; "drafted" is an answer with a draft
                root["status"] = status == "drafted" ? "answered" : status;
                var draft = AnswerChecks.Parse(root.ToJsonString());
                if (draft == null) return null;

                using var doc = JsonDocument.Parse(text);
                var e = doc.RootElement;
                var understood = Array(e, "understood")
                    .Select(u => new AssistantUnderstood(Short(Str(u, "label"), 80), Short(Str(u, "value"), 160)))
                    .Where(u => u.Label.Length > 0 && u.Value.Length > 0).Take(MaxUnderstood).ToList();
                var questions = Array(e, "questions")
                    .Select(q => new PlannerQuestion(Short(Str(q, "question"), 300),
                        Array(q, "options").Where(o => o.ValueKind == JsonValueKind.String).Select(o => Short(o.GetString()!.Trim(), 60)).Where(o => o.Length > 0).Take(4).ToList()))
                    .Where(q => q.Question.Length > 0).Take(MaxQuestions).ToList();
                var options = Array(e, "options")
                    .Select(o => new PlannerOptionRef(Short(Str(o, "label"), 80), Str(o, "simulate_call_id")))
                    .Where(o => o.Label.Length > 0 && o.SimulateCallId.Length > 0).Take(MaxOptions).ToList();
                return new PlannerAnswer(status, Short(Str(e, "title"), 120), draft, understood, questions, options);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// The drawer's checks on the answer and highlights, and the same number check on how the request was read and
        /// on the questions. While a draft is waiting, the answer mustn't say it's done.
        /// </summary>
        public static AnswerCheckResult Check(PlannerAnswer answer, IReadOnlyCollection<decimal> supported, string request,
            IReadOnlySet<string> allowedLinks, IReadOnlySet<string> chartToolCallIds, bool hasDraft)
        {
            var proposed = hasDraft ? new HashSet<string> { "draft" } : null;
            var main = AnswerChecks.Check(answer.Draft, supported, request, allowedLinks, chartToolCallIds, proposed);
            var others = answer.Understood.Select(u => u.Value).Concat(answer.Questions.Select(q => q.Question))
                .Select(v => new AssistantHighlight("x", v)).ToList();
            var extra = AnswerChecks.Check(answer.Draft with { Answer = "", Highlights = others }, supported, request, allowedLinks, chartToolCallIds);
            var problems = main.UnsupportedNumbers.Concat(extra.UnsupportedNumbers).Distinct().ToList();
            return main with { UnsupportedNumbers = problems };
        }

        private static string Short(string text, int max) => text.Length > max ? text[..max] : text;

        private static string Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

        private static IEnumerable<JsonElement> Array(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().ToList() : [];
    }
}
