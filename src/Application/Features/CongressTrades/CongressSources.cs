using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.CongressTrades
{
    /// <summary>
    /// The bookkeeping every public Congress source shares (CongressSourceRun): when it was last read, whether that
    /// worked, and its ETag. Each source fails alone: a failed read keeps the last good data, and the page shows
    /// each source's last good date.
    /// </summary>
    public static class CongressSources
    {
        public const string LegislatorsCurrent = "legislators-current";
        public const string LegislatorsHistorical = "legislators-historical";
        public const string Committees = "committees";
        public const string CommitteeSeats = "committee-seats";
        public const string HouseVotes = "house-votes";
        public const string SenateVotes = "senate-votes";
        public const string Lobbying = "lobbying";

        public static async Task<CongressSourceRun> RunAsync(PlatformContext platform, string source, CancellationToken cancellationToken)
        {
            var run = await platform.CongressSourceRuns.SingleOrDefaultAsync(r => r.Source == source, cancellationToken);
            if (run == null)
            {
                run = new CongressSourceRun { Source = source };
                platform.CongressSourceRuns.Add(run);
            }
            return run;
        }

        /// <summary>Read recently enough that it isn't asked again yet</summary>
        public static bool Fresh(CongressSourceRun run, DateTimeOffset now, TimeSpan every) =>
            run.LastGoodAt is DateTimeOffset good && now - good < every;

        public static void Record(CongressSourceRun run, CongressSourceOutcome outcome, DateTimeOffset now, string? etag = null)
        {
            run.LastTriedAt = now;
            run.Outcome = outcome switch
            {
                CongressSourceOutcome.Ok => "ok",
                CongressSourceOutcome.NotModified => "unchanged",
                CongressSourceOutcome.Refused => "refused",
                _ => "failed",
            };
            if (outcome is CongressSourceOutcome.Ok or CongressSourceOutcome.NotModified)
            {
                run.LastGoodAt = now;
                if (etag != null) run.ETag = etag;
            }
        }

        /// <summary>Each source's last good read, for the page's "as of" dates</summary>
        public static async Task<Dictionary<string, DateTimeOffset?>> AsOfAsync(PlatformContext platform, CancellationToken cancellationToken) =>
            await platform.CongressSourceRuns.AsNoTracking().ToDictionaryAsync(r => r.Source, r => r.LastGoodAt, cancellationToken);
    }
}
