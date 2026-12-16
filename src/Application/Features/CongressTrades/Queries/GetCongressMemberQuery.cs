using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.CongressTrades.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.CongressTrades.Queries
{
    /// <summary>
    /// One member (robsmitha.com /markets/congress/members/:bioguideId): their terms, trades and the links found,
    /// their votes on bills their traded companies lobbied on and their newest others, their committee seats as
    /// far back as they were recorded, and the last 30 days on one line of dates. Facts and dates only. Behind
    /// budget.read and the investments module.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetCongressMemberQuery(string Bioguide) : IRequest<CongressMemberModel>;

    public partial class GetCongressMemberQueryValidator : AbstractValidator<GetCongressMemberQuery>
    {
        public GetCongressMemberQueryValidator()
        {
            RuleFor(q => q.Bioguide).Must(b => b != null && BioguidePattern().IsMatch(b)).WithMessage("That isn't a member's id.");
        }

        [GeneratedRegex("^[A-Z][0-9]{6}$", RegexOptions.CultureInvariant)]
        public static partial Regex BioguidePattern();
    }

    public class GetCongressMemberQueryHandler(ElysianContext context, IClaimsPrincipalAccessor principal, IOptions<CongressTradesSettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> tenants, TimeProvider clock) : IRequestHandler<GetCongressMemberQuery, CongressMemberModel>
    {
        public const int OtherVotes = 20;
        public const int TimelineDays = 30;

        public async Task<CongressMemberModel> Handle(GetCongressMemberQuery request, CancellationToken cancellationToken)
        {
            if (!GetCongressTradesPageQueryHandler.Licensed(settings.Value, tenants)) throw new NotFoundException("Member", request.Bioguide);

            var member = await context.CongressMembers.AsNoTracking().Include(m => m.Terms)
                .FirstOrDefaultAsync(m => m.Bioguide == request.Bioguide, cancellationToken)
                ?? throw new NotFoundException("Member", request.Bioguide);
            var today = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

            var model = new CongressMemberModel
            {
                Bioguide = member.Bioguide,
                Name = GetCongressTradesPageQueryHandler.Name(member),
                Current = member.Current,
                Terms = [.. member.Terms.OrderByDescending(t => t.Start).Select(t => new TermModel(t.Chamber, t.State, t.District, t.Party, t.Start, t.End))],
                AsOf = await CongressReader.AsOfAsync(context, cancellationToken),
                SavedFrom = await context.CongressTrades.AsNoTracking().MinAsync(t => (DateOnly?)t.TransactionDate, cancellationToken),
            };

            var trades = await context.CongressTrades.AsNoTracking().Where(t => t.Bioguide == member.Bioguide)
                .OrderByDescending(t => t.TransactionDate).ThenBy(t => t.Ticker).ToListAsync(cancellationToken);
            var (held, watching) = await CongressReader.MineAsync(context, principal.UserId!, cancellationToken);
            var links = await CongressReader.LinksAsync(context, [.. trades.Select(t => t.CongressTradeId)], cancellationToken);
            var tradeModels = trades.Select(t => CongressReader.Trade(t, held, watching, links.TryGetValue(t.CongressTradeId, out var l) ? l : [])).ToList();
            model.Trades = tradeModels;
            foreach (var (trade, tradeModel) in trades.Zip(tradeModels))
            {
                foreach (var link in tradeModel.Related.Links)
                {
                    model.Links.Add(new TradeLinkRowModel(CongressReader.Member(trade, member.Terms), tradeModel, link));
                }
            }
            model.Links = [.. model.Links.OrderBy(l => l.Link.Kind == CongressTradeLink.Lobbying ? 0 : 1).ThenBy(l => l.Link.BillsInReport ?? int.MaxValue)
                .ThenByDescending(l => l.Trade.TransactionDate)];

            // Votes: those on bills the member's traded companies lobbied on, then the newest others
            var casts = await (from c in context.CongressVoteCasts.AsNoTracking()
                               join v in context.CongressVotes.AsNoTracking() on c.CongressVoteId equals v.CongressVoteId
                               where c.Bioguide == member.Bioguide
                               select new { Vote = v, c.Cast }).ToListAsync(cancellationToken);
            var lobbied = model.Links.Where(l => l.Link.Vote != null).Select(l => (l.Link.Vote!.Chamber, l.Link.Vote.Congress, l.Link.Vote.Session, l.Link.Vote.Number)).ToHashSet();
            model.Votes = [.. casts.Where(c => lobbied.Contains((c.Vote.Chamber, c.Vote.Congress, c.Vote.Session, c.Vote.Number)))
                .Concat(casts.Where(c => !lobbied.Contains((c.Vote.Chamber, c.Vote.Congress, c.Vote.Session, c.Vote.Number)))
                    .OrderByDescending(c => c.Vote.Date).ThenByDescending(c => c.Vote.Number).Take(OtherVotes))
                .OrderByDescending(c => c.Vote.Date).ThenByDescending(c => c.Vote.Number)
                .Select(c => CongressReader.Vote(c.Vote, c.Cast))];

            var committees = await context.CongressCommittees.AsNoTracking().ToDictionaryAsync(c => c.ThomasId, StringComparer.Ordinal, cancellationToken);
            var seats = await context.CongressCommitteeSeats.AsNoTracking().Where(s => s.Bioguide == member.Bioguide).ToListAsync(cancellationToken);
            model.Committees = [.. seats.OrderBy(s => s.LastSeen != null).ThenBy(s => committees.TryGetValue(s.ThomasId, out var c) && c.ParentId != null)
                .ThenBy(s => CongressReader.CommitteeName(committees, s.ThomasId), StringComparer.OrdinalIgnoreCase)
                .Select(s =>
                {
                    var committee = committees.TryGetValue(s.ThomasId, out var c) ? c : null;
                    var parent = committee?.ParentId != null && committees.TryGetValue(committee.ParentId, out var p) ? p.Name : null;
                    return new CommitteeModel(s.ThomasId, committee?.Name ?? s.ThomasId, parent, s.Title, s.FirstSeen, s.LastSeen, committee?.Url);
                })];

            var from = today.AddDays(-TimelineDays);
            var days = new SortedDictionary<DateOnly, TimelineDayModel>();
            TimelineDayModel Day(DateOnly date) => days.TryGetValue(date, out var day) ? day : days[date] = new TimelineDayModel(date, [], []);
            foreach (var trade in tradeModels.Where(t => t.TransactionDate >= from)) Day(trade.TransactionDate).Trades.Add(trade);
            foreach (var cast in casts.Where(c => c.Vote.Date >= from)) Day(cast.Vote.Date).Votes.Add(CongressReader.Vote(cast.Vote, cast.Cast));
            model.Timeline = [.. days.Values];
            return model;
        }
    }
}
