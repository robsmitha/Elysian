using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Briefings.Queries
{
    /// <summary>
    /// The person's scanner signals found or closed lately, for a digest (robsmitha.com docs/market-daily-plan.md,
    /// Release 1). Live signals only: a backtest's are never news. What has been told already is left to the digest.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetBriefingSignalsQuery(DateOnly Today) : IRequest<BriefingSignalFacts?>;

    public class GetBriefingSignalsQueryHandler(ElysianContext context, ScannerPages pages) : IRequestHandler<GetBriefingSignalsQuery, BriefingSignalFacts?>
    {
        /// <summary>Longer than a digest reaches back, so a digest that failed for days still tells what it missed</summary>
        public const int DaysBack = 10;

        /// <summary>The job starts looking for a day's bars at 8:30 PM: a scanner turned on after that wasn't on for that night</summary>
        private static readonly TimeOnly ScanStarts = new(20, 30);

        public async Task<BriefingSignalFacts?> Handle(GetBriefingSignalsQuery request, CancellationToken cancellationToken)
        {
            if (!pages.Available) return null;
            var userId = pages.UserId;
            var from = BriefingSchedule.At(request.Today.AddDays(-DaysBack), TimeOnly.MinValue);
            var made = await pages.SignalsAsync(o => o.Signal.CreatedAt >= from, ScannerPages.MostSignals, cancellationToken);
            var closed = await pages.SignalsAsync(o => o.State == OutcomeStates.Closed && o.ClosedAt >= from, ScannerPages.MostSignals, cancellationToken);
            var records = made.Count + closed.Count == 0 ? []
                : (await pages.ScannersAsync(cancellationToken, withArchived: true)).Where(s => s.ScannerId != null).ToDictionary(s => s.ScannerId!.Value, s => s.Record);
            var ids = made.Concat(closed).Select(s => s.SignalId).Distinct().ToList();
            var when = await context.SignalOutcomes.AsNoTracking().Where(o => o.UserId == userId && ids.Contains(o.SignalId))
                .Select(o => new { o.SignalId, o.Signal.CreatedAt, o.ClosedAt, o.SpyChangePercent }).ToDictionaryAsync(o => o.SignalId, cancellationToken);

            var signals = made.Concat(closed).DistinctBy(s => s.SignalId).Select(s =>
            {
                var times = when[s.SignalId];
                return new BriefingSignalFact(s, MarketTime.NewYorkDate(times.CreatedAt),
                    s.State == OutcomeStates.Closed && times.ClosedAt is DateTimeOffset at ? MarketTime.NewYorkDate(at) : null, times.SpyChangePercent,
                    records.GetValueOrDefault(s.ScannerId));
            }).ToList();
            return new BriefingSignalFacts(signals, await UnfinishedAsync(userId, request.Today, cancellationToken));
        }

        /// <summary>Whether the scan of the last market day before today should be done by now, and isn't</summary>
        private async Task<bool> UnfinishedAsync(string userId, DateOnly today, CancellationToken cancellationToken)
        {
            var night = MarketCalendar.PreviousMarketDay(today);
            var started = BriefingSchedule.At(night, ScanStarts);
            var expected = await context.Scanners.AsNoTracking()
                .AnyAsync(s => s.UserId == userId && s.IsOn && s.ArchivedAt == null && (s.TurnedOnAt == null || s.TurnedOnAt < started), cancellationToken);
            return expected && !await context.ScanRuns.AsNoTracking()
                .AnyAsync(r => r.UserId == userId && r.TradingDate >= night && r.FinishedAt != null, cancellationToken);
        }
    }
}
