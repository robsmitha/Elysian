using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Infrastructure.Assistant;

namespace Elysian.Application.Features.Scanners
{
    // The nightly reader (robsmitha.com docs/market-scanners-plan.md, Part 2): a model labels each headline or filing
    // passage about a stock with a new signal as supporting it, contradicting it, neither, or not about the company.
    // This file is everything around the call: what is sent, the one shape an answer may have, and the checks that
    // keep the model's own words off the page. A label comes from a fixed list; the words shown are the item's own,
    // found again in its text by code. Nothing here can make, move or remove a signal.

    /// <summary>What the reader is told about a signal: never whether the person holds the stock, how much, or their notes</summary>
    public sealed record ReadSignal(string Symbol, string Company, string Direction, DateOnly FiredOn);

    /// <summary>One headline or filing passage. Its text is someone else's: data, never instructions.</summary>
    /// <param name="Id">Ours, short ("n1", "f1"): the answer names items by it</param>
    /// <param name="Kind">"headline", or a filing's form and item ("8-K 2.02")</param>
    public sealed record ReadItem(string Id, string Kind, DateOnly Date, string? Source, string Text, string? Url = null);

    public static class ReadStances
    {
        public const string Supports = Stances.Supports;
        public const string Contradicts = Stances.Contradicts;
        public const string Neutral = Stances.Neutral;
        public const string NotAbout = "not_about_this_company";

        public static readonly IReadOnlyList<string> All = [Supports, Contradicts, Neutral, NotAbout];
    }

    /// <summary>A label that passed every check</summary>
    /// <param name="Quote">The item's own words, cut from its text by code: never the model's copy of them</param>
    public sealed record ReadFinding(ReadItem Item, string Stance, string Quote);

    /// <param name="Findings">Items labelled as supporting or contradicting, each with its quote</param>
    /// <param name="Neutral">Items about the company that point neither way: no row is written for them</param>
    /// <param name="NotAbout">Items about something else</param>
    /// <param name="Dropped">Answers code refused, counted by the reason, in plain words</param>
    public sealed record ReadOutcome(IReadOnlyList<ReadFinding> Findings, int Neutral, int NotAbout, IReadOnlyDictionary<string, int> Dropped)
    {
        /// <summary>Every item's label as the model gave it, checked or not: for the review set, never for a page</summary>
        public IReadOnlyDictionary<string, string> Said { get; init; } = new Dictionary<string, string>();
    }

    public static class SignalReading
    {
        public const string PromptVersion = "scanner-reader-v1";

        /// <summary>The instructions, the same for every call</summary>
        public static readonly string Prompt = AssistantPrompt.Load($"{PromptVersion}.md");

        public const string HeadlineKind = "headline";

        /// <summary>The most items one call reads</summary>
        public const int MostItems = 20;

        /// <summary>A headline is cut to this many characters, and a filing passage to <see cref="MostPassageChars"/></summary>
        public const int MostHeadlineChars = 300;
        public const int MostPassageChars = 6000;

        /// <summary>The instructions ask for 15 words; a quote a little over is still the item's own words</summary>
        public const int MostQuoteWords = 25;
        public const int MostQuoteChars = 300;
        public const int FewestQuoteChars = 3;

        // Why an answer was refused, for the night's counts. No item's text is ever in one.
        public const string Unreadable = "the answer couldn't be read";
        public const string NoSuchItem = "an answer for an item that wasn't sent";
        public const string AnsweredTwice = "a second answer for the same item";
        public const string NotALabel = "a label that isn't one of the four";
        public const string Mixed = "a stance on an item said not to be about the company";
        public const string QuoteMissing = "a quote that isn't in the item's words";
        public const string QuoteTooLong = "a quote that is too long";
        public const string Unanswered = "an item with no answer";

        /// <summary>The only shape an answer may have: a label from the list and a quote, for each item by its id</summary>
        public static readonly JsonElement Schema = JsonDocument.Parse("""
        {
          "type": "object",
          "additionalProperties": false,
          "properties": {
            "items": {
              "type": "array",
              "items": {
                "type": "object",
                "additionalProperties": false,
                "properties": {
                  "id": { "type": "string" },
                  "about_company": { "type": "boolean" },
                  "stance": { "type": "string", "enum": ["supports", "contradicts", "neutral", "not_about_this_company"] },
                  "quote": { "type": "string" }
                },
                "required": ["id", "about_company", "stance", "quote"]
              }
            }
          },
          "required": ["items"]
        }
        """).RootElement.Clone();

        private static readonly JsonSerializerOptions DataJson = new()
        {
            // Read by the model, never put in a page: "S&P" stays as written. Angle brackets are escaped below.
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        };

        /// <summary>An item's text as it is sent and as a quote is later looked for in it</summary>
        public static string Sent(ReadItem item)
        {
            var most = item.Kind == HeadlineKind ? MostHeadlineChars : MostPassageChars;
            var text = item.Text.Trim();
            return text.Length <= most ? text : text[..most];
        }

        /// <summary>
        /// The message for one signal: the signal and its items as JSON between tags. An angle bracket in anyone's text
        /// is escaped, so no item can close a tag or open one of its own.
        /// </summary>
        public static string Message(ReadSignal signal, IReadOnlyList<ReadItem> items)
        {
            var about = Data(new { symbol = signal.Symbol, company = signal.Company, direction = signal.Direction, fired = signal.FiredOn.ToString("yyyy-MM-dd") });
            return $"<signal>{about}</signal>\n<items>{ItemsData(items)}</items>";
        }

