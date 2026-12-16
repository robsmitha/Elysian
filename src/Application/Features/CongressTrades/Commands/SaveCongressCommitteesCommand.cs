using System.Globalization;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.CongressTrades.Commands
{
    /// <summary>
    /// Committees and who sits on them (robsmitha.com docs/congress-trades-plan.md, Phase 4). The source has only
    /// today's seats, so reading it every day is what gives them dates: a seat opens the first day it's seen and
    /// closes on the last day it was seen once it's gone. Nothing is known before the first reading.
    ///
    /// A new Congress (January 3 of an odd year) brings new committees, posted days or weeks later. From that day
    /// every open seat is closed on the last day of the old Congress, and the file is set aside until it changes, so
    /// the old Congress's seats are never taken for the new one's.
    /// </summary>
    public record SaveCongressCommitteesCommand : IRequest<string>;

    public class SaveCongressCommitteesCommandHandler(PlatformContext platform, ILegislatorsSource legislators, TimeProvider clock,
        ILogger<SaveCongressCommitteesCommandHandler> logger) : IRequestHandler<SaveCongressCommitteesCommand, string>
    {
        public static readonly TimeSpan Every = TimeSpan.FromHours(20);

        public async Task<string> Handle(SaveCongressCommitteesCommand request, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            var parts = new List<string>();

            var committeesRun = await CongressSources.RunAsync(platform, CongressSources.Committees, cancellationToken);
            if (!CongressSources.Fresh(committeesRun, now, Every))
            {
                var result = await legislators.GetCommitteesAsync(committeesRun.ETag, cancellationToken);
                if (result.Outcome == CongressSourceOutcome.Ok)
                {
                    var saved = await platform.CongressCommittees.ToDictionaryAsync(c => c.ThomasId, StringComparer.Ordinal, cancellationToken);
                    foreach (var c in result.Value!.DistinctBy(c => c.ThomasId))
                    {
                        if (!saved.TryGetValue(c.ThomasId, out var committee))
                        {
                            committee = new CongressCommittee { ThomasId = c.ThomasId };
                            platform.CongressCommittees.Add(committee);
                        }
                        committee.Name = Clip(c.Name, 300);
                        committee.Chamber = c.Chamber;
                        committee.ParentId = c.ParentId;
                        committee.Url = c.Url is { } url && Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == Uri.UriSchemeHttps ? Clip(u.AbsoluteUri, 300) : null;
                    }
                    parts.Add($"{result.Value!.Count} committees");
                }
                CongressSources.Record(committeesRun, result.Outcome, now, result.ETag);
                await platform.SaveChangesAsync(cancellationToken);
            }

            var seatsRun = await CongressSources.RunAsync(platform, CongressSources.CommitteeSeats, cancellationToken);
            if (!CongressSources.Fresh(seatsRun, now, Every))
            {
                parts.Add(await SeatsAsync(seatsRun, today, now, cancellationToken));
                await platform.SaveChangesAsync(cancellationToken);
            }

            var line = parts.Count == 0 ? "Up to date" : string.Join("; ", parts);
            if (parts.Count > 0) logger.LogInformation("Congress committees: {Line}", line);
            return line;
        }

        /// <summary>The seats step. The run's cursor is "{last day read}|{Congress}|{ETag when that Congress began}".</summary>
        private async Task<string> SeatsAsync(CongressSourceRun run, DateOnly today, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var congress = CongressCalendar.For(today).Congress;
            var (lastRead, cursorCongress, startEtag) = ReadCursor(run.Cursor);

            if (cursorCongress is int previous && previous < congress)
            {
                // A new Congress: the old one's seats end the day before it began
                var ended = CongressCalendar.Starts(congress).AddDays(-1);
                foreach (var open in await platform.CongressCommitteeSeats.Where(s => s.LastSeen == null).ToListAsync(cancellationToken))
                {
                    open.LastSeen = lastRead is DateOnly read && read < ended ? read : ended;
                }
                startEtag = run.ETag ?? "";
                run.Cursor = WriteCursor(lastRead, congress, startEtag);
            }

            var result = await legislators.GetCommitteeMembershipAsync(run.ETag, cancellationToken);
            if (result.Outcome == CongressSourceOutcome.NotModified)
            {
                CongressSources.Record(run, result.Outcome, now);
                if (startEtag is { Length: > 0 })
                {
                    // Still the old Congress's file: its seats were closed when the new Congress began
                    run.Cursor = WriteCursor(lastRead, congress, startEtag);
                    return $"seats for the {congress}th Congress not posted yet";
                }
                // Unchanged: the open seats are still there today
                run.Cursor = WriteCursor(today, congress, startEtag);
                return "seats unchanged";
            }
            if (result.Outcome != CongressSourceOutcome.Ok)
            {
                CongressSources.Record(run, result.Outcome, now);
                return "seats failed";
            }
            if (startEtag is { Length: > 0 } && result.ETag == startEtag)
            {
                CongressSources.Record(run, CongressSourceOutcome.NotModified, now);
                return $"seats for the {congress}th Congress not posted yet";
            }

            // Changed since the new Congress began (or it's an ordinary day): these are this Congress's seats
            var seen = result.Value!.Select(s => (s.ThomasId, s.Bioguide)).ToHashSet();
            var open2 = await platform.CongressCommitteeSeats.Where(s => s.LastSeen == null).ToListAsync(cancellationToken);
            var closed = 0;
            foreach (var seat in open2)
            {
                if (seen.Contains((seat.ThomasId, seat.Bioguide)) && seat.Congress == congress) continue;
                seat.LastSeen = lastRead is DateOnly read && read < today ? read : today.AddDays(-1);
                closed++;
            }
            var stillOpen = open2.Where(s => s.LastSeen == null).Select(s => (s.ThomasId, s.Bioguide)).ToHashSet();
            var opened = 0;
            foreach (var s in result.Value!.DistinctBy(s => (s.ThomasId, s.Bioguide)))
            {
                if (stillOpen.Contains((s.ThomasId, s.Bioguide))) continue;
                platform.CongressCommitteeSeats.Add(new CongressCommitteeSeat
                {
                    ThomasId = s.ThomasId,
                    Bioguide = s.Bioguide,
                    Title = s.Title == null ? null : Clip(s.Title, 100),
                    Rank = s.Rank,
                    Congress = congress,
                    FirstSeen = today,
                });
                opened++;
            }
            CongressSources.Record(run, CongressSourceOutcome.Ok, now, result.ETag);
            run.Cursor = WriteCursor(today, congress, "");
            return $"{seen.Count} seats, {opened} opened, {closed} closed";
        }

        public static (DateOnly? LastRead, int? Congress, string StartEtag) ReadCursor(string? cursor)
        {
            var parts = (cursor ?? "").Split('|');
            DateOnly? last = parts.Length > 0 && DateOnly.TryParseExact(parts[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;
            int? congress = parts.Length > 1 && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var c) ? c : null;
            return (last, congress, parts.Length > 2 ? parts[2] : "");
        }

        public static string WriteCursor(DateOnly? lastRead, int congress, string startEtag)
        {
            var cursor = $"{lastRead:yyyy-MM-dd}|{congress}|{startEtag}";
            return cursor.Length <= 200 ? cursor : cursor[..200];
        }

        private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
    }
}
