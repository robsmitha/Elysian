using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Services.Market
{
    /// <summary>
    /// The market data plan's rate limit, shared by every instance of the host: Finnhub's free plan allows 60
    /// calls a minute and 30 a second for the whole key, and answers 429 past that. The count lives in SQL
    /// (MarketApiCall) because the Function App runs many instances and one's memory isn't seen by the others.
    /// Taking calls is atomic (an app lock on SQL Server), so two instances can't both take the last one.
    /// </summary>
    public class MarketApiLimiter(PlatformContext context, TimeProvider clock)
    {
        /// <summary>Under Finnhub's 60, for clock drift and however it counts its minute (rolling or on the clock)</summary>
        public const int PerMinute = 55;

        /// <summary>Under Finnhub's 30 a second</summary>
        public const int PerSecond = 25;

        /// <summary>A job only takes calls while fewer than this were made in the last minute: a page always has 20</summary>
        public const int JobCeiling = 35;

        private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

        /// <summary>
        /// Takes up to <paramref name="wanted"/> calls and returns how many were granted (possibly none). The
        /// caller makes exactly that many.
        /// </summary>
        public async Task<int> TakeAsync(int wanted, MarketCaller caller, CancellationToken cancellationToken)
        {
            if (wanted <= 0) return 0;
            return await LockedAsync(async now =>
            {
                var since = now - Window;
                var recent = await context.MarketApiCalls.Where(c => c.At > since).Select(c => new { c.At, c.Calls }).ToListAsync(cancellationToken);
                var lastMinute = recent.Sum(c => c.Calls);
                var lastSecond = recent.Where(c => c.At > now.AddSeconds(-1)).Sum(c => c.Calls);

                var room = Math.Min(PerMinute - lastMinute, PerSecond - lastSecond);
                if (caller == MarketCaller.Job)
                {
                    room = Math.Min(room, JobCeiling - lastMinute);
                }
                var granted = Math.Clamp(Math.Min(wanted, room), 0, wanted);
                if (granted > 0)
                {
                    context.MarketApiCalls.Add(new MarketApiCall { At = now, Calls = granted });
                }
                return granted;
            }, cancellationToken);
        }

        /// <summary>
        /// After a 429 (or Finnhub saying none are left): fills the window so no instance calls again until
        /// <paramref name="retryAfter"/> has passed.
        /// </summary>
        public Task BlockAsync(TimeSpan retryAfter, CancellationToken cancellationToken) =>
            LockedAsync(now =>
            {
                // A row of a full minute's calls at (now + retryAfter − 1 minute) stops everyone until retryAfter
                var at = now + (retryAfter > Window ? retryAfter - Window : TimeSpan.Zero);
                context.MarketApiCalls.Add(new MarketApiCall { At = at, Calls = PerMinute });
                return Task.FromResult(0);
            }, cancellationToken);

        /// <summary>How long until <paramref name="caller"/> is likely to be granted a call again</summary>
        public async Task<TimeSpan> TimeUntilRoomAsync(MarketCaller caller, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var since = now - Window;
            var recent = await context.MarketApiCalls.AsNoTracking().Where(c => c.At > since)
                .OrderBy(c => c.At).Select(c => new { c.At, c.Calls }).ToListAsync(cancellationToken);

            // The oldest calls leave the window first: wait until enough have left for one more
            var limit = caller == MarketCaller.Job ? JobCeiling : PerMinute;
            var counted = recent.Sum(c => c.Calls);
            foreach (var call in recent)
            {
                if (counted < limit) break;
                counted -= call.Calls;
                if (counted < limit)
                {
                    var wait = call.At + Window - now;
                    return wait < TimeSpan.FromSeconds(1) ? TimeSpan.FromSeconds(1) : wait;
                }
            }
            return TimeSpan.FromSeconds(1);
        }

        private async Task<int> LockedAsync(Func<DateTimeOffset, Task<int>> work, CancellationToken cancellationToken)
        {
            var relational = context.Database.IsRelational();
            await using var transaction = relational ? await context.Database.BeginTransactionAsync(cancellationToken) : null;
            if (context.Database.IsSqlServer())
            {
                await context.Database.ExecuteSqlRawAsync(
                    "EXEC sp_getapplock @Resource = 'market-api-calls', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000",
                    cancellationToken);
            }

            var now = clock.GetUtcNow();
            var result = await work(now);

            // Rows that can no longer count toward any window
            var expired = now.AddMinutes(-2);
            var old = await context.MarketApiCalls.Where(c => c.At < expired).ToListAsync(cancellationToken);
            context.MarketApiCalls.RemoveRange(old);

            await context.SaveChangesAsync(cancellationToken);
            if (transaction != null) await transaction.CommitAsync(cancellationToken);
            return result;
        }
    }
}
