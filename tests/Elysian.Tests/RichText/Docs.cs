using System.Text.Json;

namespace Elysian.Tests.RichText
{
    /// <summary>
    /// Formatted words for tests, written the way a request sends them: small pieces of JSON put together.
    /// Every piece is a string, so a test can also put in something that should be refused.
    /// </summary>
    public static class Docs
    {
        public static JsonElement Json(string json)
        {
            using var parsed = JsonDocument.Parse(json);
            return parsed.RootElement.Clone();
        }

        private static string Quote(string value) => JsonSerializer.Serialize(value, Elysian.Application.Features.RichText.RichText.Canonical);

        /// <summary>A run of words, with marks: "bold", "italic", "underline", or a link written as its address</summary>
        public static string T(string text, params string[] marks) =>
            "{\"type\":\"text\",\"text\":" + Quote(text) + (marks.Length == 0 ? "" : ",\"marks\":[" + string.Join(",", marks.Select(Mark)) + "]") + "}";

        private static string Mark(string mark) => mark is "bold" or "italic" or "underline"
            ? "{\"type\":\"" + mark + "\"}"
            : "{\"type\":\"link\",\"attrs\":{\"href\":" + Quote(mark) + "}}";

        public static string Tag(string name) => "{\"type\":\"mergeTag\",\"attrs\":{\"name\":" + Quote(name) + "}}";

        public const string Break = """{"type":"hardBreak"}""";

        public const string Rule = """{"type":"horizontalRule"}""";

        public static string P(params string[] inline) =>
            inline.Length == 0 ? """{"type":"paragraph"}""" : $$"""{"type":"paragraph","content":[{{string.Join(",", inline)}}]}""";

        public static string H(int level, params string[] inline) =>
            $$"""{"type":"heading","attrs":{"level":{{level}}},"content":[{{string.Join(",", inline)}}]}""";

        /// <summary>A bulleted list of one-paragraph items</summary>
        public static string Ul(params string[] items) =>
            "{\"type\":\"bulletList\",\"content\":[" + string.Join(",", items.Select(item => "{\"type\":\"listItem\",\"content\":[" + item + "]}")) + "]}";

        public static string Quoted(params string[] paragraphs) => $$"""{"type":"blockquote","content":[{{string.Join(",", paragraphs)}}]}""";

        public static string Photo(Guid id, string? caption = null) =>
            "{\"type\":\"photo\",\"attrs\":{\"photoId\":\"" + id + "\"" + (caption == null ? "" : ",\"caption\":" + Quote(caption)) + "}}";

        public static string Button(string label, string href) => "{\"type\":\"button\",\"attrs\":{\"label\":" + Quote(label) + ",\"href\":" + Quote(href) + "}}";

        public static string Doc(params string[] blocks) => $$"""{"type":"doc","content":[{{string.Join(",", blocks)}}]}""";

        /// <summary>A document of these blocks, as a request carries it</summary>
        public static JsonElement Of(params string[] blocks) => Json(Doc(blocks));

        /// <summary>A document of plain paragraphs</summary>
        public static JsonElement Words(params string[] paragraphs) => Of([.. paragraphs.Select(p => P(T(p)))]);

        /// <summary>Words sent as a string, as a client from before there was an editor sends them</summary>
        public static JsonElement Str(string text) => JsonSerializer.SerializeToElement(text);

        /// <summary>A response's document as the JSON that is stored, or null</summary>
        public static string? Stored(JsonElement? doc) => doc?.GetRawText();

        private static readonly Elysian.Application.Features.RichText.RichTextPreset Anything = new("test",
            ["paragraph", "heading", "bulletList", "orderedList", "blockquote", "horizontalRule", "photo", "button"], [2, 3],
            ["bold", "italic", "underline", "link"], ["https", "mailto", "path"], true);

        /// <summary>A response's document as its plain words, whatever kind it is; tags as <c>{{name}}</c></summary>
        public static string Text(JsonElement? doc)
        {
            if (doc is not { } given)
            {
                return string.Empty;
            }
            var raw = given.GetRawText();
            var tags = System.Text.RegularExpressions.Regex.Matches(raw, "\"name\":\"([a-z_]+)\"").Select(m => m.Groups[1].Value).Distinct().ToArray();
            return Elysian.Application.Features.RichText.RichText.PlainText(Elysian.Application.Features.RichText.RichText.Read(raw, Anything, tags));
        }

        /// <summary>Stored words (a document's JSON, or text from before there was an editor) as plain words</summary>
        public static string TextOf(string? stored) => stored == null ? string.Empty : stored.StartsWith('{') ? Text(Json(stored)) : stored;

        /// <summary>The types of a document's blocks, in order</summary>
        public static string[] Types(JsonElement? doc) =>
            doc is { } d && d.TryGetProperty("content", out var content) ? [.. content.EnumerateArray().Select(b => b.GetProperty("type").GetString()!)] : [];
    }
}
