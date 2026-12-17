using Elysian.Application.Features.CongressTrades.Commands;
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
    /// What waits for the person: names in the trades no single member fits, lobbying clients a company could be
    /// (and those already decided, so a choice can be changed), and bill numbers in approved clients' reports whose
    /// titles don't fit. Names already decided by the person come too, so those can be changed. Behind budget.read
    /// and the investments module.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetCongressTradesReviewQuery : IRequest<CongressReviewModel>;

    public class GetCongressTradesReviewQueryHandler(ElysianContext context, IClaimsPrincipalAccessor principal, IOptions<CongressTradesSettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> tenants) : IRequestHandler<GetCongressTradesReviewQuery, CongressReviewModel>
    {
        public const int BillCheckCount = 50;

        public async Task<CongressReviewModel> Handle(GetCongressTradesReviewQuery request, CancellationToken cancellationToken)
        {
            var model = new CongressReviewModel();
            if (!GetCongressTradesPageQueryHandler.Licensed(settings.Value, tenants)) return model;

            var review = await context.CongressMemberMatches.AsNoTracking()
                .Where(m => m.Status == CongressMemberMatch.NeedsReview || m.Source == CongressMemberMatch.User).ToListAsync(cancellationToken);
            var slugs = review.Select(r => r.MemberSlug).ToList();
            var trades = await context.CongressTrades.AsNoTracking().Where(t => slugs.Contains(t.MemberSlug))
                .Select(t => new { t.MemberSlug, t.MemberName, t.Chamber, t.State, t.District, t.TransactionDate }).ToListAsync(cancellationToken);
            var candidates = review.SelectMany(r => (r.Candidates ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries))
                .Concat(review.Where(r => r.Bioguide != null).Select(r => r.Bioguide!)).Distinct().ToList();
            var people = await context.CongressMembers.AsNoTracking().Include(m => m.Terms).Where(m => candidates.Contains(m.Bioguide))
                .ToDictionaryAsync(m => m.Bioguide, cancellationToken);
            foreach (var match in review)
            {
                var mine = trades.Where(t => t.MemberSlug == match.MemberSlug).OrderByDescending(t => t.TransactionDate).ToList();
                if (mine.Count == 0) continue;
                var latest = mine[0];
                ReviewCandidateModel Candidate(CongressMember person)
                {
                    var term = person.Terms.Where(t => t.Start <= latest.TransactionDate && latest.TransactionDate <= t.End).OrderByDescending(t => t.Start).FirstOrDefault()
                        ?? person.Terms.OrderByDescending(t => t.End).FirstOrDefault();
                    return new ReviewCandidateModel(match.MemberSlug, GetCongressTradesPageQueryHandler.Name(person), person.Bioguide, term?.Chamber ?? latest.Chamber,
                        term?.State ?? "", term?.District, term?.Party,
                        person.Terms.Count > 0 ? person.Terms.Min(t => t.Start).Year : null,
                        person.Current || person.Terms.Count == 0 ? null : person.Terms.Max(t => t.End).Year);
                }

                if (match.Status != CongressMemberMatch.NeedsReview)
                {
                    model.DecidedMembers.Add(new DecidedMemberModel(match.MemberSlug, latest.MemberName, mine.Count,
                        match.Bioguide != null && people.TryGetValue(match.Bioguide, out var chosen) ? Candidate(chosen) : null, match.UpdatedAt));
                    continue;
                }
                model.Members.Add(new MemberReviewModel(match.MemberSlug, latest.MemberName, latest.Chamber, latest.State, latest.District, mine.Count,
                    [.. (match.Candidates ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Where(people.ContainsKey).Select(id => Candidate(people[id]))],
                    mine[^1].TransactionDate, latest.TransactionDate));
            }
            model.Members = [.. model.Members.OrderByDescending(m => m.Trades).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)];
            model.DecidedMembers = [.. model.DecidedMembers.OrderByDescending(m => m.DecidedAt).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)];

            // Each company's trades and whether it's the person's, so their own stocks and the most traded come first
            var clients = await context.LobbyingClientMatches.AsNoTracking().Where(m => m.ClientKey != "").ToListAsync(cancellationToken);
            var tickers = clients.Select(c => c.Ticker).Distinct().ToList();
            var tradeCounts = (await context.CongressTrades.AsNoTracking().Where(t => tickers.Contains(t.Ticker)).Select(t => t.Ticker).ToListAsync(cancellationToken))
                .GroupBy(t => t, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            var (held, watching) = await CongressReader.MineAsync(context, principal.UserId!, cancellationToken);
            model.Clients = [.. clients
                .Select(c => new ClientReviewModel(c.Ticker, c.Company, c.ClientName, c.Records, c.Status,
                    c.ClientKey == LobbyingNames.Key(c.Company), held.Contains(c.Ticker), watching.Contains(c.Ticker),
                    tradeCounts.TryGetValue(c.Ticker, out var count) ? count : 0, c.DecidedAt))
                .OrderBy(c => c.Status == LobbyingClientMatch.Suggested ? 0 : 1)
                .ThenBy(c => c.Held || c.Watching ? 0 : 1).ThenByDescending(c => c.Trades).ThenBy(c => c.Ticker, StringComparer.Ordinal)
                .ThenByDescending(c => c.Exact).ThenByDescending(c => c.Records)];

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
