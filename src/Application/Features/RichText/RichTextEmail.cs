using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace Elysian.Application.Features.RichText
{
    /// <summary>
    /// How a document's pieces are styled in an email. Every element carries its own style, because an email
    /// program keeps little else: no stylesheet, and in Outlook no default margins worth trusting.
    /// </summary>
    /// <param name="Text">On every paragraph, heading and list: the font, size and line height</param>
    /// <param name="Link">On every link</param>
    public sealed record RichTextEmailStyle(string Text = "font-size: 16px; line-height: 1.55;", string Link = "color: inherit; text-decoration: underline;")
    {
        public static readonly RichTextEmailStyle Default = new();
    }

    /// <summary>
    /// A document as the HTML part of an email. This writes the markup itself, one element it chooses per node,
    /// with every word and every address encoded, so nothing an owner typed (or a tag was filled with) is ever
    /// read as markup. The text part is <see cref="RichText.PlainText"/>.
    /// </summary>
    public static class RichTextEmail
    {
        private static string Encode(string value) => WebUtility.HtmlEncode(value);

        /// <param name="values">What each tag becomes for this person. Without them a tag is written as <c>{{name}}</c>.</param>
        /// <param name="dropEmptyTagLines">Leave out a line whose tags all came out empty for this person</param>
        public static string Html(RichDoc? doc, IReadOnlyDictionary<string, string>? values = null, RichTextEmailStyle? style = null, bool dropEmptyTagLines = true)
        {
            if (doc == null)
            {
                return string.Empty;
            }
            style ??= RichTextEmailStyle.Default;
            var html = new StringBuilder();
            foreach (var block in Children(doc.Root))
            {
                Block(html, block, values, style, dropEmptyTagLines);
            }
            return html.ToString();
        }

        private static IEnumerable<JsonObject> Children(JsonNode? node) => node?["content"] is JsonArray content ? content.OfType<JsonObject>() : [];

        private static string Type(JsonObject node) => (string)node["type"]!;

        private static void Block(StringBuilder html, JsonObject block, IReadOnlyDictionary<string, string>? values, RichTextEmailStyle style, bool drop)
        {
            switch (Type(block))
            {
                case "paragraph":
                {
                    var inner = Inline(block, values, style, drop);
                    if (inner.Length > 0)
                    {
                        html.Append($"<p style=\"margin: 0 0 16px; {style.Text}\">").Append(inner).Append("</p>\n");
                    }
                    break;
                }
                case "heading":
                {
                    var inner = Inline(block, values, style, drop);
                    if (inner.Length > 0)
                    {
                        // A paragraph in bold, a little larger: a heading element's own size and margins differ too much between email programs
                        html.Append($"<p style=\"margin: 24px 0 8px; {style.Text} font-size: 18px; font-weight: bold;\">").Append(inner).Append("</p>\n");
                    }
                    break;
                }
                case "bulletList":
                case "orderedList":
                    List(html, block, values, style, drop);
                    break;
                case "blockquote":
                    foreach (var paragraph in Children(block))
                    {
                        Block(html, paragraph, values, style, drop);
                    }
                    break;
            }
        }

        private static void List(StringBuilder html, JsonObject list, IReadOnlyDictionary<string, string>? values, RichTextEmailStyle style, bool drop)
        {
            var items = new StringBuilder();
            foreach (var item in Children(list))
            {
                var inner = new StringBuilder();
                foreach (var child in Children(item))
                {
                    if (Type(child) == "paragraph")
                    {
                        var words = Inline(child, values, style, drop);
                        if (words.Length > 0)
                        {
                            inner.Append(inner.Length > 0 ? "<br>" : string.Empty).Append(words);
                        }
                    }
                    else
                    {
                        List(inner, child, values, style, drop);
                    }
                }
                if (inner.Length > 0)
                {
                    items.Append($"<li style=\"margin: 0 0 6px; {style.Text}\">").Append(inner).Append("</li>\n");
                }
            }
            if (items.Length > 0)
            {
                var tag = Type(list) == "orderedList" ? "ol" : "ul";
                html.Append($"<{tag} style=\"margin: 0 0 16px; padding: 0 0 0 24px; {style.Text}\">\n").Append(items).Append($"</{tag}>\n");
            }
        }

        private static string Inline(JsonObject block, IReadOnlyDictionary<string, string>? values, RichTextEmailStyle style, bool drop)
        {
            var lines = RichText.Lines(block, values, drop);
            var written = new List<string>();
            foreach (var line in lines)
            {
                var html = new StringBuilder();
                foreach (var node in line)
                {
                    if (Type(node) == "mergeTag")
                    {
                        html.Append(Encode(RichText.TagValue(node, values)));
                        continue;
                    }
                    var words = Encode((string)node["text"]!);
                    if (RichText.HasMark(node, "underline")) words = $"<u>{words}</u>";
                    if (RichText.HasMark(node, "italic")) words = $"<em>{words}</em>";
                    if (RichText.HasMark(node, "bold")) words = $"<strong>{words}</strong>";
                    if (RichText.LinkOf(node) is { } href) words = $"<a href=\"{Encode(href)}\" style=\"{style.Link}\">{words}</a>";
                    html.Append(words);
                }
                written.Add(html.ToString());
            }
            // An empty line in the middle of a paragraph is kept; a paragraph of nothing is not
            return written.All(string.IsNullOrWhiteSpace) ? string.Empty : string.Join("<br>", written);
        }
    }
}
