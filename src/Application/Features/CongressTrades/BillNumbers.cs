using System.Globalization;
using System.Text.RegularExpressions;

namespace Elysian.Application.Features.CongressTrades
{
    /// <summary>
    /// Bill numbers as people write them ("H.R. 8800", "HR 8800", "H.R.8800/S.4784", "S. J. Res. 12") and as
    /// Congress.gov types them (hr, s, hjres …), and the check of a number against the title written beside it
    /// (robsmitha.com docs/congress-trades-plan.md, "Bills in a lobbying report").
    /// </summary>
    public static partial class BillNumbers
    {
        /// <summary>Congress.gov's types, and how a page writes each</summary>
        public static readonly IReadOnlyDictionary<string, string> Written = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["hr"] = "H.R.",
            ["s"] = "S.",
            ["hres"] = "H.Res.",
            ["sres"] = "S.Res.",
            ["hjres"] = "H.J.Res.",
            ["sjres"] = "S.J.Res.",
            ["hconres"] = "H.Con.Res.",
            ["sconres"] = "S.Con.Res.",
        };

        /// <summary>"H.R." / "HR" / "h. j. res." → hr / hjres; null for anything else (a nomination, an amendment)</summary>
        public static string? Type(string? written)
        {
            if (string.IsNullOrWhiteSpace(written)) return null;
            var key = new string(written.Where(char.IsLetter).ToArray()).ToLowerInvariant();
            return Written.ContainsKey(key) ? key : null;
        }

        public static string Label(string type, int number) =>
            (Written.TryGetValue(type, out var written) ? written : type.ToUpperInvariant()) + " " + number.ToString(CultureInfo.InvariantCulture);

        /// <summary>The bill's page on Congress.gov</summary>
        public static string Url(int congress, string type, int number)
        {
            var path = type switch
            {
                "hr" => "house-bill",
                "s" => "senate-bill",
                "hres" => "house-resolution",
                "sres" => "senate-resolution",
                "hjres" => "house-joint-resolution",
                "sjres" => "senate-joint-resolution",
                "hconres" => "house-concurrent-resolution",
                "sconres" => "senate-concurrent-resolution",
                _ => "bill",
            };
            return $"https://www.congress.gov/bill/{congress}th-congress/{path}/{number}";
        }

        // H.R. 8800 · HR8800 · H. R. 8800 · S. 4784 · S.J.Res. 12 · H. Con. Res. 3 · H.Res.1075 (not "S. 2" inside "U.S. 2")
        [GeneratedRegex(@"(?<![A-Za-z.])(H\.?\s?R\.?|S\.?|H\.?\s?Res\.?|S\.?\s?Res\.?|H\.?\s?J\.?\s?Res\.?|S\.?\s?J\.?\s?Res\.?|H\.?\s?Con\.?\s?Res\.?|S\.?\s?Con\.?\s?Res\.?)\s?(\d{1,5})\b",
            RegexOptions.IgnoreCase)]
        private static partial Regex BillPattern();

        /// <summary>A bill number found in text, where it was, and the words beside it that could be its title</summary>
        public record Found(string Written, string Type, int Number, int Start, int End, string Beside);

        /// <summary>
        /// Every bill number in <paramref name="text"/>, each with the text around it. Numbers written together
        /// ("H.R.8800/S.4784", "S. 4784, H.R. 8880") share the words around the group: a title can come before the
        /// numbers or after them.
        /// </summary>
        public static List<Found> Find(string? text)
        {
            var found = new List<Found>();
            if (string.IsNullOrWhiteSpace(text)) return found;

            var matches = BillPattern().Matches(text).Where(m => Type(m.Groups[1].Value) != null).ToList();
            var i = 0;
            while (i < matches.Count)
            {
                // A group: numbers separated only by "/", ",", "and", "&" or spaces
                var j = i;
                while (j + 1 < matches.Count && Joined(text[(matches[j].Index + matches[j].Length)..matches[j + 1].Index])) j++;

                var groupStart = matches[i].Index;
                var groupEnd = matches[j].Index + matches[j].Length;
                var before = text[Math.Max(PreviousEnd(matches, i), groupStart - 160)..groupStart];
                var after = text[groupEnd..Math.Min(NextStart(matches, j, text.Length), groupEnd + 160)];
                // The words before stop at the end of the previous sentence; the words after at the end of the next
                before = SentenceTail(before);
                after = SentenceHead(after);
                var beside = (before + " " + after).Trim();

                for (var k = i; k <= j; k++)
                {
                    var m = matches[k];
                    found.Add(new Found(m.Value.Trim(), Type(m.Groups[1].Value)!, int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
                        m.Index, m.Index + m.Length, beside));
                }
                i = j + 1;
            }
            return found;
        }

