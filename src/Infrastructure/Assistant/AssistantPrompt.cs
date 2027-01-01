using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// The system prompt (a versioned file, Prompts/assistant-v4.md, and its markets section for a tenant with investments)
    /// and the answer format. Both are the same on every request for a tenant, so they're cached; everything that changes
    /// per request goes in the user turn (<see cref="Context"/>).
    /// </summary>
    public static class AssistantPrompt
    {
        public const string Version = "assistant-v4";

        /// <summary>The budget prompt, for a tenant without the investments module</summary>
        public static readonly string System = Load($"{Version}.md");

        /// <summary>With the markets section, for a tenant whose drawer has the market tools</summary>
        public static readonly string WithMarkets = System.TrimEnd() + Environment.NewLine + Load($"{Version}-markets.md");

        /// <summary>With the Congress section too, for a tenant whose drawer has get_congress</summary>
        public static readonly string WithCongress = WithMarkets.TrimEnd() + Environment.NewLine + Load($"{Version}-congress.md");

        private static readonly string Web = Load($"{Version}-web.md");
        private static readonly string WithMarketsAndWeb = WithMarkets.TrimEnd() + Environment.NewLine + Web;
        private static readonly string WithCongressAndWeb = WithCongress.TrimEnd() + Environment.NewLine + Web;

        /// <summary>The prompt for a drawer's tools: the web section only beside the market tools and with search_web offered</summary>
        public static string SystemFor(bool markets, bool congress = false, bool web = false) =>
            markets && congress ? (web ? WithCongressAndWeb : WithCongress) : markets ? (web ? WithMarketsAndWeb : WithMarkets) : System;

        /// <summary>The answer format, with quotes beside the market tools (search_filings, and search_web when it's on)</summary>
        public static JsonElement AnswerSchemaFor(bool markets) => markets ? AnswerSchemaWithQuotes : AnswerSchema;

        public static readonly JsonElement AnswerSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["status", "answer", "highlights", "chart_kind", "chart_tool_call_id", "links", "sources", "follow_ups", "action_id"],
          "properties": {
            "status": { "type": "string", "enum": ["answered", "needs_clarification", "no_data", "out_of_scope"] },
            "answer": { "type": "string" },
            "highlights": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["label", "value", "call_id"],
                "properties": { "label": { "type": "string" }, "value": { "type": "string" }, "call_id": { "type": "string" } }
              }
            },
            "chart_kind": { "type": "string", "enum": ["none", "bar", "line"] },
            "chart_tool_call_id": { "type": "string" },
            "links": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["label", "to"],
                "properties": { "label": { "type": "string" }, "to": { "type": "string" } }
              }
            },
            "sources": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "required": ["label", "url"],
                "properties": { "label": { "type": "string" }, "url": { "type": "string" } }
              }
            },
            "follow_ups": { "type": "array", "items": { "type": "string" } },
            "action_id": { "type": "string" }
          }
        }
        """).RootElement.Clone();

        /// <summary>With quotes from web passages, each a passage's id and its words (robsmitha.com docs/markets-assistant-review.md, Phase 4)</summary>
        public static readonly JsonElement AnswerSchemaWithQuotes = WithQuotes(AnswerSchema);

        private static JsonElement WithQuotes(JsonElement schema)
        {
            var node = global::System.Text.Json.Nodes.JsonNode.Parse(schema.GetRawText())!.AsObject();
            node["required"]!.AsArray().Add("quotes");
            node["properties"]!.AsObject()["quotes"] = global::System.Text.Json.Nodes.JsonNode.Parse("""
                {
                  "type": "array",
                  "items": {
                    "type": "object",
                    "additionalProperties": false,
                    "required": ["passage_id", "text"],
                    "properties": { "passage_id": { "type": "string" }, "text": { "type": "string" } }
                  }
                }
                """);
            return JsonDocument.Parse(node.ToJsonString()).RootElement.Clone();
        }

        public record ContextAccount(string Name, string? Mask, string Type, string Role);
        public record ContextCategory(int Id, string Name, string Group);

        private static readonly Dictionary<string, string> Pages = new()
        {
            ["payday"] = "Payday",
            ["budget"] = "Budget",
            ["transactions"] = "Transactions",
            ["goals"] = "Goals",
            ["debt"] = "Debt",
            ["months"] = "Months",
            ["plan"] = "Plan settings",
            ["markets"] = "Markets",
            ["markets-watch"] = "Markets, the watch list",
            ["markets-news"] = "Markets, news and filings",
            ["markets-calendar"] = "Markets, the calendar",
            ["markets-congress"] = "Markets, Congress trades",
            ["markets-stock"] = "Markets, a stock's page",
            ["markets-member"] = "Markets, a member of Congress's page",
            ["markets-briefings"] = "Markets, briefings",
            ["markets-scanners"] = "Markets, scanners",
            ["markets-signal"] = "Markets, a scanner signal's page",
            ["markets-briefing"] = "Markets, a briefing's page",
        };

        /// <summary>
        /// The short block at the top of the question: today, where the drawer was opened (with the stock or member on
        /// that page), the person's accounts and categories
        /// </summary>
        /// <param name="briefing">The briefing the question was asked from, when it's the person's own</param>
        public static string Context(DateOnly today, string? page, string? pageMonth, IReadOnlyList<ContextAccount> accounts,
            IReadOnlyList<ContextCategory> categories, string question, string? symbol = null, string? bioguide = null,
            AssistantTools.BriefingContext? briefing = null)
        {
            var sb = new StringBuilder();
            sb.Append("Today is ").Append(today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
              .Append(" (").Append(today.DayOfWeek).Append(").");
            if (page != null && Pages.TryGetValue(page, out var pageName))
            {
                sb.Append(" Opened from: ").Append(pageName);
                if (pageMonth != null && DateOnly.TryParseExact(pageMonth + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var m))
                {
                    sb.Append(", ").Append(m.ToString("MMMM yyyy", CultureInfo.InvariantCulture));
                }
                sb.Append('.');
                if (symbol != null && page == "markets-stock") sb.Append(" Looking at: ").Append(symbol).Append('.');
                if (bioguide != null && page == "markets-member") sb.Append(" Looking at the member with Bioguide id ").Append(bioguide).Append('.');
            }
            if (briefing != null)
            {
                sb.Append(" Asked from the person's market briefing of ").Append(briefing.Date.ToString("dddd, MMM d, yyyy", CultureInfo.InvariantCulture));
                if (briefing.Item is int item) sb.Append(", about item ").Append(item).Append(" (").Append(briefing.ItemHeading).Append(')');
                sb.Append(". Call get_briefing first.");
            }
            sb.AppendLine();
            sb.Append("Accounts: ").AppendLine(accounts.Count == 0 ? "none linked."
                : string.Join(", ", accounts.Select(a => $"{a.Name}{(a.Mask != null ? " ••" + a.Mask : "")} ({a.Type}, {a.Role})")) + ".");
            sb.Append("Categories: ").AppendLine(categories.Count == 0 ? "none."
                : string.Join(", ", categories.Select(c => $"{c.Name} ({c.Group}, id {c.Id})")) + ".");
            sb.AppendLine();
            sb.Append("Question: ").Append(question.Trim());
            return sb.ToString();
        }

        public static string Load(string file)
        {
            var name = $"Elysian.Assistant.Prompts.{file}";
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"The prompt {name} isn't embedded");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }
}
