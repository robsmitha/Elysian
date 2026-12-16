using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.CongressTrades.Commands
{
    /// <summary>
    /// Works out what ties each trade to its member's record (robsmitha.com docs/congress-trades-plan.md, "Rules for
    /// linking"), and saves it with the trade so the pages only read:
    /// 1. The company's approved lobbying report for a quarter near the trade names a bill (its number fits its
    ///    title, or a bill that's the same bill under another number) and the member voted on that bill.
    /// 2. On the trade date the member sat on a committee that covers the company's industry (CommitteeCoverage).
    /// 3. A trade within 30 days of the vote is noted on a rule 1 link; it's never a link by itself.
    /// Facts and dates only. A trade whose checks couldn't all be made says which and why ("notChecked"), which is
    /// never shown like "none" (everything checked, nothing found).
    /// </summary>
    public record SaveTradeLinksCommand : IRequest<string>;

    public class SaveTradeLinksCommandHandler(ElysianContext context, PlatformContext platform, IMarketData market, TimeProvider clock,
        ILogger<SaveTradeLinksCommandHandler> logger) : IRequestHandler<SaveTradeLinksCommand, string>
    {
        /// <summary>A lobbying quarter counts for a trade when it overlaps this many days either side of it</summary>
        public const int QuarterWindowDays = 90;

        /// <summary>Within this many days, the trade's distance from the vote is noted</summary>
        public const int NearVoteDays = 30;

        /// <summary>A vote further than this from the trade isn't used for a link</summary>
        public const int FarthestVoteDays = 365;

        public const int CommitteeRankBase = 100_000;

        public async Task<string> Handle(SaveTradeLinksCommand request, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            var trades = await context.CongressTrades.Include(t => t.Links).ToListAsync(cancellationToken);
            if (trades.Count == 0) return "No trades";

            var data = await LoadAsync(trades, today, cancellationToken);
            int links = 0, none = 0, unchecked_ = 0;
            foreach (var trade in trades)
            {
                var (found, reasons) = Work(trade, data, today);
                context.CongressTradeLinks.RemoveRange(trade.Links);
                trade.Links = found;
                trade.RelatedState = found.Count > 0 ? "links" : reasons.Count > 0 ? "notChecked" : "none";
                trade.RelatedReason = found.Count == 0 && reasons.Count > 0 ? Clip(string.Join("; ", reasons.Distinct()), 300) : null;
                trade.RelatedAt = now;
                if (found.Count > 0) links++; else if (reasons.Count > 0) unchecked_++; else none++;
            }
            await context.SaveChangesAsync(cancellationToken);

            var line = $"{links} trades with links, {none} with none found, {unchecked_} not fully checked";
            logger.LogInformation("Trade links: {Line}", line);
            return line;
        }

        /// <summary>Everything the rules read, loaded once</summary>
        public sealed class LinkData
        {
            public Dictionary<string, List<LobbyingClientMatch>> Clients { get; init; } = [];
            public Dictionary<string, List<LobbyingReport>> ReportsByKey { get; init; } = [];
            public HashSet<(string Key, int Year, string Period)> Fetched { get; init; } = [];
            public Dictionary<(int Congress, string Type, int Number), CongressBill> Bills { get; init; } = [];
            public Dictionary<string, List<CongressBill>> Families { get; init; } = [];
            public Dictionary<(int Congress, string Type, int Number), List<CongressVote>> VotesByBill { get; init; } = [];
            public Dictionary<(int VoteId, string Bioguide), string> Casts { get; init; } = [];
            public bool HouseVotesLoaded { get; init; }
            public bool SenateVotesLoaded { get; init; }
            public Dictionary<string, string?> Industries { get; init; } = [];
            public HashSet<string> IndustryWaiting { get; init; } = [];
            public Dictionary<string, List<CongressCommitteeSeat>> Seats { get; init; } = [];
            public Dictionary<string, CongressCommittee> Committees { get; init; } = [];
            public DateOnly? SeatsSince { get; init; }
        }

        private async Task<LinkData> LoadAsync(List<CongressTrade> trades, DateOnly today, CancellationToken cancellationToken)
        {
            var clients = (await context.LobbyingClientMatches.AsNoTracking().ToListAsync(cancellationToken))
                .GroupBy(m => m.Ticker).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var keys = clients.Values.SelectMany(c => c).Where(c => c.Status == LobbyingClientMatch.Approved && c.ClientKey != "")
                .Select(c => c.ClientKey).Distinct().ToList();

            var reports = await platform.LobbyingReports.AsNoTracking().Include(r => r.Bills).Where(r => keys.Contains(r.ClientKey)).ToListAsync(cancellationToken);
            var fetched = await platform.LobbyingFetches.AsNoTracking().Where(f => keys.Contains(f.ClientKey))
                .Select(f => new { f.ClientKey, f.Year, f.Period }).ToListAsync(cancellationToken);

            var named = reports.SelectMany(r => r.Bills).Select(b => new { b.Congress, b.Type, b.Number }).Distinct().ToList();
            var congresses = named.Select(n => n.Congress).Distinct().ToList();
            var candidateBills = await platform.CongressBills.AsNoTracking().Where(b => congresses.Contains(b.Congress)).ToListAsync(cancellationToken);
            var bills = candidateBills.ToDictionary(b => (b.Congress, b.Type, b.Number));
            var families = candidateBills.Where(b => b.FamilyKey != null).GroupBy(b => b.FamilyKey!).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);

            var members = trades.Where(t => t.Bioguide != null).Select(t => t.Bioguide!).Distinct().ToList();
            var votes = await platform.CongressVotes.AsNoTracking().Where(v => v.BillType != null && congresses.Contains(v.Congress)).ToListAsync(cancellationToken);
            var voteIds = votes.Select(v => v.CongressVoteId).ToList();
            var casts = await platform.CongressVoteCasts.AsNoTracking().Where(c => voteIds.Contains(c.CongressVoteId) && members.Contains(c.Bioguide))
                .ToListAsync(cancellationToken);

            var runs = await CongressSources.AsOfAsync(platform, cancellationToken);
            var seats = await platform.CongressCommitteeSeats.AsNoTracking().Where(s => members.Contains(s.Bioguide)).ToListAsync(cancellationToken);
            var seatsSince = await platform.CongressCommitteeSeats.AsNoTracking().OrderBy(s => s.FirstSeen).Select(s => (DateOnly?)s.FirstSeen).FirstOrDefaultAsync(cancellationToken);

            // Industries only for trades whose member is known: the rest can't be linked anyway
            var tickers = trades.Where(t => t.Bioguide != null).Select(t => t.Ticker).Distinct().ToList();
            var profiles = tickers.Count == 0 ? null : await market.GetProfilesAsync(tickers, MarketCaller.Job, cancellationToken);

            return new LinkData
            {
                Clients = clients,
                ReportsByKey = reports.GroupBy(r => r.ClientKey).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal),
                Fetched = fetched.Select(f => (f.ClientKey, f.Year, f.Period)).ToHashSet(),
                Bills = bills,
                Families = families,
                VotesByBill = votes.GroupBy(v => (v.Congress, v.BillType!, v.BillNumber!.Value)).ToDictionary(g => g.Key, g => g.ToList()),
                Casts = casts.ToDictionary(c => (c.CongressVoteId, c.Bioguide), c => c.Cast),
                HouseVotesLoaded = runs.TryGetValue(CongressSources.HouseVotes, out var house) && house != null,
                SenateVotesLoaded = runs.TryGetValue(CongressSources.SenateVotes, out var senate) && senate != null,
                Industries = profiles?.Values.ToDictionary(p => p.Key, p => p.Value.Industry, StringComparer.Ordinal) ?? [],
                IndustryWaiting = profiles?.Waiting.ToHashSet(StringComparer.Ordinal) ?? [],
                Seats = seats.GroupBy(s => s.Bioguide).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal),
                Committees = await platform.CongressCommittees.AsNoTracking().ToDictionaryAsync(c => c.ThomasId, StringComparer.Ordinal, cancellationToken),
                SeatsSince = seatsSince,
            };
        }

        /// <summary>One trade's links, and why any check couldn't be made</summary>
        public static (List<CongressTradeLink> Links, List<string> Reasons) Work(CongressTrade trade, LinkData data, DateOnly today)
        {
            var links = new List<CongressTradeLink>();
            var reasons = new List<string>();
            if (trade.Bioguide is not string member)
            {
                reasons.Add("member not matched yet");
                return (links, reasons);
            }

            Lobbying(trade, member, data, today, links, reasons);
            Committees(trade, member, data, today, links, reasons);
            links = [.. links.OrderBy(l => l.Rank)];
            return (links, reasons);
        }

        private static void Lobbying(CongressTrade trade, string member, LinkData data, DateOnly today, List<CongressTradeLink> links, List<string> reasons)
        {
            var clients = data.Clients.TryGetValue(trade.Ticker, out var rows) ? rows : [];
            var approved = clients.Where(c => c.Status == LobbyingClientMatch.Approved && c.ClientKey != "").Select(c => c.ClientKey).Distinct().ToList();
            if (approved.Count == 0)
            {
                // Waiting for a decision, or never looked up: not checked. Every suggestion rejected, or none found: nothing to check.
                if (clients.Count == 0 || clients.Any(c => c.Status == LobbyingClientMatch.Suggested && c.ClientKey != "")) reasons.Add("company not mapped to a lobbying client yet");
                return;
            }
            var votesLoaded = trade.Chamber == "senate" ? data.SenateVotesLoaded : data.HouseVotesLoaded;
            if (!votesLoaded)
            {
                reasons.Add("votes not loaded yet");
                return;
            }

            var quarters = SaveLobbyingCommandHandler.Quarters(trade.TransactionDate.AddDays(-QuarterWindowDays), today)
                .Where(q => q.Ends >= trade.TransactionDate.AddDays(-QuarterWindowDays) && q.Ends.AddMonths(-3) <= trade.TransactionDate.AddDays(QuarterWindowDays))
                .ToList();
            var missing = quarters.Where(q => approved.Any(k => !data.Fetched.Contains((k, q.Year, q.Period))))
                .Select(q => SaveLobbyingCommandHandler.QuarterLabel(q.Year, q.Period)).ToList();
            if (missing.Count > 0) reasons.Add($"lobbying not loaded for {string.Join(", ", missing)}");

            var best = new Dictionary<(int, string, int), CongressTradeLink>();
            foreach (var key in approved)
            {
                foreach (var report in data.ReportsByKey.TryGetValue(key, out var reports) ? reports : [])
                {
                    if (!quarters.Any(q => q.Year == report.Year && q.Period == report.Period)) continue;
                    foreach (var named in report.Bills.Where(b => b.Check == LobbyingReportBill.Matches))
                    {
                        var (vote, votedBill) = NearestVote(named, member, trade.TransactionDate, data);
                        if (vote == null) continue;
                        var days = trade.TransactionDate.DayNumber - vote.Date.DayNumber;
                        var billKey = (named.Congress, named.Type, named.Number);
                        var label = BillNumbers.Label(named.Type, named.Number);
                        var link = new CongressTradeLink
                        {
                            Kind = CongressTradeLink.Lobbying,
                            Rank = report.BillsNamed * 10 + (Math.Abs(days) <= NearVoteDays ? 0 : 5),
                            Basis = Clip($"{report.ClientName}'s {SaveLobbyingCommandHandler.QuarterLabel(report.Year, report.Period)} lobbying report names {label} among {report.BillsNamed} {(report.BillsNamed == 1 ? "bill" : "bills")}", 500),
                            BillCongress = named.Congress,
                            BillType = named.Type,
                            BillNumber = named.Number,
                            FilingUuid = report.FilingUuid,
                            BillsInReport = report.BillsNamed,
                            CongressVoteId = vote.CongressVoteId,
                            Cast = data.Casts[(vote.CongressVoteId, member)],
                            DaysFromVote = Math.Abs(days) <= NearVoteDays ? days : null,
                            Note = votedBill != billKey
                                ? Clip($"The report names {label}; the vote was on {BillNumbers.Label(votedBill.Type, votedBill.Number)}, the same bill under another number", 300)
                                : null,
                        };
                        // One link per bill: the report naming the fewest bills
                        if (!best.TryGetValue(billKey, out var kept) || kept.BillsInReport > link.BillsInReport) best[billKey] = link;
                    }
                }
            }
            links.AddRange(best.Values);
        }

        /// <summary>The member's vote on the bill (or the same bill under another number) nearest the trade date, within a year</summary>
        private static (CongressVote? Vote, (int Congress, string Type, int Number) Bill) NearestVote(LobbyingReportBill named, string member,
            DateOnly traded, LinkData data)
        {
            var key = (named.Congress, named.Type, named.Number);
            var family = data.Bills.TryGetValue(key, out var bill) && bill.FamilyKey != null && data.Families.TryGetValue(bill.FamilyKey, out var members)
                ? members.Select(b => (b.Congress, b.Type, b.Number)).ToList()
                : [key];
            if (!family.Contains(key)) family.Add(key);

            CongressVote? nearest = null;
            var nearestBill = key;
            foreach (var each in family)
            {
                foreach (var vote in data.VotesByBill.TryGetValue(each, out var votes) ? votes : [])
                {
                    if (!data.Casts.ContainsKey((vote.CongressVoteId, member))) continue;
                    var distance = Math.Abs(traded.DayNumber - vote.Date.DayNumber);
                    if (distance > FarthestVoteDays) continue;
                    // The named bill's own vote wins a tie
                    if (nearest == null || distance < Math.Abs(traded.DayNumber - nearest.Date.DayNumber)
                        || distance == Math.Abs(traded.DayNumber - nearest.Date.DayNumber) && each == key && nearestBill != key)
                    {
                        nearest = vote;
                        nearestBill = each;
                    }
                }
            }
            return (nearest, nearestBill);
        }

        private static void Committees(CongressTrade trade, string member, LinkData data, DateOnly today, List<CongressTradeLink> links, List<string> reasons)
        {
            if (!data.Industries.TryGetValue(trade.Ticker, out var industry))
            {
                if (data.IndustryWaiting.Contains(trade.Ticker)) reasons.Add("company's industry not known yet");
                // No profile at all (a fund, or a symbol the market data doesn't know): no industry to check
                return;
            }
            var covering = CommitteeCoverage.For(industry);
            if (covering.Count == 0) return;

            if (data.SeatsSince is not DateOnly since || trade.TransactionDate < since)
            {
                reasons.Add(data.SeatsSince is DateOnly first ? $"committees before {first:MMM d, yyyy} weren't recorded" : "committees not loaded yet");
                return;
            }
            var congress = CongressCalendar.For(trade.TransactionDate).Congress;
            var seats = (data.Seats.TryGetValue(member, out var memberSeats) ? memberSeats : [])
                .Where(s => s.Congress == congress && s.FirstSeen <= trade.TransactionDate && (s.LastSeen ?? today) >= trade.TransactionDate)
                .ToList();
            if (seats.Count == 0 && !data.Seats.Values.SelectMany(s => s).Any(s => s.Congress == congress))
            {
                reasons.Add($"committees for the {congress}th Congress aren't posted yet");
                return;
            }

            foreach (var seat in seats)
            {
                var committee = data.Committees.TryGetValue(seat.ThomasId, out var c) ? c : null;
                if (!CommitteeCoverage.Covers(covering, seat.ThomasId, committee?.ParentId)) continue;
                var name = committee == null ? seat.ThomasId
                    : committee.ParentId != null && data.Committees.TryGetValue(committee.ParentId, out var parent) ? $"{parent.Name}: {committee.Name}"
                    : committee.Name;
                links.Add(new CongressTradeLink
                {
                    Kind = CongressTradeLink.Committee,
                    Rank = CommitteeRankBase + (committee?.ParentId == null ? 0 : 1),
                    Basis = Clip($"Sat on the {name} on the trade date; the list of committees by industry includes it for {industry}", 500),
                    CommitteeId = seat.ThomasId,
                });
            }
        }

        private static string Clip(string value, int max) => value.Length <= max ? value : value[..max];
    }
}
