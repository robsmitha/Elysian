using System.Text.RegularExpressions;
using Elysian.Application.Features.CongressTrades.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.CongressTrades.Queries
{
    /// <summary>
    /// What the Congress trades pages share: trades and their saved links turned into what a page shows. Reads only:
    /// the links were worked out by the job (SaveTradeLinksCommand), so a page never asks a provider for anything.
    /// </summary>
    public static class CongressReader
    {
        /// <summary>The law's limit for disclosing a trade (STOCK Act): 45 days after the trade</summary>
        public const int DisclosureLimitDays = 45;

        public static string? CastLabel(string? cast) => cast == CongressVoteCast.NotVoting ? "Not voting" : cast;

        /// <summary>Words that don't name anyone or anything: titles, and the filler around a committee's name</summary>
        private static readonly HashSet<string> Filler = new(StringComparer.OrdinalIgnoreCase)
            { "rep", "representative", "sen", "senator", "congressman", "congresswoman", "del", "delegate", "hon", "honorable", "mr", "mrs", "ms", "dr",
              "the", "of", "on", "and", "committee", "subcommittee", "house", "senate" };

        /// <summary>The words of a name to match, every one of them: "Rep. Ada Example" is "Ada" and "Example"</summary>
        public static List<string> NameWords(string text) =>
            [.. Regex.Split(text ?? "", @"[^\p{L}\p{N}'\-]+").Where(w => w.Length > 0 && !Filler.Contains(w))];

        /// <summary>The stocks the person holds and watches, each set on its own</summary>
        public static async Task<(HashSet<string> Held, HashSet<string> Watching)> MineAsync(ElysianContext context, string userId,
            CancellationToken cancellationToken)
        {
            var lots = await HoldingLots.ForUserAsync(context, userId, cancellationToken);
            var watch = await WatchList.ForUserAsync(context, userId, cancellationToken);
            return (lots.Where(l => l.Ticker != null).Select(l => l.Ticker!.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal),
                watch.Select(w => w.Symbol.ToUpperInvariant()).ToHashSet(StringComparer.Ordinal));
        }

        public static async Task<AsOfModel> AsOfAsync(ElysianContext context, CancellationToken cancellationToken)
        {
            var runs = await context.CongressSourceRuns.AsNoTracking().ToDictionaryAsync(r => r.Source, r => r.LastGoodAt, cancellationToken);
            var sync = await context.CongressTradeSyncs.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            DateTimeOffset? Run(string source) => runs.TryGetValue(source, out var at) ? at : null;
            return new AsOfModel(sync?.LastFullSweepAt, Run(CongressSources.LegislatorsCurrent), Run(CongressSources.HouseVotes),
                Run(CongressSources.SenateVotes), Run(CongressSources.CommitteeSeats), Run(CongressSources.Lobbying));
        }

        /// <summary>Each matched member's party on the days asked about, from their terms</summary>
        public static async Task<List<CongressMemberTerm>> TermsAsync(ElysianContext context, IEnumerable<string?> bioguides, CancellationToken cancellationToken)
        {
            var ids = bioguides.Where(b => b != null).Select(b => b!).Distinct().ToList();
            return ids.Count == 0 ? [] : await context.CongressMemberTerms.AsNoTracking().Where(t => ids.Contains(t.Bioguide)).ToListAsync(cancellationToken);
        }

        public static string? PartyOn(IEnumerable<CongressMemberTerm> terms, string? bioguide, DateOnly date)
        {
            if (bioguide == null) return null;
            var mine = terms.Where(t => t.Bioguide == bioguide).ToList();
            return (mine.FirstOrDefault(t => t.Start <= date && date <= t.End) ?? mine.OrderByDescending(t => t.End).FirstOrDefault())?.Party;
        }

        public static TradeMemberModel Member(CongressTrade trade, IEnumerable<CongressMemberTerm> terms) =>
            new(trade.MemberSlug, trade.MemberName, trade.Bioguide, trade.Chamber, trade.State, trade.District,
                PartyOn(terms, trade.Bioguide, trade.TransactionDate));

        public static RelatedModel Related(CongressTrade trade, List<TradeLinkModel> links) => trade.RelatedState switch
        {
            RelatedModel.HasLinks when links.Count > 0 => new RelatedModel(RelatedModel.HasLinks, null, links),
            RelatedModel.NothingFound => new RelatedModel(RelatedModel.NothingFound, null, []),
            RelatedModel.NotChecked => RelatedModel.Unchecked(trade.RelatedReason ?? "not checked yet"),
            _ => RelatedModel.Unchecked("not checked yet"),
        };

        public static TradeModel Trade(CongressTrade trade, HashSet<string> held, HashSet<string> watching, List<TradeLinkModel> links) =>
            new(trade.CongressTradeId, trade.Ticker, trade.Asset, trade.Type, trade.AmountRange, trade.TransactionDate, trade.DisclosureDate,
                trade.DisclosureDate.DayNumber - trade.TransactionDate.DayNumber, trade.Count,
                held.Contains(trade.Ticker), watching.Contains(trade.Ticker), Related(trade, links), trade.AmountLow, trade.AmountHigh);

        public static VoteRefModel Vote(CongressVote vote, string? cast) =>
            new(vote.Chamber, vote.Congress, vote.Session, vote.Number, vote.Date, vote.Question, vote.Result, CastLabel(cast), vote.Url);

        public static string? BillUrl(int? congress, string? type, int? number) =>
            congress is int c && type != null && number is int n ? BillNumbers.Url(c, type, n) : null;

        /// <summary>Each trade's saved links as the page shows them, strongest first</summary>
        public static async Task<Dictionary<int, List<TradeLinkModel>>> LinksAsync(ElysianContext context, IReadOnlyCollection<int> tradeIds,
            CancellationToken cancellationToken)
        {
            if (tradeIds.Count == 0) return [];
            var ids = tradeIds.ToList();
            var links = await context.CongressTradeLinks.AsNoTracking().Where(l => ids.Contains(l.CongressTradeId)).ToListAsync(cancellationToken);
            if (links.Count == 0) return [];

            var voteIds = links.Where(l => l.CongressVoteId != null).Select(l => l.CongressVoteId!.Value).Distinct().ToList();
            var votes = await context.CongressVotes.AsNoTracking().Where(v => voteIds.Contains(v.CongressVoteId)).ToDictionaryAsync(v => v.CongressVoteId, cancellationToken);
            var filingIds = links.Where(l => l.FilingUuid != null).Select(l => l.FilingUuid!).Distinct().ToList();
            var reports = await context.LobbyingReports.AsNoTracking().Where(r => filingIds.Contains(r.FilingUuid))
                .ToDictionaryAsync(r => r.FilingUuid, r => r.DocumentUrl, cancellationToken);
            var billKeys = links.Where(l => l.BillCongress != null).Select(l => new { Congress = l.BillCongress!.Value, Type = l.BillType!, Number = l.BillNumber!.Value }).Distinct().ToList();
            var congresses = billKeys.Select(b => b.Congress).Distinct().ToList();
            var bills = (await context.CongressBills.AsNoTracking().Where(b => congresses.Contains(b.Congress)).ToListAsync(cancellationToken))
                .ToDictionary(b => (b.Congress, b.Type, b.Number));
            var committees = await context.CongressCommittees.AsNoTracking().ToDictionaryAsync(c => c.ThomasId, StringComparer.Ordinal, cancellationToken);

            return links.GroupBy(l => l.CongressTradeId).ToDictionary(g => g.Key, g => g.OrderBy(l => l.Rank).Select(l =>
            {
                var bill = l.BillCongress is int c && bills.TryGetValue((c, l.BillType!, l.BillNumber!.Value), out var found) ? found : null;
                var vote = l.CongressVoteId is int v && votes.TryGetValue(v, out var cv) ? Vote(cv, l.Cast) : null;
                return new TradeLinkModel(l.Kind, l.Basis,
                    l.BillType != null && l.BillNumber is int n ? BillNumbers.Label(l.BillType, n) : null,
                    bill?.Found == true ? bill.Title : null,
                    BillUrl(l.BillCongress, l.BillType, l.BillNumber),
                    l.BillsInReport,
                    l.FilingUuid != null && reports.TryGetValue(l.FilingUuid, out var url) ? url : null,
                    l.CommitteeId != null ? CommitteeName(committees, l.CommitteeId) : null,
                    vote, l.DaysFromVote, l.Note);
            }).ToList());
        }

        public static string CommitteeName(IReadOnlyDictionary<string, CongressCommittee> committees, string thomasId)
        {
            if (!committees.TryGetValue(thomasId, out var committee)) return thomasId;
            return committee.ParentId != null && committees.TryGetValue(committee.ParentId, out var parent) ? $"{parent.Name}: {committee.Name}" : committee.Name;
        }

        /// <summary>Trades into one row per member and disclosure day, newest first</summary>
        public static List<TradeGroupModel> Group(IEnumerable<CongressTrade> trades, IEnumerable<CongressMemberTerm> terms, HashSet<string> held,
            HashSet<string> watching, IReadOnlyDictionary<int, List<TradeLinkModel>> links) =>
            trades.GroupBy(t => (t.MemberSlug, t.DisclosureDate))
                .OrderByDescending(g => g.Key.DisclosureDate).ThenBy(g => g.First().MemberName, StringComparer.OrdinalIgnoreCase)
                .Select(g => new TradeGroupModel(Member(g.First(), terms), g.Key.DisclosureDate,
                    [.. g.OrderByDescending(t => t.TransactionDate).ThenBy(t => t.Ticker, StringComparer.Ordinal)
                        .Select(t => Trade(t, held, watching, links.TryGetValue(t.CongressTradeId, out var l) ? l : []))]))
                .ToList();
    }
}
