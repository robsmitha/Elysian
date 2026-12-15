using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Investments.Queries
{
    /// <summary>
    /// Headlines from the last 3 days about what someone holds, watches, or one stock. Every headline comes back,
    /// with the ones matching their hidden phrases marked, so showing them needs no new request.
    /// </summary>
    /// <param name="Filter">all, holdings or watch; ignored when <paramref name="Symbol"/> is given</param>
    /// <param name="Symbol">One stock's headlines, for its page</param>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetInvestmentNewsQuery(string? Filter = null, string? Symbol = null) : IRequest<NewsModel>;

    public class GetInvestmentNewsQueryValidator : AbstractValidator<GetInvestmentNewsQuery>
    {
        public GetInvestmentNewsQueryValidator()
        {
            RuleFor(q => q.Filter).Must(f => f == null || f is NewsFilters.All or NewsFilters.Holdings or NewsFilters.Watch)
                .WithMessage("Choose all, holdings or watch.");
            RuleFor(q => q.Symbol).Must(s => s == null || InvestmentMath.IsSymbol(InvestmentMath.Normalize(s)))
                .WithMessage("That isn't a symbol: use letters, numbers, a dot or a dash, up to 12.");
        }
    }

    public class GetInvestmentNewsQueryHandler(ElysianContext context, IMarketData market, IClaimsPrincipalAccessor principal)
        : IRequestHandler<GetInvestmentNewsQuery, NewsModel>
    {
        /// <summary>Enough for a page; older ones are a scroll nobody makes</summary>
        public const int MaxItems = 40;

        public async Task<NewsModel> Handle(GetInvestmentNewsQuery request, CancellationToken cancellationToken)
        {
            var userId = principal.UserId!;
            var settings = await context.InvestmentSettings.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId, cancellationToken);
            var filter = new NewsFilterModel(NewsFilter.Read(settings?.HiddenHeadlinePhrases), settings?.HiddenHeadlinePhrases == null,
                settings?.ShowHiddenHeadlines ?? false);

            var symbols = await SymbolsAsync(request, userId, cancellationToken);
            if (symbols.Count == 0) return new NewsModel { Filter = filter };

            var state = await market.GetMarketStateAsync(MarketCaller.Page, cancellationToken);
            var batch = await market.GetNewsAsync(symbols, state.NewYorkDate, state.IsOpen, MarketCaller.Page, cancellationToken);

            // The same story about two of them comes once, with both
            var stories = new Dictionary<long, (NewsHeadline Item, SortedSet<string> Symbols)>();
            foreach (var symbol in symbols)
            {
                foreach (var item in batch.Values.GetValueOrDefault(symbol) ?? [])
                {
                    if (!stories.TryGetValue(item.Id, out var story))
                    {
                        story = (item, new SortedSet<string>(StringComparer.Ordinal));
                        stories[item.Id] = story;
                    }
                    story.Symbols.Add(symbol);
                }
            }

            var items = stories.Values
                .OrderByDescending(s => s.Item.At).ThenByDescending(s => s.Item.Id)
                .Take(MaxItems)
                .Select(s => new NewsItemModel(s.Item.Id, s.Item.Headline, s.Item.Source, s.Item.At, s.Item.Url, [.. s.Symbols],
                    NewsFilter.Hides(s.Item.Headline, filter.Phrases)))
                .ToList();

            return new NewsModel
            {
                Items = items,
                Filter = filter,
                HiddenCount = items.Count(i => i.Hidden),
                Pending = batch.Waiting.Count > 0,
                RetryAfterSeconds = batch.Waiting.Count > 0 && batch.RetryAfter is TimeSpan wait ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)) : null,
                ProviderDown = batch.ProviderFailed,
            };
        }

        private async Task<List<string>> SymbolsAsync(GetInvestmentNewsQuery request, string userId, CancellationToken cancellationToken)
        {
            if (request.Symbol != null) return [InvestmentMath.Normalize(request.Symbol)];

            var filter = request.Filter ?? NewsFilters.All;
            var held = filter == NewsFilters.Watch ? []
                : (await HoldingLots.ForUserAsync(context, userId, cancellationToken)).Where(InvestmentMath.CanPriceLive)
                    .Select(l => InvestmentMath.Normalize(l.Ticker!));
            var watched = filter == NewsFilters.Holdings ? []
                : (await WatchList.ForUserAsync(context, userId, cancellationToken)).Select(w => w.Symbol);
            return [.. held.Concat(watched).Distinct()];
        }
    }
}
