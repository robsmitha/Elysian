using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;

namespace Elysian.Application.Features.Investments.Queries
{
    /// <summary>
    /// When the stocks someone holds or watches report earnings in the next 90 days. Funds don't report, so
    /// they aren't asked about. Loaded beside the page's prices, never holding them up.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetInvestmentEarningsQuery : IRequest<EarningsModel>;

    public class GetInvestmentEarningsQueryHandler(ElysianContext context, IMarketData market, IClaimsPrincipalAccessor principal)
        : IRequestHandler<GetInvestmentEarningsQuery, EarningsModel>
    {
        public async Task<EarningsModel> Handle(GetInvestmentEarningsQuery request, CancellationToken cancellationToken)
        {
            var userId = principal.UserId!;
            var lots = await HoldingLots.ForUserAsync(context, userId, cancellationToken);
            var watch = await WatchList.ForUserAsync(context, userId, cancellationToken);
            var state = await market.GetMarketStateAsync(MarketCaller.Page, cancellationToken);
            var today = state.NewYorkDate;

            var held = HoldingLots.StockSymbols(lots);
            var names = new Dictionary<string, string>();
            foreach (var lot in lots.Where(l => l.Ticker != null && !string.IsNullOrWhiteSpace(l.Name)))
            {
                names.TryAdd(InvestmentMath.Normalize(lot.Ticker!), lot.Name!);
            }
            foreach (var w in watch) names.TryAdd(w.Symbol, w.Name);

            var stocks = held.Concat(watch.Where(w => w.Kind == HoldingKinds.Stock).Select(w => w.Symbol)).Distinct().ToList();
            var batch = await market.GetEarningsAsync(stocks, today, MarketCaller.Page, cancellationToken);

            var last = today.AddDays(90);
            var upcoming = new List<UpcomingEarningsModel>();
            var noDate = new List<string>();
            foreach (var symbol in stocks)
            {
                if (!batch.Values.TryGetValue(symbol, out var dates))
                {
                    continue;   // still waiting: not "no date"
                }
                var next = dates.Where(d => d.Date >= today && d.Date <= last && d.EpsActual == null).OrderBy(d => d.Date).FirstOrDefault();
                if (next == null)
                {
                    noDate.Add(symbol);
                    continue;
                }
                upcoming.Add(new UpcomingEarningsModel(symbol, names.GetValueOrDefault(symbol, symbol), held.Contains(symbol), next.Date,
                    next.Hour, next.EpsEstimate));
            }

            return new EarningsModel
            {
                Upcoming = [.. upcoming.OrderBy(u => u.Date).ThenBy(u => u.Hour == EarningsHours.AfterClose).ThenBy(u => u.Symbol, StringComparer.Ordinal)],
                NoDate = [.. noDate.Order(StringComparer.Ordinal)],
                Pending = batch.Waiting.Count > 0,
                RetryAfterSeconds = batch.Waiting.Count > 0 && batch.RetryAfter is TimeSpan wait ? (int)Math.Ceiling(wait.TotalSeconds) : null,
            };
        }
    }

    /// <summary>
    /// US stocks and funds matching what someone typed, to add to their watch list. Each result says whether
    /// it is already held or watched.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record SearchInvestmentSymbolsQuery(string Q) : IRequest<SymbolSearchModel>;

    public class SearchInvestmentSymbolsQueryValidator : AbstractValidator<SearchInvestmentSymbolsQuery>
    {
        public SearchInvestmentSymbolsQueryValidator()
        {
            RuleFor(q => q.Q).Must(q => !string.IsNullOrWhiteSpace(q) && q.Trim().Length <= 40)
                .WithMessage("Type a company name or a symbol, up to 40 characters.");
        }
    }

    public class SearchInvestmentSymbolsQueryHandler(ElysianContext context, IMarketData market, IClaimsPrincipalAccessor principal)
        : IRequestHandler<SearchInvestmentSymbolsQuery, SymbolSearchModel>
    {
        public async Task<SymbolSearchModel> Handle(SearchInvestmentSymbolsQuery request, CancellationToken cancellationToken)
        {
            var search = await market.SearchAsync(request.Q.Trim(), cancellationToken);
            if (search.Matches.Count == 0)
            {
                return new SymbolSearchModel
                {
                    RetryAfterSeconds = search.RetryAfter is TimeSpan wait ? Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)) : null,
                    ProviderDown = search.ProviderFailed,
                };
            }

            var userId = principal.UserId!;
            var held = InvestmentMath.SymbolsFor(await HoldingLots.ForUserAsync(context, userId, cancellationToken)).ToHashSet();
            var watching = (await WatchList.ForUserAsync(context, userId, cancellationToken)).Select(w => w.Symbol).ToHashSet();
            return new SymbolSearchModel
            {
                Results = [.. search.Matches.Select(m => new SymbolResultModel(m.Symbol, m.Name, m.Kind, held.Contains(m.Symbol), watching.Contains(m.Symbol)))],
            };
        }
    }
}
