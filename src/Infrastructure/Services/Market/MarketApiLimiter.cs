using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Services.Market
{
    /// <param name="PerMinute">Under the provider's own limit, for clock drift and however it counts its minute</param>
    /// <param name="JobCeiling">A job only takes calls while fewer than this were made in the last minute, so a page always has room</param>
    /// <param name="LockName">The SQL Server app lock that makes taking calls atomic across instances</param>
    public record ProviderLimit(int PerMinute, int PerSecond, int JobCeiling, string LockName);

    /// <summary>
    /// Each market data provider's rate limit, shared by every instance of the host. The count lives in SQL
    /// (MarketApiCall, one count per provider) because the Function App runs many instances and one's memory isn't
    /// seen by the others. Taking calls is atomic (an app lock per provider on SQL Server), so two instances can't
    /// both take the last one. A 429 from one provider blocks only that provider.
    /// </summary>
    public class MarketApiLimiter(PlatformContext context, TimeProvider clock)
    {
        public static readonly IReadOnlyDictionary<MarketProvider, ProviderLimit> Limits = new Dictionary<MarketProvider, ProviderLimit>
        {
            // Finnhub's free plan: 60 a minute and 30 a second for the whole key. Its lock keeps its old name, so an
            // instance on the previous package and one on this can't both take Finnhub's last call during a deploy.
            [MarketProvider.Finnhub] = new(55, 25, 35, "market-api-calls"),
            // Massive's free plan: 5 a minute. Only the history job calls it, so the job may use all 4.
            [MarketProvider.Massive] = new(4, 1, 4, "market-api-calls:massive"),
            // FRED: 120 a minute
            [MarketProvider.Fred] = new(100, 10, 60, "market-api-calls:fred"),
            // SEC EDGAR: 10 a second for everyone sharing the User-Agent. 5 a second keeps well under it.
            [MarketProvider.Edgar] = new(300, 5, 200, "market-api-calls:edgar"),
        };

        /// <summary>Finnhub's, kept as constants for the code and tests written against them</summary>
        public const int PerMinute = 55;
        public const int PerSecond = 25;
        public const int JobCeiling = 35;

        private static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

        public static string Name(MarketProvider provider) => provider switch
        {
            MarketProvider.Massive => "massive",
            MarketProvider.Fred => "fred",
            MarketProvider.Edgar => "edgar",
            _ => "finnhub",
        };

        /// <summary>Finnhub's: what every caller before providers were counted apart meant</summary>
        public Task<int> TakeAsync(int wanted, MarketCaller caller, CancellationToken cancellationToken) =>
            TakeAsync(MarketProvider.Finnhub, wanted, caller, cancellationToken);

        public Task BlockAsync(TimeSpan retryAfter, CancellationToken cancellationToken) =>
            BlockAsync(MarketProvider.Finnhub, retryAfter, cancellationToken);

        public Task<TimeSpan> TimeUntilRoomAsync(MarketCaller caller, CancellationToken cancellationToken) =>
            TimeUntilRoomAsync(MarketProvider.Finnhub, caller, cancellationToken);

        /// <summary>
        /// Takes up to <paramref name="wanted"/> of <paramref name="provider"/>'s calls and returns how many were
        /// granted (possibly none). The caller makes exactly that many.
        /// </summary>
        public async Task<int> TakeAsync(MarketProvider provider, int wanted, MarketCaller caller, CancellationToken cancellationToken)
        {
            if (wanted <= 0) return 0;
            var limit = Limits[provider];
            var name = Name(provider);
            return await LockedAsync(limit, async now =>
            {
                var since = now - Window;
                var recent = await context.MarketApiCalls.Where(c => c.Provider == name && c.At > since)
                    .Select(c => new { c.At, c.Calls }).ToListAsync(cancellationToken);
                var lastMinute = recent.Sum(c => c.Calls);
                var lastSecond = recent.Where(c => c.At > now.AddSeconds(-1)).Sum(c => c.Calls);

                var room = Math.Min(limit.PerMinute - lastMinute, limit.PerSecond - lastSecond);
                if (caller == MarketCaller.Job)
                {
                    room = Math.Min(room, limit.JobCeiling - lastMinute);
                }
                var granted = Math.Clamp(Math.Min(wanted, room), 0, wanted);
                if (granted > 0)
                {
                    context.MarketApiCalls.Add(new MarketApiCall { Provider = name, At = now, Calls = granted });
                }
                return granted;
            }, cancellationToken);
        }

        /// <summary>
        /// After a 429 (or a provider saying none are left): fills the provider's window so no instance calls it
        /// again until <paramref name="retryAfter"/> has passed.
        /// </summary>
        public Task BlockAsync(MarketProvider provider, TimeSpan retryAfter, CancellationToken cancellationToken)
        {
            var limit = Limits[provider];
            return LockedAsync(limit, now =>
            {
                // A row of a full minute's calls at (now + retryAfter − 1 minute) stops everyone until retryAfter
                var at = now + (retryAfter > Window ? retryAfter - Window : TimeSpan.Zero);
                context.MarketApiCalls.Add(new MarketApiCall { Provider = Name(provider), At = at, Calls = limit.PerMinute });
                return Task.FromResult(0);
            }, cancellationToken);
        }

        /// <summary>How long until <paramref name="caller"/> is likely to be granted one of the provider's calls again</summary>
        public async Task<TimeSpan> TimeUntilRoomAsync(MarketProvider provider, MarketCaller caller, CancellationToken cancellationToken)
        {
            var limits = Limits[provider];
            var name = Name(provider);
            var now = clock.GetUtcNow();
            var since = now - Window;
            var recent = await context.MarketApiCalls.AsNoTracking().Where(c => c.Provider == name && c.At > since)
                .OrderBy(c => c.At).Select(c => new { c.At, c.Calls }).ToListAsync(cancellationToken);

            // The oldest calls leave the window first: wait until enough have left for one more
            var limit = caller == MarketCaller.Job ? limits.JobCeiling : limits.PerMinute;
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

        private async Task<int> LockedAsync(ProviderLimit limit, Func<DateTimeOffset, Task<int>> work, CancellationToken cancellationToken)
        {
            var relational = context.Database.IsRelational();
            await using var transaction = relational ? await context.Database.BeginTransactionAsync(cancellationToken) : null;
            if (context.Database.IsSqlServer())
            {
                await context.Database.ExecuteSqlAsync(
                    $"EXEC sp_getapplock @Resource = {limit.LockName}, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 5000",
                    cancellationToken);
            }

            var now = clock.GetUtcNow();
            var result = await work(now);

            // Rows that can no longer count toward any window, whichever provider's (every window is a minute)
            var expired = now.AddMinutes(-2);
            var old = await context.MarketApiCalls.Where(c => c.At < expired).ToListAsync(cancellationToken);
            context.MarketApiCalls.RemoveRange(old);

            await context.SaveChangesAsync(cancellationToken);
            if (transaction != null) await transaction.CommitAsync(cancellationToken);
            return result;
        }
    }
}
