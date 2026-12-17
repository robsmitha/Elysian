using Elysian.Application.Features.CongressTrades.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using System.Text.RegularExpressions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.CongressTrades.Queries
{
    /// <summary>
    /// Every trade, newest disclosure first, a page of members' disclosure days at a time, optionally one chamber
    /// or one kind of trade. The assistant (robsmitha.com docs/markets-assistant-review.md, Phase 2) narrows it
    /// further: one stock, one member, the person's own stocks, trade dates, a disclosure date, or trades linked to
    /// a committee. With a page size it's one row per trade and a total instead, for the page's table: then a search,
    /// "only trades with links" and one filing narrow it too. Behind budget.read and the investments module.
    /// </summary>
    /// <param name="Chamber">"house", "senate" or null for both</param>
    /// <param name="Type">"purchase", "sale" or null for every kind</param>
    /// <param name="Page">From 1</param>
    /// <param name="Member">A Bioguide id, or words of a member's name ("Ada Example", "Rep. Example")</param>
    /// <param name="From">The first trade date</param>
    /// <param name="To">The last trade date</param>
    /// <param name="DisclosedSince">The first disclosure date</param>
    /// <param name="Mine">Only stocks the person holds or watches</param>
    /// <param name="Committee">Words of a committee's name: only trades linked to that committee (the member sat on it,
    /// and it covers the company's industry, on the trade date)</param>
    /// <param name="Search">What someone typed: a stock's ticker, or words of a member's or a company's name</param>
    /// <param name="Linked">Only trades with a link to the record</param>
    /// <param name="Slug">One name as the filings give it (with <paramref name="DisclosedOn"/>, one filing)</param>
    /// <param name="DisclosedOn">One disclosure date</param>
    /// <param name="PageSize">One row per trade, this many a page, with the total; null for members' disclosure days</param>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetCongressTradesQuery(string? Chamber, string? Type, int Page = 1, string? Ticker = null, string? Member = null,
        DateOnly? From = null, DateOnly? To = null, DateOnly? DisclosedSince = null, bool Mine = false, string? Committee = null,
        string? Search = null, bool Linked = false, string? Slug = null, DateOnly? DisclosedOn = null, int? PageSize = null)
        : IRequest<TradeListModel>;

    public partial class GetCongressTradesQueryValidator : AbstractValidator<GetCongressTradesQuery>
    {
        public GetCongressTradesQueryValidator()
        {
            RuleFor(q => q.Chamber).Must(c => c is null or "house" or "senate").WithMessage("Chamber is house, senate or neither.");
            RuleFor(q => q.Type).Must(t => t is null or "purchase" or "sale").WithMessage("Type is purchase, sale or neither.");
            RuleFor(q => q.Page).InclusiveBetween(1, 1000);
            RuleFor(q => q.Ticker).Must(t => t == null || TickerPattern().IsMatch(t.Trim().ToUpperInvariant())).WithMessage("That isn't a ticker.");
            RuleFor(q => q.Member).MaximumLength(100);
            RuleFor(q => q.Committee).MaximumLength(100);
            RuleFor(q => q.Search).MaximumLength(100);
            RuleFor(q => q.Slug).MaximumLength(100);
            RuleFor(q => q.PageSize).InclusiveBetween(1, 100).When(q => q.PageSize != null);
            RuleFor(q => q).Must(q => q.From == null || q.To == null || q.From <= q.To).WithMessage("The first trade date is after the last.");
        }

        [GeneratedRegex(@"^[A-Z][A-Z0-9.\-]{0,9}$", RegexOptions.CultureInvariant)]
        private static partial Regex TickerPattern();
    }

    public class GetCongressTradesQueryHandler(ElysianContext context, IClaimsPrincipalAccessor principal, IOptions<CongressTradesSettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> tenants) : IRequestHandler<GetCongressTradesQuery, TradeListModel>
    {
        public const int GroupsPerPage = 25;

        public async Task<TradeListModel> Handle(GetCongressTradesQuery request, CancellationToken cancellationToken)
        {
            var list = new TradeListModel { Page = request.Page };
            if (!GetCongressTradesPageQueryHandler.Licensed(settings.Value, tenants)) return list;
            list.Licensed = true;

            list.SavedFrom = await context.CongressTrades.AsNoTracking().MinAsync(t => (DateOnly?)t.TransactionDate, cancellationToken);
            list.AsOf = await CongressReader.AsOfAsync(context, cancellationToken);
            var (held, watching) = await CongressReader.MineAsync(context, principal.UserId!, cancellationToken);

            var trades = context.CongressTrades.AsNoTracking();
            if (request.Chamber != null) trades = trades.Where(t => t.Chamber == request.Chamber);
            if (request.Type == "purchase") trades = trades.Where(t => t.Type.StartsWith("purchase") || t.Type.StartsWith("buy"));
            if (request.Type == "sale") trades = trades.Where(t => t.Type.StartsWith("sale") || t.Type.StartsWith("sell"));
            if (request.Ticker is { Length: > 0 } ticker)
            {
                var symbol = ticker.Trim().ToUpperInvariant();
                trades = trades.Where(t => t.Ticker == symbol);
            }
            if (request.From is DateOnly from) trades = trades.Where(t => t.TransactionDate >= from);
            if (request.To is DateOnly to) trades = trades.Where(t => t.TransactionDate <= to);
            if (request.DisclosedSince is DateOnly since) trades = trades.Where(t => t.DisclosureDate >= since);
            if (request.Mine)
            {
                var mine = held.Concat(watching).ToList();
                trades = trades.Where(t => mine.Contains(t.Ticker));
            }
            if (request.Member is { Length: > 0 } member)
            {
                var memberSlugs = await MemberSlugsAsync(member.Trim(), cancellationToken);
                trades = trades.Where(t => memberSlugs.Contains(t.MemberSlug));
            }
            if (request.Committee is { Length: > 0 } committee)
            {
                var words = CongressReader.NameWords(committee);
                var ids = (await context.CongressCommittees.AsNoTracking().Select(c => new { c.ThomasId, c.Name }).ToListAsync(cancellationToken))
                    .Where(c => words.Count > 0 && words.All(w => c.Name.Contains(w, StringComparison.OrdinalIgnoreCase)))
                    .Select(c => c.ThomasId).ToList();
                trades = trades.Where(t => context.CongressTradeLinks.Any(l => l.CongressTradeId == t.CongressTradeId
                    && l.Kind == CongressTradeLink.Committee && l.CommitteeId != null && ids.Contains(l.CommitteeId)));
            }
            if (request.Search is { Length: > 0 } search)
            {
                var (bySlug, byTicker) = await SearchAsync(search.Trim(), cancellationToken);
                trades = trades.Where(t => bySlug.Contains(t.MemberSlug) || byTicker.Contains(t.Ticker));
            }
            if (request.Linked) trades = trades.Where(t => t.RelatedState == RelatedModel.HasLinks);
            if (request.Slug is { Length: > 0 } slug) trades = trades.Where(t => t.MemberSlug == slug);
            if (request.DisclosedOn is DateOnly on) trades = trades.Where(t => t.DisclosureDate == on);

            if (request.PageSize is int size) return await RowsAsync(list, trades, request.Page, size, held, watching, cancellationToken);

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

            var terms = await CongressReader.TermsAsync(context, rows.Select(t => t.Bioguide), cancellationToken);
            var links = await CongressReader.LinksAsync(context, [.. rows.Select(t => t.CongressTradeId)], cancellationToken);
            list.Groups = CongressReader.Group(rows, terms, held, watching, links);
            return list;
        }

        /// <summary>
        /// One row per trade, newest disclosure first, with how many match: the page can say "11–20 of 72" and go to any
        /// page. Each row says how many trades its filing holds, whatever the filters, so "Show that filing" is honest.
        /// </summary>
        private async Task<TradeListModel> RowsAsync(TradeListModel list, IQueryable<CongressTrade> trades, int page, int size,
            HashSet<string> held, HashSet<string> watching, CancellationToken cancellationToken)
        {
            list.PageSize = size;
            list.Total = await trades.CountAsync(cancellationToken);
            list.More = page * size < list.Total;
            var rows = await trades.OrderByDescending(t => t.DisclosureDate).ThenBy(t => t.MemberName).ThenByDescending(t => t.TransactionDate)
                .ThenBy(t => t.Ticker).ThenBy(t => t.CongressTradeId)
                .Skip((page - 1) * size).Take(size).ToListAsync(cancellationToken);
            if (rows.Count == 0) return list;

            var slugs = rows.Select(t => t.MemberSlug).Distinct().ToList();
            var days = rows.Select(t => t.DisclosureDate).Distinct().ToList();
            var filings = (await context.CongressTrades.AsNoTracking().Where(t => slugs.Contains(t.MemberSlug) && days.Contains(t.DisclosureDate))
                    .Select(t => new { t.MemberSlug, t.DisclosureDate }).ToListAsync(cancellationToken))
                .GroupBy(t => (t.MemberSlug, t.DisclosureDate)).ToDictionary(g => g.Key, g => g.Count());

            var terms = await CongressReader.TermsAsync(context, rows.Select(t => t.Bioguide), cancellationToken);
            var links = await CongressReader.LinksAsync(context, [.. rows.Select(t => t.CongressTradeId)], cancellationToken);
            list.Rows = [.. rows.Select(t => new TradeRowModel(CongressReader.Member(t, terms),
                CongressReader.Trade(t, held, watching, links.TryGetValue(t.CongressTradeId, out var l) ? l : []),
                filings.TryGetValue((t.MemberSlug, t.DisclosureDate), out var count) ? count : 1))];
            return list;
        }

        /// <summary>
        /// The members and stocks a search means: the ticker itself, or every word of it in a member's name as reported
        /// or in a company's name ("Whit" finds Whitcombe, "northwind" finds Northwind Bank)
        /// </summary>
        private async Task<(List<string> Slugs, List<string> Tickers)> SearchAsync(string text, CancellationToken cancellationToken)
        {
            var words = CongressReader.NameWords(text);
            var symbol = text.ToUpperInvariant();
            var stocks = await context.CongressTrades.AsNoTracking().Select(t => new { t.Ticker, t.Asset }).Distinct().ToListAsync(cancellationToken);
            var tickers = stocks.Where(s => s.Ticker == symbol || words.Count > 0 && words.All(w => s.Asset.Contains(w, StringComparison.OrdinalIgnoreCase)))
                .Select(s => s.Ticker).Distinct().ToList();
            if (words.Count == 0) return ([], tickers);
            var names = await context.CongressTrades.AsNoTracking().Select(t => new { t.MemberSlug, t.MemberName }).Distinct().ToListAsync(cancellationToken);
            return ([.. names.Where(n => words.All(w => n.MemberName.Contains(w, StringComparison.OrdinalIgnoreCase))).Select(n => n.MemberSlug).Distinct()], tickers);
        }

        /// <summary>The trades' members a Bioguide id or the words of a name mean: every word must be in the name as reported</summary>
        private async Task<List<string>> MemberSlugsAsync(string member, CancellationToken cancellationToken)
        {
            if (GetCongressMemberQueryValidator.BioguidePattern().IsMatch(member))
            {
                return await context.CongressTrades.AsNoTracking().Where(t => t.Bioguide == member).Select(t => t.MemberSlug).Distinct().ToListAsync(cancellationToken);
            }
            var words = CongressReader.NameWords(member);
            var names = await context.CongressTrades.AsNoTracking().Select(t => new { t.MemberSlug, t.MemberName }).Distinct().ToListAsync(cancellationToken);
            return [.. names.Where(n => words.Count > 0 && words.All(w => n.MemberName.Contains(w, StringComparison.OrdinalIgnoreCase)))
                .Select(n => n.MemberSlug).Distinct()];
        }
    }
}