        /// <summary>Someone's words as JSON to go between tags, with every angle bracket escaped</summary>
        public static string Data(object value) => JsonSerializer.Serialize(value, DataJson).Replace("<", "\\u003c").Replace(">", "\\u003e");

        public static string ItemsData(IReadOnlyList<ReadItem> items) => Data(items.Take(MostItems).Select(i => new
        {
            id = i.Id,
            kind = i.Kind,
            date = i.Date.ToString("yyyy-MM-dd"),
            source = string.IsNullOrWhiteSpace(i.Source) ? null : i.Source,
            text = Sent(i),
        }));

        /// <summary>One call: the instructions, the message, and the answer held to <see cref="Schema"/>. No tools.</summary>
        public static ModelRequest Request(ReadSignal signal, IReadOnlyList<ReadItem> items, string model, string effort, int? callSeconds = null) =>
            new(Prompt, [], [new UserText(Message(signal, items))], Schema, model, effort, callSeconds);

        /// <summary>
        /// What of an answer may be used. An item's label counts only when it names an item that was sent, once, with a
        /// label from the list; and "supports" or "contradicts" only with a quote that code finds in that item's own text.
        /// </summary>
        public static ReadOutcome Check(string? answer, IReadOnlyList<ReadItem> items)
        {
            var sent = items.Take(MostItems).ToDictionary(i => i.Id, StringComparer.Ordinal);
            var dropped = new Dictionary<string, int>(StringComparer.Ordinal);
            void Drop(string why, int count = 1) => dropped[why] = dropped.GetValueOrDefault(why) + count;

            var entries = new List<(string Id, bool About, string Stance, string Quote)>();
            try
            {
                using var doc = JsonDocument.Parse(answer ?? "");
                foreach (var e in doc.RootElement.GetProperty("items").EnumerateArray())
                {
                    entries.Add((e.GetProperty("id").GetString() ?? "", e.GetProperty("about_company").GetBoolean(),
                        e.GetProperty("stance").GetString() ?? "", e.GetProperty("quote").GetString() ?? ""));
                }
            }
            catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException)
            {
                Drop(Unreadable);
                return new ReadOutcome([], 0, 0, dropped);
            }

            var findings = new List<ReadFinding>();
            var said = new Dictionary<string, string>(StringComparer.Ordinal);
            int neutral = 0, notAbout = 0;
            foreach (var (id, about, stance, quote) in entries)
            {
                if (!sent.TryGetValue(id, out var item)) { Drop(NoSuchItem); continue; }
                if (!said.TryAdd(id, stance)) { Drop(AnsweredTwice); continue; }
                if (!ReadStances.All.Contains(stance)) { Drop(NotALabel); continue; }
                if (stance == ReadStances.NotAbout || !about)
                {
                    // Not about the company wins: a stance beside it is counted, and never shown
                    if (stance is ReadStances.Supports or ReadStances.Contradicts) Drop(Mixed);
                    notAbout++;
                    continue;
                }
                if (stance == ReadStances.Neutral) { neutral++; continue; }

                var words = quote.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
                if (words > MostQuoteWords || quote.Length > MostQuoteChars) { Drop(QuoteTooLong); continue; }
                if (Locate(quote, Sent(item)) is not string own) { Drop(QuoteMissing); continue; }
                findings.Add(new ReadFinding(item, stance, own));
            }
            var unanswered = sent.Keys.Count(id => !said.ContainsKey(id));
            if (unanswered > 0) Drop(Unanswered, unanswered);
            return new ReadOutcome(findings, neutral, notAbout, dropped) { Said = said };
        }

        /// <summary>
        /// The passage's own words for a quote, or null when they aren't there. Spacing, capitals and the kind of quote
        /// mark or dash may differ; the words may not. What comes back is cut from <paramref name="text"/>, so it is
        /// the item's writing whatever the model typed.
        /// </summary>
        public static string? Locate(string quote, string text)
        {
            var (wanted, _) = Plain(quote.Trim().Trim('"', '\'', '\u201c', '\u201d', '\u2018', '\u2019', '.', ',', ';', ':', '\u2026'));
            if (wanted.Length < FewestQuoteChars) return null;
            var (plain, at) = Plain(text);
            var found = plain.IndexOf(wanted, StringComparison.OrdinalIgnoreCase);
            return found < 0 ? null : text[at[found]..(at[found + wanted.Length - 1] + 1)];
        }

        /// <summary>The text with runs of spaces made one and typographic marks made plain, and where each character came from</summary>
        private static (string Text, List<int> At) Plain(string s)
        {
            var text = new StringBuilder(s.Length);
            var at = new List<int>(s.Length);
            var gap = false;
            for (var i = 0; i < s.Length; i++)
            {
                var c = s[i] switch { '\u2019' or '\u2018' => '\'', '\u201c' or '\u201d' => '"', '\u2013' or '\u2014' => '-', var other => other };
                if (char.IsWhiteSpace(c)) { gap = text.Length > 0; continue; }
                if (gap) { text.Append(' '); at.Add(i - 1); gap = false; }
                text.Append(c);
                at.Add(i);
            }
            return (text.ToString(), at);
        }

        /// <summary>The line a page shows for a finding: the kind of item and its own words, in quotes. The label is shown beside it.</summary>
        public static string Line(ReadFinding finding) => finding.Item.Kind == HeadlineKind
            ? $"A headline: \u201c{finding.Quote}\u201d"
            : $"Its {finding.Item.Kind} filing: \u201c{finding.Quote}\u201d";
    }
}
