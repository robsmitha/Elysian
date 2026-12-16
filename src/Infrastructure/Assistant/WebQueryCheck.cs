using System.Text.RegularExpressions;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// What a web query may hold (robsmitha.com docs/markets-assistant-review.md, Part 2 §3). The model writes the query,
    /// and it goes to Anthropic's search provider, so it's refused, with the reason, when it has:
    /// - a number other than a year, a quarter, a form or index name, a law's number ("Chapter 11") or a product name ("H100");
    /// - "I", "my", "me", "our" or "we";
    /// - a name or note of two or more words from the person's own data (accounts, goals, debts, categories, notes);
    /// - a member of Congress, by name or title, or Congress and trading together;
    /// - more than 20 words.
    /// </summary>
    public static partial class WebQueryCheck
    {
        public const int MaxWords = 20;
        public const int MaxAboutWords = 8;

        /// <summary>Why the query can't be searched, said to the model, or null when it can</summary>
        /// <param name="privateTerms">Names and notes from the person's data; only those of two or more words are looked for</param>
        /// <param name="members">Members of Congress, as "First Last"</param>
        public static string? Check(string query, string about, IReadOnlyCollection<string> privateTerms, IReadOnlyCollection<string> members)
        {
            if (string.IsNullOrWhiteSpace(query)) return "the query is empty";
            if (WordCount(query) > MaxWords) return $"it has more than {MaxWords} words";
            if (WordCount(about) > MaxAboutWords) return "about should name only the company or topic";

            foreach (var text in new[] { query, about })
            {
                if (NumberIn(text) is string number) return $"\"{number}\" is a number, and only years, quarters (Q3) and form names (10-K) may be searched";
                var person = FirstPerson().Match(text);
                if (person.Success) return $"\"{person.Value.Trim()}\" is about the person, and only public things may be searched";
                if (MemberTitle().Match(text) is { Success: true } title) return $"\"{title.Value}\" names a member of Congress, and members and their trades aren't searched";
                if (CongressWords().IsMatch(text) && TradeWords().IsMatch(text)) return "members of Congress and their trades aren't searched";
                var plain = $" {Plain(text)} ";
                if (members.FirstOrDefault(m => Plain(m) is { Length: > 0 } p && plain.Contains($" {p} ", StringComparison.Ordinal)) is string member)
                {
                    return $"\"{member}\" is a member of Congress, and members and their trades aren't searched";
                }
                if (privateTerms.FirstOrDefault(t => Plain(t) is { } p && p.Contains(' ') && p.Length >= 6 && plain.Contains($" {p} ", StringComparison.Ordinal)) is string term)
                {
                    return $"\"{term}\" is a name from the person's own data";
                }
            }
            return null;
        }

        private static int WordCount(string text) => (text ?? "").Split([' ', '\t', '\n'], StringSplitOptions.RemoveEmptyEntries).Length;

        /// <summary>Lower case letters and digits, one space between words, so names match whatever their punctuation</summary>
        public static string Plain(string text) => Regex.Replace(NotWord().Replace((text ?? "").ToLowerInvariant(), " "), @"\s+", " ").Trim();

        /// <summary>The first number left once allowed names are taken out, or null</summary>
        private static string? NumberIn(string text)
        {
            var money = Money().Match(text);
            if (money.Success) return money.Value.Trim();
            var rest = Allowed().Replace(text, " ");
            var left = Digits().Match(rest);
            return left.Success ? left.Value : null;
        }

        /// <summary>An amount, a percentage or a count with its scale, written any way</summary>
        [GeneratedRegex(@"[$€£¥]\s?\d[\d,.]*|\d[\d,.]*\s?(?:%|percent\b|k\b|bn\b|mn\b|thousand\b|million\b|billion\b|trillion\b)", RegexOptions.IgnoreCase)]
        private static partial Regex Money();

        /// <summary>
        /// Names with numbers that aren't figures: years, quarters, forms, indexes, laws, and a word mixing letters and digits
        /// (a product or model: H100, 3M, A320, 10b5-1)
        /// </summary>
        [GeneratedRegex(@"\b(?:19|20)\d{2}\b|\bQ[1-4]\b|\b[1-4]Q\b|\bH[12]\b|\bFY\s?(?:\d{2}|\d{4})\b|\b(?:1st|2nd|3rd|4th)\b|\b(?:10-K|10-Q|8-K|20-F|40-F|6-K|S-1|S-3|S-4|F-1|13F|13D|13G|DEF\s?14A|Form\s+[345])(?:/A)?\b|S&P\s?500|\bNasdaq[- ]?100\b|\bRussell\s?[123]000\b|\bDow\s?30\b|\bFTSE\s?100\b|\bNikkei\s?225\b|\b(?:Chapter|Section|Title|Rule)\s+\d{1,4}[A-Za-z]?\b|\b(?=[A-Za-z0-9\-]*[A-Za-z])(?=[A-Za-z0-9\-]*\d)[A-Za-z0-9]+(?:-[A-Za-z0-9]+)*\b", RegexOptions.IgnoreCase)]
        private static partial Regex Allowed();

        [GeneratedRegex(@"\d[\d,.]*")]
        private static partial Regex Digits();

        /// <summary>
        /// The person speaking: I, my, me, myself, our, ours, we. "mine" is left out (it's a mine in mining news), and so are
        /// I bonds, Class I shares and Phase I trials
        /// </summary>
        [GeneratedRegex(@"(?<![\w'’])(?:(?<!\b(?:Series|Class|Type|Phase|Tier|War)\s)I(?:['’](?:m|ve|d|ll))?(?!\s+bonds?\b)|i['’](?:m|ve|d|ll)|[Mm][Yy]|[Mm]e|[Mm]yself|[Oo]urs?|[Oo]urselves|[Ww]e(?:['’](?:re|ve|d|ll))?)(?![\w'’])")]
        private static partial Regex FirstPerson();

        [GeneratedRegex(@"\b(?:Sen|Rep)\.\s*[A-Z][a-z]+|\b(?:Senator|Representative|Congressman|Congresswoman|Congressmember|Speaker)\s+[A-Z][a-z]+")]
        private static partial Regex MemberTitle();

        [GeneratedRegex(@"\b(?:congress(?:ional)?|senators?|lawmakers?|politicians?|congressm[ae]n|congresswom[ae]n|members? of congress|house members?)\b", RegexOptions.IgnoreCase)]
        private static partial Regex CongressWords();

        [GeneratedRegex(@"\b(?:trades?|trading|traded|bought|sold|buys|sales|purchases?|portfolios?|disclosures?|disclosed|holdings?|STOCK Act|periodic transaction)\b", RegexOptions.IgnoreCase)]
        private static partial Regex TradeWords();

        [GeneratedRegex(@"[^a-z0-9]+")]
        private static partial Regex NotWord();
    }
}
