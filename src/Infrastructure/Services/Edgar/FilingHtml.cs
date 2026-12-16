using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using Elysian.Application.Interfaces;

namespace Elysian.Infrastructure.Services.Edgar
{
    /// <summary>
    /// A filing's HTML as paragraphs of plain text, each under the item heading it sits in ("Item 7. Management's
    /// Discussion…"). Scripts, styles and inline XBRL's hidden header are left out; a table's row is one line with its
    /// cells side by side; page numbers and contents lines are dropped. One pass over the text, so a 15 MB 10-K is
    /// read without building a document tree. Nothing in it is ever run or shown as HTML.
    /// </summary>
    public static partial class FilingHtml
    {
        /// <summary>Elements whose content isn't text to read</summary>
        private static readonly HashSet<string> Skipped = new(StringComparer.OrdinalIgnoreCase) { "script", "style", "head", "title", "ix:header", "xml", "noscript" };

        /// <summary>Elements that start a new line</summary>
        private static readonly HashSet<string> Blocks = new(StringComparer.OrdinalIgnoreCase)
        {
            "p", "div", "br", "tr", "li", "ul", "ol", "table", "h1", "h2", "h3", "h4", "h5", "h6", "hr", "center", "blockquote",
            "pre", "dt", "dd", "dl", "section", "article", "body", "html", "page", "tbody", "thead", "tfoot", "caption",
        };

        /// <summary>Where an element ends a line (a control character no filing's text holds)</summary>
        private const char Break = '\u0001';

        /// <summary>A heading or title this long or longer is a paragraph, not a heading</summary>
        private const int LongestHeading = 160;
        private const int LongestSection = 100;

        /// <param name="form">"10-K", "10-Q" or "8-K" (and "/A"): an 8-K's items are "Item 2.02"</param>
        /// <param name="first">The section before any heading: "Exhibit 99.1" for a results release</param>
        public static List<FilingParagraph> Paragraphs(string html, string form, string first = "")
        {
            var currentReport = form.StartsWith("8-K", StringComparison.OrdinalIgnoreCase);
            var lines = Lines(html);
            var paragraphs = new List<FilingParagraph>();
            var section = first;
            string? part = null;
            for (var i = 0; i < lines.Count; i++)
            {
                var line = lines[i];
                if (line.Length <= 60 && PartLine().Match(line) is { Success: true } p)
                {
                    part = p.Groups["part"].Value.ToUpperInvariant();
                    continue;
                }
                var heading = line.Length < LongestHeading ? (currentReport ? CurrentItem() : PeriodicItem()).Match(line) : Match.Empty;
                if (heading.Success)
                {
                    if (heading.Groups["part"].Success) part = heading.Groups["part"].Value.ToUpperInvariant();
                    var title = Trailing().Replace(heading.Groups["title"].Value, "").Trim();
                    // A heading with its title on the next line
                    if (title.Length == 0 && i + 1 < lines.Count && lines[i + 1].Length < LongestHeading
                        && !PeriodicItem().IsMatch(lines[i + 1]) && !CurrentItem().IsMatch(lines[i + 1]))
                    {
                        title = Trailing().Replace(lines[++i], "").Trim();
                    }
                    var number = heading.Groups["num"].Value.ToUpperInvariant();
                    var label = $"Item {number}{(title.Length > 0 ? ". " + title : "")}";
                    if (!currentReport && form.StartsWith("10-Q", StringComparison.OrdinalIgnoreCase) && part != null) label = $"Part {part}, {label}";
                    section = Cut(label, LongestSection);
                    continue;
                }
                paragraphs.Add(new FilingParagraph(section, line));
            }
            return paragraphs;
        }

