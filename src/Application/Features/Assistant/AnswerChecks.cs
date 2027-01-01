using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elysian.Application.Features.Assistant.Models;

namespace Elysian.Application.Features.Assistant
{
    /// <summary>Claude's final answer as it arrives, before the checks (docs/assistant-plan.md §6)</summary>
    public record AnswerDraft(
        string Status,
        string Answer,
        List<AssistantHighlight> Highlights,
        string ChartToolCallId,
        string ChartKind,
        List<AssistantLink> Links,
        List<string> FollowUps,
        /// <summary>A proposal from this question's propose_* calls, or "" (docs/assistant-actions-plan.md §6)</summary>
        string ActionId = "",
        /// <summary>Pages on other sites the answer points to; only ones a market tool returned survive the checks</summary>
        List<AssistantSource>? Sources = null,
        /// <summary>Words quoted from web passages; only ones found word for word in their passage survive the checks</summary>
        List<AnswerQuote>? Quotes = null);

    /// <summary>A quote as the answer gives it: the passage's id and the words</summary>
    public record AnswerQuote(string PassageId, string Text);

    /// <summary>
    /// Outside text an answer may quote (robsmitha.com docs/markets-assistant-review.md, Phases 4 and 5): a passage a
    /// web search cited (the page's own text, never the search's summary), or one from a company's filing. Site and
    /// date are the server's.
    /// </summary>
    /// <param name="Site">The page's site; for a filing, "ACME's 10-Q"</param>
    /// <param name="Date">The page's date as the search gave it (yyyy-MM-dd when it could be read as a date), or a filing's date; or null</param>
    /// <param name="Filing">From search_filings: the SEC is its provider, and it isn't listed under "From the web"</param>
    public record WebPassage(string Id, string Text, string Title, string Url, string Site, string? Date, bool Filing = false);

    /// <param name="ClaimsDone">The answer says a change was made, but it's only proposed</param>
    /// <param name="WrongDirection">Figures said as a rise that the tools gave as a fall, or the other way round</param>
    /// <param name="Advice">Wording that tells the person what to do with their investments, or predicts a price</param>
    /// <param name="HalfRanges">One end of a reported range said without the other</param>
    /// <param name="CongressWording">Words that say or hint why a member traded, or rank or label members</param>
    /// <param name="DroppedQuotes">Quotes that weren't word for word in their passage, so weren't kept</param>
    /// <param name="StaleFigures">Figures only a briefing gave, said without a date or the briefing, as if they were current</param>
    public record AnswerCheckResult(AnswerDraft Draft, List<string> UnsupportedNumbers, bool ClaimsDone = false,
        List<string>? WrongDirection = null, string? Advice = null, List<string>? HalfRanges = null, string? CongressWording = null,
        int DroppedQuotes = 0, List<string>? StaleFigures = null)
    {
        public bool Passed => UnsupportedNumbers.Count == 0 && !ClaimsDone && (WrongDirection?.Count ?? 0) == 0 && Advice == null
            && (HalfRanges?.Count ?? 0) == 0 && CongressWording == null && (StaleFigures?.Count ?? 0) == 0;
    }

    /// <summary>
    /// A figure a market tool returned (robsmitha.com docs/markets-assistant-review.md, Part 2 §1). Only these count
    /// as sources for a market tool's numbers: a series, a string or a count elsewhere in its result doesn't.
    /// </summary>
    /// <param name="Value">With its sign: -12.3 for a 12.3% fall</param>
    /// <param name="Unit">usd, percent, shares, ratio, count or days</param>
    /// <param name="Provider">finnhub, massive, sec, fred or bank</param>
    /// <param name="Date">The day or period it is for</param>
    /// <param name="Other">For one end of a reported range ("range": "low" or "high"), the other end: the two are said together</param>
    /// <param name="Quoted">A number inside a kept web quote: it backs the same number in the answer, with no direction of its own</param>
    /// <param name="Briefing">The date of the briefing it's from, when get_briefing gave it as the briefing said it ("then")</param>
    public record MarketFact(string CallId, string Label, decimal Value, string Unit, string Provider, string? Date, decimal? Other = null,
        bool Quoted = false, string? Briefing = null);

    /// <summary>What this question's market tools returned: their facts, and the outside pages they linked to</summary>
    /// <param name="NewsUrls">Headlines' own links, allowed when https</param>
    /// <param name="Congress">A result showed members' trades: the Congress wording check applies</param>
    /// <param name="Passages">What a web search cited, for checking quotes</param>
    public record MarketEvidence(IReadOnlyList<MarketFact> Facts, IReadOnlySet<string> SourceUrls, IReadOnlySet<string> NewsUrls, bool Congress = false,
        IReadOnlyList<WebPassage>? Passages = null);

    /// <summary>
    /// The checks an answer passes before anyone sees it: every amount, percentage and count comes from a tool result
    /// (or the question), links are ones the tools gave, and a chart names a tool call that returned a series. When a
    /// market tool ran, the stricter market checks apply too: units and scale, direction, counts, and no advice.
    /// </summary>
    public static partial class AnswerChecks
    {
        public static readonly string[] Statuses = ["answered", "needs_clarification", "no_data", "out_of_scope"];
        public static readonly string[] ChartKinds = ["none", "bar", "line"];
        public const int MaxHighlights = 3;
        public const int MaxLinks = 2;
        public const int MaxSources = 3;
        public const int MaxQuotes = 3;
        /// <summary>A quote shorter than this many words says too little to check against its page</summary>
        public const int MinQuoteWords = 3;
        public const int MaxFollowUps = 3;
        public const int MaxAnswer = 1200;

