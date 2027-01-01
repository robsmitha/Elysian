using System.Text.Json;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Briefings.Queries
{
    /// <summary>
    /// A finished night's scan for the scanner briefing: the person's signals still open, and those found or closed lately.
    /// Null when that day's scan hasn't finished, or scanners aren't on for the site. What was told already is left to the
    /// briefing.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetScanBriefingFactsQuery(DateOnly Day) : IRequest<ScanBriefingFacts?>;

    public class GetScanBriefingFactsQueryHandler(ElysianContext context, ScannerPages pages) : IRequestHandler<GetScanBriefingFactsQuery, ScanBriefingFacts?>
    {
        /// <summary>Longer than a briefing reaches back (<see cref="BriefingScans.MostDaysBack"/>), since a day can be scanned late</summary>
        public const int DaysBack = 10;

        public async Task<ScanBriefingFacts?> Handle(GetScanBriefingFactsQuery request, CancellationToken cancellationToken)
        {
            if (!pages.Available) return null;
            var userId = pages.UserId;
            var run = await context.ScanRuns.AsNoTracking()
                .FirstOrDefaultAsync(r => r.UserId == userId && r.TradingDate == request.Day && r.Timeframe == ScanRuleFormat.Day && r.FinishedAt != null, cancellationToken);
            if (run == null) return null;

            var from = BriefingSchedule.At(request.Day.AddDays(-DaysBack), TimeOnly.MinValue);
            var rows = await context.SignalOutcomes.AsNoTracking().Include(o => o.Signal)
                .Where(o => o.UserId == userId && o.Signal.Source == Signal.Live
                    && (o.State != OutcomeStates.Closed || o.Signal.CreatedAt >= from || o.ClosedAt >= from))
                .OrderByDescending(o => o.Signal.FiredOn).ThenBy(o => o.SignalId).ToListAsync(cancellationToken);

            var ids = rows.Where(o => o.Signal.CreatedAt >= from).Select(o => o.SignalId).ToList();
            // Rules only: the assistant's reading of headlines comes in overnight, and is never mixed with these
            var contexts = (await context.SignalContexts.AsNoTracking()
                    .Where(c => c.UserId == userId && ids.Contains(c.SignalId) && c.By == SignalContext.ByRule && (c.InWindow || c.Stance == Stances.Contradicts))
                    .OrderBy(c => c.SignalContextId).ToListAsync(cancellationToken)).ToLookup(c => c.SignalId);
            var scanners = rows.Count == 0 ? []
                : (await pages.ScannersAsync(cancellationToken, withArchived: true)).Where(s => s.ScannerId != null).ToDictionary(s => s.ScannerId!.Value);

            var lots = (await HoldingLots.ForUserAsync(context, userId, cancellationToken)).Where(l => l.Ticker != null && l.Quantity > 0).ToList();
            var held = lots.GroupBy(l => InvestmentMath.Normalize(l.Ticker!)).ToDictionary(g => g.Key, g => g.First().Name);
            var watching = (await WatchList.ForUserAsync(context, userId, cancellationToken)).GroupBy(w => InvestmentMath.Normalize(w.Symbol))
                .ToDictionary(g => g.Key, g => (string?)g.First().Name);
            var notes = (await context.StockNotes.AsNoTracking().Where(n => n.UserId == userId).Select(n => n.Symbol).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);

            return new ScanBriefingFacts(run.TradingDate, run.Scanners, run.Stocks, run.Skipped, Read<Dictionary<string, int>>(run.SkippedJson) ?? [],
                Read<ScanRegime>(run.RegimeJson), [.. rows.Select(Fact)]);

            ScanSignalFact Fact(SignalOutcome o)
            {
                var s = o.Signal;
                var scanner = scanners.GetValueOrDefault(s.ScannerId);
                return new ScanSignalFact
                {
                    SignalId = s.SignalId,
                    Symbol = s.Symbol,
                    Name = held.GetValueOrDefault(s.Symbol) ?? watching.GetValueOrDefault(s.Symbol),
                    ScannerKey = scanner is { Custom: false } ? scanner.Key : null,
                    Scanner = scanner?.Name ?? "A scanner",
                    Up = s.Direction == ScanRuleFormat.Up,
                    FiredOn = s.FiredOn,
                    FoundLate = s.FoundLate,
                    Held = held.ContainsKey(s.Symbol),
                    Watching = watching.ContainsKey(s.Symbol),
                    HasNote = notes.Contains(s.Symbol),
                    Close = s.CloseAtFire,
                    Trigger = s.TriggerLevel,
                    Wrong = s.InvalidationLevel,
                    Target = s.TargetLevel,
                    ValidBars = s.ValidBars,
                    HorizonBars = s.HorizonBars,
                    State = o.State,
                    Outcome = o.Outcome,
                    Note = o.Note,
                    EntryDate = o.EntryDate,
                    EntryPrice = o.EntryPrice,
                    ExitDate = o.ExitDate,
                    ExitPrice = o.ExitPrice,
                    LastClose = o.LastClose,
                    ClosedOn = o.State == OutcomeStates.Closed && o.ClosedAt is DateTimeOffset at ? MarketTime.NewYorkDate(at) : null,
                    MarketChangePercent = o.SpyChangePercent,
                    Matched = [.. (ScannerPages.Detail(s)?.Conditions ?? []).Select(c => (c.Name, c.Values))],
                    Against = [.. contexts[s.SignalId].Where(c => !c.InWindow).Select(c => c.Line)],
                    Coming = [.. contexts[s.SignalId].Where(c => c.InWindow).OrderBy(c => c.SourceDate).Select(c => c.Line)],
                    Record = scanner?.Record,
                };
            }
        }

        private static T? Read<T>(string? json) where T : class
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                return JsonSerializer.Deserialize<T>(json, ScanService.Json);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
