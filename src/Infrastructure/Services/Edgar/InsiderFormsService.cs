using System.Globalization;
using System.Text.Json;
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
    /// Each company's Form 4s from SEC EDGAR (robsmitha.com docs/market-briefings-review.md, Phase 6), saved in
    /// MarketDataCache and shared by every instance:
    /// - "edgar-form4-list", keyed by company id: its Form 4s and 4/As of the last 30 days, as fresh as its 8-Ks.
    /// - "edgar-form4", keyed by accession number: one form as read from its XML. A filed form never changes (a
    ///   correction is a new 4/A), so it's read once; one that can't be read is saved as such and not asked for again.
    /// Only the market-watch job calls the SEC here, within its per-second limit. Logs counts only: a company's id in a
    /// log would say what someone holds.
    /// </summary>
    public class InsiderFormsService(PlatformContext context, IEdgarClient edgar, EdgarFilingsService filings, MarketApiLimiter limiter,
        MarketJobPacing pacing, TimeProvider clock, ILogger<InsiderFormsService> logger) : IInsiderForms
    {
        public const string ListEndpoint = "edgar-form4-list";
        public const string FormEndpoint = "edgar-form4";
        public const int DaysListed = 30;

        public static readonly IReadOnlySet<string> Forms = new HashSet<string>(StringComparer.Ordinal) { "4", "4/A" };

        /// <summary>All of a run's calls; what's left waits for the next run</summary>
        public static readonly TimeSpan Budget = TimeSpan.FromSeconds(60);

        /// <summary>Longer than this to wait for room, and the rest is left for the next run</summary>
        private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(5);

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private sealed record SavedListed(string F, DateOnly D, string A, string X);

        /// <param name="R">Read: false when the XML couldn't be read, so it isn't asked for again</param>
        private sealed record SavedForm(bool R, string F, DateOnly D, List<InsiderOwner> O, bool P, List<InsiderFormTrade> T, string U);

        public async Task<InsiderFormsRefresh> RefreshAsync(IReadOnlyCollection<string> stocks, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var started = now;
            var today = MarketTime.NewYorkDate(now);
            var wanted = stocks.Select(InvestmentMath.Normalize).Where(InvestmentMath.IsSymbol).Distinct().ToList();
            if (wanted.Count == 0) return new InsiderFormsRefresh(0, 0, 0, false);
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(Budget + TimeSpan.FromSeconds(30));

            // 1. Each company's id, from what's saved or the SEC's ticker list
            var lookup = await filings.CiksAsync(wanted, MarketCaller.Job, now, now, budget.Token, cancellationToken);
            await SaveAsync(cancellationToken);
            var failed = lookup.Failed;
            var stopped = lookup.Stopped;
            var ciks = lookup.Ciks.Values.OfType<long>().Distinct().ToList();
            var keys = ciks.Select(Key).ToList();

            // 2. Each company's list of Form 4s, when it isn't fresh
            var lists = await context.MarketData.Where(e => e.Endpoint == ListEndpoint && keys.Contains(e.Key)).ToDictionaryAsync(e => e.Key, cancellationToken);
            var listed = 0;
            var left = 0;
            foreach (var cik in ciks)
            {
                var key = Key(cik);
                if (lists.TryGetValue(key, out var fresh) && fresh.FreshUntil > now) continue;
                if (stopped || !await TakeAsync(started, cancellationToken))
                {
                    left++;
                    continue;
                }
                var result = await CallAsync(token => edgar.GetFilingsAsync(cik, Forms, token), budget.Token, cancellationToken);
                listed++;
                if (result.Outcome is EdgarOutcome.Ok or EdgarOutcome.NotFound)
                {
                    var kept = (result.Value?.Filings ?? []).Where(f => f.FiledOn >= today.AddDays(-DaysListed))
                        .Select(f => Form4Xml.XmlName(f.PrimaryDocument) is { } xml && EdgarClient.Folder(f.Accession) != null ? new SavedListed(f.Form, f.FiledOn, f.Accession, xml) : null)
                        .OfType<SavedListed>().ToList();
                    if (!lists.TryGetValue(key, out var entry))
                    {
                        entry = new MarketDataEntry { Endpoint = ListEndpoint, Key = key };
                        context.MarketData.Add(entry);
                        lists[key] = entry;
                    }
                    entry.Json = JsonSerializer.Serialize(kept, Json);
                    entry.FetchedAt = now;
                    entry.FreshUntil = now + EdgarFilingsService.FreshFor(now);
                    continue;
                }
                failed = true;
                stopped = await HoldOffAsync(result.Outcome, cancellationToken);
            }
            await SaveAsync(cancellationToken);

            // 3. Each form of the last two weeks not read yet: one call each
            var due = new List<(long Cik, SavedListed Form)>();
            foreach (var cik in ciks)
            {
                if (!lists.TryGetValue(Key(cik), out var entry) || Read<List<SavedListed>>(entry.Json) is not { } saved) continue;
                due.AddRange(saved.Where(f => f.D >= today.AddDays(-IInsiderForms.DaysRead)).Select(f => (cik, f)));
            }
            var folders = due.Select(d => EdgarClient.Folder(d.Form.A)!).Distinct().ToList();
            var have = (await context.MarketData.AsNoTracking().Where(e => e.Endpoint == FormEndpoint && folders.Contains(e.Key)).Select(e => e.Key)
                .ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
            var read = 0;
            foreach (var (cik, form) in due.OrderByDescending(d => d.Form.D))
            {
                var folder = EdgarClient.Folder(form.A)!;
                if (!have.Add(folder)) continue;
                if (stopped || !await TakeAsync(started, cancellationToken))
                {
                    left++;
                    continue;
                }
                var result = await CallAsync(token => edgar.GetDocumentAsync(cik, form.A, form.X, token), budget.Token, cancellationToken);
                if (result.Outcome is not (EdgarOutcome.Ok or EdgarOutcome.NotFound))
                {
                    failed = true;
                    left++;
                    stopped = await HoldOffAsync(result.Outcome, cancellationToken);
                    continue;
                }
                var parsed = result.Value is { Cut: false } document ? Form4Xml.Parse(document.Html) : null;
                var url = EdgarFilingsService.DocumentUrl(cik, form.A, form.X) ?? "";
                var saved = parsed == null
                    ? new SavedForm(false, form.F, form.D, [], false, [], url)
                    : new SavedForm(true, parsed.Form, form.D, [.. parsed.Owners], parsed.PrePlanned, [.. parsed.Trades], url);
                context.MarketData.Add(new MarketDataEntry
                {
                    Endpoint = FormEndpoint,
                    Key = folder,
                    Json = JsonSerializer.Serialize(saved, Json),
                    FetchedAt = now,
                    FreshUntil = now.AddDays(DaysListed),
                });
                read++;
                await SaveAsync(cancellationToken);
            }

            logger.LogInformation("Insider forms: listed {Listed}, read {Read}, left {Left}{Failed}", listed, read, left, failed ? ", some failed" : "");
            return new InsiderFormsRefresh(listed, read, left, failed);
        }

        public async Task<IReadOnlyDictionary<string, IReadOnlyList<InsiderForm>>> GetAsync(IReadOnlyCollection<string> stocks, DateOnly since,
            CancellationToken cancellationToken)
        {
            var wanted = stocks.Select(InvestmentMath.Normalize).Where(InvestmentMath.IsSymbol).Distinct().ToList();
            var found = new Dictionary<string, IReadOnlyList<InsiderForm>>(StringComparer.Ordinal);
            if (wanted.Count == 0) return found;

            var cikRows = await context.MarketData.AsNoTracking().Where(e => e.Endpoint == EdgarFilingsService.CikEndpoint && wanted.Contains(e.Key))
                .ToDictionaryAsync(e => e.Key, cancellationToken);
            var ciks = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var (symbol, row) in cikRows)
            {
                if (Read<SavedCik>(row.Json) is { Cik: long cik }) ciks[symbol] = cik;
            }
            var keys = ciks.Values.Distinct().Select(Key).ToList();
            var lists = await context.MarketData.AsNoTracking().Where(e => e.Endpoint == ListEndpoint && keys.Contains(e.Key))
                .ToDictionaryAsync(e => e.Key, cancellationToken);
            var listed = new Dictionary<string, List<SavedListed>>(StringComparer.Ordinal);
            foreach (var (key, row) in lists)
            {
                listed[key] = [.. (Read<List<SavedListed>>(row.Json) ?? []).Where(f => f.D >= since)];
            }
            var folders = listed.Values.SelectMany(l => l).Select(f => EdgarClient.Folder(f.A)).OfType<string>().Distinct().ToList();
            var forms = await context.MarketData.AsNoTracking().Where(e => e.Endpoint == FormEndpoint && folders.Contains(e.Key))
                .ToDictionaryAsync(e => e.Key, cancellationToken);

            foreach (var (symbol, cik) in ciks)
            {
                if (!listed.TryGetValue(Key(cik), out var list)) continue;
                var theirs = new List<InsiderForm>();
                foreach (var f in list.OrderByDescending(f => f.D))
                {
                    if (EdgarClient.Folder(f.A) is not { } folder || !forms.TryGetValue(folder, out var row) || Read<SavedForm>(row.Json) is not { R: true } form) continue;
                    theirs.Add(new InsiderForm(f.A, form.F, form.D, form.O, form.P, form.T, form.U));
                }
                if (theirs.Count > 0) found[symbol] = theirs;
            }
            return found;
        }

        /// <summary>As EdgarFilingsService saves a company's id</summary>
        private sealed record SavedCik(long? Cik);

        private static string Key(long cik) => cik.ToString(CultureInfo.InvariantCulture);

        /// <summary>One call within the SEC's limit for jobs, waiting a moment for room while the run's time lasts</summary>
        private async Task<bool> TakeAsync(DateTimeOffset started, CancellationToken cancellationToken)
        {
            while (clock.GetUtcNow() - started < Budget)
            {
                if (await limiter.TakeAsync(MarketProvider.Edgar, 1, MarketCaller.Job, cancellationToken) == 1) return true;
                var wait = await limiter.TimeUntilRoomAsync(MarketProvider.Edgar, MarketCaller.Job, cancellationToken);
                if (wait > LongestWait) return false;
                await pacing.WaitAsync(wait > TimeSpan.Zero ? wait : TimeSpan.FromSeconds(1), cancellationToken);
            }
            return false;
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
                // Another instance saved the same rows first: it read the same forms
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
