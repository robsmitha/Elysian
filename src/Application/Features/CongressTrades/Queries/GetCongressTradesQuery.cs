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
    /// Every trade, newest disclosure first, a page of members' disclosure days at a time, optionally one chamber
    /// or one kind of trade. Behind budget.read and the investments module.
    /// </summary>
    /// <param name="Chamber">"house", "senate" or null for both</param>
    /// <param name="Type">"purchase", "sale" or null for every kind</param>
    /// <param name="Page">From 1</param>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetCongressTradesQuery(string? Chamber, string? Type, int Page = 1) : IRequest<TradeListModel>;

    public class GetCongressTradesQueryValidator : AbstractValidator<GetCongressTradesQuery>
    {
        public GetCongressTradesQueryValidator()
        {
            RuleFor(q => q.Chamber).Must(c => c is null or "house" or "senate").WithMessage("Chamber is house, senate or neither.");
            RuleFor(q => q.Type).Must(t => t is null or "purchase" or "sale").WithMessage("Type is purchase, sale or neither.");
            RuleFor(q => q.Page).InclusiveBetween(1, 1000);
        }
    }

    public class GetCongressTradesQueryHandler(ElysianContext context, IClaimsPrincipalAccessor principal, IOptions<CongressTradesSettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> tenants) : IRequestHandler<GetCongressTradesQuery, TradeListModel>
    {
        public const int GroupsPerPage = 25;

        public async Task<TradeListModel> Handle(GetCongressTradesQuery request, CancellationToken cancellationToken)
        {
            var list = new TradeListModel { Page = request.Page };
            if (!GetCongressTradesPageQueryHandler.Licensed(settings.Value, tenants)) return list;

            var trades = context.CongressTrades.AsNoTracking();
            if (request.Chamber != null) trades = trades.Where(t => t.Chamber == request.Chamber);
            if (request.Type == "purchase") trades = trades.Where(t => t.Type.StartsWith("purchase") || t.Type.StartsWith("buy"));
            if (request.Type == "sale") trades = trades.Where(t => t.Type.StartsWith("sale") || t.Type.StartsWith("sell"));

            // A page of (member, disclosure day) first, then those days' trades: the list grows forever
            var keys = await trades.Select(t => new { t.MemberSlug, t.DisclosureDate }).Distinct()
                .OrderByDescending(k => k.DisclosureDate).ThenBy(k => k.MemberSlug)
                .Skip((request.Page - 1) * GroupsPerPage).Take(GroupsPerPage + 1)
                .ToListAsync(cancellationToken);
            list.More = keys.Count > GroupsPerPage;
            keys = [.. keys.Take(GroupsPerPage)];
            if (keys.Count == 0) return list;

            var slugs = keys.Select(k => k.MemberSlug).Distinct().ToList();
            var oldest = keys.Min(k => k.DisclosureDate);
            var wanted = keys.Select(k => (k.MemberSlug, k.DisclosureDate)).ToHashSet();
            var rows = (await trades.Where(t => slugs.Contains(t.MemberSlug) && t.DisclosureDate >= oldest).ToListAsync(cancellationToken))
                .Where(t => wanted.Contains((t.MemberSlug, t.DisclosureDate))).ToList();

            var (held, watching) = await CongressReader.MineAsync(context, principal.UserId!, cancellationToken);
            var terms = await CongressReader.TermsAsync(context, rows.Select(t => t.Bioguide), cancellationToken);
            var links = await CongressReader.LinksAsync(context, [.. rows.Select(t => t.CongressTradeId)], cancellationToken);
            list.Groups = CongressReader.Group(rows, terms, held, watching, links);
            return list;
        }
    }
}
