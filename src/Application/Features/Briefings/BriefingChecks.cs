using System.Globalization;
using System.Text.RegularExpressions;
using Elysian.Application.Features.Assistant;
using Elysian.Application.Features.Briefings.Models;

namespace Elysian.Application.Features.Briefings
{
    /// <summary>The names a failed check goes by, in the log and in the retry's note: never the text or the number</summary>
    public static class BriefingCheckNames
    {
        /// <summary>Not the JSON asked for, or cut off</summary>
        public const string Format = "format";

        /// <summary>An emailed item left out or empty, one that isn't emailed, or one twice; or no summary</summary>
        public const string Items = "items";
        public const string Length = "length";

        /// <summary>A number that isn't one of the item's own facts</summary>
        public const string Numbers = "numbers";

        /// <summary>A rise said as a fall, or the other way round</summary>
        public const string Direction = "direction";

        /// <summary>One end of a range given alone</summary>
        public const string Ranges = "ranges";

        /// <summary>A date, weekday, month, year or "yesterday" the facts don't have</summary>
        public const string Dates = "dates";

        /// <summary>A company, person, ticker, report or form the facts don't name</summary>
        public const string Names = "names";
        public const string Links = "links";
        public const string Markup = "markup";
        public const string Quotes = "quotes";

        /// <summary>Saying or hinting why something happened</summary>
        public const string Cause = "cause";
        public const string Hype = "hype";
        public const string Advice = "advice";

        /// <summary>Wording about why a member of Congress traded, or ranking members</summary>
        public const string Congress = "congress";

        /// <summary>An item with an Update or Corrected line that doesn't say so</summary>
        public const string Marks = "marks";

        /// <summary>Every name, in the order they're reported</summary>
        public static readonly IReadOnlyList<string> All =
            [Format, Items, Length, Numbers, Direction, Ranges, Dates, Names, Links, Markup, Quotes, Cause, Hype, Advice, Congress, Marks];
    }

    /// <param name="Item">The item's number; null for the summary line, or the whole answer</param>
    public record BriefingCheckFailure(string Check, int? Item);

    /// <summary>What the model wrote: one summary line, and a short version of each emailed item by its number</summary>
    public record WrittenBriefing(string Summary, List<WrittenItem> Items);

    public record WrittenItem(int Number, string Text);

    /// <summary>
    /// The checks a digest's written text must pass before it goes out (robsmitha.com docs/market-briefings-review.md,
    /// Part 6 §4). Each item's text is checked against that item's own facts only, and the summary against the emailed
    /// items' facts. From <see cref="AnswerChecks"/>: units, rounding, direction, ranges, advice and Congress wording.
    /// New here: items, numbers item by item, dates and weekdays, names, links and markup, quotes, cause, hype, length
    /// and marks. A briefing never quotes anyone (the model gets no headlines), so no quotation marks are allowed at all.
    /// </summary>
    public static partial class BriefingChecks
    {
        public const int MostItemWords = 60;
        public const int MostSummaryWords = 30;

        /// <summary>Every failure, at most once per check and item; empty when it may go out</summary>
        public static List<BriefingCheckFailure> Check(WrittenBriefing written, BriefingContent content)
        {
            var failures = new List<BriefingCheckFailure>();
            void Fail(string check, int? item)
            {
                var failure = new BriefingCheckFailure(check, item);
                if (!failures.Contains(failure)) failures.Add(failure);
            }

            var emailed = content.Items.Take(content.EmailCount).ToList();
            var numbers = emailed.Select(i => i.Number).ToHashSet();
            foreach (var group in written.Items.GroupBy(i => i.Number))
            {
                if (!numbers.Contains(group.Key) || group.Count() > 1) Fail(BriefingCheckNames.Items, group.Key);
            }
            foreach (var item in emailed)
            {
                var text = written.Items.FirstOrDefault(i => i.Number == item.Number)?.Text;
                if (string.IsNullOrWhiteSpace(text))
                {
                    Fail(BriefingCheckNames.Items, item.Number);
                    continue;
                }
                foreach (var check in CheckText(text, BriefingFactSet.For([item], content.Date), MostItemWords, marks: true))
                {
                    Fail(check, item.Number);
                }
            }
            if (string.IsNullOrWhiteSpace(written.Summary))
            {
                Fail(BriefingCheckNames.Items, null);
            }
            else
            {
                foreach (var check in CheckText(written.Summary, BriefingFactSet.For(emailed, content.Date), MostSummaryWords, marks: false))
                {
                    Fail(check, null);
                }
            }
            return failures;
        }

