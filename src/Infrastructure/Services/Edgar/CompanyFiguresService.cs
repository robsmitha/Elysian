using System.Text.Json;
using Elysian.Application.Features.Investments;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services.Market;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Services.Edgar
{
    /// <summary>
    /// A company's reported figures, from the SEC's company concept answer, saved in MarketDataCache as
    /// "edgar-concept" (keyed by <see cref="RowKey"/>) for a day and shared by every instance. Only 10-K and 10-Q
    /// values from the last 10 years are kept. A tag the company doesn't report is saved empty, so it isn't asked
    /// for again that day. The company's id comes from the filings service's saved ids.
    /// </summary>
    public class CompanyFiguresService(PlatformContext context, IEdgarClient edgar, EdgarFilingsService filings, MarketApiLimiter limiter,
        MarketJobPacing pacing, TimeProvider clock) : ICompanyFigures
    {
        public const string ConceptEndpoint = "edgar-concept";
        public static readonly TimeSpan ConceptFresh = TimeSpan.FromDays(1);
        public const int YearsKept = 10;

        /// <summary>All of one question's calls together; past it, what's saved is used and the rest is "waiting"</summary>
        public static readonly TimeSpan Budget = TimeSpan.FromSeconds(12);

        /// <summary>The SEC allows a few calls a second: a short wait for the next one is worth it, a long one isn't</summary>
        private static readonly TimeSpan LongestWait = TimeSpan.FromSeconds(2);

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private sealed record SavedConcept(string? N, List<SavedFact> F);
        private sealed record SavedFact(string U, DateOnly? S, DateOnly E, decimal V, string A, string F, DateOnly D);

        public async Task<CompanyConcepts> GetAsync(string symbol, IReadOnlyCollection<string> concepts, CancellationToken cancellationToken,
            MarketCaller caller = MarketCaller.Page)
        {
            var now = clock.GetUtcNow();
            var wanted = InvestmentMath.Normalize(symbol);
            var keys = concepts.Where(c => c.Count(ch => ch == ':') == 1).Distinct().ToList();
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(Budget);

            var lookup = await filings.CiksAsync([wanted], caller, now, now, budget.Token, cancellationToken);
            await SaveAsync(cancellationToken);
            var none = new Dictionary<string, IReadOnlyList<ConceptFact>>();
            if (!lookup.Ciks.TryGetValue(wanted, out var found))
            {
                var retry = await limiter.TimeUntilRoomAsync(MarketProvider.Edgar, caller, cancellationToken);
                return new CompanyConcepts(true, null, null, none, keys.ToHashSet(), retry, lookup.Failed);
            }
            if (found is not long cik) return new CompanyConcepts(false, null, null, none, new HashSet<string>(), null, false);

            var rowKey = keys.ToDictionary(k => k, k => RowKey(cik, k));
            var rowKeys = rowKey.Values.ToList();
            var rows = await context.MarketData.Where(e => e.Endpoint == ConceptEndpoint && rowKeys.Contains(e.Key)).ToDictionaryAsync(e => e.Key, cancellationToken);
            var waiting = new HashSet<string>();
            var failed = false;
            var stopped = false;
            var since = MarketTime.NewYorkDate(now).AddYears(-YearsKept);
            foreach (var key in keys.Where(k => !rows.TryGetValue(rowKey[k], out var e) || e.FreshUntil <= now))
            {
                if (stopped || budget.IsCancellationRequested || !await TakeAsync(caller, cancellationToken))
                {
                    waiting.Add(key);
                    continue;
                }
                var (taxonomy, tag) = (key[..key.IndexOf(':')], key[(key.IndexOf(':') + 1)..]);
                EdgarResult<EdgarConcept> result;
                try
                {
                    result = await edgar.GetConceptAsync(cik, taxonomy, tag, budget.Token);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    result = new EdgarResult<EdgarConcept>(EdgarOutcome.Failed);
                }
                if (result.Outcome is EdgarOutcome.Ok or EdgarOutcome.NotFound)
                {
                    var kept = (result.Value?.Facts ?? []).Where(f => f.End >= since)
                        .Select(f => new SavedFact(f.Unit, f.Start, f.End, f.Value, f.Accession, f.Form, f.Filed)).ToList();
                    var entry = Entry(rows, rowKey[key]);
                    entry.Json = JsonSerializer.Serialize(new SavedConcept(result.Value?.EntityName, kept), Json);
                    entry.FetchedAt = now;
                    entry.FreshUntil = now + ConceptFresh;
                    continue;
                }
                // Not asked again in this call: what was saved before, if anything, is still read
                failed = true;
                waiting.Add(key);
                if (result.Outcome is EdgarOutcome.RateLimited or EdgarOutcome.Refused)
                {
                    await limiter.BlockAsync(MarketProvider.Edgar, EdgarFilingsService.HoldOff, cancellationToken);
                    stopped = true;
                }
            }
            await SaveAsync(cancellationToken);

            var facts = new Dictionary<string, IReadOnlyList<ConceptFact>>();
            string? company = null;
            foreach (var key in keys)
            {
                if (!rows.TryGetValue(rowKey[key], out var entry) || Read(entry.Json) is not { } saved) continue;
                facts[key] = [.. saved.F.Select(f => new ConceptFact(f.U, f.S, f.E, f.V, f.A, f.F, f.D))];
                company ??= saved.N;
                // Saved before but stale, and not refreshed this time: still read, still said to be waiting
            }
            TimeSpan? retryAfter = waiting.Count > 0 ? await limiter.TimeUntilRoomAsync(MarketProvider.Edgar, caller, cancellationToken) : null;
            return new CompanyConcepts(true, cik, company, facts, waiting, retryAfter, failed);
        }

        /// <summary>"{cik}:{taxonomy}:{tag}", or when that's past the key's 64 characters, the id and a hash of the concept</summary>
        public static string RowKey(long cik, string concept)
        {
            var key = $"{cik.ToString(System.Globalization.CultureInfo.InvariantCulture)}:{concept}";
            if (key.Length <= 64) return key;
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(concept)))[..20];
            return $"{cik.ToString(System.Globalization.CultureInfo.InvariantCulture)}:#{hash}";
        }

        /// <summary>One call within the SEC's limit, waiting a moment for room when it's that close</summary>
        private async Task<bool> TakeAsync(MarketCaller caller, CancellationToken cancellationToken)
        {
            if (await limiter.TakeAsync(MarketProvider.Edgar, 1, caller, cancellationToken) == 1) return true;
            var wait = await limiter.TimeUntilRoomAsync(MarketProvider.Edgar, caller, cancellationToken);
            if (wait <= TimeSpan.Zero || wait > LongestWait) return false;
            await pacing.WaitAsync(wait, cancellationToken);
            return await limiter.TakeAsync(MarketProvider.Edgar, 1, caller, cancellationToken) == 1;
        }

        private async Task SaveAsync(CancellationToken cancellationToken)
        {
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another instance saved the same rows first: what this call read is still returned
                context.ChangeTracker.Clear();
            }
        }

        private MarketDataEntry Entry(Dictionary<string, MarketDataEntry> rows, string key)
        {
            if (rows.TryGetValue(key, out var entry)) return entry;
            entry = new MarketDataEntry { Endpoint = ConceptEndpoint, Key = key };
            context.MarketData.Add(entry);
            rows[key] = entry;
            return entry;
        }

        private static SavedConcept? Read(string? json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                return JsonSerializer.Deserialize<SavedConcept>(json, Json);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
