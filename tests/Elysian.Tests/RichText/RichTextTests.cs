using System.Text.Json;
using Elysian.Application.Features.RichText;

namespace Elysian.Tests.RichText
{
    using RichText = Elysian.Application.Features.RichText.RichText;

    /// <summary>
    /// Formatted words: the check on save, the forgiving read, plain text and an email's HTML. The cases in
    /// richtext-cases.json are the platform reader's own (packages/ui/test), with the same answers.
    /// </summary>
    public class RichTextTests
    {
        private static readonly JsonElement[] Cases =
            [.. JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "RichText", "richtext-cases.json"))).RootElement.EnumerateArray()];

        public static IEnumerable<object[]> CaseNames() => Cases.Select(c => new object[] { c.GetProperty("name").GetString()! });

        private static RichTextPreset Preset(string name) => name switch
        {
            "blog" => RichTextPreset.Blog,
            "site" => RichTextPreset.Site,
            "email" => RichTextPreset.Email,
            "contract" => RichTextPreset.Contract,
            _ => RichTextPreset.Inline,
        };

        private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement;

        private static string P(string inline) => $$"""{"type":"paragraph","content":[{{inline}}]}""";
        private static string T(string text, string? marks = null) =>
            $$"""{"type":"text","text":{{JsonSerializer.Serialize(text, RichText.Canonical)}}{{(marks == null ? "" : $",\"marks\":[{marks}]")}}}""";
        private static string Doc(params string[] blocks) => $$"""{"type":"doc","content":[{{string.Join(",", blocks)}}]}""";
        private static RichDoc Parsed(string json, RichTextPreset preset, params string[] tags)
        {
            var result = RichText.Parse(Json(json), preset, new RichTextOptions(tags));
            Assert.True(result.Ok, string.Join(" ", result.Problems));
            return result.Doc!;
        }

        [Theory]
        [MemberData(nameof(CaseNames))]
        public void Shared_cases_give_the_same_answers_as_the_platform(string name)
        {
            var c = Cases.Single(x => x.GetProperty("name").GetString() == name);
            var preset = Preset(c.GetProperty("preset").GetString()!);
            var tags = c.TryGetProperty("tags", out var t) ? t.EnumerateArray().Select(x => x.GetString()!).ToArray() : null;
            var options = new RichTextOptions(tags,
                c.TryGetProperty("maxLength", out var m) ? m.GetInt32() : null,
                c.TryGetProperty("maxPhotos", out var p) ? p.GetInt32() : null);

            var result = RichText.Parse(c.GetProperty("input"), preset, options);

            Assert.Equal(c.GetProperty("ok").GetBoolean(), result.Ok);
            if (!result.Ok)
            {
                Assert.Null(result.Doc);
                return;
            }
            var canonical = c.GetProperty("canonical");
            if (canonical.ValueKind == JsonValueKind.Null)
            {
                Assert.Null(result.Doc);
                return;
            }
            var doc = result.Doc!;
            // The same characters JavaScript writes: key order included, since a contract's hash is of this string
            Assert.Equal(JsonSerializer.Serialize(canonical, RichText.Canonical), doc.Json);
            Assert.Equal(c.GetProperty("length").GetInt32(), doc.Length);
            Assert.Equal(c.GetProperty("text").GetString(), RichText.PlainText(doc));
            Assert.Equal(c.GetProperty("words").GetString(), RichText.PlainText(doc, links: false));
            Assert.Equal(c.GetProperty("first").GetString(), RichText.FirstParagraph(doc));
            // What was stored reads back as itself, strictly and forgivingly
            Assert.Equal(doc.Json, RichText.Parse(doc.Element, preset, new RichTextOptions(tags)).Doc!.Json);
            Assert.Equal(doc.Json, RichText.Read(doc.Json, preset, tags)!.Json);
        }

        [Fact]
        public void Takes_exactly_2000_nodes_and_no_more()
        {
            var four = P(string.Join(",", T("x", """{"type":"bold"}"""), """{"type":"hardBreak"}""", T("y")));
            var blocks = Enumerable.Repeat(four, 500).ToArray();
            Assert.True(RichText.Parse(Json(Doc(blocks)), RichTextPreset.Site).Ok);
            var over = RichText.Parse(Json(Doc([.. blocks, """{"type":"paragraph"}"""])), RichTextPreset.Site);
            Assert.Equal([RichText.TooMuch], over.Problems);
        }

        [Fact]
        public void Refuses_more_than_256_KB()
        {
            string Big(int paragraphs) => Doc([.. Enumerable.Repeat(P(T(new string('é', 5000))), paragraphs)]);
            Assert.Equal([RichText.TooMuch], RichText.Parse(Json(Big(30)), RichTextPreset.Site).Problems);
            Assert.True(RichText.Parse(Json(Big(20)), RichTextPreset.Site).Ok);
        }

        [Fact]
        public void Says_what_is_wrong_in_words()
        {
            Assert.Equal(["A quote can’t be used here."], RichText.Parse(Json(Doc("""{"type":"blockquote","content":[{"type":"paragraph"}]}""")), RichTextPreset.Site).Problems);
            Assert.Equal(["A link must be a web address that starts with https:// or an email address."],
                RichText.Parse(Json(Doc(P(T("x", """{"type":"link","attrs":{"href":"/contact"}}""")))), RichTextPreset.Email).Problems);
            Assert.Equal(["{{amount}} isn’t something this can fill in."],
                RichText.Parse(Json(Doc(P("""{"type":"mergeTag","attrs":{"name":"amount"}}"""))), RichTextPreset.Email, new RichTextOptions(["client_name"])).Problems);
            Assert.Equal(["This is 1,001 characters. Keep it to 1,000."],
                RichText.Parse(Json(Doc(P(T(new string('a', 1001))))), RichTextPreset.Site, new RichTextOptions(MaxLength: 1000)).Problems);
        }

        [Fact]
        public void Read_leaves_out_what_it_cannot_read_and_keeps_the_rest()
        {
            var stored = Doc(
                """{"type":"iframe","attrs":{"src":"https://evil.example"}}""",
                P($"{T("kept ")},{T("link", """{"type":"link","attrs":{"href":"javascript:alert(1)"}}""")},{T(" code", """{"type":"code"}""")}"),
                """{"type":"heading","attrs":{"level":2},"content":[{"type":"text","text":"Too big"}]}""",
                """{"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"item"}]}]},{"type":"listItem","content":[]}]}""");

            var doc = RichText.Read(stored, RichTextPreset.Site)!;

            Assert.Equal(Doc(P(T("kept link code")), P(T("Too big")), """{"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"item"}]}]}]}"""), doc.Json);
        }

        [Fact]
        public void Read_takes_old_text_and_text_that_only_looks_like_a_document()
        {
            Assert.Equal(Doc(P(T("One.")), P(T("Two."))), RichText.Read("One.\n\nTwo.", RichTextPreset.Site)!.Json);
            Assert.Null(RichText.Read("  ", RichTextPreset.Site));
            Assert.Null(RichText.Read(null, RichTextPreset.Site));
            Assert.Equal("{\"type\":\"doc\" and then it stops", RichText.PlainText(RichText.Read("{\"type\":\"doc\" and then it stops", RichTextPreset.Site)));
        }

        [Fact]
        public void Tags_are_filled_then_encoded_and_a_line_of_empty_ones_is_left_out()
        {
            var doc = RichText.FromText("Hi {{client_name}},\nYour code: {{access_code}}\nSee you soon.\n\nPIN: {{download_pin}}", ["client_name", "access_code", "download_pin"])!;
            var values = new Dictionary<string, string> { ["client_name"] = "<b>Ann</b>\nSmith", ["access_code"] = "", ["download_pin"] = " " };

            var html = RichTextEmail.Html(doc, values);
            var text = RichText.PlainText(doc, values, dropEmptyTagLines: true);

            Assert.Equal("<p style=\"margin: 0 0 16px; font-size: 16px; line-height: 1.55;\">Hi &lt;b&gt;Ann&lt;/b&gt; Smith,<br>See you soon.</p>\n", html);
            Assert.Equal("Hi <b>Ann</b> Smith,\nSee you soon.", text);
            Assert.Equal(["client_name", "access_code", "download_pin"], RichText.Tags(doc));
        }

        [Fact]
        public void An_email_is_written_from_the_nodes_and_never_from_what_was_typed()
        {
            var doc = Parsed(Doc(
                """{"type":"heading","attrs":{"level":2},"content":[{"type":"text","text":"News & <more>"}]}""",
                P($"{T("<script>alert(1)</script> ")},{T("all three", """{"type":"bold"},{"type":"italic"},{"type":"link","attrs":{"href":"https://example.com/?a=1&b=\"2\""}}""")}"),
                """{"type":"orderedList","content":[{"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"one"}]},{"type":"bulletList","content":[{"type":"listItem","content":[{"type":"paragraph","content":[{"type":"text","text":"inner"}]}]}]}]}]}""",
                """{"type":"paragraph"}"""), RichTextPreset.Email);

            var html = RichTextEmail.Html(doc, style: new RichTextEmailStyle("font: x;", "color: #123456;"));

            Assert.Equal(
                "<p style=\"margin: 24px 0 8px; font: x; font-size: 18px; font-weight: bold;\">News &amp; &lt;more&gt;</p>\n"
                + "<p style=\"margin: 0 0 16px; font: x;\">&lt;script&gt;alert(1)&lt;/script&gt; <a href=\"https://example.com/?a=1&amp;b=&quot;2&quot;\" style=\"color: #123456;\"><strong><em>all three</em></strong></a></p>\n"
                + "<ol style=\"margin: 0 0 16px; padding: 0 0 0 24px; font: x;\">\n<li style=\"margin: 0 0 6px; font: x;\">one<ul style=\"margin: 0 0 16px; padding: 0 0 0 24px; font: x;\">\n<li style=\"margin: 0 0 6px; font: x;\">inner</li>\n</ul>\n</li>\n</ol>\n",
                html);
            Assert.DoesNotContain("<script", html);
        }

        [Fact]
        public void Fill_replaces_tags_for_good_and_keeps_the_ones_it_has_no_words_for()
        {
            var doc = RichText.FromText("Between {{site_name}} and {{client_full_name}} on {{today}}.", ["site_name", "client_full_name", "today"])!;

            var filled = RichText.Fill(doc, new Dictionary<string, string> { ["site_name"] = "Ann's Studio", ["client_full_name"] = "  ", ["today"] = "12 December 2026" });

            Assert.Equal(Doc(P(string.Join(",", T("Between Ann's Studio and "), """{"type":"mergeTag","attrs":{"name":"client_full_name"}}""", T(" on 12 December 2026.")))), filled.Json);
            Assert.Equal(["client_full_name"], RichText.Tags(filled));
            Assert.Equal(["site_name", "client_full_name", "today"], RichText.Tags(doc));
        }

        [Fact]
        public void Knows_the_photos_a_document_shows()
        {
            var id = Guid.NewGuid();
            string Photo(string photoId, string more = "") => "{\"type\":\"photo\",\"attrs\":{\"photoId\":\"" + photoId + "\"" + more + "}}";
            var doc = Parsed(Doc(Photo(id.ToString()), P(T("x")), Photo(id.ToString().ToUpperInvariant(), ",\"caption\":\"Again\"")), RichTextPreset.Blog);
            Assert.Equal([id, id], RichText.PhotoIds(doc));
        }
    }
}
