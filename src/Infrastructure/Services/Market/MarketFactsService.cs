using Elysian.Application.Features.Investments;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services.Edgar;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Services.Market
{
    /// <summary>Keeps <see cref="IMarketFacts"/> in the shared market tables. The rules are in <see cref="EarningsFacts"/>.</summary>
    public class MarketFactsService(PlatformContext context, IEdgarClient edgar, EdgarFilingsService filings, MarketApiLimiter limiter, TimeProvider clock)
        : IMarketFacts
    {
        /// <summary>
        /// "Asked the SEC for this stock's past results", by symbol in MarketDataCache. The evening job forgets entries
        /// 90 days old, so a company is asked again about once a quarter, which only fills in what was missed.
        /// </summary>
        public const string BackfillEndpoint = "edgar-results";

        public const int CompaniesPerRun = 20;

        public async Task<int> SaveCalendarsAsync(IReadOnlyDictionary<string, IReadOnlyList<EarningsDate>> calendars, DateOnly today,
            CancellationToken cancellationToken)
        {
            if (calendars.Count == 0) return 0;
            var now = clock.GetUtcNow();
            var symbols = calendars.Keys.ToList();
            var from = today.AddDays(-EarningsFacts.SameReportDays);
            var estimates = (await context.MarketEarningsEstimates.Where(e => symbols.Contains(e.Symbol) && e.ReportDate >= from).ToListAsync(cancellationToken))
                .ToLookup(e => e.Symbol);
            var results = (await context.MarketEarningsResults.Where(r => symbols.Contains(r.Symbol) && r.ReportedOn >= from).ToListAsync(cancellationToken))
                .ToLookup(r => r.Symbol);
            var added = 0;
            foreach (var (symbol, calendar) in calendars)
            {
                var expected = EarningsFacts.NewEstimates(symbol, calendar, [.. estimates[symbol]], today, now);
                context.MarketEarningsEstimates.AddRange(expected);
                added += expected.Count;

                var rows = results[symbol].ToList();
                foreach (var report in calendar)
                {
                    if (EarningsFacts.Place(symbol, report, rows, today, now) is not { } result) continue;
                    context.MarketEarningsResults.Add(result);
                    added++;
                }
            }
            return await SaveAsync(added, cancellationToken);
        }

        public async Task<int> SaveFilingsAsync(IReadOnlyDictionary<string, IReadOnlyList<CompanyFiling>> filingsBySymbol, CancellationToken cancellationToken)
        {
            var releases = filingsBySymbol.ToDictionary(f => f.Key, f => f.Value
                .Select(x => ReleaseFiling.From(x.Form, x.FiledOn, x.Items, x.AcceptedAt, AccessionIn(x.Url))).OfType<ReleaseFiling>().ToList());
            return await SaveAsync(await PlaceAsync(releases, clock.GetUtcNow(), cancellationToken), cancellationToken);
        }

        public async Task<ResultsBackfill> BackfillResultsAsync(IReadOnlyCollection<string> stocks, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var wanted = stocks.Select(InvestmentMath.Normalize).Where(InvestmentMath.IsSymbol).Distinct().ToList();
            var asked = (await context.MarketData.AsNoTracking().Where(e => e.Endpoint == BackfillEndpoint && wanted.Contains(e.Key))
                .Select(e => e.Key).ToListAsync(cancellationToken)).ToHashSet();
            var left = wanted.Where(s => !asked.Contains(s)).ToList();
            if (left.Count == 0) return new ResultsBackfill(0, 0, 0);

            var lookup = await filings.CiksAsync(left, MarketCaller.Job, now, now, cancellationToken, cancellationToken);
            var releases = new Dictionary<string, List<ReleaseFiling>>();
            var done = new List<string>();
            var companies = 0;
            var stopped = lookup.Stopped;
            foreach (var company in lookup.Ciks.GroupBy(c => c.Value))
            {
                // Not listed by the SEC: a fund, or a company that files elsewhere. There is nothing to ask for.
                if (company.Key is not long cik)
                {
                    done.AddRange(company.Select(c => c.Key));
                    continue;
                }
                if (stopped || companies >= CompaniesPerRun || await limiter.TakeAsync(MarketProvider.Edgar, 1, MarketCaller.Job, cancellationToken) != 1) continue;
                companies++;
                var result = await edgar.GetCurrentReportsAsync(cik, cancellationToken);
                if (result.Outcome is EdgarOutcome.RateLimited or EdgarOutcome.Refused)
                {
                    await limiter.BlockAsync(MarketProvider.Edgar, EdgarFilingsService.HoldOff, cancellationToken);
                    stopped = true;
                }
                if (result.Outcome is not (EdgarOutcome.Ok or EdgarOutcome.NotFound)) continue;
                var found = (result.Value ?? []).Select(f => ReleaseFiling.From(f.Form, f.FiledOn, f.Items, f.AcceptedAt, f.Accession)).OfType<ReleaseFiling>().ToList();
                foreach (var (symbol, _) in company)
                {
                    releases[symbol] = found;
                    done.Add(symbol);
                }
            }

            var added = await PlaceAsync(releases, now, cancellationToken);
            foreach (var symbol in done)
            {
                context.MarketData.Add(new MarketDataEntry { Endpoint = BackfillEndpoint, Key = symbol, Json = "{}", FetchedAt = now, FreshUntil = DateTimeOffset.MaxValue });
            }
            return new ResultsBackfill(companies, await SaveAsync(added, cancellationToken), left.Count - done.Count);
        }

        /// <summary>Adds each filing to its stock's results, unsaved</summary>
        private async Task<int> PlaceAsync(Dictionary<string, List<ReleaseFiling>> releases, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var some = releases.Where(r => r.Value.Count > 0).ToList();
            if (some.Count == 0) return 0;
            var symbols = some.Select(r => r.Key).ToList();
            var from = some.Min(r => r.Value.Min(f => f.Day)).AddDays(-7);
            var saved = (await context.MarketEarningsResults.Where(r => symbols.Contains(r.Symbol) && r.ReportedOn >= from).ToListAsync(cancellationToken))
                .ToLookup(r => r.Symbol);
            var today = MarketTime.NewYorkDate(now);
            var added = 0;
            foreach (var (symbol, found) in some)
            {
                var rows = saved[symbol].ToList();
                foreach (var filing in found.OrderBy(f => f.Day).ThenBy(f => f.AcceptedAt))
                {
                    var (add, remove) = EarningsFacts.Place(symbol, filing, rows, today, now);
                    if (remove != null) context.MarketEarningsResults.Remove(remove);
                    if (add == null) continue;
                    context.MarketEarningsResults.Add(add);
                    added++;
                }
            }
            return added;
        }

        /// <summary>The filing's folder in its address on sec.gov is its accession number without dashes</summary>
        private static string AccessionIn(string url)
        {
            var parts = url.Split('/');
            return parts.Length >= 2 ? parts[^2] : "";
        }

        private async Task<int> SaveAsync(int added, CancellationToken cancellationToken)
        {
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return added;
            }
            catch (DbUpdateException)
            {
                // Another instance saved the same rows first. Nothing is lost: the next run reads the same answers again.
                context.ChangeTracker.Clear();
                return 0;
            }
        }

        public async Task<IReadOnlyDictionary<string, IReadOnlyList<MarketEarningsResult>>> GetResultsAsync(IReadOnlyCollection<string> symbols, DateOnly since,
            CancellationToken cancellationToken)
        {
            var wanted = symbols.Select(InvestmentMath.Normalize).Distinct().ToList();
            return (await context.MarketEarningsResults.AsNoTracking().Where(r => wanted.Contains(r.Symbol) && r.ReportedOn >= since)
                .OrderBy(r => r.ReportedOn).ToListAsync(cancellationToken))
                .GroupBy(r => r.Symbol).ToDictionary(g => g.Key, g => (IReadOnlyList<MarketEarningsResult>)[.. g]);
        }

        public async Task<IReadOnlyList<MarketEarningsEstimate>> GetEstimatesAsync(string symbol, DateOnly since, CancellationToken cancellationToken)
        {
            var wanted = InvestmentMath.Normalize(symbol);
            return await context.MarketEarningsEstimates.AsNoTracking().Where(e => e.Symbol == wanted && e.ReportDate >= since)
                .OrderBy(e => e.SeenOn).ThenBy(e => e.SavedAt).ToListAsync(cancellationToken);
        }

        public async Task<IReadOnlyDictionary<string, IReadOnlyList<MarketShortInterest>>> GetShortInterestAsync(IReadOnlyCollection<string> symbols, DateOnly since,
            CancellationToken cancellationToken)
        {
            var wanted = symbols.Select(InvestmentMath.Normalize).Distinct().ToList();
            return (await context.MarketShortInterests.AsNoTracking().Where(s => wanted.Contains(s.Symbol) && s.SettlementDate >= since)
                .OrderBy(s => s.SettlementDate).ToListAsync(cancellationToken))
                .GroupBy(s => s.Symbol).ToDictionary(g => g.Key, g => (IReadOnlyList<MarketShortInterest>)[.. g]);
        }
    }
}
