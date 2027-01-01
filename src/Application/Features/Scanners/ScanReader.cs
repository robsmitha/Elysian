using System.Globalization;
using System.Text;
using System.Text.Json;
using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Assistant;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.Scanners
{
    /// <summary>An item as it went to the model, kept until the answers are in so a quote can be found in it again</summary>
    public sealed record SentItem(string Id, string Kind, DateOnly Date, string? Source, string Text, string? Url);

    /// <param name="FiringNight">Read on the night the signal fired: what it finds was on record at the time</param>
    public sealed record SentRead(string Id, int SignalId, bool FiringNight, List<SentItem> Items);

    /// <param name="Facts">The sentences the night's summary or the week's review was to be written from; null when none was asked for</param>
    /// <param name="Reasons">What was read against the person's own reasons; null for a night or a week of the scanners'</param>
    public sealed record SentBatch(List<SentRead> Reads, List<string>? Facts, List<SentReason>? Reasons = null);

    /// <summary>What came of a batch, as counts: never an item's text, a stock or a person</summary>
    public sealed record ReadingCounts(int Signals, int Items, int Supports, int Contradicts, int Neutral, int NotAbout, int Declined, int Unanswered,
        Dictionary<string, int> Dropped, string? Writing, List<string>? FailedChecks);

    /// <summary>The month's money for AI, shared with briefings: what is spent, what is held for batches still out, and the limits</summary>
    public sealed record AiBudget(decimal Spent, decimal Held, decimal Limit, decimal SiteSpent, decimal SiteHeld, decimal SiteLimit)
    {
        public bool Takes(decimal more) => Spent + Held + more <= Limit;
        public bool SiteTakes(decimal more) => SiteSpent + SiteHeld + more <= SiteLimit;
    }

    /// <param name="Sent">Batches sent this run</param>
    /// <param name="Collected">Batches whose answers were saved this run</param>
    public sealed record ReaderCounts(int Sent, int Collected, int Findings)
    {
        public static readonly ReaderCounts None = new(0, 0, 0);
    }

    public static class ReadingWords
    {
        public const string Source = "Read by the assistant";
        public const string Edgar = "SEC EDGAR";
        public const string ByAssistant = "Written by the assistant from the facts below";

        public const string Note = "The assistant read the headlines and filing passages about this stock and labelled each as pointing the signal's way, "
            + "against it, or neither. The words in quotes are the item's own, found in its text by code. A label is shown beside the signal and "
            + "was no part of how the signal was found.";

        public const string Split = "Live signals that were read the night they fired, by whether the assistant labelled anything as pointing against "
            + "them. The label never changes a signal. It is kept only if the record shows it tells signals apart: with few in a row, the ranges "
            + "overlap and it doesn't yet.";

        public const string Explain = "Overnight, headlines and filing passages about stocks with a new or open signal are labelled as pointing the "
            + "signal's way, against it, or neither, and the night's summary and the week's review are written from code's facts. It shares your "
            + "briefings' monthly limit. Off: every page is written by code.";

        public const string HostOff = "The assistant's reading is turned off for this site.";

        /// <summary>The newest night's reading in a sentence, from its counts: never an item, a stock or a label's words</summary>
        public static string Last(ScanReading row)
        {
            var day = ScannerWords.Date(row.Day);
            if (row.State == ScanReading.Sent) return $"The night of {day} is with the assistant. Its labels appear when the batch comes back, usually within the hour.";
            if (row.State == ScanReading.Expired) return $"The night of {day} had no answer within a day, so nothing was read and nothing was charged.";
            if (row.State == ScanReading.Skipped)
            {
                return row.Note switch
                {
                    ScanReader.NoteLimit => $"The night of {day} wasn't read: this month's limit is reached.",
                    ScanReader.NoteSiteLimit => $"The night of {day} wasn't read: the site's limit for the month is reached.",
                    ScanReader.NoteLate => $"The night of {day} wasn't read: it was scanned after the next market day had opened.",
                    _ => $"The night of {day} had nothing to read: no new signal and no news about a stock with one open.",
                };
            }
            var counts = ScanReader.Read<ReadingCounts>(row.CountsJson);
            if (counts == null) return $"The night of {day} was read.";
            var line = $"The night of {day}: {ScannerWords.Count(counts.Items, "item", "items")} read for {ScannerWords.Count(counts.Signals, "signal", "signals")}, "
                + $"{counts.Contradicts} labelled against and {counts.Supports} for.";
            var refused = counts.Dropped.Values.Sum();
            if (refused > 0) line += $" {ScannerWords.Count(refused, "label was", "labels were")} thrown away by the checks.";
            if (counts.Declined + counts.Unanswered > 0) line += $" {ScannerWords.Count(counts.Declined + counts.Unanswered, "signal", "signals")} went unread.";
            return line;
        }

        public static string Read(int headlines, int passages, int against, int with, int neither)
        {
            var read = new List<string>();
            if (headlines > 0) read.Add(ScannerWords.Count(headlines, "headline", "headlines"));
            if (passages > 0) read.Add(ScannerWords.Count(passages, "filing passage", "filing passages"));
            return $"The assistant read {string.Join(" and ", read)} that night: {against} pointed against the signal, {with} its way, "
                + $"and {neither} neither way or about something else.";
        }
    }

    /// <summary>
    /// The scanners' overnight AI (robsmitha.com docs/market-scanners-plan.md, Part 2), run by the 10-minute scan job
    /// after a person's scan. Once a night it gathers the headlines and filing passages about their stocks with a new
    /// or open signal and sends one batch: a labelling request for each signal, and one for the night's summary. Later
    /// runs ask whether the batch is done and, when it is, keep only what <see cref="SignalReading.Check"/> and
    /// <see cref="ScanWriting.Check"/> pass. On a weekend it does the same for the week's review. A batch is sent only
    /// when the person and the host have reading on and the month's limits can take it. Nothing here can make, move or
    /// remove a signal, and a failure leaves the code-made context and summary as they were.
    /// </summary>
    public partial class ScanReader(ElysianContext context, ScannerPages pages, ScanStocks stocks, IMarketData data, IFilingData filings,
        ITenantSettings<BriefingsSettings> briefings, IOptions<ScannersSettings> hostSettings, TimeProvider clock, ILogger<ScanReader> logger,
        IAssistantBatch? batch = null, IFilingText? filingText = null)
    {
        public const string ContextKind = "scanner-context";
        public const string SummaryKind = "scanner-summary";
        public const string ReviewKind = "scanner-review";

        public const string SummaryId = "summary";
        public const string ReviewId = "review";

        /// <summary>Signals read in a night at most, new ones first</summary>
        public const int MostSignals = 40;

        /// <summary>Filings whose text is fetched from the SEC in a night at most</summary>
        public const int MostFilings = 5;

        /// <summary>A filing is read when it was filed within this many market days of the night</summary>
        public const int FilingDays = 5;

        /// <summary>8-K items whose code can't say which way they cut: an agreement, results, a restructuring, an officer leaving or arriving</summary>
        public static readonly IReadOnlyList<string> ReadableItems = ["1.01", "2.02", "2.05", "5.02"];

        /// <summary>A batch with no answer after this long has expired at the provider (24 hours)</summary>
        public static readonly TimeSpan GiveUpAfter = TimeSpan.FromHours(26);

        public static readonly TimeSpan RetakeAfter = TimeSpan.FromMinutes(15);

        public const string NoteNothing = "nothing";
        public const string NoteLate = "late";
        public const string NoteLimit = "limit";
        public const string NoteSiteLimit = "site_limit";

        public const string ReadingRow = "reading";
        public const string HeadlineRow = "headline_read";
        public const string FilingRow = "filing_read";

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        /// <summary>True when a request may go to the model at all on this host</summary>
        public bool HostOn => batch != null && hostSettings.Value.Reading;

        public async Task<bool> PersonOnAsync(string userId, CancellationToken cancellationToken) =>
            await context.ScanSettings.AsNoTracking().Where(s => s.UserId == userId).Select(s => s.Reading).FirstOrDefaultAsync(cancellationToken);

        /// <summary>What one labelling request is taken to cost at most, held back before it is sent: 8,000 tokens in and 2,000 out, at the batch price</summary>
        public static decimal ReadReserve(string model) => Held(ModelPrices.BatchCost(model, new ModelUsage(8000, 2000, 0, 0)));

        /// <summary>The same for a summary or a review: 6,000 tokens in and 2,000 out</summary>
        public static decimal WriteReserve(string model) => Held(ModelPrices.BatchCost(model, new ModelUsage(6000, 2000, 0, 0)));

        /// <summary>Rounded up to the hundredth of a cent the column keeps, and never nothing</summary>
        private static decimal Held(decimal cost) => Math.Max(0.0001m, Math.Ceiling(cost * 10_000m) / 10_000m);

        public async Task<AiBudget> BudgetAsync(string userId, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var spend = await BriefingWriter.SpendAsync(context, userId, now, cancellationToken);
            var held = await context.ScanReadings.AsNoTracking().Where(r => r.State == ScanReading.Sent)
                .Select(r => new { r.UserId, r.Reserve }).ToListAsync(cancellationToken);
            var limit = await context.BriefingSettings.AsNoTracking().Where(s => s.UserId == userId).Select(s => (decimal?)s.MonthlyLimit)
                .FirstOrDefaultAsync(cancellationToken) ?? new BriefingSettings().MonthlyLimit;
            return new AiBudget(spend.Person, held.Where(h => h.UserId == userId).Sum(h => h.Reserve), limit, spend.Site, held.Sum(h => h.Reserve),
                briefings.Value.TenantMonthlyDollars);
        }

        public async Task<ReaderCounts> RunAsync(string userId, CancellationToken cancellationToken)
        {
            var (collected, findings) = batch == null ? (0, 0) : await CollectAsync(userId, cancellationToken);
            var sent = 0;
            if (HostOn && await PersonOnAsync(userId, cancellationToken))
            {
                if (await SendNightAsync(userId, cancellationToken)) sent++;
            }
            if (HostOn && await ReasonsOnAsync(userId, cancellationToken) && await SendReasonsAsync(userId, cancellationToken)) sent++;
            // The week's review by code is kept whether or not the assistant is on
            if (await SendWeekAsync(userId, cancellationToken)) sent++;
            return new ReaderCounts(sent, collected, findings);
        }

        // ---- Sending the night

        private async Task<bool> SendNightAsync(string userId, CancellationToken cancellationToken)
        {
            var run = await context.ScanRuns.AsNoTracking().Where(r => r.UserId == userId && r.Timeframe == ScanRuleFormat.Day && r.FinishedAt != null)
                .OrderByDescending(r => r.TradingDate).FirstOrDefaultAsync(cancellationToken);
            if (run == null) return false;
            var day = run.TradingDate;
            if (await context.ScanReadings.AsNoTracking().AnyAsync(r => r.UserId == userId && r.Kind == ScanReading.Night && r.Day == day, cancellationToken))
            {
                return false;
            }
            var now = clock.GetUtcNow();
            var today = MarketTime.NewYorkDate(now);
            // A night scanned after the next market day opened is read by nobody in time: its headlines are no longer the night's
            if (run.Late || ScanService.IsLate(day, now)) return await SkipAsync(userId, ScanReading.Night, day, NoteLate, cancellationToken);

            var outcomes = await context.SignalOutcomes.AsNoTracking().Include(o => o.Signal)
                .Where(o => o.UserId == userId && o.Signal.Source == Signal.Live && (o.Signal.FiredOn == day || o.State != OutcomeStates.Closed))
                .OrderByDescending(o => o.Signal.FiredOn).ThenBy(o => o.SignalId).Take(MostSignals).ToListAsync(cancellationToken);
            var lists = await stocks.ListsAsync(userId, cancellationToken);
            var signals = outcomes.Select(o => o.Signal).Where(s => lists.Companies.Contains(s.Symbol)).ToList();
            var lastSent = await context.ScanReadings.AsNoTracking().Where(r => r.UserId == userId && r.Kind == ScanReading.Night && r.SentAt != null)
                .MaxAsync(r => r.SentAt, cancellationToken);

            var reads = signals.Count == 0 ? [] : await GatherAsync(signals, day, today, lastSent, cancellationToken);
            var host = hostSettings.Value;
            var facts = await NightFactsAsync(userId, day, cancellationToken);
            if (reads.Count == 0 && facts == null) return await SkipAsync(userId, ScanReading.Night, day, NoteNothing, cancellationToken);

            var reserve = reads.Count * ReadReserve(host.ReadingModel) + (facts == null ? 0 : WriteReserve(host.WritingModel));
            var budget = await BudgetAsync(userId, cancellationToken);
            if (!budget.Takes(reserve)) return await SkipAsync(userId, ScanReading.Night, day, NoteLimit, cancellationToken);
            if (!budget.SiteTakes(reserve)) return await SkipAsync(userId, ScanReading.Night, day, NoteSiteLimit, cancellationToken);

            var names = await NamesAsync(signals.Select(s => s.Symbol).Distinct().ToList(), cancellationToken);
            var bySignal = signals.ToDictionary(s => s.SignalId);
            var requests = reads.Select(r =>
            {
                var signal = bySignal[r.SignalId];
                return new BatchRequest(r.Id, SignalReading.Request(new ReadSignal(signal.Symbol, names.GetValueOrDefault(signal.Symbol, signal.Symbol), signal.Direction, signal.FiredOn),
                    [.. r.Items.Select(i => new ReadItem(i.Id, i.Kind, i.Date, i.Source, i.Text, i.Url))], host.ReadingModel, host.ReadingEffort));
            }).ToList();
            if (facts != null) requests.Add(new BatchRequest(SummaryId, ScanWriting.NightRequest(facts, host.WritingModel, host.WritingEffort)));

            return await SendAsync(userId, ScanReading.Night, day, requests, new SentBatch(reads, facts?.Facts.ToList()), reserve, cancellationToken);
        }

        private async Task<bool> SendAsync(string userId, string kind, DateOnly day, List<BatchRequest> requests, SentBatch sent, decimal reserve,
            CancellationToken cancellationToken)
        {
            string id;
            try
            {
                id = await batch!.SendAsync(requests, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // No row: the next run tries again. The type only: a message can carry what was sent.
                logger.LogWarning("Scanner reading: the {Kind} batch couldn't be sent: {Error}", kind, ex.GetType().Name);
                return false;
            }
            var now = clock.GetUtcNow();
            context.ScanReadings.Add(new ScanReading
            {
                UserId = userId, Kind = kind, Day = day, State = ScanReading.Sent, BatchId = id, Requests = requests.Count, Reserve = reserve,
                SentJson = JsonSerializer.Serialize(sent, Json), SentAt = now, CreatedAt = now,
            });
            await context.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Scanner reading: sent a {Kind} batch of {Requests} request(s), {Items} item(s)", kind, requests.Count,
                sent.Reads.Sum(r => r.Items.Count) + (sent.Reasons?.Sum(r => r.Items.Count) ?? 0));
            return true;
        }

        /// <summary>Records that a night or a week isn't sent, and why, so it isn't looked at again every 10 minutes</summary>
        private async Task<bool> SkipAsync(string userId, string kind, DateOnly day, string note, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            context.ScanReadings.Add(new ScanReading { UserId = userId, Kind = kind, Day = day, State = ScanReading.Skipped, Note = note, CreatedAt = now, EndedAt = now });
            await context.SaveChangesAsync(cancellationToken);
            return false;
        }

        /// <summary>
        /// The items for each signal. A signal that fired tonight gets every headline still saved (3 days) and its
        /// stock's recent filings; one that fired earlier gets only what has come out since the last night was sent.
        /// A provider that can't be read tonight leaves its part out: the reading goes ahead with the rest.
        /// </summary>
        private async Task<List<SentRead>> GatherAsync(List<Signal> signals, DateOnly day, DateOnly today, DateTimeOffset? lastSent, CancellationToken cancellationToken)
        {
            var firing = signals.Where(s => s.FiredOn == day).Select(s => s.Symbol).ToHashSet(StringComparer.Ordinal);
            var sources = await SourcesAsync([.. signals.Select(s => s.Symbol).Distinct(StringComparer.Ordinal)], firing, day, today,
                lastSent ?? new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), cancellationToken);
            return [.. signals.Select(s => new SentRead($"r{s.SignalId}", s.SignalId, s.FiredOn == day, sources.For(s.Symbol, s.FiredOn == day))).Where(r => r.Items.Count > 0)];
        }

        /// <summary>What was found about some stocks. A stock's items are everything found, or only what came out since the last night sent.</summary>
        private sealed record Sources(IReadOnlyDictionary<string, IReadOnlyList<NewsHeadline>> News, Dictionary<string, List<(SentItem Passage, DateTimeOffset FiledAt)>> Passages,
            DateTimeOffset Since)
        {
            public List<SentItem> For(string symbol, bool all)
            {
                var items = new List<SentItem>();
                foreach (var (passage, filedAt) in Passages.GetValueOrDefault(symbol, []))
                {
                    if (all || filedAt > Since) items.Add(passage with { Id = $"f{items.Count + 1}" });
                }
                var headlines = News.GetValueOrDefault(symbol, []).Where(h => !string.IsNullOrWhiteSpace(h.Headline) && (all || h.At > Since))
                    .GroupBy(h => h.Headline.Trim(), StringComparer.OrdinalIgnoreCase).Select(g => g.OrderBy(h => h.At).First())
                    .OrderByDescending(h => h.At).Take(SignalReading.MostItems - items.Count).ToList();
                var n = 0;
                foreach (var headline in headlines)
                {
                    items.Add(new SentItem($"n{++n}", SignalReading.HeadlineKind, MarketTime.NewYorkDate(headline.At),
                        string.IsNullOrWhiteSpace(headline.Source) ? null : headline.Source.Trim(), headline.Headline.Trim(), Link(headline.Url)));
                }
                return items;
            }
        }

        /// <param name="whole">The stocks whose recent filings are read even when they came out before the last night sent</param>
        private async Task<Sources> SourcesAsync(List<string> symbols, HashSet<string> whole, DateOnly day, DateOnly today, DateTimeOffset since, CancellationToken cancellationToken)
        {
            IReadOnlyDictionary<string, IReadOnlyList<NewsHeadline>> news = new Dictionary<string, IReadOnlyList<NewsHeadline>>();
            try
            {
                news = (await data.GetNewsAsync(symbols, today, false, MarketCaller.Job, cancellationToken)).Values;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Scanner reading: headlines couldn't be read: {Error}", ex.GetType().Name);
            }

            return new Sources(news, await PassagesAsync(symbols, whole, day, since, cancellationToken), since);
        }

        private static string? Link(string? url) => !string.IsNullOrWhiteSpace(url) && url.Length <= 500 && Uri.TryCreate(url, UriKind.Absolute, out var parsed)
            && parsed.Scheme == Uri.UriSchemeHttps ? url : null;

        /// <summary>Each stock's filing passages worth reading, with when each was filed: five filings a night at most, the firing stocks' first</summary>
        private async Task<Dictionary<string, List<(SentItem Passage, DateTimeOffset FiledAt)>>> PassagesAsync(List<string> symbols, HashSet<string> firing,
            DateOnly day, DateTimeOffset since, CancellationToken cancellationToken)
        {
            var found = new Dictionary<string, List<(SentItem, DateTimeOffset)>>(StringComparer.Ordinal);
            if (filingText == null) return found;
            try
            {
                var filed = await filings.GetAsync(symbols, MarketCaller.Job, cancellationToken);
                var oldest = day;
                for (var i = 0; i < FilingDays; i++) oldest = MarketCalendar.PreviousMarketDay(oldest);

                var chosen = new List<(string Symbol, CompanyFiling Filing, DateTimeOffset At)>();
                foreach (var symbol in symbols)
                {
                    if (filed.Waiting.Contains(symbol) || !filed.Values.TryGetValue(symbol, out var list)) continue;
                    foreach (var filing in list.Where(f => f.Form.StartsWith("8-K", StringComparison.Ordinal) && f.FiledOn >= oldest && f.Items.Any(ReadableItems.Contains)))
                    {
                        var at = filing.AcceptedAt ?? new DateTimeOffset(filing.FiledOn.ToDateTime(new TimeOnly(23, 59)), TimeSpan.Zero);
                        if (firing.Contains(symbol) || at > since) chosen.Add((symbol, filing, at));
                    }
                }
                foreach (var (symbol, filing, at) in chosen.OrderByDescending(c => firing.Contains(c.Symbol)).ThenByDescending(c => c.At).Take(MostFilings))
                {
                    var texts = await filingText.GetAsync(symbol, ["8-K"], filing.FiledOn, cancellationToken);
                    var code = filing.Items.First(ReadableItems.Contains);
                    // A results release is the exhibit; the report itself says little more than that there is one
                    var documents = texts.Read.Where(d => d.FiledOn == filing.FiledOn && d.Items.Any(filing.Items.Contains))
                        .OrderByDescending(d => d.Part.StartsWith("exhibit", StringComparison.OrdinalIgnoreCase)).Take(2);
                    foreach (var document in documents)
                    {
                        var text = Passage(document.Paragraphs);
                        if (text.Length == 0) continue;
                        if (!found.TryGetValue(symbol, out var list)) found[symbol] = list = [];
                        list.Add((new SentItem("f", $"8-K {code}", filing.FiledOn, ReadingWords.Edgar, text, Link(document.Url) ?? Link(filing.Url)), at));
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Scanner reading: filings couldn't be read: {Error}", ex.GetType().Name);
            }
            return found;
        }

        /// <summary>A document's paragraphs up to the most a passage holds, cut between paragraphs and never inside one</summary>
        public static string Passage(IReadOnlyList<FilingParagraph> paragraphs)
        {
            var text = new StringBuilder();
            foreach (var paragraph in paragraphs)
            {
                var words = paragraph.Text.Trim();
                if (words.Length == 0) continue;
                if (text.Length + words.Length + 1 > SignalReading.MostPassageChars)
                {
                    // A first paragraph longer than the limit is cut by what's sent; a later one ends the passage
                    if (text.Length == 0) text.Append(words);
                    break;
                }
                if (text.Length > 0) text.Append('\n');
                text.Append(words);
            }
            return text.ToString();
        }

        private async Task<Dictionary<string, string>> NamesAsync(List<string> symbols, CancellationToken cancellationToken)
        {
            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            try
            {
                var profiles = await data.GetProfilesAsync(symbols, MarketCaller.Job, cancellationToken);
                foreach (var (symbol, profile) in profiles.Values)
                {
                    if (!string.IsNullOrWhiteSpace(profile.Name)) names[symbol] = profile.Name.Trim();
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Scanner reading: company names couldn't be read: {Error}", ex.GetType().Name);
            }
            return names;
        }

        /// <summary>
        /// What the night's summary is written from: code's own summary, the market's state, each new signal and each
        /// that closed tonight in a line, and the facts on record against a new one. Null on a night with nothing new
        /// and nothing closed: code's "Nothing matched tonight" says it all.
        /// </summary>
        public async Task<WritingFacts?> NightFactsAsync(string userId, DateOnly day, CancellationToken cancellationToken)
        {
            var overview = await pages.OverviewAsync(cancellationToken);
            if (overview.Night?.Day != day) return null;
            var closed = overview.Closed.Where(c => c.ExitDate == day).ToList();
            if (overview.New.Count == 0 && closed.Count == 0) return null;

            static string Sentence(SignalLineModel line) => line.Line.Replace(" \u00b7 ", ", ") + ".";
            var lines = new List<string>(ScannerPages.Summary(overview.Night, overview.New, closed));
            lines.AddRange(overview.Regime?.Lines ?? []);
            var fresh = overview.New.OrderByDescending(n => n.Held).ThenByDescending(n => n.Disagrees).Take(12).ToList();
            foreach (var line in fresh) lines.Add((line.Held ? "A stock you hold. " : "") + Sentence(line));
            foreach (var line in closed.Take(8)) lines.Add("Closed: " + Sentence(line));

            var against = fresh.Where(f => f.Disagrees > 0).Select(f => f.SignalId).ToList();
            if (against.Count > 0)
            {
                var rows = await context.SignalContexts.AsNoTracking()
                    .Where(c => c.UserId == userId && against.Contains(c.SignalId) && c.Stance == Stances.Contradicts && c.By == SignalContext.ByRule)
                    .OrderBy(c => c.SignalContextId).Select(c => new { c.SignalId, c.Line }).ToListAsync(cancellationToken);
                foreach (var group in rows.GroupBy(r => r.SignalId))
                {
                    var symbol = fresh.First(f => f.SignalId == group.Key).Symbol;
                    foreach (var row in group.Take(2)) lines.Add($"On record against the {symbol} signal: {row.Line}");
                }
            }
            return ScanWriting.Facts(day, lines);
        }

        // ---- The week's review

        /// <summary>The last market day of the week that has just ended, on a Saturday or Sunday in New York; null on any other day</summary>
        public static DateOnly? WeekEnded(DateOnly today) =>
            today.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? MarketCalendar.PreviousMarketDay(today) : null;

        private async Task<bool> SendWeekAsync(string userId, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            if (WeekEnded(MarketTime.NewYorkDate(now)) is not DateOnly last) return false;
            if (await context.ScanOverviews.AsNoTracking().AnyAsync(o => o.UserId == userId && o.Kind == ScanReading.Week && o.Day == last, cancellationToken))
            {
                return false;
            }
            // The week isn't over for this person until its last day has been scanned
            var scanned = await context.ScanRuns.AsNoTracking().AnyAsync(r => r.UserId == userId && r.Timeframe == ScanRuleFormat.Day
                && r.FinishedAt != null && r.TradingDate >= last, cancellationToken);
            if (!scanned) return false;

            var facts = await WeekFactsAsync(userId, last, cancellationToken);
            if (facts == null) return false;
            context.ScanOverviews.Add(new ScanOverview
            {
                UserId = userId, Kind = ScanReading.Week, Day = last, LinesJson = JsonSerializer.Serialize(facts.Facts, Json), WrittenBy = ScanOverview.ByCode,
                CreatedAt = now, UpdatedAt = now,
            });
            await context.SaveChangesAsync(cancellationToken);

            var host = hostSettings.Value;
            if (batch == null || !host.Reading || !await PersonOnAsync(userId, cancellationToken)) return false;
            var reserve = WriteReserve(host.WritingModel);
            var budget = await BudgetAsync(userId, cancellationToken);
            if (!budget.Takes(reserve)) return await SkipAsync(userId, ScanReading.Week, last, NoteLimit, cancellationToken);
            if (!budget.SiteTakes(reserve)) return await SkipAsync(userId, ScanReading.Week, last, NoteSiteLimit, cancellationToken);
            return await SendAsync(userId, ScanReading.Week, last, [new BatchRequest(ReviewId, ScanWriting.WeekRequest(facts, host.WritingModel, host.WritingEffort))],
                new SentBatch([], facts.Facts.ToList()), reserve, cancellationToken);
        }

        /// <summary>
        /// The record in sentences, by code: the week's signals and how those that closed turned out, then each
        /// scanner with a closed signal, its count beside its rate and the range the true rate plausibly lies in.
        /// Null for someone with no live signal yet.
        /// </summary>
        public async Task<WritingFacts?> WeekFactsAsync(string userId, DateOnly last, CancellationToken cancellationToken)
        {
            var first = last.AddDays(-(((int)last.DayOfWeek + 6) % 7));
            var rows = await context.SignalOutcomes.AsNoTracking().Where(o => o.UserId == userId && o.Signal.Source == Signal.Live)
                .Select(o => new { o.Signal.FiredOn, o.Signal.FoundLate, o.State, o.Outcome, o.ExitDate, o.LastDay }).ToListAsync(cancellationToken);
            if (rows.Count == 0) return null;

            var fired = rows.Count(r => r.FiredOn >= first && r.FiredOn <= last);
            var closed = rows.Where(r => r.State == OutcomeStates.Closed && (r.ExitDate ?? r.LastDay) >= first && (r.ExitDate ?? r.LastDay) <= last).ToList();
            var hits = closed.Count(r => r.Outcome == Outcomes.HitTarget);
            var wrong = closed.Count(r => r.Outcome == Outcomes.Invalidated);
            var lines = new List<string>
            {
                $"In the week to {ScannerWords.Date(last)}, {ScannerWords.Count(fired, "signal", "signals")} fired and {closed.Count} closed"
                    + (closed.Count == 0 ? "." : $": {hits} reached the target, {wrong} invalidated, {closed.Count - hits - wrong} ran out of time or never triggered."),
            };
            var open = rows.Count(r => r.State != OutcomeStates.Closed);
            lines.Add(open == 0 ? "No signal is open." : $"{ScannerWords.Count(open, "signal is", "signals are")} open.");
            var late = rows.Count(r => r.FoundLate);
            if (late > 0) lines.Add($"{ScannerWords.Count(late, "signal was", "signals were")} found late and kept out of every rate.");

            var scanners = await pages.ScannersAsync(cancellationToken, withArchived: true);
            foreach (var scanner in scanners.Where(s => s.Record.Signals > 0).OrderByDescending(s => s.Record.Closed).ThenBy(s => s.Number).Take(10))
            {
                lines.Add(RecordLine(scanner.Name, scanner.Record));
            }
            lines.Add("Past results don't predict future ones.");
            return ScanWriting.Facts(last, lines);
        }

        /// <summary>One scanner's live record in a sentence: its count beside its rate, never a rate alone</summary>
        public static string RecordLine(string name, ScanRecordModel record)
        {
            if (record.Closed == 0)
            {
                return $"{name}: none of its {ScannerWords.Count(record.Signals, "signal has", "signals have")} closed with an entry yet, so it has no rate.";
            }
            var line = $"{name}: {record.Hits} of {record.Closed} closed signals reached the target ({record.HitPercent}%)";
            if (record is { RangeLow: int low, RangeHigh: int high }) line += $", and the true rate plausibly lies between {low}% and {high}%";
            line += ".";
            if (record.Caution != null) line += $" That is {record.Caution}.";
            if (record.AverageR is decimal r) line += $" The average result was {r.ToString("0.##", CultureInfo.InvariantCulture)} times the risk taken.";
            return line;
        }

        // ---- Collecting

        private async Task<(int Collected, int Findings)> CollectAsync(string userId, CancellationToken cancellationToken)
        {
            var out_ = await context.ScanReadings.Where(r => r.UserId == userId && r.State == ScanReading.Sent).OrderBy(r => r.ScanReadingId).ToListAsync(cancellationToken);
            var (collected, findings) = (0, 0);
            foreach (var row in out_)
            {
                var now = clock.GetUtcNow();
                if (row.ClaimedAt is DateTimeOffset claimed && now - claimed < RetakeAfter) continue;
                BatchState state;
                try
                {
                    state = await batch!.ReadAsync(row.BatchId ?? "", cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("Scanner reading: the batch couldn't be asked about: {Error}", ex.GetType().Name);
                    continue;
                }
                if (!state.Ended)
                {
                    if (row.SentAt is DateTimeOffset sentAt && now - sentAt > GiveUpAfter) await ExpireAsync(row, cancellationToken);
                    continue;
                }
                if (!await ClaimAsync(row, now, cancellationToken)) continue;

                var sent = Read<SentBatch>(row.SentJson) ?? new SentBatch([], null);
                var counts = row.Kind == ScanReading.Week ? await SaveWeekAsync(row, sent, state, cancellationToken)
                    : row.Kind == ScanReading.Reasons ? await SaveReasonsAsync(row, sent, state, cancellationToken) : await SaveNightAsync(row, sent, state, cancellationToken);
                row.State = ScanReading.Done;
                row.CountsJson = JsonSerializer.Serialize(counts, Json);
                row.SentJson = null;
                row.Reserve = 0;
                row.EndedAt = clock.GetUtcNow();
                // The rows, the spend and the batch's own row go in together, or not at all
                await context.SaveChangesAsync(cancellationToken);
                collected++;
                findings += counts.Supports + counts.Contradicts;
                logger.LogInformation(
                    "Scanner reading: a {Kind} batch came back: {Signals} signal(s), {Items} item(s), {Supports} for, {Contradicts} against, {Neutral} neither, "
                    + "{NotAbout} about something else, {Declined} declined, {Unanswered} unanswered, {Dropped} refused by the checks; writing {Writing}",
                    row.Kind, counts.Signals, counts.Items, counts.Supports, counts.Contradicts, counts.Neutral, counts.NotAbout, counts.Declined, counts.Unanswered,
                    counts.Dropped.Values.Sum(), counts.Writing ?? "none");
                await ForgetAsync(row.BatchId, cancellationToken);
            }
            return (collected, findings);
        }

        private async Task ExpireAsync(ScanReading row, CancellationToken cancellationToken)
        {
            row.State = ScanReading.Expired;
            row.SentJson = null;
            row.Reserve = 0;
            row.EndedAt = clock.GetUtcNow();
            await context.SaveChangesAsync(cancellationToken);
            logger.LogInformation("Scanner reading: a {Kind} batch had no answer in a day; code's version stands", row.Kind);
        }

        /// <summary>Takes the batch for this run, or says another copy of the job has it</summary>
        private async Task<bool> ClaimAsync(ScanReading row, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (context.Database.IsRelational())
            {
                var was = row.ClaimedAt;
                var took = await context.ScanReadings.Where(r => r.ScanReadingId == row.ScanReadingId && r.State == ScanReading.Sent && r.ClaimedAt == was)
                    .ExecuteUpdateAsync(set => set.SetProperty(r => r.ClaimedAt, now), cancellationToken);
                if (took == 0) return false;
                await context.Entry(row).ReloadAsync(cancellationToken);
                return true;
            }
            row.ClaimedAt = now;
            return true;
        }

        private async Task ForgetAsync(string? batchId, CancellationToken cancellationToken)
        {
            if (string.IsNullOrEmpty(batchId)) return;
            try
            {
                await batch!.ForgetAsync(batchId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // It goes by itself in 29 days
                logger.LogInformation("Scanner reading: the batch couldn't be removed at the provider: {Error}", ex.GetType().Name);
            }
        }

        private async Task<ReadingCounts> SaveNightAsync(ScanReading row, SentBatch sent, BatchState state, CancellationToken cancellationToken)
        {
            var host = hostSettings.Value;
            var answers = state.Answers.GroupBy(a => a.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var now = clock.GetUtcNow();
            var ids = sent.Reads.Select(r => r.SignalId).ToList();
            var fired = await context.Signals.AsNoTracking().Where(s => s.UserId == row.UserId && ids.Contains(s.SignalId))
                .Select(s => new { s.SignalId, s.FiredOn }).ToDictionaryAsync(s => s.SignalId, s => s.FiredOn, cancellationToken);
            var already = (await context.SignalContexts.AsNoTracking().Where(c => c.UserId == row.UserId && ids.Contains(c.SignalId) && c.By == SignalContext.ByModel)
                .Select(c => new { c.SignalId, c.Kind, c.Url, c.Quote, c.FoundOn }).ToListAsync(cancellationToken))
                .Select(c => (c.SignalId, c.Kind, c.Url, c.Quote, c.FoundOn)).ToHashSet();

            var dropped = new Dictionary<string, int>(StringComparer.Ordinal);
            int signals = 0, items = 0, supports = 0, contradicts = 0, neutral = 0, notAbout = 0, declined = 0, unanswered = 0;
            foreach (var read in sent.Reads)
            {
                // A signal deleted since (its scanner's owner left) has nowhere to keep a row
                if (!fired.TryGetValue(read.SignalId, out var firedOn)) continue;
                if (!answers.TryGetValue(read.Id, out var answer) || answer.Result != BatchResults.Succeeded || answer.Response is not ModelResponse response)
                {
                    unanswered++;
                    continue;
                }
                var refused = response.Stop == ModelStop.Refusal;
                Spend(row.UserId, ContextKind, SignalReading.PromptVersion, host.ReadingModel, response,
                    refused ? BriefingUsageOutcomes.Refused : BriefingUsageOutcomes.Written, now);
                if (refused)
                {
                    declined++;
                    continue;
                }

                var sentItems = read.Items.Select(i => new ReadItem(i.Id, i.Kind, i.Date, i.Source, i.Text, i.Url)).ToList();
                var outcome = SignalReading.Check(response.Stop == ModelStop.EndTurn ? response.Text : null, sentItems);
                foreach (var (why, count) in outcome.Dropped) dropped[why] = dropped.GetValueOrDefault(why) + count;
                signals++;
                items += sentItems.Count;
                neutral += outcome.Neutral;
                notAbout += outcome.NotAbout;
                // A night that couldn't be read at all says nothing about the signal: no row claims it was read
                if (outcome.Dropped.ContainsKey(SignalReading.Unreadable)) continue;

                foreach (var finding in outcome.Findings)
                {
                    var headline = finding.Item.Kind == SignalReading.HeadlineKind;
                    var kind = headline ? HeadlineRow : FilingRow;
                    var quote = Cut(finding.Quote, 400);
                    if (!already.Add((read.SignalId, kind, finding.Item.Url, quote, row.Day))) continue;
                    if (finding.Stance == Stances.Supports) supports++;
                    else contradicts++;
                    context.SignalContexts.Add(new SignalContext
                    {
                        SignalId = read.SignalId, UserId = row.UserId, Kind = kind, Stance = finding.Stance, By = SignalContext.ByModel, Quote = quote,
                        Line = Cut(SignalReading.Line(finding), 600), Source = Cut(headline ? finding.Item.Source ?? "A headline" : ReadingWords.Edgar, 60),
                        SourceDate = finding.Item.Date, InWindow = false, Url = finding.Item.Url, FoundOn = row.Day, CreatedAt = now,
                    });
                }
                // The night it fired only: this row is what says a signal was read at the time, whatever was found
                if (read.FiringNight && firedOn == row.Day && already.Add((read.SignalId, ReadingRow, null, null, row.Day)))
                {
                    var against = outcome.Findings.Count(f => f.Stance == Stances.Contradicts);
                    var with = outcome.Findings.Count(f => f.Stance == Stances.Supports);
                    var headlines = sentItems.Count(i => i.Kind == SignalReading.HeadlineKind);
                    context.SignalContexts.Add(new SignalContext
                    {
                        SignalId = read.SignalId, UserId = row.UserId, Kind = ReadingRow, Stance = Stances.Neutral, By = SignalContext.ByModel,
                        Line = ReadingWords.Read(headlines, sentItems.Count - headlines, against, with, sentItems.Count - against - with),
                        Source = ReadingWords.Source, SourceDate = row.Day, InWindow = false, FoundOn = row.Day, CreatedAt = now,
                    });
                }
            }

            string? writing = null;
            List<string>? failed = null;
            if (sent.Facts is { Count: > 0 } facts)
            {
                (writing, failed) = await WriteAsync(row, new WritingFacts(row.Day, facts), answers.GetValueOrDefault(SummaryId), SummaryKind, ScanWriting.SummaryVersion,
                    host.WritingModel, week: false, now, cancellationToken);
            }
            return new ReadingCounts(signals, items, supports, contradicts, neutral, notAbout, declined, unanswered, dropped, writing, failed);
        }

        private async Task<ReadingCounts> SaveWeekAsync(ScanReading row, SentBatch sent, BatchState state, CancellationToken cancellationToken)
        {
            var answer = state.Answers.FirstOrDefault(a => a.Id == ReviewId);
            var (writing, failed) = await WriteAsync(row, new WritingFacts(row.Day, sent.Facts ?? []), answer, ReviewKind, ScanWriting.ReviewVersion,
                hostSettings.Value.WritingModel, week: true, clock.GetUtcNow(), cancellationToken);
            return new ReadingCounts(0, 0, 0, 0, 0, 0, 0, answer?.Result == BatchResults.Succeeded ? 0 : 1, [], writing, failed);
        }

        /// <summary>Keeps the assistant's sentences when they pass every check; otherwise notes why code's are the ones shown</summary>
        private async Task<(string Outcome, List<string>? Failed)> WriteAsync(ScanReading row, WritingFacts facts, BatchAnswer? answer, string usageKind,
            string promptVersion, string asked, bool week, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var overview = await context.ScanOverviews.FirstOrDefaultAsync(o => o.UserId == row.UserId && o.Kind == row.Kind && o.Day == row.Day, cancellationToken);
            if (overview == null)
            {
                overview = new ScanOverview
                {
                    UserId = row.UserId, Kind = row.Kind, Day = row.Day, LinesJson = JsonSerializer.Serialize(facts.Facts, Json), CreatedAt = now,
                };
                context.ScanOverviews.Add(overview);
            }
            overview.UpdatedAt = now;

            if (answer?.Result != BatchResults.Succeeded || answer.Response is not ModelResponse response)
            {
                overview.Note = answer?.Result ?? BatchResults.Expired;
                return (overview.Note, null);
            }
            if (response.Stop == ModelStop.Refusal)
            {
                Spend(row.UserId, usageKind, promptVersion, asked, response, BriefingUsageOutcomes.Refused, now);
                overview.Note = BriefingUsageOutcomes.Refused;
                return (overview.Note, null);
            }
            var sentences = ScanWriting.Parse(response);
            var failed = ScanWriting.Check(sentences, facts, week);
            if (failed.Count > 0)
            {
                Spend(row.UserId, usageKind, promptVersion, asked, response, BriefingUsageOutcomes.Fallback, now);
                overview.Note = "checks";
                return (BriefingUsageOutcomes.Fallback, failed);
            }
            Spend(row.UserId, usageKind, promptVersion, asked, response, BriefingUsageOutcomes.Written, now);
            overview.WrittenJson = JsonSerializer.Serialize(sentences, Json);
            overview.WrittenBy = ScanOverview.ByAssistant;
            overview.Note = null;
            overview.Model = Cut(string.IsNullOrWhiteSpace(response.Model) ? asked : response.Model, 64);
            overview.PromptVersion = promptVersion;
            return (BriefingUsageOutcomes.Written, null);
        }

        /// <summary>One row in the briefings' ledger, at the batch price: the same month's limit covers both</summary>
        private void Spend(string userId, string kind, string promptVersion, string asked, ModelResponse response, string outcome, DateTimeOffset now)
        {
            var name = string.IsNullOrWhiteSpace(response.Model) ? asked : response.Model;
            context.BriefingUsage.Add(new BriefingUsage
            {
                UserId = userId, Kind = kind, Model = Cut(name, 64), PromptVersion = promptVersion, InputTokens = response.Usage.InputTokens,
                OutputTokens = response.Usage.OutputTokens, CacheReadTokens = response.Usage.CacheReadTokens, CacheWriteTokens = response.Usage.CacheWriteTokens,
                Cost = ModelPrices.BatchCost(name, response.Usage), Outcome = outcome, CreatedAt = now,
            });
        }

        private static string Cut(string text, int most) => text.Length <= most ? text : text[..most];

        public static T? Read<T>(string? json) where T : class
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                return JsonSerializer.Deserialize<T>(json, Json);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
