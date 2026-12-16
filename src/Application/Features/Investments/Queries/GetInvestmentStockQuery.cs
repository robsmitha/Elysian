using Elysian.Application.Exceptions;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;

namespace Elysian.Application.Features.Investments.Queries
{
    /// <summary>
    /// One stock or fund's page: its price, what the person holds of it (the same figures as their row on the
    /// Investments page), returns against the S&amp;P 500, the closes saved, and, for a stock, EPS, analysts'
    /// ratings, key numbers, insiders' trades, the next report and its recent 8-Ks. Asked again each minute while the market is open.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetInvestmentStockQuery(string Symbol) : IRequest<StockModel>;

    public class GetInvestmentStockQueryValidator : AbstractValidator<GetInvestmentStockQuery>
    {
        public GetInvestmentStockQueryValidator()
        {
            RuleFor(q => q.Symbol).Must(s => s != null && InvestmentMath.IsSymbol(InvestmentMath.Normalize(s)))
                .WithMessage("That isn't a symbol: use letters, numbers, a dot or a dash, up to 12.");
        }
    }

    public class GetInvestmentStockQueryHandler(ElysianContext context, IMarketData market, IMarketHistory marketHistory, IFilingData filingData,
        IClaimsPrincipalAccessor principal)
        : IRequestHandler<GetInvestmentStockQuery, StockModel>
    {
        public async Task<StockModel> Handle(GetInvestmentStockQuery request, CancellationToken cancellationToken)
        {
            var symbol = InvestmentMath.Normalize(request.Symbol);
            var userId = principal.UserId!;
            var lots = await HoldingLots.ForUserAsync(context, userId, cancellationToken);
            var watch = await WatchList.ForUserAsync(context, userId, cancellationToken);
            var state = await market.GetMarketStateAsync(MarketCaller.Page, cancellationToken);
            var today = state.NewYorkDate;

            // Every holding's price, so its share of the whole is the same as on the Investments page; usually
            // all saved from the page this one was opened from
            var quotes = await market.GetQuotesAsync([.. InvestmentMath.SymbolsFor(lots).Append(symbol).Distinct()], state, MarketCaller.Page, cancellationToken);
            var page = InvestmentMath.Build(lots, quotes, state);
            var row = page.Holdings.Concat(page.Other).FirstOrDefault(r => r.Symbol == symbol);
            var watched = watch.FirstOrDefault(w => w.Symbol == symbol);
            if (row == null && watched == null && quotes.Unknown.Contains(symbol))
            {
                throw new NotFoundException($"Finnhub doesn't have {symbol} as a US stock or fund.");
            }

            var metrics = await market.GetMetricsAsync([symbol, InvestmentMath.MarketSymbol], MarketCaller.Page, cancellationToken, withKeyNumbers: true);

            // A fund is known from the brokerage or the watch list; otherwise Finnhub's profile says, by having none
            string? kind = row?.Kind switch
            {
                HoldingKinds.Stock => HoldingKinds.Stock,
                HoldingKinds.Fund or HoldingKinds.MutualFund => HoldingKinds.Fund,
                _ => watched?.Kind
            };
            DataBatch<CompanyProfile>? profiles = null;
            if (kind != HoldingKinds.Fund)
            {
                profiles = await market.GetProfilesAsync([symbol], MarketCaller.Page, cancellationToken);
                kind ??= profiles.Values.TryGetValue(symbol, out var found) && found.Name == null ? HoldingKinds.Fund : HoldingKinds.Stock;
            }
            var profile = profiles?.Values.GetValueOrDefault(symbol);
            var isStock = kind == HoldingKinds.Stock;

            DataBatch<IReadOnlyList<EpsQuarter>>? eps = null;
            DataBatch<IReadOnlyList<AnalystRatings>>? ratings = null;
            DataBatch<IReadOnlyList<InsiderTrade>>? insiders = null;
            DataBatch<IReadOnlyList<EarningsDate>>? calendar = null;
            DataBatch<IReadOnlyList<CompanyFiling>>? filings = null;
            if (isStock)
            {
                eps = await market.GetEpsAsync([symbol], MarketCaller.Page, cancellationToken);
                calendar = await market.GetEarningsAsync([symbol], today, MarketCaller.Page, cancellationToken);
                ratings = await market.GetRatingsAsync([symbol], MarketCaller.Page, cancellationToken);
                insiders = await market.GetInsiderTradesAsync([symbol], today, MarketCaller.Page, cancellationToken);
                filings = await filingData.GetAsync([symbol], MarketCaller.Page, cancellationToken);
            }

            // Two years from Massive, read from what the history job saved: a page never calls Massive
            var history = await market.GetClosesAsync(symbol, today.AddYears(-2), cancellationToken);
            var tracked = row != null || watched != null || symbol == InvestmentMath.MarketSymbol;
            var saved = await marketHistory.GetAsync(symbol, tracked, today, cancellationToken);
            var loading = saved.State == HistoryStates.Loading;
            var (closes, gaps) = InvestmentStock.Closes(history);

            var quote = quotes.Quotes.GetValueOrDefault(symbol);
            var metric = metrics.Values.GetValueOrDefault(symbol);
            var averageCost = row is { CostBasis: decimal cost, Shares: > 0 } ? Math.Round(cost / row.Shares, 4, MidpointRounding.AwayFromZero) : (decimal?)null;
            var trades = insiders?.Values.TryGetValue(symbol, out var found2) == true ? InvestmentStock.Insiders(found2) : default;

            var pending = new List<(string Part, TimeSpan? Retry)>();
            void Waiting<T>(DataBatch<T>? batch, string part, params string[] of)
            {
                if (batch != null && of.Any(batch.Waiting.Contains)) pending.Add((part, batch.RetryAfter));
            }
            if (quotes.Waiting.Contains(symbol)) pending.Add((StockParts.Quote, quotes.RetryAfter));
            Waiting(metrics, StockParts.Returns, symbol, InvestmentMath.MarketSymbol);
            Waiting(profiles, StockParts.Profile, symbol);
            Waiting(eps, StockParts.Eps, symbol);
            Waiting(ratings, StockParts.Ratings, symbol);
            Waiting(insiders, StockParts.Insiders, symbol);
            Waiting(calendar, StockParts.Earnings, symbol);
            Waiting(filings, StockParts.Filings, symbol);
            var retry = pending.Where(p => p.Retry != null).Select(p => p.Retry!.Value).DefaultIfEmpty().Min();

            return new StockModel
            {
                Symbol = symbol,
                Name = row?.Name ?? watched?.Name ?? profile?.Name ?? symbol,
                Exchange = profile?.Exchange,
                Industry = profile?.Industry,
                Kind = kind,
                Market = page.Market,
                Quote = quote == null ? null : new StockQuoteModel(quote.Price,
                    quote.PreviousClose > 0 ? Math.Round(quote.Price - quote.PreviousClose, 4, MidpointRounding.AwayFromZero) : null,
                    Round2(quote.ChangePercent), quote.Low is > 0 ? quote.Low : null, quote.High is > 0 ? quote.High : null, quote.QuotedAt,
                    quote.IsFresh ? PriceSources.Live : PriceSources.LastKnown),
                SpyChangePercent = page.Totals.SpyChangePercent,
                Position = row == null ? null : new StockPositionModel(row.Shares, row.Worth, row.WeightPercent, row.DayChange, row.CostBasis, row.Gain,
                    row.GainPercent, averageCost, row.PriceSource, row.Note, row.Accounts, row.BankPriceAsOf),
                Watching = watched != null,
                Returns = InvestmentStock.Returns(metric, metrics.Values.GetValueOrDefault(InvestmentMath.MarketSymbol)),
                Range52 = InvestmentMath.Range(metric, quote, averageCost),
                Closes = closes,
                Gaps = gaps,
                Splits = [.. history.Splits.Select(s => new SplitModel(s.Date, s.Factor))],
                History = new HistoryModel(saved.State, saved.ReadyInMinutes),
                LastDividend = Dividend(saved.LastDividend),
                NextDividend = Dividend(saved.NextDividend),
                Filings = isStock ? CompanyFilings.ForPage(filings?.Values.GetValueOrDefault(symbol), today) : null,
                Eps = !isStock ? null : [.. (eps?.Values.GetValueOrDefault(symbol) ?? []).Select(q => new EpsModel(q.Period, q.Expected, q.Actual, Round2(q.SurprisePercent)))],
                NextReport = isStock ? InvestmentStock.NextReport(calendar?.Values.GetValueOrDefault(symbol), today) : null,
                Ratings = isStock ? InvestmentStock.Ratings(ratings?.Values.GetValueOrDefault(symbol)) : null,
                KeyNumbers = isStock ? InvestmentStock.KeyNumbers(metric) : null,
                Insiders = isStock ? trades.Trades ?? [] : null,
                InsiderNet90Days = isStock && trades.Trades != null ? trades.Net : null,
                Pending = [.. pending.Select(p => p.Part)],
                RetryAfterSeconds = pending.Count > 0 && retry > TimeSpan.Zero ? (int)Math.Ceiling(retry.TotalSeconds) : null,
                // While two years of closes are on their way, the page asks every 2 minutes even with the market closed
                RefreshAfterSeconds = state.IsOpen ? 60 : loading ? 120 : null,
                ProviderDown = quotes.ProviderFailed || metrics.ProviderFailed || profiles?.ProviderFailed == true || eps?.ProviderFailed == true
                    || ratings?.ProviderFailed == true || insiders?.ProviderFailed == true || calendar?.ProviderFailed == true,
            };
        }

        private static decimal? Round2(decimal? value) => value is decimal v ? Math.Round(v, 2, MidpointRounding.AwayFromZero) : null;

        private static DividendModel? Dividend(CorporateDividend? d) => d == null ? null
            : new DividendModel(d.ExDividendDate, d.PayDate, d.CashAmount, d.Currency, d.Frequency > 0 ? d.Frequency : null,
                string.Equals(d.DistributionType, Domain.Data.MarketDividend.Special, StringComparison.OrdinalIgnoreCase));
    }
}
