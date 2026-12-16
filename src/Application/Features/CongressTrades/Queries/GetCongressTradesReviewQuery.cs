using Elysian.Application.Features.CongressTrades.Commands;
using Elysian.Application.Features.CongressTrades.Models;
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
    /// What waits for the person: names in the trades no single member fits, lobbying clients a company could be
    /// (and those already decided, so a choice can be changed), and bill numbers in approved clients' reports whose
    /// titles don't fit. Behind budget.read and the investments module.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetCongressTradesReviewQuery : IRequest<CongressReviewModel>;

    public class GetCongressTradesReviewQueryHandler(ElysianContext context, IOptions<CongressTradesSettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> tenants) : IRequestHandler<GetCongressTradesReviewQuery, CongressReviewModel>
    {
        public const int BillCheckCount = 50;

        public async Task<CongressReviewModel> Handle(GetCongressTradesReviewQuery request, CancellationToken cancellationToken)
        {
            var model = new CongressReviewModel();
            if (!GetCongressTradesPageQueryHandler.Licensed(settings.Value, tenants)) return model;

            var review = await context.CongressMemberMatches.AsNoTracking().Where(m => m.Status == CongressMemberMatch.NeedsReview).ToListAsync(cancellationToken);
            var slugs = review.Select(r => r.MemberSlug).ToList();
            var trades = await context.CongressTrades.AsNoTracking().Where(t => slugs.Contains(t.MemberSlug))
                .Select(t => new { t.MemberSlug, t.MemberName, t.Chamber, t.State, t.District, t.TransactionDate }).ToListAsync(cancellationToken);
            var candidates = review.SelectMany(r => (r.Candidates ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries)).Distinct().ToList();
            var people = await context.CongressMembers.AsNoTracking().Include(m => m.Terms).Where(m => candidates.Contains(m.Bioguide))
                .ToDictionaryAsync(m => m.Bioguide, cancellationToken);
            foreach (var match in review)
            {
                var mine = trades.Where(t => t.MemberSlug == match.MemberSlug).OrderByDescending(t => t.TransactionDate).ToList();
                if (mine.Count == 0) continue;
                var latest = mine[0];
                model.Members.Add(new MemberReviewModel(match.MemberSlug, latest.MemberName, latest.Chamber, latest.State, latest.District, mine.Count,
                    [.. (match.Candidates ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Where(people.ContainsKey).Select(id =>
                    {
                        var person = people[id];
                        var term = person.Terms.Where(t => t.Start <= latest.TransactionDate && latest.TransactionDate <= t.End).OrderByDescending(t => t.Start).FirstOrDefault()
                            ?? person.Terms.OrderByDescending(t => t.End).FirstOrDefault();
                        return new TradeMemberModel(match.MemberSlug, GetCongressTradesPageQueryHandler.Name(person), id, term?.Chamber ?? latest.Chamber,
                            term?.State ?? "", term?.District, term?.Party);
                    })]));
            }
            model.Members = [.. model.Members.OrderByDescending(m => m.Trades).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)];

            var clients = await context.LobbyingClientMatches.AsNoTracking().Where(m => m.ClientKey != "").ToListAsync(cancellationToken);
            model.Clients = [.. clients.OrderBy(c => c.Status == LobbyingClientMatch.Suggested ? 0 : 1).ThenBy(c => c.Ticker, StringComparer.Ordinal)
                .ThenByDescending(c => c.Records)
                .Select(c => new ClientReviewModel(c.Ticker, c.Company, c.ClientName, c.Records, c.Status))];

            var approved = clients.Where(c => c.Status == LobbyingClientMatch.Approved).Select(c => c.ClientKey).Distinct().ToList();
            var checks = await (from b in context.LobbyingReportBills.AsNoTracking()
                                join r in context.LobbyingReports.AsNoTracking() on b.FilingUuid equals r.FilingUuid
                                where approved.Contains(r.ClientKey) && b.Check != LobbyingReportBill.Matches
                                orderby r.Year descending, r.Period descending
                                select new { r.ClientName, r.Year, r.Period, b.Written, b.TitleWritten, b.Congress, b.Type, b.Number, b.Check })
                .Take(BillCheckCount).ToListAsync(cancellationToken);
            var congresses = checks.Select(c => c.Congress).Distinct().ToList();
            var bills = (await context.CongressBills.AsNoTracking().Where(b => congresses.Contains(b.Congress)).ToListAsync(cancellationToken))
                .ToDictionary(b => (b.Congress, b.Type, b.Number));
            model.BillChecks = [.. checks.Select(c => new BillCheckModel(c.ClientName, SaveLobbyingCommandHandler.QuarterLabel(c.Year, c.Period), c.Written, c.TitleWritten,
                bills.TryGetValue((c.Congress, c.Type, c.Number), out var bill) && bill.Found ? bill.Title : null, c.Check))];
            return model;
        }
    }
}
