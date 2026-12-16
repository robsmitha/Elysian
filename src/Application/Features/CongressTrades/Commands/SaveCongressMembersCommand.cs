using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.CongressTrades.Commands
{
    /// <summary>
    /// Members of Congress and who is who in the trades (robsmitha.com docs/congress-trades-plan.md, Phase 2). Run
    /// as a tenant job twice a day, after each trade run:
    /// - Reads the congress-legislators data into the shared member tables: the current members once a day, and
    ///   those who left since 2024 once a week, each only when its file changed.
    /// - Matches each name in the site's trades to a member, unless the person already chose. Exactly one member
    ///   fitting is a match; anything else waits for the person.
    /// </summary>
    /// <returns>What was done, counts only, for the log</returns>
    public record SaveCongressMembersCommand : IRequest<string>;

    public class SaveCongressMembersCommandHandler(ElysianContext context, PlatformContext platform, ILegislatorsSource legislators,
        TimeProvider clock, ILogger<SaveCongressMembersCommandHandler> logger) : IRequestHandler<SaveCongressMembersCommand, string>
    {
        public static readonly TimeSpan CurrentEvery = TimeSpan.FromHours(20);
        public static readonly TimeSpan HistoricalEvery = TimeSpan.FromDays(6.5);

        /// <summary>Members who left before this can't be in the trades the provider serves</summary>
        public static readonly DateOnly LeftSince = new(2024, 1, 1);

        public async Task<string> Handle(SaveCongressMembersCommand request, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var parts = new List<string>();
            parts.Add(await RefreshAsync(now, cancellationToken));
            parts.Add(await MatchAsync(now, cancellationToken));
            var line = string.Join("; ", parts.Where(p => p.Length > 0));
            logger.LogInformation("Congress members: {Line}", line);
            return line;
        }

        private async Task<string> RefreshAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var parts = new List<string>();

            // Those who left first, then those serving, so someone who just left or just arrived ends up right
            var historical = await CongressSources.RunAsync(platform, CongressSources.LegislatorsHistorical, cancellationToken);
            if (!CongressSources.Fresh(historical, now, HistoricalEvery))
            {
                var result = await legislators.GetHistoricalAsync(LeftSince, historical.ETag, cancellationToken);
                if (result.Outcome == CongressSourceOutcome.Ok) parts.Add($"{await SaveAsync(result.Value!, current: false, now, cancellationToken)} former members read");
                else if (result.Outcome != CongressSourceOutcome.NotModified) parts.Add("former members failed");
                CongressSources.Record(historical, result.Outcome, now, result.ETag);
                await platform.SaveChangesAsync(cancellationToken);
            }

            var current = await CongressSources.RunAsync(platform, CongressSources.LegislatorsCurrent, cancellationToken);
            if (!CongressSources.Fresh(current, now, CurrentEvery))
            {
                var result = await legislators.GetCurrentAsync(current.ETag, cancellationToken);
                if (result.Outcome == CongressSourceOutcome.Ok)
                {
                    var serving = result.Value!.Select(l => l.Bioguide).ToHashSet(StringComparer.Ordinal);
                    parts.Add($"{await SaveAsync(result.Value!, current: true, now, cancellationToken)} members read");
                    // Whoever isn't in the current file has left
                    foreach (var gone in await platform.CongressMembers.Where(m => m.Current).ToListAsync(cancellationToken))
                    {
                        if (!serving.Contains(gone.Bioguide)) gone.Current = false;
                    }
                }
                else if (result.Outcome != CongressSourceOutcome.NotModified) parts.Add("members failed");
                CongressSources.Record(current, result.Outcome, now, result.ETag);
                await platform.SaveChangesAsync(cancellationToken);
            }
            return string.Join(", ", parts);
        }

        /// <summary>Adds or updates each member and replaces their terms with the file's</summary>
        private async Task<int> SaveAsync(IReadOnlyList<Legislator> people, bool current, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var ids = people.Select(p => p.Bioguide).ToList();
            var existing = await platform.CongressMembers.Include(m => m.Terms).Where(m => ids.Contains(m.Bioguide))
                .ToDictionaryAsync(m => m.Bioguide, StringComparer.Ordinal, cancellationToken);
            foreach (var person in people.DistinctBy(p => p.Bioguide))
            {
                if (!existing.TryGetValue(person.Bioguide, out var member))
                {
                    member = new CongressMember { Bioguide = person.Bioguide };
                    platform.CongressMembers.Add(member);
                }
                member.Lis = person.Lis;
                member.FirstName = Clip(person.FirstName, 100);
                member.LastName = Clip(person.LastName, 100);
                member.Nickname = person.Nickname == null ? null : Clip(person.Nickname, 100);
                member.Suffix = person.Suffix == null ? null : Clip(person.Suffix, 20);
                member.OfficialName = Clip(person.OfficialName, 200);
                member.Current = current;
                member.SeenAt = now;

                var terms = person.Terms.Select(t => new CongressMemberTerm
                {
                    Bioguide = person.Bioguide,
                    Chamber = t.Chamber,
                    State = t.State,
                    District = t.District,
                    Party = t.Party == null ? null : Clip(t.Party, 40),
                    Start = t.Start,
                    End = t.End,
                }).ToList();
                var same = member.Terms.Count == terms.Count && member.Terms.OrderBy(t => t.Start).Zip(terms.OrderBy(t => t.Start))
                    .All(p => (p.First.Chamber, p.First.State, p.First.District, p.First.Party, p.First.Start, p.First.End)
                        == (p.Second.Chamber, p.Second.State, p.Second.District, p.Second.Party, p.Second.Start, p.Second.End));
                if (!same)
                {
                    platform.CongressMemberTerms.RemoveRange(member.Terms);
                    member.Terms = terms;
                }
            }
            return people.Count;
        }

        private async Task<string> MatchAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var trades = await context.CongressTrades
                .Select(t => new { t.CongressTradeId, t.MemberSlug, t.MemberName, t.Chamber, t.State, t.District, t.TransactionDate, t.Bioguide })
                .ToListAsync(cancellationToken);
            if (trades.Count == 0) return "";

            var members = await platform.CongressMembers.AsNoTracking().Include(m => m.Terms).ToListAsync(cancellationToken);
            if (members.Count == 0) return "no members to match against yet";

            var matches = await context.CongressMemberMatches.ToDictionaryAsync(m => m.MemberSlug, StringComparer.Ordinal, cancellationToken);
            int matched = 0, review = 0, chosen = 0;
            foreach (var slug in trades.GroupBy(t => t.MemberSlug, StringComparer.Ordinal))
            {
                if (!matches.TryGetValue(slug.Key, out var match))
                {
                    match = new CongressMemberMatch { MemberSlug = slug.Key };
                    context.CongressMemberMatches.Add(match);
                    matches[slug.Key] = match;
                }
                if (match.Source == CongressMemberMatch.User)
                {
                    // The person's choice stands, whatever the data says now
                    chosen++;
                    continue;
                }

                // Each seat and chamber the slug traded from, at its latest trade there
                var appearances = slug.GroupBy(t => (t.Chamber, t.State, t.District))
                    .Select(g => g.OrderByDescending(t => t.TransactionDate).First())
                    .Select(t => new MemberMatching.Appearance(t.MemberName, t.Chamber, t.State, t.District, t.TransactionDate))
                    .ToList();
                var (bioguide, candidates) = MemberMatching.Match(appearances, members);
                var status = bioguide != null ? CongressMemberMatch.Matched : CongressMemberMatch.NeedsReview;
                var candidateText = candidates.Count == 0 ? null : string.Join(',', candidates);
                if (match.Bioguide != bioguide || match.Status != status || match.Candidates != candidateText)
                {
                    match.Bioguide = bioguide;
                    match.Status = status;
                    match.Source = CongressMemberMatch.Auto;
                    match.Candidates = candidateText;
                    match.UpdatedAt = now;
                }
                if (bioguide != null) matched++; else review++;
            }

            await ApplyAsync(context, matches, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            return $"{matched} names matched, {review} waiting, {chosen} chosen by hand";
        }

        /// <summary>Puts each slug's match on its trades: a bioguide only when matched</summary>
        public static async Task ApplyAsync(ElysianContext context, IReadOnlyDictionary<string, CongressMemberMatch> matches, CancellationToken cancellationToken)
        {
            var trades = await context.CongressTrades.ToListAsync(cancellationToken);
            foreach (var trade in trades)
            {
                var bioguide = matches.TryGetValue(trade.MemberSlug, out var match) && match.Status == CongressMemberMatch.Matched ? match.Bioguide : null;
                if (trade.Bioguide == bioguide) continue;
                trade.Bioguide = bioguide;
                trade.RelatedAt = null;
            }
        }

        private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
    }
}
