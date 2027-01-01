using System.Diagnostics;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.Scanners
{
    /// <summary>What is saved about a company with the day each part became public</summary>
    /// <param name="Concepts">What its 10-Ks and 10-Qs reported; null when the SEC's answer isn't all in</param>
    public sealed record PastFacts(IReadOnlyList<MarketShortInterest> ShortInterest, IReadOnlyDictionary<string, IReadOnlyList<ConceptFact>>? Concepts);

    /// <summary>Reads short interest and company reports for the scanners, live and replayed (robsmitha.com docs/market-daily-plan.md, Release 4)</summary>
    public class PastFactsReader(IMarketFacts facts, ICompanyFigures figures)
    {
        /// <summary>All the SEC's calls for one backtest: past it, the companies left are counted as not read</summary>
        public static readonly TimeSpan Budget = TimeSpan.FromMinutes(2);

        public async Task<IReadOnlyDictionary<string, PastFacts>> ReadAsync(IReadOnlyCollection<string> companies, DateOnly since, CancellationToken cancellationToken)
        {
            var found = new Dictionary<string, PastFacts>(StringComparer.Ordinal);
            if (companies.Count == 0) return found;
            var shorts = await facts.GetShortInterestAsync(companies, since, cancellationToken);
            var watch = Stopwatch.StartNew();
            foreach (var company in companies)
            {
                IReadOnlyDictionary<string, IReadOnlyList<ConceptFact>>? concepts = null;
                if (watch.Elapsed < Budget)
                {
                    var read = await figures.GetAsync(company, CompanyFactRules.Concepts, cancellationToken, MarketCaller.Job);
                    // Half a company's figures could hide the ones that count against it
                    if (read.Waiting.Count == 0) concepts = read.Facts;
                }
                found[company] = new PastFacts(shorts.GetValueOrDefault(company) ?? [], concepts);
            }
            return found;
        }

        /// <summary>Each stock's results dates, for a rule that asks about them</summary>
        public async Task<IReadOnlyDictionary<string, PastResults>> ResultsAsync(IReadOnlyCollection<string> companies, DateOnly since, DateOnly today, CancellationToken cancellationToken)
        {
            var results = await facts.GetResultsAsync(companies, since, cancellationToken);
            var found = new Dictionary<string, PastResults>(StringComparer.Ordinal);
            foreach (var company in companies)
            {
                var estimates = await facts.GetEstimatesAsync(company, today, cancellationToken);
                var next = estimates.OrderByDescending(e => e.SeenOn).ThenByDescending(e => e.SavedAt).FirstOrDefault();
                found[company] = new PastResults(results.GetValueOrDefault(company) ?? [], next);
            }
            return found;
        }
    }

    /// <summary>A replay's matches with a fact against them that day, and without one</summary>
    /// <param name="NotRead">Matches where the fact couldn't be looked up for that day: in neither</param>
    public record BacktestFactSplit(string Kind, ScanRecordModel Against, ScanRecordModel Without, int NotRead);

    /// <summary>A scanner's live signals with one kind of fact against them the night they fired, and without</summary>
    /// <param name="Verdict">Whether there is enough to say the fact tells signals apart</param>
    public record FactSplitModel(string Kind, ScanRecordModel Against, ScanRecordModel Without, string Verdict);

    public static class FactSplitWords
    {
        /// <summary>Closed live signals needed on each side before a fact may be made a filter</summary>
        public const int Needed = 50;

        public const string Explain = "A fact can be made a filter only after 50 closed live signals on each side, with ranges that don't overlap. A backtest can rule it out early, but can't approve it.";

        public static string Verdict(ScanRecordModel against, ScanRecordModel without)
        {
            if (against.Closed < Needed || without.Closed < Needed) return $"Too early to say: {against.Closed} and {without.Closed} closed, of the {Needed} needed on each side.";
            var apart = against.RangeHigh < without.RangeLow || without.RangeHigh < against.RangeLow;
            return apart ? "The two ranges don't overlap: enough to consider making it a filter." : "The two ranges overlap: no difference shown.";
        }
    }
}
