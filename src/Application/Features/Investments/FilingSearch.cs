using System.Text.RegularExpressions;
using Elysian.Application.Interfaces;

namespace Elysian.Application.Features.Investments
{
    /// <summary>
    /// The passages of a company's filings that hold the words asked for (robsmitha.com
    /// docs/markets-assistant-review.md, Phase 5): each a paragraph, or a part of a long one around the words, of at
    /// most 1,200 characters, word for word as filed, so a quote from one can be checked against it.
    /// </summary>
    public static partial class FilingSearch
    {
        public const int MaxPassages = 6;
        public const int MaxPerDocument = 3;
        public const int MaxLength = 1200;
        public const int MaxTerms = 6;
        public const int MaxTermLength = 60;

        /// <summary>Shorter lines are headings, contents lines and table labels, not passages</summary>
        public const int ShortestParagraph = 50;

        /// <param name="Document">Its index in the documents given</param>
        /// <param name="Terms">The terms found in it, as asked</param>
        public sealed record Hit(int Document, string Section, string Text, IReadOnlyList<string> Terms);

        /// <summary>
        /// A term as a whole word or phrase, with a plural, any spacing or a hyphen between its words, and either
        /// apostrophe. Case doesn't matter, except for a short term in capitals ("AI", "EV"), which matches only as
        /// written.
        /// </summary>
        public static Regex Pattern(string term)
        {
            var words = Spaces().Split(term.Trim().Replace('’', '\''));
            var body = string.Join(@"[\s\-‐–]+", words.Select(w => Regex.Escape(w).Replace("'", "['’]").Replace("-", @"[\s\-‐–]?")));
            var exact = term.Trim().Length <= 5 && term.Trim().All(c => char.IsUpper(c) || char.IsDigit(c) || c == '&');
            return new Regex(@"(?<![\p{L}\p{N}])" + body + @"(?:s|es|'s|’s)?(?![\p{L}\p{N}])",
                (exact ? RegexOptions.None : RegexOptions.IgnoreCase) | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
        }

        /// <summary>
        /// Up to 6 passages that hold the most of the terms, at most 3 from a document and none twice, in the
        /// documents' order and then the order they're written in; and which documents mention any term at all
        /// </summary>
        public static (List<Hit> Hits, HashSet<int> Mentioned) Pick(IReadOnlyList<FilingDocument> documents, IReadOnlyList<string> terms)
        {
            var patterns = terms.Select(t => t.Trim()).Where(t => t.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(t => (Term: t, Regex: Pattern(t))).ToList();
            var mentioned = new HashSet<int>();
            var scored = new List<(int Document, int Paragraph, int Score, string Section, string Text, List<string> Terms, int At)>();
            for (var d = 0; d < documents.Count; d++)
            {
                var paragraphs = documents[d].Paragraphs;
                for (var p = 0; p < paragraphs.Count; p++)
                {
                    var text = paragraphs[p].Text;
                    var found = new List<string>();
                    var count = 0;
                    var at = int.MaxValue;
                    foreach (var (term, regex) in patterns)
                    {
                        var matches = regex.Matches(text);
                        if (matches.Count == 0) continue;
                        found.Add(term);
                        count += matches.Count;
                        at = Math.Min(at, matches[0].Index);
                    }
                    if (found.Count == 0) continue;
                    mentioned.Add(d);
                    if (text.Length < ShortestParagraph || Contents().IsMatch(text)) continue;
                    scored.Add((d, p, found.Count * 10 + Math.Min(count, 5), paragraphs[p].Section, text, found, at));
                }
            }

            var picked = new List<(int Document, int Paragraph, Hit Hit)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in scored.OrderByDescending(s => s.Score).ThenBy(s => s.Document).ThenBy(s => s.Paragraph))
            {
                if (picked.Count >= MaxPassages) break;
                if (picked.Count(x => x.Document == s.Document) >= MaxPerDocument) continue;
                var passage = Window(s.Text, s.At);
                // The same words in two filings (risk factors repeat from the 10-K into each 10-Q): the newer one only
                var key = Spaces().Replace(passage, " ").ToLowerInvariant();
                if (!seen.Add(key[..Math.Min(key.Length, 200)])) continue;
                picked.Add((s.Document, s.Paragraph, new Hit(s.Document, s.Section, passage, s.Terms)));
            }
            return ([.. picked.OrderBy(x => x.Document).ThenBy(x => x.Paragraph).Select(x => x.Hit)], mentioned);
        }

        /// <summary>
        /// A paragraph of up to 1,200 characters whole; a longer one from the start of a sentence a little before
        /// <paramref name="at"/>, to the end of a sentence
        /// </summary>
        public static string Window(string text, int at)
        {
            if (text.Length <= MaxLength) return text;
            var start = Math.Max(0, Math.Min(at, text.Length) - 200);
            if (start > 0)
            {
                // Back to the sentence it's in, if that's near
                var stop = SentenceStart(text, start, Math.Max(0, start - 400));
                start = stop ?? start;
            }
            var end = Math.Min(text.Length, start + MaxLength);
            if (end < text.Length)
            {
                var last = text.LastIndexOf(". ", end - 1, end - start, StringComparison.Ordinal);
                end = last > start + MaxLength / 2 ? last + 1 : LastSpace(text, start, end);
            }
            return text[start..end].Trim();
        }

        /// <summary>Just after the ". " nearest before <paramref name="from"/>, not before <paramref name="floor"/>; 0 at the text's start</summary>
        private static int? SentenceStart(string text, int from, int floor)
        {
            for (var i = from; i > floor; i--)
            {
                if (i >= 2 && text[i - 1] == ' ' && text[i - 2] is '.' or '?' or '!' or ';') return i;
            }
            return floor == 0 ? 0 : null;
        }

        private static int LastSpace(string text, int start, int end)
        {
            var space = text.LastIndexOf(' ', end - 1, end - start);
            return space > start + MaxLength / 2 ? space : end;
        }

        [GeneratedRegex(@"\s+")]
        private static partial Regex Spaces();

        /// <summary>A contents line: "Table of Contents", or a row of dot leaders</summary>
        [GeneratedRegex(@"table of contents|\.{6,}", RegexOptions.IgnoreCase)]
        private static partial Regex Contents();
    }
}
