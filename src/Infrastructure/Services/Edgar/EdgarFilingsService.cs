using System.Globalization;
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
    /// Each stock's recent 8-Ks from SEC EDGAR, saved in MarketDataCache and shared by every instance:
    /// - "edgar-cik", keyed by symbol: the SEC's company id, from the ticker list, kept 30 days (7 when not found,
    ///   as for a fund). The list is asked for only when a symbol has no id saved.
    /// - "edgar-filings", keyed by company id: its 8-Ks of the last 100 days, kept 30 minutes on weekdays from
    ///   6 AM to 10 PM ET and 6 hours otherwise. Share classes (GOOG, GOOGL) share one.
    /// The market-history job keeps them fresh, so a page rarely calls the SEC itself.
    /// </summary>
    public class EdgarFilingsService(PlatformContext context, IEdgarClient edgar, MarketApiLimiter limiter, MarketJobPacing pacing, TimeProvider clock)
        : IFilingData
    {
        public const string CikEndpoint = "edgar-cik";
        public const string FilingsEndpoint = "edgar-filings";
        public static readonly TimeSpan CikFresh = TimeSpan.FromDays(30);
        public static readonly TimeSpan NoCikFresh = TimeSpan.FromDays(7);
        public static readonly TimeSpan FreshWhileFiling = TimeSpan.FromMinutes(30);
        public static readonly TimeSpan FreshOtherwise = TimeSpan.FromHours(6);
        public const int DaysKept = 100;

        /// <summary>After a 403 or 429 the SEC holds a caller off for about 10 minutes</summary>
        public static readonly TimeSpan HoldOff = TimeSpan.FromMinutes(10);

        /// <summary>How long a job keeps going for the per-second limit; a page takes what it can at once</summary>
        public static readonly TimeSpan JobBudget = TimeSpan.FromSeconds(60);

        /// <summary>All a page's calls together: past it, the page shows what is saved, so a slow SEC never holds up prices</summary>
        public static readonly TimeSpan PageBudget = TimeSpan.FromSeconds(6);

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        private record SavedCik(long? Cik);
        /// <param name="A">When EDGAR accepted it, for an alert's "filed at 2:14 PM ET"; missing from what was saved before it was kept</param>
        private record SavedFiling(string F, DateOnly D, List<string> I, string U, DateTimeOffset? A = null);

        /// <summary>Companies file 8-Ks on weekdays, mostly 6 AM to 10 PM ET (EDGAR accepts them until 10)</summary>
        public static TimeSpan FreshFor(DateTimeOffset now)
        {
            var newYork = MarketTime.ToNewYork(now);
            return MarketTime.IsWeekday(DateOnly.FromDateTime(newYork)) && newYork.Hour is >= 6 and < 22 ? FreshWhileFiling : FreshOtherwise;
        }

        /// <summary>The SEC writes a class share with a dash: BRK.B is BRK-B</summary>
        public static string SecTicker(string symbol) => symbol.Replace('.', '-');

        /// <summary>The filing's document on sec.gov, or null when its parts aren't what EDGAR uses</summary>
        public static string? DocumentUrl(long cik, string accession, string document)
        {
            var folder = accession.Replace("-", "");
            if (folder.Length != 18 || !folder.All(char.IsAsciiDigit)) return null;
            if (document.Length is 0 or > 120 || !document.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')) return null;
            return $"https://www.sec.gov/Archives/edgar/data/{cik.ToString(CultureInfo.InvariantCulture)}/{folder}/{document}";
        }

        public async Task<DataBatch<IReadOnlyList<CompanyFiling>>> GetAsync(IReadOnlyCollection<string> stocks, MarketCaller caller,
            CancellationToken cancellationToken, TimeSpan? refreshWithin = null)
        {
            var now = clock.GetUtcNow();
            var started = now;
            var horizon = now + (refreshWithin ?? TimeSpan.Zero);
            var wanted = stocks.Select(InvestmentMath.Normalize).Where(InvestmentMath.IsSymbol).Distinct().ToList();
            var failed = false;
            var stopped = false;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(caller == MarketCaller.Page ? PageBudget : JobBudget + TimeSpan.FromSeconds(30));
            if (wanted.Count == 0) return new DataBatch<IReadOnlyList<CompanyFiling>>(new Dictionary<string, IReadOnlyList<CompanyFiling>>(), new HashSet<string>(), null, false);

            // 1. Each symbol's company id, from the ticker list when one isn't saved
            var lookup = await CiksAsync(wanted, caller, now, horizon, budget.Token, cancellationToken);
            var (ciks, unknown, fetched) = (lookup.Ciks, lookup.Unknown, lookup.Fetched);
            failed = lookup.Failed;
            stopped = lookup.Stopped;

            // 2. Each company's 8-Ks, a call each, within the SEC's per-second limit
            var keys = ciks.Values.OfType<long>().Distinct().Select(Key).ToList();
            var filingRows = await context.MarketData.Where(e => e.Endpoint == FilingsEndpoint && keys.Contains(e.Key)).ToDictionaryAsync(e => e.Key, cancellationToken);
            var stale = keys.Where(k => !filingRows.TryGetValue(k, out var e) || e.FreshUntil <= horizon).ToHashSet();
            var tried = new HashSet<string>();
            var done = new HashSet<string>();
            var today = MarketTime.NewYorkDate(now);
            while (!stopped && !budget.IsCancellationRequested && tried.Count < stale.Count)
            {
                var left = stale.Where(k => !tried.Contains(k)).ToList();
                var granted = await limiter.TakeAsync(MarketProvider.Edgar, left.Count, caller, cancellationToken);
                if (granted == 0)
                {
                    if (caller != MarketCaller.Job || clock.GetUtcNow() - started > JobBudget) break;
                    var wait = await limiter.TimeUntilRoomAsync(MarketProvider.Edgar, caller, cancellationToken);
                    await pacing.WaitAsync(wait > TimeSpan.Zero && wait < TimeSpan.FromSeconds(5) ? wait : TimeSpan.FromSeconds(1), cancellationToken);
                    continue;
                }
                foreach (var key in left.Take(granted))
                {
                    tried.Add(key);
                    var cik = long.Parse(key, CultureInfo.InvariantCulture);
                    var result = await CallAsync(token => edgar.GetCurrentReportsAsync(cik, token), budget.Token, cancellationToken);
                    fetched++;
                    if (result.Outcome is EdgarOutcome.Ok or EdgarOutcome.NotFound)
                    {
                        var kept = (result.Value ?? []).Where(f => f.FiledOn >= today.AddDays(-DaysKept))
                            .Select(f => DocumentUrl(cik, f.Accession, f.PrimaryDocument) is { } url ? new SavedFiling(f.Form, f.FiledOn, [.. f.Items], url, f.AcceptedAt) : null)
                            .OfType<SavedFiling>().ToList();
                        var entry = Entry(filingRows, FilingsEndpoint, key);
                        entry.Json = JsonSerializer.Serialize(kept, Json);
                        entry.FetchedAt = now;
                        entry.FreshUntil = now + FreshFor(now);
                        done.Add(key);
                        continue;
                    }
                    // Not asked again in this call: it stays stale, and what was saved is still shown
                    failed = true;
                    if (await HoldOffAsync(result.Outcome, cancellationToken))
                    {
                        stopped = true;
                        break;
                    }
                }
            }

            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another instance saved the same rows first: what this call read is still returned
                context.ChangeTracker.Clear();
            }

            var values = new Dictionary<string, IReadOnlyList<CompanyFiling>>();
            var waiting = new HashSet<string>(unknown);
            foreach (var (symbol, cik) in ciks)
            {
                if (cik is not long id)
                {
                    values[symbol] = [];   // the SEC doesn't list it: a fund, or a company that doesn't file
                    continue;
                }
                var key = Key(id);
                if (filingRows.TryGetValue(key, out var entry) && Read<List<SavedFiling>>(entry.Json) is { } saved)
                {
                    values[symbol] = [.. saved.Select(f => new CompanyFiling(f.F, f.D, f.I, f.U, f.A))];
                }
                if (stale.Contains(key) && !done.Contains(key)) waiting.Add(symbol);
            }
            TimeSpan? retry = waiting.Count > 0 ? await limiter.TimeUntilRoomAsync(MarketProvider.Edgar, caller, cancellationToken) : null;
            return new DataBatch<IReadOnlyList<CompanyFiling>>(values, waiting, retry, failed, fetched);
        }

        /// <param name="Ciks">Each symbol's id; null when the SEC doesn't list it (a fund, or a company that doesn't file)</param>
        /// <param name="Unknown">Symbols with nothing saved that the ticker list couldn't be asked for</param>
        public sealed record CikLookup(Dictionary<string, long?> Ciks, List<string> Unknown, bool Failed, bool Stopped, int Fetched);

        /// <summary>
        /// Each symbol's company id, from what is saved, or the SEC's ticker list (one call for them all) when it isn't.
        /// New ids are added to the context; the caller saves them.
        /// </summary>
        public async Task<CikLookup> CiksAsync(IReadOnlyCollection<string> wanted, MarketCaller caller, DateTimeOffset now, DateTimeOffset horizon,
            CancellationToken budget, CancellationToken cancellationToken)
        {
            var cikRows = await context.MarketData.Where(e => e.Endpoint == CikEndpoint && wanted.Contains(e.Key)).ToDictionaryAsync(e => e.Key, cancellationToken);
            var unknown = wanted.Where(s => !cikRows.TryGetValue(s, out var e) || e.FreshUntil <= horizon).ToList();
            var fetched = 0;
            var failed = false;
            var stopped = false;
            if (unknown.Count > 0 && await limiter.TakeAsync(MarketProvider.Edgar, 1, caller, cancellationToken) == 1)
            {
                var list = await CallAsync(edgar.GetTickersAsync, budget, cancellationToken);
                fetched++;
                if (list.Outcome == EdgarOutcome.Ok)
                {
                    var byTicker = list.Value!.GroupBy(c => c.Ticker).ToDictionary(g => g.Key, g => g.First().Cik);
                    foreach (var symbol in unknown)
                    {
                        long? cik = byTicker.TryGetValue(SecTicker(symbol), out var found) || byTicker.TryGetValue(symbol, out found) ? found : null;
                        var entry = Entry(cikRows, CikEndpoint, symbol);
                        entry.Json = JsonSerializer.Serialize(new SavedCik(cik), Json);
                        entry.FetchedAt = now;
                        entry.FreshUntil = now + (cik == null ? NoCikFresh : CikFresh);
                    }
                    unknown.Clear();
                }
                else
                {
                    failed = true;
                    stopped = await HoldOffAsync(list.Outcome, cancellationToken);
                }
            }
            var ciks = new Dictionary<string, long?>();
            foreach (var symbol in wanted)
            {
                if (cikRows.TryGetValue(symbol, out var entry) && Read<SavedCik>(entry.Json) is { } saved) ciks[symbol] = saved.Cik;
            }
            return new CikLookup(ciks, unknown, failed, stopped, fetched);
        }

        private static string Key(long cik) => cik.ToString(CultureInfo.InvariantCulture);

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
            await limiter.BlockAsync(MarketProvider.Edgar, HoldOff, cancellationToken);
            return true;
        }

        private MarketDataEntry Entry(Dictionary<string, MarketDataEntry> rows, string endpoint, string key)
        {
            if (rows.TryGetValue(key, out var entry)) return entry;
            entry = new MarketDataEntry { Endpoint = endpoint, Key = key };
            context.MarketData.Add(entry);
            rows[key] = entry;
            return entry;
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
