using Elysian.Application.Features.CongressTrades.Models;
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
    /// How many trades members reported making between two dates, by party on the trade date, and how many were
    /// disclosed within the law's 45 days (robsmitha.com docs/markets-assistant-review.md, Phase 2: "how many trades
    /// did each party report this quarter?", "how long do members take to disclose?"). Counts only: no member is
    /// named or put in order. Behind budget.read and the investments module.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetCongressTradeCountsQuery(DateOnly From, DateOnly To) : IRequest<TradeCountsModel>;

    public class GetCongressTradeCountsQueryValidator : AbstractValidator<GetCongressTradeCountsQuery>
    {
        public GetCongressTradeCountsQueryValidator()
        {
            RuleFor(q => q).Must(q => q.From <= q.To).WithMessage("The first date is after the last.");
            RuleFor(q => q).Must(q => q.To.DayNumber - q.From.DayNumber <= 400).WithMessage("Ask about at most 400 days at a time.");
        }
    }

    public class GetCongressTradeCountsQueryHandler(ElysianContext context, IOptions<CongressTradesSettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> tenants) : IRequestHandler<GetCongressTradeCountsQuery, TradeCountsModel>
    {
        /// <summary>Always counted, with zeros when they have no trades, so a count never leaves one out</summary>
        public static readonly string[] MajorParties = ["Democrat", "Republican"];

        public const string NotMatched = "Not matched to a member yet";

        public async Task<TradeCountsModel> Handle(GetCongressTradeCountsQuery request, CancellationToken cancellationToken)
        {
            var model = new TradeCountsModel { Licensed = GetCongressTradesPageQueryHandler.Licensed(settings.Value, tenants), From = request.From, To = request.To };
            if (!model.Licensed) return model;

            model.SavedFrom = await context.CongressTrades.AsNoTracking().MinAsync(t => (DateOnly?)t.TransactionDate, cancellationToken);
            model.CompleteAsOf = (await CongressReader.AsOfAsync(context, cancellationToken)).Trades;

            var trades = await context.CongressTrades.AsNoTracking()
                .Where(t => t.TransactionDate >= request.From && t.TransactionDate <= request.To)
                .Select(t => new { t.Bioguide, t.MemberSlug, t.Type, t.Count, t.TransactionDate, t.DisclosureDate })
                .ToListAsync(cancellationToken);
            var terms = await CongressReader.TermsAsync(context, trades.Select(t => t.Bioguide), cancellationToken);

            model.Trades = trades.Sum(t => t.Count);
            model.Purchases = trades.Where(t => GetCongressTradesPageQueryHandler.IsPurchase(t.Type)).Sum(t => t.Count);
            model.Sales = trades.Where(t => GetCongressTradesPageQueryHandler.IsSale(t.Type)).Sum(t => t.Count);

            var byParty = trades.GroupBy(t => t.Bioguide == null ? NotMatched : CongressReader.PartyOn(terms, t.Bioguide, t.TransactionDate) ?? "Party not recorded")
                .ToDictionary(g => g.Key, g => g.ToList());
            foreach (var party in MajorParties) byParty.TryAdd(party, []);
            model.ByParty = [.. byParty
                .OrderBy(p => p.Key == NotMatched ? 2 : MajorParties.Contains(p.Key) ? 0 : 1).ThenBy(p => p.Key, StringComparer.Ordinal)
                .Select(p => new PartyCountModel(p.Key, p.Value.Select(t => t.Bioguide ?? t.MemberSlug).Distinct().Count(), p.Value.Sum(t => t.Count),
                    p.Value.Where(t => GetCongressTradesPageQueryHandler.IsPurchase(t.Type)).Sum(t => t.Count),
                    p.Value.Where(t => GetCongressTradesPageQueryHandler.IsSale(t.Type)).Sum(t => t.Count)))];

            var days = trades.Select(t => t.DisclosureDate.DayNumber - t.TransactionDate.DayNumber).Order().ToList();
            var onTime = days.Count(d => d <= CongressReader.DisclosureLimitDays);
            model.OnTime = new OnTimeModel(days.Count, onTime, days.Count - onTime, CongressReader.DisclosureLimitDays);
            model.MedianDaysToDisclose = days.Count == 0 ? null : days[(days.Count - 1) / 2];
            return model;
        }
    }
}
