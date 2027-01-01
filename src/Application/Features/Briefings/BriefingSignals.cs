using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;

namespace Elysian.Application.Features.Briefings
{
    /// <summary>
    /// A digest's scanner signals: new ones and ones that closed, each told once. Code writes every word, and the block
    /// is kept beside the items, never in them, so it is never sent to the writer. Pure.
    /// </summary>
    public static class BriefingSignals
    {
        /// <summary>The most new signals, and the most closed ones, listed; the rest are counted</summary>
        public const int Most = 5;

        public const string Order = "Stocks you hold come first, then signals with a fact against them, then by symbol. The order isn't a ranking.";
        public const string Unfinished = "Last night's scan hasn't finished. What it finds comes in your next digest.";

        /// <summary>The same, for someone who gets the scanner email</summary>
        public const string UnfinishedEmailed = "Last night's scan hasn't finished. What it finds comes in your scanner email.";

        private const string Prefix = "signal:";
        public static string NewKey(int signalId) => $"{Prefix}{signalId}:new";
        public static string ClosedKey(int signalId, string? outcome) => $"{Prefix}{signalId}:{outcome ?? "closed"}";

        /// <summary>The digest's block; null when there's nothing to say about signals</summary>
        /// <param name="since">The first New York date the digest covers. The first digest to carry signals starts there; later ones go by what was told.</param>
        public static SignalsBlockModel? Block(BriefingSignalFacts? facts, InvestmentsModel investments, BriefingRules rules, DateOnly since,
            IReadOnlyDictionary<string, ToldEvent> told)
        {
            if (facts == null || !rules.Has(BriefingSections.Signals)) return null;
            var first = !told.Keys.Any(k => k.StartsWith(Prefix, StringComparison.Ordinal));
            bool Counts(DateOnly day) => !first || day >= since;
            var signals = facts.Signals.Where(s => !rules.IsMuted(BriefingSections.Signals, s.Line.Symbol)).ToList();

            var closed = signals.Where(s => s.ClosedOn is DateOnly day && Counts(day) && !told.ContainsKey(ClosedKey(s.Line.SignalId, s.Line.Outcome))).ToList();
            // Found and closed since the last digest: told once, as closed
            var made = signals.Where(s => s.ClosedOn == null && Counts(s.FoundOn) && !told.ContainsKey(NewKey(s.Line.SignalId))).ToList();
            if (made.Count + closed.Count == 0 && !facts.Unfinished) return null;

            var held = investments.Holdings.Concat(investments.Other).Where(h => h.Symbol != null && h.Shares > 0).Select(h => h.Symbol!)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            List<BriefingSignalModel> Show(List<BriefingSignalFact> all, Func<BriefingSignalFact, string> text) =>
                [.. all.OrderByDescending(s => held.Contains(s.Line.Symbol)).ThenByDescending(s => s.Line.Disagrees > 0)
                    .ThenBy(s => s.Line.Symbol, StringComparer.Ordinal).ThenBy(s => s.Line.SignalId).Take(Most)
                    .Select(s => new BriefingSignalModel(s.Line.SignalId, s.Line.Symbol, text(s)))];

            return new SignalsBlockModel
            {
                New = Show(made, s => $"{s.Line.Line}. {Record(s.Record)}"),
                MoreNew = Math.Max(0, made.Count - Most),
                Closed = Show(closed, s => $"{s.Line.Symbol} \u00b7 {s.Line.Scanner} \u00b7 {s.Line.StateLine}"
                    + (s.Line.ResultPercent != null && s.MarketChangePercent is decimal spy ? $" (S&P 500 {ScannerWords.Percent(spy)})" : "") + "."),
                MoreClosed = Math.Max(0, closed.Count - Most),
                Note = facts.Unfinished ? Unfinished : null,
                // The ones only counted are told too: they are on the page the count links to
                Keys = [.. made.Select(s => NewKey(s.Line.SignalId)), .. closed.SelectMany(s => new[] { NewKey(s.Line.SignalId), ClosedKey(s.Line.SignalId, s.Line.Outcome) })],
            };
        }

        /// <summary>"This scanner: 31 of 80 closed signals reached the target.": live signals only, with how little a small count says</summary>
        public static string Record(ScanRecordModel? record)
        {
            if (record is not { Closed: > 0 }) return "This scanner: none closed yet.";
            if (record.Closed < SignalMath.TooFewUnder) return $"This scanner: {record.Closed} closed, too few to say.";
            return $"This scanner: {record.Hits} of {record.Closed} closed signals reached the target{(record.Caution is string caution ? $" ({caution})" : "")}.";
        }
    }
}