        /// <summary>The checks one piece of text fails, each once, in <see cref="BriefingCheckNames.All"/>'s order</summary>
        /// <param name="marks">An item's text must say "Update" or "Corrected" when its facts are marked so</param>
        public static List<string> CheckText(string text, BriefingFactSet facts, int mostWords, bool marks)
        {
            var failed = new HashSet<string>();
            text ??= "";

            if (Words(text) > mostWords) failed.Add(BriefingCheckNames.Length);
            CheckNumbers(text, facts, failed);
            if (!DatesFit(text, facts)) failed.Add(BriefingCheckNames.Dates);
            if (!NamesFit(text, facts)) failed.Add(BriefingCheckNames.Names);
            if (LinkLike().IsMatch(text)) failed.Add(BriefingCheckNames.Links);
            if (Markup().IsMatch(text)) failed.Add(BriefingCheckNames.Markup);
            if (QuoteMarks().IsMatch(text)) failed.Add(BriefingCheckNames.Quotes);
            if (CauseWords().IsMatch(text)) failed.Add(BriefingCheckNames.Cause);
            if (HypeWords().IsMatch(text)) failed.Add(BriefingCheckNames.Hype);
            if (AnswerChecks.AdviceIn(text, market: true) != null) failed.Add(BriefingCheckNames.Advice);
            if (AnswerChecks.CongressWordingIn(text) != null) failed.Add(BriefingCheckNames.Congress);
            if (marks && ((facts.Update && !SaysUpdate().IsMatch(text)) || (facts.Corrected && !SaysCorrected().IsMatch(text))))
            {
                failed.Add(BriefingCheckNames.Marks);
            }
            return [.. BriefingCheckNames.All.Where(failed.Contains)];
        }

