using System.Text.Json;

namespace Elysian.Infrastructure.Assistant
{
    // The stand-in's answers for market scanners (robsmitha.com docs/market-scanners-plan.md, Part 2), so the night's
    // reading, its summary and the weekly review run offline. Switches in an item's text, for tests and local dev:
    // "#supports" and "#contradicts" label it so, quoting its first words; "#elsewhere" says it's about another
    // company; "#misquote" quotes words that aren't in it. Anything else is "neutral".
    public partial class FakeAssistantModel
    {
        public const string ItemsTag = "<items>";
        public const string NightTag = "<night>";
        public const string WeekTag = "<week>";
        public const string WordsTag = "<words>";

        /// <summary>True when the request is one of the scanners' (the reader, the night's summary, the week's review or a rule from words)</summary>
        public static bool IsScanner(ModelRequest request) => Sent(request) is { } text
            && (text.Contains(ItemsTag, StringComparison.Ordinal) || text.Contains(NightTag, StringComparison.Ordinal) || text.Contains(WeekTag, StringComparison.Ordinal)
                || text.Contains(WordsTag, StringComparison.Ordinal));

        private static string? Sent(ModelRequest request) => request.Messages.OfType<UserText>().FirstOrDefault()?.Text;

        /// <summary>The answer to a scanner request, at once: a batch has no one waiting on it</summary>
        public static ModelResponse Scanner(ModelRequest request)
        {
            var text = Sent(request) ?? "";
            if (text.Contains(ItemsTag, StringComparison.Ordinal)) return Reading(text);
            if (text.Contains(WordsTag, StringComparison.Ordinal)) return Draft(Between(text, "words"));
            var tag = text.Contains(NightTag, StringComparison.Ordinal) ? "night" : "week";
            return Sentences(Between(text, tag));
        }

        private static string Between(string text, string tag)
        {
            var start = text.IndexOf($"<{tag}>", StringComparison.Ordinal) + tag.Length + 2;
            var end = text.IndexOf($"</{tag}>", start, StringComparison.Ordinal);
            return end < 0 ? "{}" : text[start..end];
        }

        private static ModelResponse Reading(string message)
        {
            using var items = JsonDocument.Parse(Between(message, "items"));
            var answer = JsonSerializer.Serialize(new
            {
                items = items.RootElement.EnumerateArray().Select(i =>
                {
                    var text = i.GetProperty("text").GetString() ?? "";
                    var first = string.Join(' ', text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(w => !w.StartsWith('#')).Take(6));
                    var stance = text.Contains("#supports") || text.Contains("#misquote") ? "supports" : text.Contains("#contradicts") ? "contradicts"
                        : text.Contains("#elsewhere") ? "not_about_this_company" : "neutral";
                    return new
                    {
                        id = i.GetProperty("id").GetString(),
                        about_company = stance != "not_about_this_company",
                        stance,
                        quote = text.Contains("#misquote") ? "words that are nowhere in it" : stance is "supports" or "contradicts" ? first : "",
                    };
                }),
            });
            return new ModelResponse(ModelStop.EndTurn, answer, [], new ModelUsage(900, 120, 0, 0), Name, null);
        }

        /// <summary>
        /// A rule from words: always the same small rule, whatever was asked, so the form's flow can be seen offline.
        /// Switches in the words: "#advice" and "#nothing" answer that there is no rule; "#down" points it down;
        /// "#wide" gives a look-back the rule reader refuses; "#hype" gives it a name the page won't show.
        /// </summary>
        private static ModelResponse Draft(string words)
        {
            var outcome = words.Contains("#advice") ? "asks_for_advice" : words.Contains("#nothing") ? "nothing_fits" : "rule";
            var answer = JsonSerializer.Serialize(new
            {
                outcome,
                left_out = words.Contains("#news") ? new[] { "news" } : [],
                name = words.Contains("#hype") ? "Sure winners to buy" : "Close above the 200-day average, RSI low",
                direction = words.Contains("#down") ? "down" : "up",
                conditions = new[]
                {
                    new { left = "close", left_bars = 0, op = ">", by = 0.0, right = "sma", right_bars = words.Contains("#wide") ? 5000 : 200, right_times = 1.0, right_number = 0.0, span = "today", span_bars = 0 },
                    new { left = "rsi", left_bars = 2, op = "<", by = 0.0, right = "number", right_bars = 0, right_times = 1.0, right_number = 10.0, span = "today", span_bars = 0 },
                },
                spy_above_days = 0, first_day = false, weekly_agrees = false, trigger = "next_open", valid_bars = 0,
                invalidation = "atr", invalidation_value = 2.0, target = "atr", target_value = 2.0, horizon_bars = 5,
            });
            return new ModelResponse(ModelStop.EndTurn, answer, [], new ModelUsage(2400, 260, 0, 0), Name, null);
        }

        /// <summary>The night's summary or the week's review: the first two facts, word for word, so the checks pass offline</summary>
        private static ModelResponse Sentences(string json)
        {
            using var facts = JsonDocument.Parse(json);
            var lines = facts.RootElement.TryGetProperty("facts", out var list) && list.ValueKind == JsonValueKind.Array
                ? list.EnumerateArray().Select(f => f.GetString() ?? "").Where(f => f.Length > 0).Take(2).ToList() : [];
            var answer = JsonSerializer.Serialize(new { sentences = lines });
            return new ModelResponse(ModelStop.EndTurn, answer, [], new ModelUsage(1500, 200, 0, 0), Name, null);
        }
    }
}
