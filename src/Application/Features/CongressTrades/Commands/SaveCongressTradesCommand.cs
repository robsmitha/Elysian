using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.CongressTrades.Commands
{
    /// <summary>
    /// The daily trade save (robsmitha.com docs/congress-trades-plan.md, Phase 1): sweeps the provider's last 3
    /// months of congressional stock trades a week at a time and saves what it finds, within the provider's daily
    /// allowance. Run as a tenant job twice a day; the second run finishes a sweep the first couldn't, and a run
    /// after a finished sweep makes no calls. Trades are never deleted: once saved they're kept, past the provider's
    /// 3 months (the owner's choice, answer 2).
    ///
    /// Only runs for the sites in CongressTrades:Tenants: the provider's key is one person's licence.
    /// </summary>
    /// <returns>What was done, counts only, for the log</returns>
    public record SaveCongressTradesCommand : IRequest<string>;

    public class SaveCongressTradesCommandHandler(ElysianContext context, ICongressTradeSource source,
        IOptions<CongressTradesSettings> settings, IMultiTenantContextAccessor<ElysianTenantInfo> tenants, TimeProvider clock,
        MarketJobPacing pacing, ILogger<SaveCongressTradesCommandHandler> logger) : IRequestHandler<SaveCongressTradesCommand, string>
    {
        public const string NotLicensed = "Skipped: this site isn't covered by the trade data licence";
        public const string UpToDate = "Up to date";

        /// <summary>Between two calls to the provider</summary>
        public static readonly TimeSpan Pause = TimeSpan.FromSeconds(1);

        public async Task<string> Handle(SaveCongressTradesCommand request, CancellationToken cancellationToken)
        {
            var tenant = tenants.MultiTenantContext?.TenantInfo?.Identifier;
            if (tenant == null || !settings.Value.Tenants.Contains(tenant, StringComparer.OrdinalIgnoreCase))
            {
                logger.LogInformation("Congress trades: {Line}", NotLicensed);
                return NotLicensed;
            }

            var now = clock.GetUtcNow();
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            var sync = await context.CongressTradeSyncs.SingleOrDefaultAsync(cancellationToken);
            if (sync == null)
            {
                sync = new CongressTradeSync();
                context.CongressTradeSyncs.Add(sync);
            }
            sync.LastRunAt = now;

            if (sync.BlockedUntil > now)
            {
                sync.LastOutcome = "waiting";
                await context.SaveChangesAsync(cancellationToken);
                return "Waiting: the provider's allowance for the day is used up";
            }

            if (sync.NextWindowEnd == null)
            {
                if (sync.SweepStartedAt is DateTimeOffset started && now - started < TradeSweep.RestartAfter)
                {
                    await context.SaveChangesAsync(cancellationToken);
                    return UpToDate;
                }
                sync.NextWindowEnd = today;
                sync.SweepStartedAt = now;
            }
            if (sync.NextWindowEnd > today) sync.NextWindowEnd = today;
            // What was left belongs to an earlier run, perhaps an earlier day: the first answer says what's left now
            sync.RequestsLeft = null;
            sync.RowsLeft = null;

            var calls = 0;
            var added = 0;
            var seen = 0;
            var weeks = 0;
            var skipped = 0;
            var tooBig = 0;
            string? stopped = null;

            while (sync.NextWindowEnd is DateOnly end && end >= TradeSweep.Oldest(today))
            {
                var (from, to) = TradeSweep.Window(end, today);
                var rows = new List<CongressTradeRow>();
                var weekDone = false;

                for (var page = 0; ; page++)
                {
                    if (calls >= TradeSweep.MaxCallsPerRun
                        || sync.RequestsLeft is int requestsLeft && requestsLeft <= TradeSweep.RequestsReserve
                        || sync.RowsLeft is int rowsLeft && rowsLeft < source.PageSize)
                    {
                        stopped = "partial";
                        break;
                    }
                    if (page > source.MaxPage)
                    {
                        // More than the provider serves for one query: keep what came back and move on
                        tooBig++;
                        weekDone = true;
                        break;
                    }

                    if (calls > 0) await pacing.WaitAsync(Pause, cancellationToken);
                    var result = await source.GetTradesAsync(from, to, page, cancellationToken);
                    calls++;

                    if (result.Outcome == TradeSourceOutcome.Ok)
                    {
                        rows.AddRange(result.Rows);
                        skipped += result.Skipped;
                        sync.RequestsLeft = result.RequestsLeft ?? sync.RequestsLeft;
                        sync.RowsLeft = result.RowsLeft ?? sync.RowsLeft;
                        if (result.Rows.Count + result.Skipped < source.PageSize)
                        {
                            weekDone = true;
                            break;
                        }
                        continue;
                    }

                    if (result.Outcome == TradeSourceOutcome.TooDeep)
                    {
                        tooBig++;
                        weekDone = true;
                        break;
                    }
                    if (result.Outcome == TradeSourceOutcome.RateLimited)
                    {
                        // Bargo's allowance is per day: without a Retry-After, wait for the next UTC day
                        var nextDay = new DateTimeOffset(today.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero).AddMinutes(10);
                        sync.BlockedUntil = result.RetryAfter is TimeSpan wait && wait > TimeSpan.Zero ? now + wait : nextDay;
                        sync.RequestsLeft = null;
                        sync.RowsLeft = null;
                        stopped = "waiting";
                    }
                    else
                    {
                        stopped = result.Outcome == TradeSourceOutcome.Refused ? "refused" : "failed";
                    }
                    break;
                }

                // Even a week cut short is saved: a trade's count only ever goes up, so part of an answer can't undo anything
                var (newRows, againRows) = await SaveAsync(rows, now, cancellationToken);
                added += newRows;
                seen += againRows;
                if (weekDone)
                {
                    weeks++;
                    sync.NextWindowEnd = from.AddDays(-1);
                }
                await context.SaveChangesAsync(cancellationToken);
                if (stopped != null) break;
            }

            if (stopped == null)
            {
                sync.NextWindowEnd = null;
                sync.LastFullSweepAt = now;
                sync.LastOutcome = "done";
            }
            else
            {
                sync.LastOutcome = stopped;
            }
            await context.SaveChangesAsync(cancellationToken);

            var line = $"{added} new, {seen} seen again, {weeks} weeks, {calls} calls"
                + (skipped > 0 ? $", {skipped} rows skipped" : "")
                + (tooBig > 0 ? $", {tooBig} weeks over the provider's cap" : "")
                + (stopped == null ? "; sweep done" : $"; stopped ({stopped}) with {sync.NextWindowEnd:yyyy-MM-dd} next")
                + (sync.RowsLeft is int left ? $"; {left} rows left today" : "")
                + (sync.RequestsLeft is int callsLeft ? $"; {callsLeft} calls left today" : "");
            // Counts and dates only: never a member or a ticker
            logger.LogInformation("Congress trades: {Line}", line);
            return line;
        }

        private async Task<(int Added, int Seen)> SaveAsync(List<CongressTradeRow> rows, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (rows.Count == 0) return (0, 0);
            var counted = TradeSweep.Count(rows);
            var keys = counted.Keys.ToList();
            var existing = await context.CongressTrades.Where(t => keys.Contains(t.Fingerprint))
                .ToDictionaryAsync(t => t.Fingerprint, StringComparer.Ordinal, cancellationToken);

            var added = 0;
            foreach (var (key, (row, count)) in counted)
            {
                if (existing.TryGetValue(key, out var trade))
                {
                    trade.Count = Math.Max(trade.Count, count);
                    trade.LastSeenAt = now;
                    continue;
                }
                context.CongressTrades.Add(new CongressTrade
                {
                    Fingerprint = key,
                    MemberSlug = row.MemberSlug,
                    MemberName = row.MemberName,
                    Chamber = row.Chamber,
                    State = row.State,
                    District = row.District,
                    Ticker = row.Ticker,
                    Asset = row.Asset,
                    Type = row.Type,
                    AmountLow = row.AmountLow,
                    AmountHigh = row.AmountHigh,
                    AmountRange = row.AmountRange,
                    TransactionDate = row.TransactionDate,
                    DisclosureDate = row.DisclosureDate,
                    Count = count,
                    FirstSeenAt = now,
                    LastSeenAt = now,
                });
                added++;
            }
            return (added, counted.Count - added);
        }
    }
}
