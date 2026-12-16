using Elysian.Application.Features.CongressTrades.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.CongressTrades.Queries
{
    /// <summary>
    /// The Congress trades page (robsmitha.com /markets/congress): trades in the person's stocks, the most traded,
    /// how many were disclosed on time, where trades and votes meet, the bills about members trading, and the latest
    /// votes. Facts and dates only. Behind budget.read and the investments module: the trade data is one person's
    /// licence, so being signed in isn't enough.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetCongressTradesPageQuery : IRequest<CongressTradesPageModel>;

    public class GetCongressTradesPageQueryHandler(ElysianContext context, IClaimsPrincipalAccessor principal, IOptions<CongressTradesSettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> tenants, TimeProvider clock) : IRequestHandler<GetCongressTradesPageQuery, CongressTradesPageModel>
    {
        public const int Days = 90;
        public const int OwnedGroups = 20;
        public const int MostTradedCount = 10;
        public const int LinkRows = 20;
        public const int LatestVoteCount = 10;

        public async Task<CongressTradesPageModel> Handle(GetCongressTradesPageQuery request, CancellationToken cancellationToken)
        {
            var model = new CongressTradesPageModel { Licensed = Licensed(settings.Value, tenants) };
            if (!model.Licensed) return model;

            var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            var since = today.AddDays(-Days);
            var (held, watching) = await CongressReader.MineAsync(context, principal.UserId!, cancellationToken);
            var mine = held.Concat(watching).ToHashSet(StringComparer.Ordinal);
            model.HasStocks = mine.Count > 0;
            model.AsOf = await CongressReader.AsOfAsync(context, cancellationToken);

            var recent = await context.CongressTrades.AsNoTracking()
                .Where(t => t.DisclosureDate >= since || t.TransactionDate >= since)
                .ToListAsync(cancellationToken);
            var terms = await CongressReader.TermsAsync(context, recent.Select(t => t.Bioguide), cancellationToken);

            // Trades in the person's stocks
            var ownedTrades = recent.Where(t => t.DisclosureDate >= since && mine.Contains(t.Ticker)).ToList();
            var ownedKeys = ownedTrades.GroupBy(t => (t.MemberSlug, t.DisclosureDate)).OrderByDescending(g => g.Key.DisclosureDate)
                .Take(OwnedGroups).SelectMany(g => g).ToList();

            // Links, strongest first
            var linkRows = await (from l in context.CongressTradeLinks.AsNoTracking()
                                  join t in context.CongressTrades.AsNoTracking() on l.CongressTradeId equals t.CongressTradeId
                                  where t.DisclosureDate >= since
                                  orderby l.Rank, t.TransactionDate descending
                                  select new { l.CongressTradeId, l.CongressTradeLinkId })
                .Take(LinkRows * 3)
                .ToListAsync(cancellationToken);

            var tradeIds = ownedKeys.Select(t => t.CongressTradeId).Concat(linkRows.Select(l => l.CongressTradeId)).Distinct().ToList();
            var links = await CongressReader.LinksAsync(context, tradeIds, cancellationToken);
            model.Owned = CongressReader.Group(ownedKeys, terms, held, watching, links);

            var byId = recent.ToDictionary(t => t.CongressTradeId);
            foreach (var tradeId in linkRows.Select(l => l.CongressTradeId).Distinct())
            {
                if (!byId.TryGetValue(tradeId, out var trade) || !links.TryGetValue(tradeId, out var tradeLinks)) continue;
                var tradeModel = CongressReader.Trade(trade, held, watching, tradeLinks);
                foreach (var link in tradeLinks)
                {
                    if (model.Links.Count >= LinkRows) break;
                    model.Links.Add(new TradeLinkRowModel(CongressReader.Member(trade, terms), tradeModel, link));
                }
            }

            // The most traded, by how many members traded each: a ranking of stocks, never of members
            model.MostTraded = recent.Where(t => t.TransactionDate >= since)
                .GroupBy(t => t.Ticker)
                .Select(g => new MostTradedModel(g.Key, g.OrderByDescending(t => t.DisclosureDate).First().Asset,
                    g.Select(t => t.Bioguide ?? t.MemberSlug).Distinct().Count(), g.Sum(t => t.Count),
                    g.Where(t => IsPurchase(t.Type)).Sum(t => t.Count), g.Where(t => IsSale(t.Type)).Sum(t => t.Count),
                    held.Contains(g.Key), watching.Contains(g.Key)))
                .OrderByDescending(m => m.Members).ThenByDescending(m => m.Trades).ThenBy(m => m.Ticker, StringComparer.Ordinal)
                .Take(MostTradedCount)
                .ToList();

            var disclosed = recent.Where(t => t.DisclosureDate >= since).ToList();
            var onTime = disclosed.Count(t => t.DisclosureDate.DayNumber - t.TransactionDate.DayNumber <= CongressReader.DisclosureLimitDays);
            model.OnTime = new OnTimeModel(disclosed.Count, onTime, disclosed.Count - onTime, CongressReader.DisclosureLimitDays);

            model.StockTradingBills = await StockBillsAsync(context, cancellationToken);
            model.LatestVotes = await LatestVotesAsync(context, cancellationToken);

            model.Waiting = await context.CongressMemberMatches.CountAsync(m => m.Status == CongressMemberMatch.NeedsReview, cancellationToken)
                + await context.LobbyingClientMatches.CountAsync(m => m.Status == LobbyingClientMatch.Suggested && m.ClientKey != "", cancellationToken);

            var committees = await context.CongressCommittees.AsNoTracking().ToDictionaryAsync(c => c.ThomasId, StringComparer.Ordinal, cancellationToken);
            model.Coverage = [.. CommitteeCoverage.ByIndustry.Select(c => new CoverageModel(c.Key, [.. c.Value.Select(id => CongressReader.CommitteeName(committees, id))]))];
            return model;
        }

        public static bool Licensed(CongressTradesSettings settings, IMultiTenantContextAccessor<ElysianTenantInfo> tenants) =>
            tenants.MultiTenantContext?.TenantInfo?.Identifier is string tenant && settings.Tenants.Contains(tenant, StringComparer.OrdinalIgnoreCase);

        public static bool IsPurchase(string type) => type.StartsWith("purchase", StringComparison.OrdinalIgnoreCase) || type.StartsWith("buy", StringComparison.OrdinalIgnoreCase);

        public static bool IsSale(string type) => type.StartsWith("sale", StringComparison.OrdinalIgnoreCase) || type.StartsWith("sell", StringComparison.OrdinalIgnoreCase);

        /// <summary>The bills on the hand-kept list, their votes, and how members with trades here voted on each</summary>
        public static async Task<List<StockBillModel>> StockBillsAsync(ElysianContext context, CancellationToken cancellationToken)
        {
            var congresses = StockTradingBills.All.Select(b => b.Congress).Distinct().ToList();
            var bills = (await context.CongressBills.AsNoTracking().Where(b => congresses.Contains(b.Congress)).ToListAsync(cancellationToken))
                .ToDictionary(b => (b.Congress, b.Type, b.Number));
            var votes = (await context.CongressVotes.AsNoTracking().Where(v => v.BillType != null && congresses.Contains(v.Congress)).ToListAsync(cancellationToken))
                .Where(v => StockTradingBills.Contains(v.Congress, v.BillType, v.BillNumber)).ToList();
            var voteIds = votes.Select(v => v.CongressVoteId).ToList();
            var traders = await context.CongressTrades.AsNoTracking().Where(t => t.Bioguide != null).Select(t => t.Bioguide!).Distinct().ToListAsync(cancellationToken);
            var casts = await context.CongressVoteCasts.AsNoTracking().Where(c => voteIds.Contains(c.CongressVoteId) && traders.Contains(c.Bioguide)).ToListAsync(cancellationToken);
            var people = await context.CongressMembers.AsNoTracking().Where(m => traders.Contains(m.Bioguide)).ToDictionaryAsync(m => m.Bioguide, cancellationToken);
            var terms = await CongressReader.TermsAsync(context, traders, cancellationToken);

            var result = new List<StockBillModel>();
            foreach (var (congress, type, number) in StockTradingBills.All)
            {
                var bill = bills.TryGetValue((congress, type, number), out var found) ? found : null;
                var billVotes = votes.Where(v => v.Congress == congress && v.BillType == type && v.BillNumber == number).OrderBy(v => v.Date).ThenBy(v => v.Number).ToList();
                var voteModels = billVotes.Select(v =>
                {
                    var members = casts.Where(c => c.CongressVoteId == v.CongressVoteId && people.ContainsKey(c.Bioguide))
                        .Select(c =>
                        {
                            var term = terms.Where(t => t.Bioguide == c.Bioguide && t.Start <= v.Date && v.Date <= t.End).OrderByDescending(t => t.Start).FirstOrDefault();
                            return new MemberCastModel(c.Bioguide, Name(people[c.Bioguide]), term?.Chamber ?? v.Chamber, term?.State ?? "", term?.District,
                                term?.Party, CongressReader.CastLabel(c.Cast)!);
                        })
                        .OrderBy(m => m.Name, StringComparer.OrdinalIgnoreCase).ToList();
                    return new StockBillVoteModel(CongressReader.Vote(v, null), v.Yes, v.No, members);
                }).ToList();
                var last = billVotes.LastOrDefault();
                result.Add(new StockBillModel(BillNumbers.Label(type, number), bill?.Found == true ? bill.Title : "",
                    BillNumbers.Url(congress, type, number),
                    last == null ? null : $"{last.Question}: {last.Result} ({last.Date:MMM d, yyyy})", voteModels));
            }
            // Bills with votes first, the newest vote first
            return [.. result.OrderByDescending(b => b.Votes.Count > 0).ThenByDescending(b => b.Votes.Select(v => v.Vote.Date).DefaultIfEmpty().Max())];
        }

        private static async Task<List<LatestVoteModel>> LatestVotesAsync(ElysianContext context, CancellationToken cancellationToken)
        {
            var votes = await context.CongressVotes.AsNoTracking().OrderByDescending(v => v.Date).ThenByDescending(v => v.Number)
                .Take(LatestVoteCount).ToListAsync(cancellationToken);
            var congresses = votes.Select(v => v.Congress).Distinct().ToList();
            var bills = (await context.CongressBills.AsNoTracking().Where(b => congresses.Contains(b.Congress)).ToListAsync(cancellationToken))
                .ToDictionary(b => (b.Congress, b.Type, b.Number));
            return [.. votes.Select(v =>
            {
                var bill = v.BillType != null && v.BillNumber is int n && bills.TryGetValue((v.Congress, v.BillType, n), out var b) ? b : null;
                return new LatestVoteModel(CongressReader.Vote(v, null),
                    v.BillType != null && v.BillNumber is int number ? BillNumbers.Label(v.BillType, number) : null,
                    bill?.Found == true ? bill.Title : v.Title,
                    CongressReader.BillUrl(v.Congress, v.BillType, v.BillNumber), v.Yes, v.No);
            })];
        }

        public static string Name(CongressMember member) =>
            $"{member.Nickname ?? member.FirstName} {member.LastName}{(member.Suffix is { Length: > 0 } s ? " " + s : "")}";
    }
}
