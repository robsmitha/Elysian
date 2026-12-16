using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.CongressTrades.Commands
{
    /// <summary>
    /// Roll call votes in both chambers (robsmitha.com docs/congress-trades-plan.md, Phase 3), into the shared vote
    /// tables. House votes from Congress.gov, Senate votes from senate.gov, each on its own: one failing keeps the
    /// other and its own saved votes. Reads the current session, and the one before for two weeks after a new
    /// Congress starts. The first runs fill the last 150 days a batch at a time; after that only new votes are read.
    /// </summary>
    public record SaveCongressVotesCommand : IRequest<string>;

    public class SaveCongressVotesCommandHandler(PlatformContext platform, ICongressGov congressGov, ISenateVotes senate,
        TimeProvider clock, MarketJobPacing pacing, ILogger<SaveCongressVotesCommandHandler> logger) : IRequestHandler<SaveCongressVotesCommand, string>
    {
        /// <summary>Votes are read again this often: new ones come in through the day while Congress sits</summary>
        public static readonly TimeSpan Every = TimeSpan.FromHours(3);

        /// <summary>How far back the first runs fill</summary>
        public const int FillDays = 150;

        /// <summary>Per run, so one run stays short; the next carries on</summary>
        public const int HouseCallsPerRun = 150;
        public const int SenateCallsPerRun = 80;

        public static readonly TimeSpan HousePause = TimeSpan.FromMilliseconds(250);

        /// <summary>senate.gov asks nothing, but one a second is polite</summary>
        public static readonly TimeSpan SenatePause = TimeSpan.FromSeconds(1);

        public async Task<string> Handle(SaveCongressVotesCommand request, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            var parts = new List<string>();

            var house = await CongressSources.RunAsync(platform, CongressSources.HouseVotes, cancellationToken);
            if (!CongressSources.Fresh(house, now, Every)) parts.Add("House: " + await HouseAsync(house, today, now, cancellationToken));

            var senateRun = await CongressSources.RunAsync(platform, CongressSources.SenateVotes, cancellationToken);
            if (!CongressSources.Fresh(senateRun, now, Every)) parts.Add("Senate: " + await SenateAsync(senateRun, today, now, cancellationToken));

            // The bills on the hand-kept list, so the page can name them before any vote on them is read
            var listed = 0;
            foreach (var (congress, type, number) in StockTradingBills.All) listed += await CongressBills.EnsureAsync(platform, congressGov, congress, type, number, now, cancellationToken);
            if (listed > 0) parts.Add($"{listed} listed bills looked up");

            var line = parts.Count == 0 ? "Up to date" : string.Join("; ", parts);
            if (parts.Count > 0) logger.LogInformation("Congress votes: {Line}", line);
            return line;
        }

        private async Task<string> HouseAsync(CongressSourceRun run, DateOnly today, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var calls = 0;
            var saved = 0;
            var complete = true;
            var since = today.AddDays(-FillDays);
            foreach (var (congress, session) in CongressCalendar.SessionsToRead(today))
            {
                var list = await congressGov.GetHouseVotesAsync(congress, session, cancellationToken);
                calls++;
                if (list.Outcome != CongressSourceOutcome.Ok)
                {
                    CongressSources.Record(run, list.Outcome, now);
                    await platform.SaveChangesAsync(cancellationToken);
                    return $"{saved} saved, then the list failed ({run.Outcome})";
                }

                var have = (await platform.CongressVotes.Where(v => v.Chamber == "house" && v.Congress == congress && v.Session == session)
                    .Select(v => v.Number).ToListAsync(cancellationToken)).ToHashSet();
                // Newest first, so a run cut short leaves the oldest for later
                foreach (var vote in list.Value!.Where(v => v.Date >= since && !have.Contains(v.Number)).OrderByDescending(v => v.Number))
                {
                    if (calls >= HouseCallsPerRun)
                    {
                        complete = false;
                        break;
                    }
                    await pacing.WaitAsync(HousePause, cancellationToken);
                    var members = await congressGov.GetHouseVoteMembersAsync(congress, session, vote.Number, cancellationToken);
                    calls++;
                    if (members.Outcome != CongressSourceOutcome.Ok)
                    {
                        complete = false;
                        break;
                    }
                    var casts = members.Value!.Casts;
                    platform.CongressVotes.Add(new CongressVote
                    {
                        Chamber = "house",
                        Congress = congress,
                        Session = session,
                        Number = vote.Number,
                        Date = vote.Date,
                        Question = Clip(members.Value.Question ?? "Recorded vote", 300),
                        Result = vote.Result ?? members.Value.Result,
                        BillType = vote.BillType,
                        BillNumber = vote.BillNumber,
                        Yes = casts.Values.Count(c => c == CongressVoteCast.Yes),
                        No = casts.Values.Count(c => c == CongressVoteCast.No),
                        Url = vote.SourceUrl,
                        Casts = [.. casts.Select(c => new CongressVoteCast { Bioguide = c.Key, Cast = c.Value })],
                    });
                    await platform.SaveChangesAsync(cancellationToken);
                    saved++;
                    if (vote.BillType != null && vote.BillNumber is int number)
                    {
                        calls += await CongressBills.EnsureAsync(platform, congressGov, congress, vote.BillType, number, now, cancellationToken);
                    }
                }
                if (!complete) break;
            }

            if (complete) CongressSources.Record(run, CongressSourceOutcome.Ok, now);
            else
            {
                run.LastTriedAt = now;
                run.Outcome = "partial";
            }
            await platform.SaveChangesAsync(cancellationToken);
            return $"{saved} saved in {calls} calls" + (complete ? "" : ", more next run");
        }

        private async Task<string> SenateAsync(CongressSourceRun run, DateOnly today, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var calls = 0;
            var saved = 0;
            var unknown = 0;
            var complete = true;
            var since = today.AddDays(-FillDays);
            var lis = await platform.CongressMembers.AsNoTracking().Where(m => m.Lis != null)
                .ToDictionaryAsync(m => m.Lis!, m => m.Bioguide, StringComparer.Ordinal, cancellationToken);

            foreach (var (congress, session) in CongressCalendar.SessionsToRead(today))
            {
                if (calls > 0) await pacing.WaitAsync(SenatePause, cancellationToken);
                var menu = await senate.GetMenuAsync(congress, session, cancellationToken);
                calls++;
                if (menu.Outcome != CongressSourceOutcome.Ok)
                {
                    CongressSources.Record(run, menu.Outcome, now);
                    await platform.SaveChangesAsync(cancellationToken);
                    return $"{saved} saved, then the list failed ({run.Outcome})";
                }

                var have = (await platform.CongressVotes.Where(v => v.Chamber == "senate" && v.Congress == congress && v.Session == session)
                    .Select(v => v.Number).ToListAsync(cancellationToken)).ToHashSet();
                foreach (var summary in menu.Value!.Where(v => v.Date >= since && !have.Contains(v.Number)).OrderByDescending(v => v.Number))
                {
                    if (calls >= SenateCallsPerRun)
                    {
                        complete = false;
                        break;
                    }
                    await pacing.WaitAsync(SenatePause, cancellationToken);
                    var detail = await senate.GetVoteAsync(congress, session, summary.Number, cancellationToken);
                    calls++;
                    if (detail.Outcome != CongressSourceOutcome.Ok)
                    {
                        complete = false;
                        break;
                    }

                    var vote = detail.Value!;
                    var (billType, billNumber) = vote.BillType != null ? (vote.BillType, vote.BillNumber) : FromIssue(summary.Issue);
                    var casts = new List<CongressVoteCast>();
                    foreach (var (id, cast) in vote.Casts)
                    {
                        // A senator the member data doesn't know yet is counted and left out, never guessed
                        if (lis.TryGetValue(id, out var bioguide)) casts.Add(new CongressVoteCast { Bioguide = bioguide, Cast = cast });
                        else unknown++;
                    }
                    platform.CongressVotes.Add(new CongressVote
                    {
                        Chamber = "senate",
                        Congress = congress,
                        Session = session,
                        Number = summary.Number,
                        Date = vote.Date,
                        Question = Clip(vote.Question ?? summary.Question ?? "Roll call vote", 300),
                        Result = vote.Result ?? summary.Result,
                        Title = (vote.Title ?? summary.Title) is { } title ? Clip(title, 1000) : null,
                        BillType = billType,
                        BillNumber = billNumber,
                        Yes = vote.Yes > 0 || vote.No > 0 ? vote.Yes : summary.Yes,
                        No = vote.Yes > 0 || vote.No > 0 ? vote.No : summary.No,
                        Url = $"https://www.senate.gov/legislative/LIS/roll_call_votes/vote{congress}{session}/vote_{congress}_{session}_{summary.Number:00000}.htm",
                        Casts = casts.DistinctBy(c => c.Bioguide).ToList(),
                    });
                    await platform.SaveChangesAsync(cancellationToken);
                    saved++;
                    if (billType != null && billNumber is int number)
                    {
                        // Congress.gov, not senate.gov: it doesn't count against the Senate's pace
                        await CongressBills.EnsureAsync(platform, congressGov, congress, billType, number, now, cancellationToken);
                    }
                }
                if (!complete) break;
            }

            if (complete) CongressSources.Record(run, CongressSourceOutcome.Ok, now);
            else
            {
                run.LastTriedAt = now;
                run.Outcome = "partial";
            }
            await platform.SaveChangesAsync(cancellationToken);
            return $"{saved} saved in {calls} calls" + (unknown > 0 ? $", {unknown} votes by senators not known yet left out" : "") + (complete ? "" : ", more next run");
        }

        /// <summary>The Senate list's issue, e.g. "H.R. 11270", when the vote's own file named no bill</summary>
        public static (string? Type, int? Number) FromIssue(string? issue)
        {
            var found = BillNumbers.Find(issue);
            return found.Count == 1 ? (found[0].Type, found[0].Number) : (null, null);
        }

        private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
    }

    /// <summary>Bills, fetched once from Congress.gov when a vote or a report first points at them</summary>
    public static class CongressBills
    {
        /// <summary>Saves the bill if it isn't saved yet; returns the calls made (0 or 1)</summary>
        public static async Task<int> EnsureAsync(PlatformContext platform, ICongressGov congressGov, int congress, string type, int number,
            DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (await platform.CongressBills.AnyAsync(b => b.Congress == congress && b.Type == type && b.Number == number, cancellationToken)) return 0;
            if (platform.CongressBills.Local.Any(b => b.Congress == congress && b.Type == type && b.Number == number)) return 0;

            var bill = await congressGov.GetBillAsync(congress, type, number, cancellationToken);
            if (bill.Outcome != CongressSourceOutcome.Ok) return 1;
            var info = bill.Value!;
            var title = info.Found ? (info.Title.Length <= 1000 ? info.Title : info.Title[..1000]) : "";
            platform.CongressBills.Add(new CongressBill
            {
                Congress = congress,
                Type = type,
                Number = number,
                Title = title,
                SponsorBioguide = info.SponsorBioguide,
                IntroducedOn = info.IntroducedOn,
                Found = info.Found,
                FetchedAt = now,
                FamilyKey = info.Found ? Family(congress, title, info.SponsorBioguide) : null,
            });
            await platform.SaveChangesAsync(cancellationToken);
            return 1;
        }

        /// <summary>The same bill under another number: same Congress, same title, same sponsor</summary>
        public static string? Family(int congress, string title, string? sponsor)
        {
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(sponsor)) return null;
            var text = $"{congress}|{sponsor.Trim().ToUpperInvariant()}|{new string(title.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray())}";
            return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..32].ToLowerInvariant();
        }
    }
}