        public static int Words(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

        // ---- Numbers, item by item

        private static void CheckNumbers(string text, BriefingFactSet facts, HashSet<string> failed)
        {
            var written = AnswerChecks.Numbers(text, market: true);
            foreach (var n in written)
            {
                var among = AnswerChecks.FactsFor(n, facts.Numbers);
                if (among.Count == 0)
                {
                    if (!AnswerChecks.IsSmallCount(n)) failed.Add(BriefingCheckNames.Numbers);
                    continue;
                }

                // Said as a rise when every fact it could be is a fall, or the other way round
                var claim = AnswerChecks.Direction(n);
                var directions = among.Select(AnswerChecks.Direction).Where(d => d != 0).ToList();
                if (claim != 0 && directions.Count > 0 && directions.All(d => d != claim)) failed.Add(BriefingCheckNames.Direction);

                // Only ever one end of a range in the facts ("4.25% to 4.50%"): the other end must be written too
                if (AnswerChecks.FactsFor(n, facts.Singles).Count > 0) continue;
                var ranges = facts.Ranges.Where(r => AnswerChecks.FactsFor(n, [r.Low, r.High]).Count > 0).ToList();
                if (ranges.Count == 0) continue;
                var paired = ranges.Any(r =>
                {
                    var other = AnswerChecks.FactsFor(n, [r.Low]).Count > 0 ? r.High : r.Low;
                    return written.Any(m => !ReferenceEquals(m, n) && AnswerChecks.FactsFor(m, [other]).Count > 0);
                });
                if (!paired) failed.Add(BriefingCheckNames.Ranges);
            }
        }

        // ---- Dates: each one a fact's, and a weekday beside a date must be that date's

        private static bool DatesFit(string text, BriefingFactSet facts)
        {
            var taken = new List<(int Start, int End)>();
            bool Free(Match m) => !taken.Any(t => m.Index < t.End && t.Start < m.Index + m.Length);

            foreach (Match m in MonthDay().Matches(text))
            {
                taken.Add((m.Index, m.Index + m.Length));
                var month = MonthNumber(m.Groups["mon"].Value);
                var day = int.Parse(m.Groups["day"].Value, CultureInfo.InvariantCulture);
                int? year = m.Groups["year"].Success ? int.Parse(m.Groups["year"].Value, CultureInfo.InvariantCulture) : null;
                DayOfWeek? weekday = m.Groups["wd"].Success ? WeekdayOf(m.Groups["wd"].Value) : null;
                if (!facts.Dates.Any(d => d.Month == month && d.Day == day && (year == null || d.Year == year) && (weekday == null || d.DayOfWeek == weekday)))
                {
                    return false;
                }
            }
            foreach (Match m in IsoDate().Matches(text))
            {
                if (!Free(m)) continue;
                taken.Add((m.Index, m.Index + m.Length));
                if (!DateOnly.TryParseExact(m.Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) || !facts.Dates.Contains(date)) return false;
            }
            foreach (Match m in SlashDate().Matches(text))
            {
                if (!Free(m)) continue;
                taken.Add((m.Index, m.Index + m.Length));
                var month = int.Parse(m.Groups["m"].Value, CultureInfo.InvariantCulture);
                var day = int.Parse(m.Groups["d"].Value, CultureInfo.InvariantCulture);
                if (!facts.Dates.Any(d => d.Month == month && d.Day == day)) return false;
            }
            foreach (Match m in Weekday().Matches(text))
            {
                if (!Free(m)) continue;
                var weekday = WeekdayOf(m.Groups["wd"].Value);
                if (!facts.Dates.Any(d => d.DayOfWeek == weekday)) return false;
            }
            foreach (Match m in MonthAlone().Matches(text))
            {
                if (!Free(m)) continue;
                var month = MonthNumber(m.Value);
                if (!facts.Dates.Any(d => d.Month == month) && !facts.Lower.Contains(m.Value.ToLowerInvariant(), StringComparison.Ordinal)) return false;
            }
            foreach (Match m in Year().Matches(text))
            {
                if (!Free(m)) continue;
                var year = int.Parse(m.Value, CultureInfo.InvariantCulture);
                if (!facts.Dates.Any(d => d.Year == year) && !facts.Lower.Contains(m.Value, StringComparison.Ordinal)) return false;
            }
            foreach (Match m in Ordinal().Matches(text))
            {
                if (!Free(m)) continue;
                if (!facts.Lower.Contains(m.Value.ToLowerInvariant(), StringComparison.Ordinal)) return false;
            }
            foreach (Match m in Relative().Matches(text))
            {
                var on = m.Value.ToLowerInvariant() switch
                {
                    "yesterday" => facts.Today.AddDays(-1),
                    "tomorrow" => facts.Today.AddDays(1),
                    _ => facts.Today,
                };
                if (!facts.Dates.Contains(on)) return false;
            }
            return true;
        }

        private static readonly string[] Months = ["jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec"];

        private static int MonthNumber(string name) => Array.IndexOf(Months, name.Trim().TrimEnd('.')[..3].ToLowerInvariant()) + 1;

        private static DayOfWeek WeekdayOf(string name) => name.Trim().TrimEnd('.')[..3].ToLowerInvariant() switch
        {
            "mon" => DayOfWeek.Monday,
            "tue" => DayOfWeek.Tuesday,
            "wed" => DayOfWeek.Wednesday,
            "thu" => DayOfWeek.Thursday,
            "fri" => DayOfWeek.Friday,
            "sat" => DayOfWeek.Saturday,
            _ => DayOfWeek.Sunday,
        };

        // ---- Names: a capitalized word mid-sentence, or a ticker anywhere, must be the facts' own

        /// <summary>Words any text may use capitalized: months, weekdays, times and the marks code uses</summary>
        private static readonly HashSet<string> CommonNames = new(StringComparer.OrdinalIgnoreCase)
        {
            "January", "February", "March", "April", "May", "June", "July", "August", "September", "October", "November", "December",
            "Jan", "Feb", "Mar", "Apr", "Jun", "Jul", "Aug", "Sep", "Sept", "Oct", "Nov", "Dec",
            "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday", "Sunday",
            "Mon", "Tue", "Tues", "Wed", "Thu", "Thur", "Thurs", "Fri", "Sat", "Sun",
            "ET", "EST", "EDT", "AM", "PM", "A.M", "P.M",
            "Update", "Updated", "Corrected", "Correction", "Also",
        };

        private static bool NamesFit(string text, BriefingFactSet facts)
        {
            foreach (Match m in CapitalWord().Matches(text))
            {
                var word = Clean(m.Value);
                if (word.Length == 0) continue;
                if (StartsSentence(text, m.Index) && !TickerLike().IsMatch(word)) continue;
                if (!CommonNames.Contains(word) && !facts.Words.Contains(word)) return false;
            }
            // Names with numbers in them ("10-K", "Item 2.02", "S&P 500", "3-day") only as the facts give them
            foreach (var name in AnswerChecks.MarketNamesIn(text))
            {
                var lower = Squeeze(name);
                if (ItemCodes().IsMatch(lower) && lower.StartsWith("item", StringComparison.Ordinal))
                {
                    if (ItemCodes().Matches(lower).Any(c => !facts.Lower.Contains(c.Value, StringComparison.Ordinal))) return false;
                }
                else if (!facts.Lower.Contains(lower, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }

        /// <summary>At the start of the text or after a sentence's end or a colon</summary>
        private static bool StartsSentence(string text, int index)
        {
            var i = index - 1;
            while (i >= 0 && char.IsWhiteSpace(text[i])) i--;
            return i < 0 || text[i] is '.' or '!' or '?' or ':';
        }

        /// <summary>"ACME's" is ACME, "Inc." is Inc, "U.S." is U.S</summary>
        public static string Clean(string word)
        {
            var w = word.Trim().TrimEnd('.', ',', '-');
            if (w.EndsWith("'s", StringComparison.Ordinal) || w.EndsWith("’s", StringComparison.Ordinal)) w = w[..^2];
            return w.TrimEnd('\'', '’', '.', '-');
        }

        /// <summary>Lower case, single spaces</summary>
        public static string Squeeze(string text) => Spaces().Replace(text.ToLowerInvariant(), " ").Trim();

        // ---- Patterns

        [GeneratedRegex(@"\b(?:(?<wd>Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday|Mon|Tues|Tue|Wed|Thurs|Thur|Thu|Fri|Sat|Sun)\.?,?\s+)?(?<mon>January|February|March|April|May|June|July|August|September|October|November|December|Jan|Feb|Mar|Apr|Jun|Jul|Aug|Sept|Sep|Oct|Nov|Dec)\.?\s+(?<day>\d{1,2})(?:st|nd|rd|th)?\b(?:,?\s+(?<year>(?:19|20)\d{2})\b)?")]
        private static partial Regex MonthDay();

        [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}\b")]
        private static partial Regex IsoDate();

        [GeneratedRegex(@"(?<![\d.$])\b(?<m>\d{1,2})/(?<d>\d{1,2})(?:/\d{2,4})?\b")]
        private static partial Regex SlashDate();

        [GeneratedRegex(@"\b(?<wd>Monday|Tuesday|Wednesday|Thursday|Friday|Saturday|Sunday)s?\b")]
        private static partial Regex Weekday();

        [GeneratedRegex(@"\b(?:January|February|March|April|May|June|July|August|September|October|November|December)\b")]
        private static partial Regex MonthAlone();

        [GeneratedRegex(@"(?<![\d,.$])\b(?:19|20)\d{2}\b(?![.,]?\d)")]
        private static partial Regex Year();

        [GeneratedRegex(@"\b\d{1,2}(?:st|nd|rd|th)\b", RegexOptions.IgnoreCase)]
        private static partial Regex Ordinal();

        [GeneratedRegex(@"\b(?:today|tonight|this morning|this afternoon|this evening|yesterday|tomorrow)\b", RegexOptions.IgnoreCase)]
        private static partial Regex Relative();

        [GeneratedRegex(@"(?<![\p{L}\p{N}&'’.\-])\p{Lu}[\p{L}\p{N}&'’.\-]*")]
        private static partial Regex CapitalWord();

        [GeneratedRegex(@"^[A-Z]{2,5}(?:\.[A-Z])?$")]
        private static partial Regex TickerLike();

        [GeneratedRegex(@"\d\.\d{2}")]
        private static partial Regex ItemCodes();

        [GeneratedRegex(@"\s+")]
        private static partial Regex Spaces();

        [GeneratedRegex(@"(?i)\b(?:https?://|www\.)|\b[\w-]+\.(?:com|net|org|gov|edu|io|ai|co|us|info|biz|app|dev|me|news|ly)\b|[\w.+-]+@[\w-]+\.[a-z]{2,}")]
        private static partial Regex LinkLike();

        [GeneratedRegex(@"[*_#`<>{}\[\]|\\~^]|&(?:[a-z]+|#\d+);", RegexOptions.IgnoreCase)]
        private static partial Regex Markup();

        [GeneratedRegex(@"[""“”„‟«»]")]
        private static partial Regex QuoteMarks();

        /// <summary>Joining a move to an event: "because", "due to", "after the report"; not "after the close" or "after hours"</summary>
        [GeneratedRegex(@"\b(?:because|due to|driven by|thanks to|as a result|on (?:the )?news|in response to|in reaction to|amid|amidst|sparked|triggered|fu?el(?:l)?ed|led to|caused|causing|weigh(?:ed|ing|s)? on|dragged|on the back of|owing to|attributed to|sent (?:shares|the stock|the price|it)|pushed (?:shares|the stock|the price|it)|(?<!\bthe\s)following)\b|\bafter\b(?![- ](?:hours|market)\b)(?!\s+(?:the\s+|\w+['’]s\s+)?(?:close|closing bell|bell|open|opening bell|market\s+(?:close|closed|open|opened))\b)", RegexOptions.IgnoreCase)]
        private static partial Regex CauseWords();

        [GeneratedRegex(@"\b(?:soar(?:s|ed|ing)?|plung(?:e|es|ed|ing)|surg(?:e|es|ed|ing)|crash(?:es|ed|ing)?|skyrocket(?:s|ed|ing)?|plummet(?:s|ed|ing)?|tank(?:s|ed|ing)|rocket(?:s|ed|ing)|explod(?:e|es|ed|ing)|huge|massive|enormous|whopping|stunning|shocking|dramatic(?:ally)?|staggering|spectacular|bombshell|meltdown|bloodbath|blockbuster|historic|don['’]t miss|must[- ]see|urgent(?:ly)?|breaking)\b|!", RegexOptions.IgnoreCase)]
        private static partial Regex HypeWords();

        [GeneratedRegex(@"\bupdat(?:e|ed|es)\b", RegexOptions.IgnoreCase)]
        private static partial Regex SaysUpdate();

        [GeneratedRegex(@"\bcorrect(?:ed|ion|s)\b", RegexOptions.IgnoreCase)]
        private static partial Regex SaysCorrected();
    }

    /// <summary>
    /// What a piece of written text may draw on: the facts' sentences, numbers (and which are ranges), dates, words and
    /// marks. For an item, its own heading, relation and lines; for the summary, every emailed item's.
    /// </summary>
    public sealed partial class BriefingFactSet
    {
        public List<string> Texts { get; private init; } = [];
        public List<AnswerChecks.FoundNumber> Numbers { get; private init; } = [];

        /// <summary>The numbers that aren't one end of a range</summary>
        public List<AnswerChecks.FoundNumber> Singles { get; private init; } = [];
        public List<(AnswerChecks.FoundNumber Low, AnswerChecks.FoundNumber High)> Ranges { get; private init; } = [];
        public HashSet<DateOnly> Dates { get; private init; } = [];
        public HashSet<string> Words { get; private init; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Every text, lower case with single spaces, for names with numbers in them</summary>
        public string Lower { get; private init; } = "";
        public bool Update { get; private init; }
        public bool Corrected { get; private init; }

        /// <summary>The briefing's date, for "yesterday" and "tomorrow"</summary>
        public DateOnly Today { get; private init; }

        public static BriefingFactSet For(IReadOnlyList<BriefingItemModel> items, DateOnly today)
        {
            var texts = new List<string>();
            var dates = new HashSet<DateOnly>();
            foreach (var item in items)
            {
                texts.Add(item.Heading);
                if (item.Relation != null) texts.Add(item.Relation);
                foreach (var line in item.Lines)
                {
                    texts.Add(line.Text);
                    if (line.Also != null) texts.Add(line.Also);
                    dates.Add(line.Date);
                }
            }

            var numbers = new List<AnswerChecks.FoundNumber>();
            var singles = new List<AnswerChecks.FoundNumber>();
            var ranges = new List<(AnswerChecks.FoundNumber, AnswerChecks.FoundNumber)>();
            var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var text in texts)
            {
                numbers.AddRange(AnswerChecks.Numbers(text, market: true));
                foreach (Match m in RangePattern().Matches(text))
                {
                    var low = AnswerChecks.Numbers(m.Groups["low"].Value, market: true).FirstOrDefault();
                    var high = AnswerChecks.Numbers(m.Groups["high"].Value, market: true).FirstOrDefault();
                    if (low != null && high != null) ranges.Add((low, high));
                }
                singles.AddRange(AnswerChecks.Numbers(RangePattern().Replace(text, " "), market: true));
                foreach (Match m in WordPattern().Matches(text))
                {
                    var word = BriefingChecks.Clean(m.Value);
                    if (word.Length > 0) words.Add(word);
                }
                foreach (Match m in DatePattern().Matches(text))
                {
                    if (ParseDate(m, today) is DateOnly date) dates.Add(date);
                }
            }
            return new BriefingFactSet
            {
                Texts = texts,
                Numbers = numbers,
                Singles = singles,
                Ranges = ranges,
                Dates = dates,
                Words = words,
                Lower = BriefingChecks.Squeeze(string.Join(" \n ", texts)),
                Update = items.Any(i => i.Lines.Any(l => l.Mark == BriefingMarks.Update)),
                Corrected = items.Any(i => i.Lines.Any(l => l.Mark == BriefingMarks.Corrected)),
                Today = today,
            };
        }

        /// <summary>"Jan 13" or "Jan 13, 2026" as code writes them, in the briefing's year unless one is given</summary>
        private static DateOnly? ParseDate(Match m, DateOnly today)
        {
            var month = Array.IndexOf(MonthAbbreviations, m.Groups["mon"].Value[..3]) + 1;
            var day = int.Parse(m.Groups["day"].Value, CultureInfo.InvariantCulture);
            var year = m.Groups["year"].Success ? int.Parse(m.Groups["year"].Value, CultureInfo.InvariantCulture) : today.Year;
            return month > 0 && day <= DateTime.DaysInMonth(year, month) ? new DateOnly(year, month, day) : null;
        }

        private static readonly string[] MonthAbbreviations = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

        /// <summary>"4.25% to 4.50%", "$1,001–$15,000"</summary>
        [GeneratedRegex(@"(?<low>\$?\d[\d,]*(?:\.\d+)?%?)\s*(?:to|–|—)\s*(?<high>\$?\d[\d,]*(?:\.\d+)?%?)")]
        private static partial Regex RangePattern();

        [GeneratedRegex(@"[\p{L}\p{N}&'’.\-]+")]
        private static partial Regex WordPattern();

        [GeneratedRegex(@"\b(?<mon>January|February|March|April|May|June|July|August|September|October|November|December|Jan|Feb|Mar|Apr|Jun|Jul|Aug|Sept|Sep|Oct|Nov|Dec)\.?\s+(?<day>\d{1,2})\b(?:,?\s+(?<year>(?:19|20)\d{2})\b)?")]
        private static partial Regex DatePattern();
    }
}
