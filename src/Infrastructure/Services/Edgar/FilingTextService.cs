using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elysian.Application.Features.Investments;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services.Market;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Services.Edgar
{
    /// <summary>
    /// The text of a company's recent filings (robsmitha.com docs/markets-assistant-review.md, Phase 5):
    /// - Its 10-Ks, 10-Qs and 8-Ks of the last 3 years from EDGAR's submissions list, saved in MarketDataCache as
    ///   "edgar-recent" by company id, as fresh as the 8-K list.
    /// - Of those filed since the date asked: the newest 10-K, the newest two 10-Qs and the newest three 8-Ks (and
    ///   their amendments), with an earnings 8-K's results release (exhibit 99.1).
    /// - Each document read into text once and kept in <see cref="IFilingTextStore"/>; a question reads at most
    ///   <see cref="MostCalls"/> from the SEC, within <see cref="Budget"/> and the SEC's per-second share for pages.
    /// Logs counts only: a company's id in a log would say what someone asked about.
    /// </summary>
    public partial class FilingTextService(PlatformContext context, IEdgarClient edgar, EdgarFilingsService filings, MarketApiLimiter limiter,
        MarketJobPacing pacing, IFilingTextStore store, TimeProvider clock, ILogger<FilingTextService> logger) : IFilingText
    {
        public const string RecentEndpoint = "edgar-recent";

        /// <summary>The reader's version, in every key: a change to <see cref="FilingHtml"/> reads documents again</summary>
        public const string Reader = "v1";

        /// <summary>All of a question's calls; past it, what's kept is used and the rest is "not read"</summary>
        public static readonly TimeSpan Budget = TimeSpan.FromSeconds(15);

        /// <summary>Calls to the SEC a question, after the list: every document chosen, the first time a company is asked about</summary>
        public const int MostCalls = 8;

        public const int Annuals = 1, Quarterlies = 2, CurrentReports = 3;
        public const int YearsKept = 3;

        /// <summary>An 8-K whose items say it has a release worth reading: results, and Regulation FD (often guidance)</summary>
        private static readonly HashSet<string> Releases = new(StringComparer.Ordinal) { "2.02", "7.01" };

        public const string Report = "report", Release = "exhibit 99.1";

        public static readonly IReadOnlySet<string> Forms = new HashSet<string>(StringComparer.Ordinal) { "10-K", "10-K/A", "10-Q", "10-Q/A", "8-K", "8-K/A" };

        private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(2);
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private sealed record SavedRecent(string? N, List<SavedFiling> F);
        private sealed record SavedFiling(string F, DateOnly D, DateOnly? P, List<string> I, string A, string M);

        /// <summary>One document chosen: the filing, which part of it, and how soon it's read (0 first)</summary>
        private sealed record Wanted(SavedFiling Filing, string Part, int Order);

        public async Task<FilingTexts> GetAsync(string symbol, IReadOnlyCollection<string> forms, DateOnly since, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var today = MarketTime.NewYorkDate(now);
            var wanted = InvestmentMath.Normalize(symbol);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(Budget);

            // 1. The company's id
            var lookup = await filings.CiksAsync([wanted], MarketCaller.Page, now, now, budget.Token, cancellationToken);
            await SaveAsync(cancellationToken);
            if (!lookup.Ciks.TryGetValue(wanted, out var found))
            {
                var retry = await limiter.TimeUntilRoomAsync(MarketProvider.Edgar, MarketCaller.Page, cancellationToken);
                return new FilingTexts(true, null, [], [], [], retry, true);
            }
            if (found is not long cik) return new FilingTexts(false, null, [], [], [], null, false);

            // 2. Its filings, from what's saved when fresh
            var key = cik.ToString(CultureInfo.InvariantCulture);
            var row = await context.MarketData.FirstOrDefaultAsync(e => e.Endpoint == RecentEndpoint && e.Key == key, cancellationToken);
            var failed = lookup.Failed;
            var stopped = lookup.Stopped;
            if ((row == null || row.FreshUntil <= now) && !stopped && await TakeAsync(cancellationToken))
            {
                var result = await CallAsync(token => edgar.GetFilingsAsync(cik, Forms, token), budget.Token, cancellationToken);
                if (result.Outcome is EdgarOutcome.Ok or EdgarOutcome.NotFound)
                {
                    var oldest = today.AddYears(-YearsKept);
                    var kept = (result.Value?.Filings ?? []).Where(f => f.FiledOn >= oldest)
                        .Select(f => new SavedFiling(f.Form, f.FiledOn, f.ReportDate, [.. f.Items], f.Accession, f.PrimaryDocument)).ToList();
                    if (row == null)
                    {
                        row = new MarketDataEntry { Endpoint = RecentEndpoint, Key = key };
                        context.MarketData.Add(row);
                    }
                    row.Json = JsonSerializer.Serialize(new SavedRecent(result.Value?.Company, kept), Json);
                    row.FetchedAt = now;
                    row.FreshUntil = now + EdgarFilingsService.FreshFor(now);
                    await SaveAsync(cancellationToken);
                }
                else
                {
                    failed = true;
                    stopped = await HoldOffAsync(result.Outcome, cancellationToken);
                }
            }
            if (Read<SavedRecent>(row?.Json) is not { } recent)
            {
                var retry = await limiter.TimeUntilRoomAsync(MarketProvider.Edgar, MarketCaller.Page, cancellationToken);
                return new FilingTexts(true, null, [], [], [], retry, true);
            }

            // 3. The documents wanted, the most useful read first
            var (choice, missing) = Choose(recent.F, forms, since, today);

            // 4. Each from what's kept, or the SEC while the question's calls and time last
            var read = new List<FilingDocument>();
            var notRead = new List<FilingNotRead>();
            var calls = 0;
            var fetched = 0;
            foreach (var w in choice)
            {
                var f = w.Filing;
                var url = EdgarFilingsService.DocumentUrl(cik, f.A, f.M) ?? "";
                var textKey = StoreKey(cik, f.A, w.Part == Release ? "ex99-1" : f.M);
                var saved = await store.GetAsync(textKey, cancellationToken);
                if (saved == null && (stopped || budget.IsCancellationRequested || calls >= MostCalls))
                {
                    notRead.Add(new FilingNotRead(f.F, f.D, w.Part, url));
                    continue;
                }
                if (saved == null)
                {
                    var (text, outcome, used) = await FetchAsync(cik, f, w.Part, budget.Token, cancellationToken);
                    calls += used;
                    if (text == null)
                    {
                        // No outcome: no room in the SEC's share for pages, or no time left; not a failure of the SEC's
                        if (outcome is EdgarOutcome answered)
                        {
                            failed = true;
                            stopped |= await HoldOffAsync(answered, cancellationToken);
                        }
                        else
                        {
                            stopped = true;
                        }
                        notRead.Add(new FilingNotRead(f.F, f.D, w.Part, url));
                        continue;
                    }
                    saved = text;
                    fetched++;
                    await store.SaveAsync(textKey, saved, cancellationToken);
                }
                // An 8-K with no results release in it has nothing more to read
                if (saved.Url.Length == 0) continue;
                read.Add(new FilingDocument(f.F, f.D, f.P, f.I, w.Part, saved.Url,
                    [.. saved.Paragraphs.Select(p => new FilingParagraph(p.S >= 0 && p.S < saved.Sections.Count ? saved.Sections[p.S] : "", p.T))], saved.Cut));
            }

            // Newest filing first, a report before its release
            read = [.. read.OrderByDescending(d => d.FiledOn).ThenBy(d => d.Part == Release)];
            notRead = [.. notRead.OrderByDescending(d => d.FiledOn).ThenBy(d => d.Part == Release)];
            logger.LogInformation("Filing text: {Read} read ({Fetched} from the SEC, {Calls} calls), {NotRead} not read", read.Count, fetched, calls, notRead.Count);
            TimeSpan? retryAfter = notRead.Count > 0 ? await limiter.TimeUntilRoomAsync(MarketProvider.Edgar, MarketCaller.Page, cancellationToken) : null;
            return new FilingTexts(true, recent.N, read, notRead, missing, retryAfter, failed);
        }

        /// <summary>"v1/{cik}/{accession folder}/{document}": the document read, by the reader that read it</summary>
        public static string StoreKey(long cik, string accession, string document) =>
            $"{Reader}/{cik.ToString(CultureInfo.InvariantCulture)}/{EdgarClient.Folder(accession) ?? accession}/{document}";

        /// <summary>
        /// The newest 10-K, two 10-Qs and three 8-Ks filed from <paramref name="since"/> to today, as asked; amendments
        /// count only for 8-Ks (a 10-K/A is usually only its governance part). An earnings 8-K adds its release. Read
        /// first: the newest 10-Q, the 10-K, an earnings 8-K and its release, then the other 10-Q and 8-Ks.
        /// </summary>
        private static (List<Wanted> Choice, List<string> Missing) Choose(List<SavedFiling> all, IReadOnlyCollection<string> forms, DateOnly since, DateOnly today)
        {
            var inRange = all.Where(f => f.D >= since && f.D <= today).OrderByDescending(f => f.D).ToList();
            var choice = new List<Wanted>();
            var missing = new List<string>();
            foreach (var form in new[] { "10-K", "10-Q", "8-K" }.Where(forms.Contains))
            {
                var (most, these) = form switch
                {
                    "10-K" => (Annuals, inRange.Where(f => f.F == "10-K")),
                    "10-Q" => (Quarterlies, inRange.Where(f => f.F == "10-Q")),
                    _ => (CurrentReports, inRange.Where(f => f.F is "8-K" or "8-K/A")),
                };
                var picked = these.Take(most).ToList();
                if (picked.Count == 0) missing.Add(form);
                for (var i = 0; i < picked.Count; i++)
                {
                    var f = picked[i];
                    var release = form == "8-K" && f.I.Any(Releases.Contains);
                    var order = form switch
                    {
                        "10-Q" => i == 0 ? 0 : 3,
                        "10-K" => 1,
                        _ => release ? 2 : 4,
                    };
                    choice.Add(new Wanted(f, Report, order));
                    if (release) choice.Add(new Wanted(f, Release, order));
                }
            }
            return ([.. choice.OrderBy(w => w.Order).ThenByDescending(w => w.Filing.D).ThenBy(w => w.Part == Release)], missing);
        }

        /// <summary>One document from the SEC, read into text: a call, or two for a release (its folder, then the exhibit)</summary>
        private async Task<(SavedFilingText? Text, EdgarOutcome? Outcome, int Calls)> FetchAsync(long cik, SavedFiling f, string part, CancellationToken budget,
            CancellationToken cancellationToken)
        {
            var calls = 0;
            var document = f.M;
            if (part == Release)
            {
                if (!await TakeAsync(cancellationToken)) return (null, null, calls);
                calls++;
                var index = await CallAsync(token => edgar.GetFilingIndexAsync(cik, f.A, token), budget, cancellationToken);
                if (index.Outcome != EdgarOutcome.Ok) return (null, index.Outcome, calls);
                if (Exhibit(index.Value!) is not { } exhibit)
                {
                    // No exhibit 99.1 in it: kept as nothing more to read
                    return (new SavedFilingText("", "", [], [], false), EdgarOutcome.Ok, calls);
                }
                document = exhibit;
            }
            if (budget.IsCancellationRequested || !await TakeAsync(cancellationToken)) return (null, null, calls);
            calls++;
            var result = await CallAsync(token => edgar.GetDocumentAsync(cik, f.A, document, token), budget, cancellationToken);
            if (result.Outcome != EdgarOutcome.Ok) return (null, result.Outcome, calls);

            var paragraphs = FilingHtml.Paragraphs(result.Value!.Html, f.F, part == Release ? "Exhibit 99.1" : "");
            var sections = paragraphs.Select(p => p.Section).Distinct().ToList();
            var index2 = sections.Select((s, i) => (s, i)).ToDictionary(x => x.s, x => x.i);
            var url = EdgarFilingsService.DocumentUrl(cik, f.A, document) ?? "";
            return (new SavedFilingText(url, document, sections, [.. paragraphs.Select(p => new SavedParagraph(index2[p.Section], p.Text))], result.Value.Cut),
                EdgarOutcome.Ok, calls);
        }

        /// <summary>A results release's file: exhibit 99.1 by the names filers give it ("ex99-1.htm", "d123dex991.htm", "exhibit991.htm"), else another 99</summary>
        public static string? Exhibit(IReadOnlyList<string> names)
        {
            var pages = names.Where(n => n.EndsWith(".htm", StringComparison.OrdinalIgnoreCase) || n.EndsWith(".html", StringComparison.OrdinalIgnoreCase)).ToList();
            return pages.FirstOrDefault(n => ExhibitOne().IsMatch(n)) ?? pages.FirstOrDefault(n => ExhibitAny().IsMatch(n));
        }

        [GeneratedRegex(@"ex(?:hibit)?[-_]?99(?:[-_.]?0?1)(?!\d)", RegexOptions.IgnoreCase)]
        private static partial Regex ExhibitOne();

        [GeneratedRegex(@"ex(?:hibit)?[-_]?99", RegexOptions.IgnoreCase)]
        private static partial Regex ExhibitAny();

        /// <summary>One call within the SEC's limit, waiting a moment for room when it's that close</summary>
        private async Task<bool> TakeAsync(CancellationToken cancellationToken)
        {
            if (await limiter.TakeAsync(MarketProvider.Edgar, 1, MarketCaller.Page, cancellationToken) == 1) return true;
            var wait = await limiter.TimeUntilRoomAsync(MarketProvider.Edgar, MarketCaller.Page, cancellationToken);
            if (wait <= TimeSpan.Zero || wait > LongestWait) return false;
            await pacing.WaitAsync(wait, cancellationToken);
            return await limiter.TakeAsync(MarketProvider.Edgar, 1, MarketCaller.Page, cancellationToken) == 1;
        }

        /// <summary>A call cut off by the budget is a failure like a timeout; one cut off by the caller still throws</summary>
        private static async Task<EdgarResult<T>> CallAsync<T>(Func<CancellationToken, Task<EdgarResult<T>>> call, CancellationToken budget,
            CancellationToken cancellationToken) where T : class
        {
            try
            {
                return await call(budget);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                return new EdgarResult<T>(EdgarOutcome.Failed);
            }
        }

        /// <summary>A 403 or 429 holds every instance off the SEC for 10 minutes; true when it did</summary>
        private async Task<bool> HoldOffAsync(EdgarOutcome outcome, CancellationToken cancellationToken)
        {
            if (outcome is not (EdgarOutcome.RateLimited or EdgarOutcome.Refused)) return false;
            await limiter.BlockAsync(MarketProvider.Edgar, EdgarFilingsService.HoldOff, cancellationToken);
            return true;
        }

        private async Task SaveAsync(CancellationToken cancellationToken)
        {
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another instance saved the same row first: what this call read is still used
                context.ChangeTracker.Clear();
            }
        }

        private static T? Read<T>(string? json) where T : class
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
