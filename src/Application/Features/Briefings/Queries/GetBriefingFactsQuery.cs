using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.CongressTrades.Models;
using Elysian.Application.Features.CongressTrades.Queries;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using MediatR;

namespace Elysian.Application.Features.Briefings.Queries
{
    /// <summary>
    /// Everything a digest is built from, for the signed-in person or a briefing run as them (<see cref="IPersonScope"/>).
    /// It asks the pages' own queries, so each one checks access again; insider trades and dividends are read from what
    /// the jobs saved, for the stocks the investments query returned.
    /// </summary>
    /// <param name="Since">The first New York date the briefing covers: Congress trades disclosed from then</param>
    /// <param name="LastWeek">The first digest of a week: also last week's moves</param>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetBriefingFactsQuery(DateOnly Today, DateOnly Since, IReadOnlyCollection<string> Sections, bool LastWeek) : IRequest<BriefingFacts>;

    public class GetBriefingFactsQueryHandler(ISender sender, IMarketData market, IMarketHistory history, TimeProvider clock)
        : IRequestHandler<GetBriefingFactsQuery, BriefingFacts>
    {
        /// <summary>Congress pages read at most, 20 groups each</summary>
        public const int CongressPagesMost = 10;

        public async Task<BriefingFacts> Handle(GetBriefingFactsQuery request, CancellationToken cancellationToken)
        {
            bool Has(string section) => request.Sections.Contains(section);
            var gatheredAt = clock.GetUtcNow();

            var investments = await sender.Send(new GetInvestmentsQuery(EveryMatch: true), cancellationToken);
            var stocks = BriefingEvents.Stocks(investments);
            var stockSymbols = stocks.Values.Where(s => s.IsStock).Select(s => s.Symbol).ToList();

            var filings = Has(BriefingSections.Filings) ? await sender.Send(new GetInvestmentFilingsQuery(), cancellationToken) : null;
            var earnings = Has(BriefingSections.Earnings) ? await sender.Send(new GetInvestmentEarningsQuery(), cancellationToken) : null;
            var economy = Has(BriefingSections.Economy) ? await sender.Send(new GetEconomyQuery(), cancellationToken) : null;

            var licensed = false;
            DateTimeOffset? congressAsOf = null;
            var trades = new List<TradeModel>();
            if (Has(BriefingSections.Congress))
            {
                for (var page = 1; page <= CongressPagesMost; page++)
                {
                    var list = await sender.Send(new GetCongressTradesQuery(null, null, page, DisclosedSince: request.Since, Mine: true), cancellationToken);
                    licensed = list.Licensed;
                    congressAsOf = list.AsOf.Trades;
                    trades.AddRange(list.Groups.SelectMany(g => g.Trades));
                    if (!list.More) break;
                }
            }

            Dictionary<string, IReadOnlyList<InsiderTrade>> insiders = [];
            List<string> insidersWaiting = [];
            var insidersFailed = false;
            if (Has(BriefingSections.Insiders) && stockSymbols.Count > 0)
            {
                var batch = await market.GetInsiderTradesAsync(stockSymbols, request.Today, MarketCaller.Page, cancellationToken);
                insiders = batch.Values.ToDictionary(v => v.Key, v => v.Value);
                insidersWaiting = [.. batch.Waiting.Order(StringComparer.Ordinal)];
                insidersFailed = batch.ProviderFailed;
            }

            var dividends = Has(BriefingSections.Dividends) && stocks.Count > 0
                ? await history.GetDividendsForAsync(stocks.Keys.ToList(), request.Today.AddDays(-400), cancellationToken)
                : [];

            var news = Has(BriefingSections.Headlines) && stocks.Values.Any(s => s.Owned)
                ? await sender.Send(new GetInvestmentNewsQuery(NewsFilters.Holdings), cancellationToken)
                : null;

            return new BriefingFacts
            {
                Today = request.Today,
                GatheredAt = gatheredAt,
                Investments = investments,
                Filings = filings,
                Earnings = earnings,
                Economy = economy,
                CongressLicensed = licensed,
                CongressTrades = licensed ? trades : [],
                CongressAsOf = congressAsOf,
                Insiders = insiders,
                InsidersNotChecked = insidersWaiting,
                InsidersProviderFailed = insidersFailed,
                Dividends = [.. dividends],
                News = news,
                LastWeek = request.LastWeek ? await LastWeekAsync(investments, request.Today, cancellationToken) : null,
            };
        }

        /// <summary>Today's live-priced holdings at last week's first and last closes, through the price-moves query</summary>
        private async Task<LastWeekFacts?> LastWeekAsync(InvestmentsModel investments, DateOnly today, CancellationToken cancellationToken)
        {
            var held = investments.Holdings.Where(h => h.Symbol != null && h.Shares > 0).ToList();
            if (held.Count == 0) return null;
            var monday = Briefings.BriefingSchedule.WeekStart(today).AddDays(-7);
            var from = monday.AddDays(-1);
            var to = monday.AddDays(4);
            while (!MarketCalendar.IsMarketDay(to) && to > monday) to = to.AddDays(-1);

            var portfolio = await sender.Send(new GetPriceMovesQuery([], from, to, [PriceMeasures.Change], Portfolio: true), cancellationToken);
            var moves = new List<LastWeekMove>();
            var leftOut = new List<string>();
            foreach (var chunk in held.Chunk(GetPriceMovesQueryValidator.MaxSymbols))
            {
                var answer = await sender.Send(new GetPriceMovesQuery([.. chunk.Select(h => h.Symbol!)], from, to, [PriceMeasures.Change]), cancellationToken);
                foreach (var row in chunk)
                {
                    var found = answer.Symbols.FirstOrDefault(s => s.Symbol == row.Symbol);
                    if (found?.Window is { } window)
                    {
                        moves.Add(new LastWeekMove(row.Symbol!, string.IsNullOrWhiteSpace(row.Name) ? row.Symbol! : row.Name, row.Shares,
                            window.StartClose, window.EndClose, found.ChangePercent));
                    }
                    else
                    {
                        leftOut.Add(row.Symbol!);
                    }
                }
            }
            // Closes from the Friday before to the week's last, so Monday's move counts; the week is told from its Monday
            return new LastWeekFacts(monday, to, portfolio.Portfolio?.StartWorth, moves, leftOut);
        }
    }
}