        private static bool Joined(string between) =>
            between.Length <= 8 && between.Trim().Trim('/', ',', '&', ';').Trim() is "" or "and" or "or";

        private static int PreviousEnd(List<Match> matches, int i) => i == 0 ? 0 : matches[i - 1].Index + matches[i - 1].Length;

        private static int NextStart(List<Match> matches, int j, int length) => j + 1 < matches.Count ? matches[j + 1].Index : length;

        // A sentence ends at ";" or ". " before a capital, but not in "H.R." or "Rep." style abbreviations, which the
        // pattern for numbers already took out of the text around a group
        private static string SentenceTail(string text)
        {
            var cut = Math.Max(text.LastIndexOf(';'), LastSentenceEnd(text));
            return cut >= 0 ? text[(cut + 1)..] : text;
        }

        private static string SentenceHead(string text)
        {
            var semicolon = text.IndexOf(';');
            var period = FirstSentenceEnd(text);
            var cut = new[] { semicolon, period }.Where(c => c >= 0).DefaultIfEmpty(text.Length).Min();
            return text[..cut];
        }

        private static int LastSentenceEnd(string text)
        {
            for (var k = text.Length - 2; k > 0; k--)
            {
                if (text[k] == '.' && char.IsWhiteSpace(text[k + 1]) && !char.IsUpper(text[k - 1])) return k;
            }
            return -1;
        }

        private static int FirstSentenceEnd(string text)
        {
            for (var k = 1; k < text.Length - 1; k++)
            {
                if (text[k] == '.' && char.IsWhiteSpace(text[k + 1]) && !char.IsUpper(text[k - 1])) return k;
            }
            return text.EndsWith('.') ? text.Length - 1 : -1;
        }

        private static readonly HashSet<string> Common = new(StringComparer.Ordinal)
        {
            "a", "an", "and", "act", "acts", "the", "of", "for", "to", "in", "on", "by", "with", "or", "other", "purposes", "provide",
            "bill", "resolution", "joint", "concurrent", "fiscal", "year", "fy", "related", "issues", "issue", "relating", "regarding",
            "re", "amend", "amendments", "amendment", "title", "certain", "united", "states", "us", "s", "h", "r", "res", "this", "that",
            "house", "senate", "congress", "federal", "program", "programs", "national", "establish", "act's",
        };

        /// <summary>The words of a title that tell it apart: no common words, no numbers, no years</summary>
        public static HashSet<string> Distinctive(string? text) =>
            Words(text).Where(w => w.Length > 2 && !Common.Contains(w) && !w.All(char.IsDigit)).ToHashSet(StringComparer.Ordinal);

        /// <summary>Lower-case words, with "FY2027" and "2027" left out</summary>
        private static IEnumerable<string> Words(string? text) =>
            string.IsNullOrWhiteSpace(text) ? []
            : WordPattern().Matches(text.ToLowerInvariant()).Select(m => m.Value).Where(w => !FiscalYear().IsMatch(w));

        [GeneratedRegex(@"[a-z0-9]+")]
        private static partial Regex WordPattern();

        [GeneratedRegex(@"^fy\d+$")]
        private static partial Regex FiscalYear();

        /// <summary>Popular names the full title doesn't spell out</summary>
        private static readonly IReadOnlyDictionary<string, string> Aliases = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["ndaa"] = "defense authorization",
            ["chips"] = "chips semiconductors",
            ["farm"] = "agriculture agricultural",
            ["approps"] = "appropriations",
        };

        /// <summary>
        /// Whether the words beside a number fit the bill's real title: at least two of its distinctive words (or all
        /// of them when it has fewer), counting popular names like "NDAA". No words beside it can't be checked.
        /// </summary>
        public static string Check(string? beside, string? actualTitle)
        {
            var written = Distinctive(beside);
            foreach (var word in written.ToList())
            {
                if (Aliases.TryGetValue(word, out var means)) written.UnionWith(means.Split(' '));
            }
            if (written.Count == 0) return Domain.Data.LobbyingReportBill.NoTitle;
            var actual = Distinctive(actualTitle);
            if (actual.Count == 0) return Domain.Data.LobbyingReportBill.NoTitle;
            var shared = actual.Count(written.Contains);
            return shared >= Math.Min(2, actual.Count) ? Domain.Data.LobbyingReportBill.Matches : Domain.Data.LobbyingReportBill.TitleDisagrees;
        }
    }
}