        /// <summary>The text's lines, decoded and with their spacing evened out, without page numbers or empty lines</summary>
        public static List<string> Lines(string html)
        {
            var text = new StringBuilder(html.Length / 6);
            var i = 0;
            while (i < html.Length)
            {
                var c = html[i];
                if (c != '<')
                {
                    var next = html.IndexOf('<', i);
                    if (next < 0) next = html.Length;
                    // A line break in the source is only spacing: lines come from the elements
                    for (var k = i; k < next; k++) text.Append(html[k] is '\n' or '\r' or Break ? ' ' : html[k]);
                    i = next;
                    continue;
                }
                // A comment, a declaration or a processing instruction
                if (string.CompareOrdinal(html, i, "<!--", 0, 4) == 0)
                {
                    var end = html.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    i = end < 0 ? html.Length : end + 3;
                    continue;
                }
                if (i + 1 < html.Length && html[i + 1] is '!' or '?')
                {
                    var end = html.IndexOf('>', i + 2);
                    i = end < 0 ? html.Length : end + 1;
                    continue;
                }
                var close = TagEnd(html, i + 1);
                var (name, closing, selfClosing) = Tag(html, i + 1, close);
                i = close < 0 ? html.Length : close + 1;
                if (name.Length == 0)
                {
                    text.Append('<');   // a "<" in text that isn't a tag
                    continue;
                }
                if (!closing && !selfClosing && Skipped.Contains(name))
                {
                    var end = html.IndexOf("</" + name, i, StringComparison.OrdinalIgnoreCase);
                    if (end < 0) break;
                    var after = html.IndexOf('>', end);
                    i = after < 0 ? html.Length : after + 1;
                    continue;
                }
                if (Blocks.Contains(name)) text.Append(Break);
                else if (closing && name.Equals("td", StringComparison.OrdinalIgnoreCase) || closing && name.Equals("th", StringComparison.OrdinalIgnoreCase)) text.Append(' ');
            }

            var lines = new List<string>();
            foreach (var raw in text.ToString().Split(Break))
            {
                var line = Spacing().Replace(WebUtility.HtmlDecode(raw), " ").Trim();
                if (line.Length == 0 || PageNumber().IsMatch(line)) continue;
                lines.Add(line);
            }
            return lines;
        }

        /// <summary>The ">" that ends a tag starting at <paramref name="from"/>, past any quoted attribute</summary>
        private static int TagEnd(string html, int from)
        {
            char? quote = null;
            for (var j = from; j < html.Length; j++)
            {
                var c = html[j];
                if (quote != null)
                {
                    if (c == quote) quote = null;
                }
                else if (c is '"' or '\'') quote = c;
                else if (c == '>') return j;
            }
            return -1;
        }

        private static (string Name, bool Closing, bool SelfClosing) Tag(string html, int from, int end)
        {
            if (end < 0) end = html.Length;
            var j = from;
            var closing = j < end && html[j] == '/';
            if (closing) j++;
            var start = j;
            while (j < end && (char.IsAsciiLetterOrDigit(html[j]) || html[j] is ':' or '-' or '_')) j++;
            if (j == start || !char.IsAsciiLetter(html[start])) return ("", false, false);
            return (html[start..j], closing, end > from && html[end - 1] == '/');
        }

        private static string Cut(string text, int most)
        {
            if (text.Length <= most) return text;
            var space = text.LastIndexOf(' ', most - 1);
            return (space > most / 2 ? text[..space] : text[..most]).TrimEnd(',', ';', ':', ' ') + "…";
        }

        /// <summary>Every kind of space EDGAR's HTML uses (non-breaking, thin, zero-width) as one</summary>
        [GeneratedRegex(@"[\s  -​  　﻿]+")]
        private static partial Regex Spacing();

        /// <summary>A page number or running footer: "12", "F-3", "ii", "Page 4", "Table of Contents"</summary>
        [GeneratedRegex(@"^(?:\d{1,3}|[A-Z]-\d{1,3}|(?=[ivx])x{0,3}(?:ix|iv|v?i{0,3})|(?i:page \d{1,3}(?: of \d{1,3})?|table of contents|index))$")]
        private static partial Regex PageNumber();

        [GeneratedRegex(@"^PART\s+(?<part>IV|I{1,3})\b[\s.:\-–—]*(?:[A-Z][\w ,'’&\-]*)?$", RegexOptions.IgnoreCase)]
        private static partial Regex PartLine();

        /// <summary>"Item 7. Management's…", "ITEM 1A — RISK FACTORS", "Part II, Item 1A. Risk Factors"; not "Item 7 of this report"</summary>
        [GeneratedRegex(@"^(?:PART\s+(?<part>IV|I{1,3})\b[\s.,:\-–—]*)?ITEM\s+(?<num>\d{1,2}[A-D]?)(?:\s*[.:\-–—]+\s*|\s+(?=(?-i:[A-Z“""']))|\s*$)(?<title>.*)$", RegexOptions.IgnoreCase)]
        private static partial Regex PeriodicItem();

        /// <summary>"Item 2.02 Results of Operations and Financial Condition"</summary>
        [GeneratedRegex(@"^ITEM\s+(?<num>\d{1,2}\.\d{2})\b\s*[.:\-–—]?\s*(?<title>.*)$", RegexOptions.IgnoreCase)]
        private static partial Regex CurrentItem();

        /// <summary>A contents line's page number or dot leaders after a title</summary>
        [GeneratedRegex(@"(?:\s*\.{2,})?\s+\d{1,3}$|\.{2,}$")]
        private static partial Regex Trailing();
    }
}