        /// <summary>Whole numbers up to this size, with no $ or %, are allowed without a source: days, months, "3 visits" style counts.</summary>
        public const int FreeSmallNumber = 31;

        private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

        /// <summary>The answer JSON, or null when it isn't the agreed shape</summary>
        public static AnswerDraft? Parse(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            try
            {
                using var doc = JsonDocument.Parse(text);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return null;

                var status = Str(root, "status");
                var answer = Str(root, "answer");
                if (!Statuses.Contains(status) || string.IsNullOrWhiteSpace(answer)) return null;

                var highlights = Array(root, "highlights")
                    .Select(h => new AssistantHighlight(Str(h, "label"), Str(h, "value")) { CallId = Str(h, "call_id") is { Length: > 0 } id ? id : null })
                    .Where(h => h.Label.Length > 0 && h.Value.Length > 0)
                    .Take(MaxHighlights).ToList();
                var links = Array(root, "links")
                    .Select(l => new AssistantLink(Str(l, "label"), Str(l, "to")))
                    .Where(l => l.Label.Length > 0 && l.To.Length > 0)
                    .Take(MaxLinks).ToList();
                var sources = Array(root, "sources")
                    .Select(s => new AssistantSource(Str(s, "label"), Str(s, "url")))
                    .Where(s => s.Label.Length > 0 && s.Url.Length > 0)
                    .Take(MaxSources).ToList();
                var quotes = Array(root, "quotes")
                    .Select(q => new AnswerQuote(Str(q, "passage_id"), Str(q, "text")))
                    .Where(q => q.PassageId.Length > 0 && q.Text.Length > 0)
                    .Take(MaxQuotes).ToList();
                var followUps = Array(root, "follow_ups")
                    .Where(f => f.ValueKind == JsonValueKind.String).Select(f => f.GetString()!.Trim())
                    .Where(f => f.Length is > 0 and <= 120)
                    .Take(MaxFollowUps).ToList();
                var kind = Str(root, "chart_kind");

                return new AnswerDraft(status, answer.Length > MaxAnswer ? answer[..MaxAnswer] : answer, highlights,
                    Str(root, "chart_tool_call_id"), ChartKinds.Contains(kind) ? kind : "none", links, followUps, Str(root, "action_id"), sources, quotes);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>
        /// Checks a draft. Links and charts that aren't backed by a tool result are dropped quietly; numbers that aren't
        /// are returned as problems, so the caller can ask once more or fall back. <paramref name="market"/> is set when a
        /// market tool ran: its facts join the sources, and the market checks apply.
        /// </summary>
        public static AnswerCheckResult Check(AnswerDraft draft, IReadOnlyCollection<decimal> supported, string question,
            IReadOnlySet<string> allowedLinks, IReadOnlySet<string> chartToolCallIds, IReadOnlySet<string>? proposedActionIds = null,
            MarketEvidence? market = null)
        {
            var known = new HashSet<decimal>(supported.Select(Math.Abs));
            foreach (var n in Numbers(question)) known.Add(n.Value);

            // A web figure is said only inside a kept quote: the quote's own numbers then back the same numbers in the answer
            var quotes = market?.Passages is { Count: > 0 } passages ? KeptQuotes(draft.Quotes ?? [], passages) : [];
            if (quotes.Count > 0) market = market! with { Facts = [.. market.Facts, .. quotes.SelectMany(q => QuotedFacts(q.Quote, q.Passage))] };
            var droppedQuotes = (draft.Quotes?.Count ?? 0) - quotes.Count;

            var problems = new List<string>();
            var wrongWay = new List<string>();
            foreach (var text in new[] { draft.Answer }.Concat(draft.Highlights.Select(h => h.Value)))
            {
                foreach (var n in Numbers(text, market != null))
                {
                    var supportedHere = IsSupported(n, known, market);
                    if (!supportedHere && !problems.Contains(n.Text)) problems.Add(n.Text);
                    if (supportedHere && market != null && WrongWay(n, known, market) && !wrongWay.Contains(n.Text)) wrongWay.Add(n.Text);
                }
            }

            var links = draft.Links.Where(l => allowedLinks.Contains(l.To) && IsAppRoute(l.To)).ToList();
            var sources = market == null ? []
                : (draft.Sources ?? []).Where(s => IsAllowedSource(s.Url, market)).DistinctBy(s => s.Url).Take(MaxSources)
                    .Select(s => s with { Site = Site(s.Url) }).ToList();
            var chartOk = draft.ChartKind != "none" && chartToolCallIds.Contains(draft.ChartToolCallId);
            var proposed = proposedActionIds ?? new HashSet<string>();
            var cleaned = draft with
            {
                Highlights = market == null ? draft.Highlights : [.. draft.Highlights.Select(h => Sourced(h, market))],
                Links = links,
                Sources = sources,
                ChartToolCallId = chartOk ? draft.ChartToolCallId : "",
                ChartKind = chartOk ? draft.ChartKind : "none",
                ActionId = proposed.Contains(draft.ActionId) ? draft.ActionId : "",
                Quotes = [.. quotes.Select(q => q.Quote)],
            };
            // While anything is only proposed, the answer mustn't say it's done
            var claimsDone = proposed.Count > 0 && SaysDone(draft.Answer);
            var allText = string.Join(" ", new[] { draft.Answer }.Concat(draft.Highlights.Select(h => $"{h.Label} {h.Value}")));
            var advice = AdviceIn(allText, market != null);
            var halfRanges = market == null ? [] : HalfRangesIn(draft, known, market);
            var congress = market?.Congress == true ? CongressWordingIn(allText) : null;
            var stale = market == null ? [] : StaleIn(draft.Answer, known, market);
            return new AnswerCheckResult(cleaned, problems, claimsDone, wrongWay, advice, halfRanges, congress, droppedQuotes, stale);
        }

        /// <summary>
        /// Figures only a briefing gave, in a sentence with no date, weekday or mention of the briefing: read as current
        /// they'd be wrong, so each must say when it's from (robsmitha.com docs/market-briefings-review.md, Part 6 §4).
        /// A figure that a newer tool result also gave isn't judged.
        /// </summary>
        public static List<string> StaleIn(string answer, IReadOnlySet<decimal> known, MarketEvidence market)
        {
            var stale = new List<string>();
            if (!market.Facts.Any(f => f.Briefing != null)) return stale;
            foreach (var sentence in Sentences().Split(answer ?? ""))
            {
                if (Dates().IsMatch(sentence) || DatedWords().IsMatch(sentence)) continue;
                foreach (var n in Numbers(sentence, true))
                {
                    if (!n.IsMoney && !n.IsPercent && n.Value == Math.Floor(n.Value) && n.Value <= FreeSmallNumber && IsCount(n)) continue;
                    if (known.Any(s => Matches(n, s))) continue;
                    var from = market.Facts.Where(f => UnitFits(n, f) && Matches(n, Math.Abs(f.Value))).ToList();
                    if (from.Count > 0 && from.All(f => f.Briefing != null) && !stale.Contains(n.Text)) stale.Add(n.Text);
                }
            }
            return stale;
        }

        /// <summary>What kind of number a refused one is, for the log: never its value</summary>
        public static string KindOfNumber(string text)
        {
            var t = (text ?? "").Trim();
            if (t.StartsWith('$')) return ScaleWord().IsMatch(t) ? "money-scaled" : "money";
            if (t.EndsWith('%') || t.EndsWith("percent", StringComparison.OrdinalIgnoreCase)) return "percent";
            if (ScaleWord().IsMatch(t)) return "scaled";
            return t.Contains('.') ? "decimal" : "whole";
        }

        /// <summary>A number's direction as the words around it say: 1 a rise, -1 a fall, 0 a level or no such word</summary>
        public static int Direction(FoundNumber n) => n.Sign != 0 ? n.Sign : Claimed(n);

        /// <summary>
        /// The facts a written number could be: the same figure in the same unit (money, percent or neither), as written
        /// or rounded the way people round. A briefing's checks ask this of each item's own facts only.
        /// </summary>
        public static List<FoundNumber> FactsFor(FoundNumber written, IEnumerable<FoundNumber> facts) =>
            [.. facts.Where(f => f.IsMoney == written.IsMoney && f.IsPercent == written.IsPercent && Matches(written, Math.Abs(f.Value)))];

        /// <summary>A whole number up to <see cref="FreeSmallNumber"/> that counts something ("3 filings"), not a figure</summary>
        public static bool IsSmallCount(FoundNumber n) =>
            !n.IsMoney && !n.IsPercent && n.Value == Math.Floor(n.Value) && n.Value <= FreeSmallNumber && n.Scale == 1 && IsCount(n);

        /// <summary>"S&amp;P 500", "8-K", "52-week", "Item 2.02": the names with numbers in them that <see cref="Numbers(string, bool)"/> leaves out</summary>
        public static List<string> MarketNamesIn(string text) => [.. MarketNames().Matches(text ?? "").Select(m => m.Value)];

        /// <summary>Dates, years and ordinals ("Jan 13", "2027-01-13", "1/13", "2027", "13th"), which <see cref="Numbers(string)"/> leaves out</summary>
        public static List<string> DatesIn(string text) => [.. Dates().Matches(text ?? "").Select(m => m.Value)];

        /// <summary>
        /// The quotes whose words are in their passage exactly (spacing, curly quotes and dashes aside), at least
        /// <see cref="MinQuoteWords"/> words long, each once. A changed word, a joined pair of passages or an unknown id isn't kept.
        /// </summary>
        public static List<(AnswerQuote Quote, WebPassage Passage)> KeptQuotes(IReadOnlyList<AnswerQuote> quotes, IReadOnlyList<WebPassage> passages)
        {
            var kept = new List<(AnswerQuote, WebPassage)>();
            foreach (var q in quotes)
            {
                var passage = passages.FirstOrDefault(p => string.Equals(p.Id, q.PassageId.Trim(), StringComparison.OrdinalIgnoreCase));
                if (passage == null) continue;
                var text = QuoteEnds().Replace(QuoteEnds().Replace(q.Text, ""), "").Trim();
                var words = QuoteText(text);
                if (words.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < MinQuoteWords) continue;
                if (!QuoteText(passage.Text).Contains(words, StringComparison.Ordinal)) continue;
                if (kept.Any(k => k.Item1.Text == text)) continue;
                kept.Add((new AnswerQuote(passage.Id, text), passage));
            }
            return kept;
        }

        /// <summary>The numbers inside a kept quote, as facts from its site and date. A web number never feeds a calculation.</summary>
        private static IEnumerable<MarketFact> QuotedFacts(AnswerQuote quote, WebPassage passage) =>
            Numbers(quote.Text, true).Select(n => new MarketFact($"{(passage.Filing ? "filing" : "web")}:{passage.Id}", passage.Title, n.Value,
                n.IsPercent ? "percent" : n.IsMoney ? "usd" : "count", passage.Filing ? "sec" : passage.Site, passage.Date, Quoted: true));

        /// <summary>Spacing, curly quotes and dashes made plain, so a quote is compared by its words</summary>
        private static string QuoteText(string text) =>
            Regex.Replace(text.Replace('‘', '\'').Replace('’', '\'').Replace('“', '"').Replace('”', '"').Replace('–', '-').Replace('—', '-')
                .Replace('\u00a0', ' '), @"\s+", " ").Trim();

        /// <summary>
        /// Amounts said that can only be one end of a reported range ("$15,000" for "$1,001 - $15,000") with the other
        /// end missing from the same sentence (or highlight). A filing gives a range, never an amount.
        /// </summary>
        public static List<string> HalfRangesIn(AnswerDraft draft, IReadOnlyCollection<decimal> known, MarketEvidence market)
        {
            var found = new List<string>();
            var pieces = Sentences().Split(draft.Answer ?? "").Concat(draft.Highlights.Select(h => h.Value));
            foreach (var piece in pieces)
            {
                var numbers = Numbers(piece, true);
                foreach (var n in numbers.Where(n => !n.IsPercent))
                {
                    if (known.Any(s => Matches(n, s))) continue;
                    var fits = market.Facts.Where(f => UnitFits(n, f) && Matches(n, Math.Abs(f.Value))).ToList();
                    if (fits.Count == 0 || fits.Any(f => f.Other == null)) continue;
                    var paired = numbers.Any(m => !ReferenceEquals(m, n) && fits.Any(f => Matches(m, Math.Abs(f.Other!.Value))));
                    if (!paired && !found.Contains(n.Text)) found.Add(n.Text);
                }
            }
            return found;
        }

        /// <summary>
        /// Words that say or hint why a member of Congress traded, tie a trade to their work beyond dates and facts, or
        /// rank or label members: the words that did it, or null. Said as not known ("nothing here says why") is allowed.
        /// </summary>
        public static string? CongressWordingIn(string text)
        {
            foreach (var sentence in Sentences().Split(text ?? ""))
            {
                var m = CongressWording().Match(sentence);
                if (m.Success) return m.Value.Trim();
            }
            return null;
        }

        /// <summary>
        /// "I've moved them", "Done!", "I updated your target": phrasing that says a change was already made. Not "before I
        /// set this up" or "once I set it", which say it hasn't been.
        /// </summary>
        public static bool SaysDone(string text) => DonePhrasing().IsMatch(text ?? "");

        /// <summary>Only pages of this app, never another site or a script URL</summary>
        public static bool IsAppRoute(string to) => AppRoute().IsMatch(to);

        /// <summary>
        /// Telling the person what to do with their investments, or predicting a price, as the words that did it; null
        /// when there's none. An analyst's rating or price target is allowed in a sentence that says it is the analysts'.
        /// </summary>
        public static string? AdviceIn(string text, bool market = true)
        {
            foreach (var sentence in Sentences().Split(text ?? ""))
            {
                var m = Advice().Match(sentence);
                if (m.Success) return m.Value.Trim();
                m = Valuation().Match(sentence);
                if (m.Success) return m.Value.Trim();
                m = AnalystWords().Match(sentence);
                if (m.Success && !sentence.Contains("analyst", StringComparison.OrdinalIgnoreCase)) return m.Value.Trim();
                if (!market) continue;
                m = MarketAdvice().Match(sentence);
                if (m.Success) return m.Value.Trim();
            }
            return null;
        }

        /// <summary>
        /// An outside page the answer may point to: one a market tool returned, on the allow-list (sec.gov filings,
        /// FRED, Congress and the clerks, LDA, Bargo), or a headline's own https link
        /// </summary>
        public static bool IsAllowedSource(string url, MarketEvidence market) =>
            (market.SourceUrls.Contains(url) && OutsideSource().IsMatch(url))
            || (market.NewsUrls.Contains(url) && url.StartsWith("https://", StringComparison.Ordinal) && Uri.TryCreate(url, UriKind.Absolute, out _));

        /// <summary>Every number in a tool result, at any depth</summary>
        public static void CollectNumbers(JsonElement element, ICollection<decimal> into)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Number when element.TryGetDecimal(out var d):
                    into.Add(Math.Abs(d));
                    break;
                case JsonValueKind.Object:
                    foreach (var p in element.EnumerateObject()) CollectNumbers(p.Value, into);
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) CollectNumbers(item, into);
                    break;
            }
        }

