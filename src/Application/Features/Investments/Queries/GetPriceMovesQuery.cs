using Elysian.Domain.Security;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Interfaces;

using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Investments.Queries
{
    /// <summary>
    /// How symbols moved between two dates, from the closes saved for what the person holds or watches (and SPY), for
    /// the assistant's get_price_moves (robsmitha.com docs/markets-assistant-review.md, Phase 1). With
    /// <see cref="Portfolio"/>, also how today's holdings would have moved over the same dates.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    /// <param name="FetchIfMissing">
    /// The assistant's, once a question: the first symbol nobody holds or watches has its history fetched now
    /// (<see cref="IMarketHistory.FillNowAsync"/>); any other such symbol says one at a time
    /// </param>
    public record GetPriceMovesQuery(List<string> Symbols, DateOnly From, DateOnly To, List<string> Measures, bool Portfolio = false,
        bool FetchIfMissing = false) : IRequest<PriceMovesModel>;

    public static class PriceMeasures
    {
        public const string Change = "change";
        public const string TotalReturn = "total_return";
        public const string BestWorstDays = "best_worst_days";
        public const string BiggestDrop = "biggest_drop";
        public const string Swings = "swings";
        public const string MovesTogether = "moves_together";

        public static readonly IReadOnlyList<string> All = [Change, TotalReturn, BestWorstDays, BiggestDrop, Swings, MovesTogether];
    }

    public static class MoveStates
    {
        public const string Ok = "ok";
        /// <summary>Neither held nor watched, so no closes are kept for it</summary>
        public const string NotKept = "not-kept";
        /// <summary>Just added: two years of closes are being filled in</summary>
        public const string Loading = "loading";
        /// <summary>Not kept, and another symbol's history was already fetched for this question</summary>
        public const string OneAtATime = "one-at-a-time";
    }

    public class GetPriceMovesQueryValidator : AbstractValidator<GetPriceMovesQuery>
    {
        public const int MaxSymbols = 3;

        public GetPriceMovesQueryValidator()
        {
            RuleFor(q => q.Symbols).NotNull().Must(s => s.Count <= MaxSymbols).WithMessage($"At most {MaxSymbols} symbols at a time.");
            RuleForEach(q => q.Symbols).Must(s => s != null && InvestmentMath.IsSymbol(InvestmentMath.Normalize(s)))
                .WithMessage("That isn't a symbol: use letters, numbers, a dot or a dash, up to 12.");
            RuleFor(q => q).Must(q => q.Symbols.Count > 0 || q.Portfolio).WithMessage("Name a symbol, or ask about the portfolio.");
            RuleFor(q => q.To).GreaterThan(q => q.From).WithMessage("The end date must be after the start date.");
            RuleFor(q => q.Measures).NotNull();
            RuleForEach(q => q.Measures).Must(m => PriceMeasures.All.Contains(m))
                .WithMessage($"Measures are {string.Join(", ", PriceMeasures.All)}.");
        }
    }

    public class GetPriceMovesQueryHandler(ElysianContext context, IMarketData market, IMarketHistory history, IClaimsPrincipalAccessor principal)
        : IRequestHandler<GetPriceMovesQuery, PriceMovesModel>
    {
        /// <summary>Asks for closes this far before the start, so a start on a weekend or holiday finds the day before</summary>
        private const int Lead = 10;

        /// <summary>A holding whose window starts or ends further than this from SPY's is left out of the portfolio's</summary>
        private const int PortfolioSlackDays = 3;

        public async Task<PriceMovesModel> Handle(GetPriceMovesQuery request, CancellationToken cancellationToken)
        {
            var userId = principal.UserId!;
            var lots = await HoldingLots.ForUserAsync(context, userId, cancellationToken);
            var watch = await WatchList.ForUserAsync(context, userId, cancellationToken);
            var state = await market.GetMarketStateAsync(MarketCaller.Page, cancellationToken);
            var today = state.NewYorkDate;

            var held = lots.Where(l => !string.IsNullOrWhiteSpace(l.Ticker) && !l.IsCash && l.Quantity > 0)
                .Select(l => InvestmentMath.Normalize(l.Ticker!)).ToHashSet();
            var tracked = held.Concat(watch.Select(w => InvestmentMath.Normalize(w.Symbol))).Append(InvestmentMath.MarketSymbol).ToHashSet();

            var measures = request.Measures.Count == 0 ? [PriceMeasures.Change] : request.Measures.Distinct().ToList();
            var wanted = request.Symbols.Select(InvestmentMath.Normalize).Append(InvestmentMath.MarketSymbol).Distinct().ToList();

            var series = new Dictionary<string, Series>();
            var fetchLeft = request.FetchIfMissing;
            foreach (var symbol in wanted)
            {
                series[symbol] = await SeriesAsync(symbol, tracked.Contains(symbol), fetchLeft, request.FetchIfMissing, request.From, request.To, today, cancellationToken);
                if (series[symbol].Fetched) fetchLeft = false;
            }

            var spy = series[InvestmentMath.MarketSymbol];
            var spyMoves = spy.Window == null ? [] : PriceMath.DailyMoves(spy.Closes, spy.Window);
            var results = new List<SymbolMovesModel>();
            foreach (var symbol in wanted)
            {
                results.Add(await MovesAsync(symbol, series[symbol], measures, symbol == InvestmentMath.MarketSymbol ? null : spy, spyMoves, cancellationToken));
            }

            PortfolioMoveModel? portfolio = null;
            if (request.Portfolio)
            {
                portfolio = await PortfolioAsync(lots, held, request, today, spy, series, cancellationToken);
            }
            return new PriceMovesModel(today, results, portfolio);
        }

        /// <param name="Fetched">Its history was asked of Massive for this question</param>
        private sealed record Series(string Symbol, string State, int? ReadyInMinutes, List<CloseModel> Closes, PriceHistory Raw,
            PriceWindow? Window, string? Problem, bool Fetched = false);

        /// <param name="fetch">Fetch its history now if nobody holds or watches it and it isn't kept</param>
        /// <param name="mayFetch">The caller fetches missing histories, one a question</param>
        private async Task<Series> SeriesAsync(string symbol, bool tracked, bool fetch, bool mayFetch, DateOnly from, DateOnly to, DateOnly today, CancellationToken ct)
        {
            var empty = new PriceHistory([], []);
            var fetched = false;
            if (!tracked)
            {
                // Kept already: someone else holds or watches it, or it was asked about lately
                var kept = await history.GetAsync(symbol, false, today, ct);
                // Not kept, or left loading by an earlier question that couldn't get Massive's calls: try now
                if (fetch && kept.State is HistoryStates.NotTracked or HistoryStates.Loading)
                {
                    kept = await history.FillNowAsync(symbol, today, ct);
                    fetched = true;
                }
                else if (kept.State == HistoryStates.NotTracked)
                {
                    return new Series(symbol, mayFetch ? MoveStates.OneAtATime : MoveStates.NotKept, null, [], empty, null, null);
                }
                if (kept.State == HistoryStates.Loading) return new Series(symbol, MoveStates.Loading, kept.ReadyInMinutes, [], empty, null, null, fetched);
                if (kept.State != HistoryStates.Ready) return new Series(symbol, WindowProblems.NoHistory, null, [], empty, null, WindowProblems.NoHistory, fetched);
            }
            var raw = await market.GetClosesAsync(symbol, from.AddDays(-Lead), ct);
            var (closes, _) = InvestmentStock.Closes(raw);
            if (closes.Count == 0)
            {
                var saved = await history.GetAsync(symbol, true, today, ct);
                return saved.State == HistoryStates.Loading
                    ? new Series(symbol, MoveStates.Loading, saved.ReadyInMinutes, [], raw, null, null, fetched)
                    : new Series(symbol, WindowProblems.NoHistory, null, [], raw, null, WindowProblems.NoHistory, fetched);
            }
            var (window, problem) = PriceMath.Window(closes, from, to, today);
            return new Series(symbol, problem ?? MoveStates.Ok, null, closes, raw, window, problem, fetched);
        }

        /// <param name="spy">SPY's closes, for moving together and for its line on the chart; null for SPY itself</param>
        private async Task<SymbolMovesModel> MovesAsync(string symbol, Series s, List<string> measures, Series? spy, List<DayMove> spyMoves, CancellationToken ct)
        {
            var model = new SymbolMovesModel
            {
                Symbol = symbol,
                State = s.State,
                ReadyInMinutes = s.ReadyInMinutes,
                FetchedNow = s.Fetched,
                HistoryStarts = s.Closes.Count > 0 ? s.Closes[0].Date : null,
                LastSaved = s.Closes.Count > 0 ? s.Closes[^1].Date : null,
            };
            if (s.Window is not { } w) return model;

            var dividends = PriceMath.AdjustDividends(await history.GetDividendsAsync(symbol, w.From, w.To, ct), s.Raw.Splits);
            var moves = PriceMath.DailyMoves(s.Closes, w);
            var want = measures.ToHashSet();
            var indexed = PriceMath.Indexed(s.Closes, w);

            return model with
            {
                Window = w,
                EndSource = s.Raw.Closes.LastOrDefault(c => c.Date == w.To)?.Source,
                ChangePercent = PriceMath.Change(w.StartClose, w.EndClose),
                TotalReturnPercent = want.Contains(PriceMeasures.TotalReturn) ? PriceMath.TotalReturn(s.Closes, dividends, w) : null,
                DividendsPerShare = want.Contains(PriceMeasures.TotalReturn) && dividends.Count > 0 ? PriceMath.DividendsIn(dividends, w) : null,
                BestDays = want.Contains(PriceMeasures.BestWorstDays) ? PriceMath.BestDays(moves) : null,
                WorstDays = want.Contains(PriceMeasures.BestWorstDays) ? PriceMath.WorstDays(moves) : null,
                BiggestDrop = want.Contains(PriceMeasures.BiggestDrop) ? PriceMath.BiggestDrop(s.Closes, w) : null,
                Swings = want.Contains(PriceMeasures.Swings) ? PriceMath.SwingsOf(moves) : null,
                MovesTogetherWithSpy = want.Contains(PriceMeasures.MovesTogether) && spy != null ? PriceMath.MovesTogether(moves, spyMoves) : null,
                SplitsAdjusted = [.. s.Raw.Splits.Where(x => x.Date > w.From).Select(x => new SplitModel(x.Date, x.Factor))],
                Indexed = indexed,
                SpyIndexed = spy?.Window is { } sw ? PriceMath.IndexedOn(spy.Closes, sw, indexed.Select(c => c.Date)) : null,
            };
        }

        private async Task<PortfolioMoveModel?> PortfolioAsync(List<HoldingLot> lots, HashSet<string> held, GetPriceMovesQuery request, DateOnly today,
            Series spy, Dictionary<string, Series> series, CancellationToken ct)
        {
            var shares = lots.Where(l => !string.IsNullOrWhiteSpace(l.Ticker) && !l.IsCash && l.Quantity > 0 && InvestmentMath.IsDollars(l))
                .GroupBy(l => InvestmentMath.Normalize(l.Ticker!))
                .ToDictionary(g => g.Key, g => g.Sum(l => l.Quantity));
            var leftOut = lots.Where(l => l.IsCash || string.IsNullOrWhiteSpace(l.Ticker) || !InvestmentMath.IsDollars(l))
                .Select(l => l.IsCash ? "Cash" : l.Name ?? l.Ticker ?? "A holding").Distinct().ToList();
            if (shares.Count == 0) return null;

            decimal start = 0, end = 0;
            var included = new List<string>();
            foreach (var (symbol, count) in shares.OrderBy(p => p.Key))
            {
                if (!series.TryGetValue(symbol, out var s))
                {
                    s = await SeriesAsync(symbol, held.Contains(symbol), false, false, request.From, request.To, today, ct);
                    series[symbol] = s;
                }
                var w = s.Window;
                var lined = w != null && (spy.Window == null
                    || (Math.Abs(w.From.DayNumber - spy.Window.From.DayNumber) <= PortfolioSlackDays
                        && Math.Abs(w.To.DayNumber - spy.Window.To.DayNumber) <= PortfolioSlackDays));
                if (!lined || w == null)
                {
                    leftOut.Add(symbol);
                    continue;
                }
                start += count * w.StartClose;
                end += count * w.EndClose;
                included.Add(symbol);
            }
            if (start <= 0) return new PortfolioMoveModel(request.From, request.To, null, null, null, null, included, leftOut, null);
            var from = spy.Window?.From ?? request.From;
            var to = spy.Window?.To ?? request.To;
            return new PortfolioMoveModel(from, to, Math.Round(start, 2, MidpointRounding.AwayFromZero), Math.Round(end, 2, MidpointRounding.AwayFromZero),
                Math.Round(end - start, 2, MidpointRounding.AwayFromZero), PriceMath.Change(start, end), included, leftOut,
                spy.Window is { } sw ? PriceMath.Change(sw.StartClose, sw.EndClose) : null);
        }
    }
}