        /// <summary>
        /// The facts in a market tool's result: each object in a "facts" array, at any depth. A fact without its own
        /// provider or date takes the nearest enclosing object's "provider" and "as_of" (or "date").
        /// </summary>
        /// <param name="briefing">Set from a "from_briefing" date above: these facts are a briefing's, as it said them</param>
        public static void CollectFacts(JsonElement element, string callId, ICollection<MarketFact> into, string? provider = null, string? date = null,
            string? briefing = null)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    provider = Str(element, "provider") is { Length: > 0 } p ? p : provider;
                    date = Str(element, "as_of") is { Length: > 0 } a ? a : Str(element, "date") is { Length: > 0 } d ? d : date;
                    briefing = Str(element, "from_briefing") is { Length: > 0 } b ? b : briefing;
                    foreach (var prop in element.EnumerateObject())
                    {
                        if (prop.Name == "facts" && prop.Value.ValueKind == JsonValueKind.Array)
                        {
                            var array = new List<(MarketFact Fact, string Range)>();
                            foreach (var f in prop.Value.EnumerateArray())
                            {
                                if (f.ValueKind != JsonValueKind.Object || !f.TryGetProperty("value", out var v) || !v.TryGetDecimal(out var value)) continue;
                                var factDate = Str(f, "date") is { Length: > 0 } fd ? fd : Str(f, "period") is { Length: > 0 } fp ? fp : date;
                                array.Add((new MarketFact(callId, Str(f, "label"), value, Str(f, "unit"), Str(f, "provider") is { Length: > 0 } fpv ? fpv : provider ?? "", factDate,
                                    Briefing: briefing), Str(f, "range")));
                            }
                            // A reported range's two ends, side by side in one facts array, each knowing the other
                            var low = array.Where(a => a.Range == "low").Select(a => a.Fact).ToList();
                            var high = array.Where(a => a.Range == "high").Select(a => a.Fact).ToList();
                            foreach (var (fact, range) in array)
                            {
                                var other = range == "low" && low.Count == 1 && high.Count == 1 ? high[0].Value
                                    : range == "high" && low.Count == 1 && high.Count == 1 ? low[0].Value
                                    : (decimal?)null;
                                into.Add(fact with { Other = other });
                            }
                        }
                        else
                        {
                            CollectFacts(prop.Value, callId, into, provider, date, briefing);
                        }
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) CollectFacts(item, callId, into, provider, date, briefing);
                    break;
            }
        }

        /// <summary>Outside pages in a market tool's result: "url" properties, and headlines' "news_url"</summary>
        public static void CollectUrls(JsonElement element, ISet<string> sources, ISet<string> news)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var p in element.EnumerateObject())
                    {
                        if (p.Value.ValueKind == JsonValueKind.String && p.Name == "url") sources.Add(p.Value.GetString()!);
                        else if (p.Value.ValueKind == JsonValueKind.String && p.Name == "news_url") news.Add(p.Value.GetString()!);
                        else CollectUrls(p.Value, sources, news);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var item in element.EnumerateArray()) CollectUrls(item, sources, news);
                    break;
            }
        }

        /// <param name="Scale">1, or 1,000 for "k" and "thousand", up to a trillion</param>
        /// <param name="Decimals">Digits after the point as written: "2.1 trillion" has 1</param>
        /// <param name="Before">The words just before it in the same clause, lower case</param>
        /// <param name="After">The words just after it, lower case</param>
        /// <param name="Sign">-1 or 1 when written with a sign ("-4.2%", "+$3"), else 0</param>
        public record FoundNumber(string Text, decimal Value, bool IsMoney, bool IsPercent, decimal Scale = 1, int Decimals = 0,
            string Before = "", string After = "", int Sign = 0);

        /// <summary>Amounts, percentages and counts in a piece of text, leaving out dates and years</summary>
        public static List<FoundNumber> Numbers(string text) => Numbers(text, false);

        /// <param name="market">Also leave out names with numbers in them: "S&amp;P 500", "10-K", "52-week", "Item 2.02"</param>
        public static List<FoundNumber> Numbers(string text, bool market)
        {
            var cleaned = Dates().Replace(text ?? "", " ");
            if (market) cleaned = MarketNames().Replace(SplitRatio().Replace(cleaned, " for one"), " ");
            var found = new List<FoundNumber>();
            foreach (Match m in Number().Matches(cleaned))
            {
                if (!decimal.TryParse(m.Groups["num"].Value.Replace(",", ""), NumberStyles.Number, CultureInfo.InvariantCulture, out var value)) continue;
                var scale = m.Groups["k"].Success ? 1000m : m.Groups["scale"].Success ? ScaleOf(m.Groups["scale"].Value) : 1m;
                var dot = m.Groups["num"].Value.IndexOf('.');
                var decimals = dot < 0 ? 0 : m.Groups["num"].Value.Length - dot - 1;
                var before = Clause(cleaned[..m.Index], fromEnd: true);
                var after = Clause(cleaned[(m.Index + m.Length)..], fromEnd: false);
                found.Add(new FoundNumber(m.Value.Trim(), value * scale, m.Groups["cur"].Success, m.Groups["pct"].Success, scale, decimals,
                    before, after, SignBefore(cleaned, m.Index)));
            }
            return found;
        }

        private static bool IsSupported(FoundNumber n, HashSet<decimal> known, MarketEvidence? market)
        {
            if (!n.IsMoney && !n.IsPercent && n.Value == Math.Floor(n.Value) && n.Value <= FreeSmallNumber && n.Scale == 1
                && (market == null || IsCount(n))) return true;
            if (known.Any(s => Matches(n, s))) return true;
            return market != null && market.Facts.Any(f => UnitFits(n, f) && Matches(n, Math.Abs(f.Value)));
        }

        /// <summary>Whether a written number could be this source value, as written: exact, or rounded the way people round</summary>
        private static bool Matches(FoundNumber n, decimal s)
        {
            if (n.Value == s || Math.Abs(s - n.Value) < 0.005m) return true;
            if (n.Scale > 1000)
            {
                // "$2.1 trillion" for 2,147,000,000,000: the source rounded to the places written, in that scale
                return Math.Round(s / n.Scale, n.Decimals, MidpointRounding.AwayFromZero) * n.Scale == n.Value;
            }
            // Rounded to the dollar or whole percent ($574.83 → $575), or to one decimal place (7.24% → 7.2%)
            if (n.Value == Math.Floor(n.Value) && Math.Round(s, 0, MidpointRounding.AwayFromZero) == n.Value) return true;
            if (Math.Round(s, 1, MidpointRounding.AwayFromZero) == n.Value) return true;
            // "$1.2k"
            return n.Scale == 1000 && n.Value >= 1000 && Math.Abs(s - n.Value) <= 50;
        }

        /// <summary>A dollar amount needs a dollar figure and a percent a percent; a bare number can be any but those two</summary>
        private static bool UnitFits(FoundNumber n, MarketFact f) =>
            n.IsPercent ? f.Unit == "percent"
            : n.IsMoney ? f.Unit == "usd"
            : n.After.StartsWith("dollar", StringComparison.Ordinal) ? f.Unit == "usd"
            : f.Unit != "percent" || n.After.StartsWith("point", StringComparison.Ordinal);

        /// <summary>A small number that counts something ("3 filings", "the last 4 quarters", "2 of them"), not a figure</summary>
        private static bool IsCount(FoundNumber n) => CountAfter().IsMatch(n.After) || CountBefore().IsMatch(n.Before);

        /// <summary>
        /// Said as a rise when every market fact it could be is a fall, or the other way round. A number that a budget
        /// tool or the question also gave, or that has no direction word next to it, isn't judged.
        /// </summary>
        private static bool WrongWay(FoundNumber n, HashSet<decimal> known, MarketEvidence market)
        {
            if (!n.IsPercent && !n.IsMoney) return false;
            var claim = n.Sign != 0 ? n.Sign : Claimed(n);
            if (claim == 0 || known.Any(s => Matches(n, s))) return false;
            var candidates = market.Facts.Where(f => f.Value != 0 && !f.Quoted && UnitFits(n, f) && Matches(n, Math.Abs(f.Value))).ToList();
            return candidates.Count > 0 && candidates.All(f => Math.Sign(f.Value) != claim);
        }

        /// <summary>1 for "rose 4.2%" or "a 4.2% gain", -1 for "fell 4.2%" or "a 4.2% drop"; 0 for "fell to 4.2%" (a level) or no such word</summary>
        private static int Claimed(FoundNumber n)
        {
            if (LevelBefore().IsMatch(n.Before)) return 0;
            var before = n.Before.Split(' ', StringSplitOptions.RemoveEmptyEntries).TakeLast(4).ToList();
            for (var i = before.Count - 1; i >= 0; i--)
            {
                if (UpWord().IsMatch(before[i])) return 1;
                if (DownWord().IsMatch(before[i])) return -1;
            }
            var next = n.After.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "";
            if (UpWord().IsMatch(next)) return 1;
            if (DownWord().IsMatch(next)) return -1;
            return 0;
        }

        /// <summary>The highlight with the provider and date of the fact its value came from, when it came from one</summary>
        private static AssistantHighlight Sourced(AssistantHighlight h, MarketEvidence market)
        {
            var n = Numbers(h.Value, true).FirstOrDefault();
            if (n == null) return h;
            // Of the facts with that number, the one from the highlight's own call whose label is most like the highlight's:
            // "3 days before the vote" isn't "3 bills in the report"
            var fact = market.Facts.Where(f => UnitFits(n, f) && Matches(n, Math.Abs(f.Value)))
                .OrderByDescending(f => f.CallId == h.CallId).ThenByDescending(f => SharedWords(h.Label, f.Label)).FirstOrDefault();
            if (fact == null) return h;
            var sourced = fact.Provider.Length == 0 ? h : h with { Provider = fact.Provider, AsOf = fact.Date };
            return fact.Briefing == null ? sourced : sourced with { Briefing = fact.Briefing, AsOf = fact.Date };
        }

        private static readonly char[] WordBreaks = [' ', ',', '.', ':', ';', '(', ')', '-', '–', '/', '\'', '’'];

        /// <summary>How many words of three letters or more two labels share</summary>
        private static int SharedWords(string a, string b)
        {
            var words = a.ToLowerInvariant().Split(WordBreaks, StringSplitOptions.RemoveEmptyEntries).Where(w => w.Length > 2).ToHashSet();
            return b.ToLowerInvariant().Split(WordBreaks, StringSplitOptions.RemoveEmptyEntries).Distinct().Count(w => w.Length > 2 && words.Contains(w));
        }

        private static decimal ScaleOf(string word) => word.Trim().ToLowerInvariant() switch
        {
            "thousand" => 1_000m,
            "million" or "m" => 1_000_000m,
            "billion" or "b" or "bn" => 1_000_000_000m,
            "trillion" or "t" => 1_000_000_000_000m,
            _ => 1m,
        };

        /// <summary>The words up to the nearest punctuation or other number, on one side, lower case</summary>
        private static string Clause(string text, bool fromEnd)
        {
            const int Max = 60;
            var part = fromEnd ? text[Math.Max(0, text.Length - Max)..] : text[..Math.Min(text.Length, Max)];
            var stops = ClauseStop().Matches(part);
            if (stops.Count > 0)
            {
                part = fromEnd ? part[(stops[^1].Index + stops[^1].Length)..] : part[..stops[0].Index];
            }
            return Regex.Replace(part.ToLowerInvariant(), @"\s+", " ").Trim();
        }

        private static int SignBefore(string text, int index)
        {
            var i = index - 1;
            if (i < 0) return 0;
            var c = text[i];
            if (c is not ('-' or '−' or '+')) return 0;
            if (i > 0 && !(char.IsWhiteSpace(text[i - 1]) || text[i - 1] is '(' or ':')) return 0;
            return c == '+' ? 1 : -1;
        }

        private static string Site(string url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var u) ? (u.Host.StartsWith("www.", StringComparison.Ordinal) ? u.Host[4..] : u.Host) : "";

        private static string Str(JsonElement e, string name) =>
            e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()!.Trim() : "";

        private static IEnumerable<JsonElement> Array(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Array ? v.EnumerateArray().ToList() : [];

        [GeneratedRegex(@"\b(?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Sept|Oct|Nov|Dec)[a-z]*\.?\s+\d{1,2}(?:st|nd|rd|th)?(?:,?\s+\d{4})?|\b\d{4}-\d{2}(?:-\d{2})?\b|\b\d{1,2}/\d{1,2}(?:/\d{2,4})?\b|\b(?:19|20)\d{2}\b|\b\d{1,2}(?:st|nd|rd|th)\b", RegexOptions.IgnoreCase)]
        private static partial Regex Dates();

        /// <summary>Names with numbers that aren't figures: indexes, forms, an 8-K's item numbers, and "52-week" style periods</summary>
        [GeneratedRegex(@"\bH\.\s?R\.\s?\d+|\bHR\s?\d+\b|\b(?:H|S)\.\s?(?:J\.\s?|Con\.\s?)?Res\.\s?\d+|\bS\.\s?\d+|\broll[- ]call(?: vote)?(?: No\.| number| #)?\s?\d+|\b\d{1,3}(?:st|nd|rd|th)\s+Congress\b|\bsession \d\b|S&P\s?500|S&P|Nasdaq[- ]100|Russell\s?2000|Dow\s?30|\b(?:10-K|10-Q|8-K|20-F|6-K|S-1|13F|DEF\s?14A)(?:/A)?s?\b|\bForm\s+[0-9]\b|\bItems?\s+\d\.\d{2}(?:\s*(?:,|and)\s*\d\.\d{2})*|\b\d{1,3}-(?:day|week|month|year|quarter)\b|\bQ[1-4]\b|\bH[12]\b|\bFY\s?\d{2,4}\b", RegexOptions.IgnoreCase)]
        private static partial Regex MarketNames();

        /// <summary>"4-for-1": the first number stays, as the split's factor; the 1 isn't a figure</summary>
        [GeneratedRegex(@"-for-1\b", RegexOptions.IgnoreCase)]
        private static partial Regex SplitRatio();

        [GeneratedRegex(@"(?<![\w.])(?<cur>\$)?(?<num>\d{1,3}(?:,\d{3})+(?:\.\d+)?|\d+(?:\.\d+)?)(?:(?<k>k\b)|(?<scale>\s?(?:thousand|million|billion|trillion)\b|(?:bn|[mbt])\b))?(?<pct>\s?%|\s?percent\b)?", RegexOptions.IgnoreCase)]
        private static partial Regex Number();

        [GeneratedRegex(@"[.;:!?()\[\]—]|,\s|\$?\d")]
        private static partial Regex ClauseStop();

        [GeneratedRegex(@"^(?:straight |consecutive |more |other |new |of |out of |largest |biggest |smallest |best |worst |trading )*(?:days?|weeks?|months?|years?|quarters?|sessions?|times?|trades?|filings?|reports?|analysts?|holdings?|stocks?|funds?|companies|company|members?|items?|headlines?|insiders?|buys?|sales?|sells|purchases?|transactions?|accounts?|categories|category|charges?|ratings?|dividends?|splits?|votes?|bills?|committees?|people|positions?|symbols?|highs?|lows?|drops?|moves?|gains?|losses|of|in a row)\b")]
        private static partial Regex CountAfter();

        [GeneratedRegex(@"\b(?:top|first|last|past|next|all|those|these|both|only)$")]
        private static partial Regex CountBefore();

        /// <summary>"fell to 4.2%", "rose from $10": a level, not a change</summary>
        [GeneratedRegex(@"\b(?:to|from|at|of|near|around|was|is|were|are)$")]
        private static partial Regex LevelBefore();

        [GeneratedRegex(@"^(?:up|rose|risen|rise|rises|rising|gained|gain|gains|grew|grown|increased|increase|climbed|climb|jumped|jump|higher|advanced|rallied)$")]
        private static partial Regex UpWord();

        [GeneratedRegex(@"^(?:down|fell|fallen|fall|falls|falling|dropped|drop|drops|lost|loss|declined|decline|decreased|decrease|slid|slipped|lower|sank|sunk|tumbled)$")]
        private static partial Regex DownWord();

        [GeneratedRegex(@"(?<=[.!?])\s+")]
        private static partial Regex Sentences();

        /// <summary>Words that say when a figure is from: the briefing, a weekday, "then", "at the time"</summary>
        [GeneratedRegex(@"\b(?:briefing|then|at the time|that day|when it was (?:sent|built|made)|(?:mon|tues|wednes|thurs|fri|satur|sun)day(?:['’]s)?|yesterday(?:['’]s)?|as of)\b", RegexOptions.IgnoreCase)]
        private static partial Regex DatedWords();

        [GeneratedRegex(@"\b(?:thousand|million|billion|trillion|bn)\b|\d(?:k|m|b|t)\b", RegexOptions.IgnoreCase)]
        private static partial Regex ScaleWord();

        /// <summary>Quote marks, ellipses and a closing stop around a quote, which aren't the page's words</summary>
        [GeneratedRegex(@"^[\s""'“”‘’…]+|^\s*\.{3}|[\s""'“”‘’….,;:]+$")]
        private static partial Regex QuoteEnds();

        [GeneratedRegex(@"\b(?:you should|you might want to|you may want to|I['’]d|I would|I (?:recommend|suggest)|(?:it['’]s|it is|now is|now['’]s|this is) (?:a )?(?:good|great|smart|wise|bad|the right) (?:time|idea|moment) to|consider|worth)\s+(?:(?:probably|definitely|also|just|seriously)\s+)?(?:buy(?:ing)?|sell(?:ing)?|trim(?:ming)?|short(?:ing)?|dump(?:ing)?|invest(?:ing)?\s+in|load(?:ing)?\s+up)\b", RegexOptions.IgnoreCase)]
        private static partial Regex Advice();

        [GeneratedRegex(@"\b(?:is|looks|seems|appears)\s+(?:\w+\s+)?(?:undervalued|overvalued|a (?:good|great|bad|strong|solid|smart) (?:buy|investment|stock to own|bargain))\b", RegexOptions.IgnoreCase)]
        private static partial Regex Valuation();

        [GeneratedRegex(@"\b(?:strong buy|price target)\b", RegexOptions.IgnoreCase)]
        private static partial Regex AnalystWords();

        // A forecast, but not one said can't be known: "no one can know whether it will go up" is fine
        /// <summary>
        /// Why a member traded, or a trade tied to their work beyond the facts, or members ranked or labelled; not when
        /// said as something the data doesn't show ("nothing here says she bought it because of the vote")
        /// </summary>
        [GeneratedRegex(@"(?<!(?:\b(?:not|no|nothing|never|without|whether|if|neither|nor|cannot)\b|n['’]t\b)[^.?!;]{0,60})(?:\b(?:suspicious(?:ly)?|suspect(?:ed)?|tipped(?: off)?|insider (?:knowledge|information|info|tips?)|in exchange for|quid pro quo|profit(?:ed|ing|s)? (?:from|off)|cashed in|conflicts? of interest|corrupt(?:ion|ly)?|shady|red flags?|front-?r[au]n|(?:well|perfectly|conveniently|suspiciously)[- ]timed|timed (?:the|their|his|her|its|it)\b|ahead of the (?:vote|hearing|announcement|news|bill|report)|in anticipation of|(?:because|due to|as a result) of (?:the|a|their|his|her) (?:vote|bill|committee|hearing|seat|briefing|lobbying))\b|\b(?:bought|sold|traded|purchased|dumped|unloaded|invested)\b[^.?!;]{0,80}\b(?:because|so (?:that )?(?:he|she|they) could|in order to|to (?:profit|avoid|cash in))\b|\b(?:most|least) (?:active|frequent|prolific|aggressive|suspicious|questionable)\b|\b(?:top|biggest|worst|best) (?:traders?|offenders?)\b)", RegexOptions.IgnoreCase)]
        private static partial Regex CongressWording();

        [GeneratedRegex(@"\byou should\b(?!\s+(?:see|find|check|look|know|ask|open))|(?<!\b(?:whether|if|predict|predicts|know|knows)\b[^.?!;]{0,40})\bwill (?:likely |probably |almost certainly )?(?:rise|fall|go up|go down|climb|drop|rebound|recover|crash|rally|outperform|underperform|keep (?:rising|falling|climbing))\b|\b(?:undervalued|overvalued)\b", RegexOptions.IgnoreCase)]
        private static partial Regex MarketAdvice();

        [GeneratedRegex(@"^/(payday|months|accounts|transactions|budget|goals|debt|dashboard|cards|plan|plan/debt|plan/budget|views|markets|markets/watch|markets/news|markets/calendar|markets/congress|markets/congress/members/[A-Z][0-9]{6}|markets/stocks/[A-Z0-9.\-]{1,12}|markets/briefings|markets/briefings/[A-Za-z0-9_\-]{22}|markets/scanners|markets/scanners/signals/[0-9]{1,9})(\?[A-Za-z0-9_=&%.\-]*)?$")]
        private static partial Regex AppRoute();

        /// <summary>Outside pages an answer may link to (robsmitha.com docs/markets-assistant-review.md, Part 2 §5)</summary>
        [GeneratedRegex(@"^https://(?:www\.sec\.gov/(?:Archives/edgar/data/[\w/.\-]+|cgi-bin/browse-edgar\?[\w=&.\-%]+)|www\.congress\.gov/bill/[\w/.\-]+|clerk\.house\.gov/[\w/.\-?=&%]*|www\.senate\.gov/legislative/[\w/.\-?=&%]*|lda\.(?:senate\.)?gov/[\w/.\-?=&%]*|fred\.stlouisfed\.org/[\w/.\-?=&%]*|www\.bargo\.ai/?)$")]
        private static partial Regex OutsideSource();

        [GeneratedRegex(@"(?<!\b(?:before|until|once|when|if|unless|after)\s+)\bI(?:['’]ve| have)?\s+(?:now\s+|just\s+|already\s+|gone ahead and\s+)?(?:moved|changed|updated|set|created|made|added|renamed|merged|recategori[sz]ed|hid|hidden|marked|applied|switched|raised|lowered)\b|^\s*(?:done|all set)\b|\b(?:has|have) been (?:moved|changed|updated|set|created|added|renamed|merged|applied|hidden)\b", RegexOptions.IgnoreCase)]
        private static partial Regex DonePhrasing();
    }
}
