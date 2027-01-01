using Elysian.Application.Interfaces;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Investments.Commands
{
    /// <summary>
    /// Saves today's close for every symbol this tenant holds, and for the S&amp;P 500's stand-in, from Finnhub's quote
    /// just after the close, so the chart has today the same evening. Massive's bar for the day replaces it that night
    /// (SaveMarketHistoryCommand). Run as a tenant job several times each weekday evening; a run that finds the day
    /// done makes no calls.
    ///
    /// Closes are shared market data (no tenant), so a symbol another tenant's run already saved is skipped.
    /// The day's quote also carries the previous close, which mends a day the job missed, corrects a close saved
    /// a few cents off, and shows a split: on the day of a split the provider's previous close is adjusted, so it
    /// stops matching the one saved by about the split's ratio.
    /// </summary>
    /// <returns>What was done, in a line for the log</returns>
    public record SaveMarketClosesCommand : IRequest<string>;

    public class SaveMarketClosesCommandHandler(ElysianContext context, PlatformContext platform, IMarketData market,
        IMarketFacts facts, MarketJobPacing pacing, TimeProvider clock, ILogger<SaveMarketClosesCommandHandler> logger) : IRequestHandler<SaveMarketClosesCommand, string>
    {
        /// <summary>The close is settled a little after 4 PM; runs before this do nothing</summary>
        public static readonly TimeOnly EarliestRun = new(16, 20);

        public const int MaxPasses = 5;

        /// <summary>Common split ratios (and, upside down, reverse splits)</summary>
        private static readonly decimal[] SplitRatios = [1.5m, 2m, 3m, 4m, 5m, 8m, 10m, 15m, 20m, 25m, 50m];

        public async Task<string> Handle(SaveMarketClosesCommand request, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var newYork = MarketTime.ToNewYork(now);
            var today = DateOnly.FromDateTime(newYork);
            if (!MarketTime.IsWeekday(today)) return "Not a trading day";
            if (TimeOnly.FromDateTime(newYork) < EarliestRun) return "Before today's close";

            var state = await market.GetMarketStateAsync(MarketCaller.Job, cancellationToken);
            if (state.Holiday != null) return "The market is closed today";
            if (state.IsOpen || state.Session == "regular") return "The market is still open";

            var (symbols, stocks) = await HoldingLots.TenantSymbolsAsync(context, cancellationToken);
            var done = await platform.MarketCloses.Where(c => c.TradingDate == today && symbols.Contains(c.Symbol))
                .Select(c => c.Symbol).ToListAsync(cancellationToken);
            var remaining = symbols.Except(done).ToList();
            var alreadySaved = remaining.Count == 0;
            var (saved, notTraded) = alreadySaved ? (0, 0) : await SaveClosesAsync(remaining, state, today, now, cancellationToken);

            // Then tomorrow morning's first visit costs only prices: the ranges and earnings dates are ready
            var (ranges, calendars, warmLeft) = await WarmAsync(symbols, stocks, today, cancellationToken);

            await ForgetOldMarketDataAsync(now, cancellationToken);

            var line = alreadySaved ? "Today's closes are already saved"
                : $"Saved {saved} close(s)" + (remaining.Count > 0 ? $"; {remaining.Count} left for the next run" : "")
                    + (notTraded > 0 ? $"; {notTraded} didn't trade today" : "");
            if (ranges + calendars > 0) line += $"; refreshed {ranges} 52-week range(s) and {calendars} earnings calendar(s)";
            if (warmLeft > 0) line += $"; {warmLeft} to refresh next run";
            if (remaining.Count > 0 || warmLeft > 0) logger.LogInformation("Market closes: {Line}", line);
            return line;
        }

        /// <summary>A day's answers older than this are refreshed in the evening, so they last until the next one</summary>
        public static readonly TimeSpan WarmOlderThan = TimeSpan.FromHours(20);

        private async Task<(int Ranges, int Calendars, int Left)> WarmAsync(List<string> symbols, List<string> stocks, DateOnly today,
            CancellationToken cancellationToken)
        {
            var ranges = 0;
            var calendars = 0;
            List<string> rangesLeft = [.. symbols];
            List<string> calendarsLeft = [.. stocks];
            var read = new Dictionary<string, IReadOnlyList<EarningsDate>>();
            for (var pass = 0; pass < MaxPasses && rangesLeft.Count + calendarsLeft.Count > 0; pass++)
            {
                TimeSpan? wait = null;
                if (rangesLeft.Count > 0)
                {
                    var batch = await market.GetMetricsAsync(rangesLeft, MarketCaller.Job, cancellationToken, WarmOlderThan);
                    ranges += batch.Fetched;
                    rangesLeft = [.. batch.Waiting];
                    wait = batch.RetryAfter;
                }
                if (rangesLeft.Count == 0 && calendarsLeft.Count > 0)
                {
                    var batch = await market.GetEarningsAsync(calendarsLeft, today, MarketCaller.Job, cancellationToken, WarmOlderThan);
                    calendars += batch.Fetched;
                    calendarsLeft = [.. batch.Waiting];
                    foreach (var (symbol, calendar) in batch.Values.Where(v => !batch.Waiting.Contains(v.Key))) read[symbol] = calendar;
                    wait = batch.RetryAfter;
                }
                if (rangesLeft.Count + calendarsLeft.Count == 0) break;
                await pacing.WaitAsync(wait ?? TimeSpan.FromMinutes(1), cancellationToken);
            }
            // What is expected of each coming report, kept from today: Finnhub replaces an estimate and never gives the old one
            await facts.SaveCalendarsAsync(read, today, cancellationToken);
            return (ranges, calendars, rangesLeft.Count + calendarsLeft.Count);
        }

        /// <param name="remaining">Symbols still without today's close; what is left in it is for the next run</param>
        private async Task<(int Saved, int NotTraded)> SaveClosesAsync(List<string> remaining, MarketState state, DateOnly today, DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            var recentFrom = today.AddDays(-10);
            var recent = await platform.MarketCloses.Where(c => remaining.Contains(c.Symbol) && c.TradingDate >= recentFrom && c.TradingDate < today)
                .ToListAsync(cancellationToken);
            // A split already recorded today, or one of Massive's from the last week that Finnhub notices a day
            // later: a second record would apply the same split twice
            var weekAgo = today.AddDays(-7);
            var splits = await platform.MarketSplits.Where(s => remaining.Contains(s.Symbol)
                    && (s.EffectiveDate == today || (s.Source == MarketSplit.FromMassive && s.EffectiveDate >= weekAgo && s.EffectiveDate <= today)))
                .Select(s => s.Symbol).ToListAsync(cancellationToken);

            var saved = 0;
            var notTraded = 0;
            for (var pass = 0; pass < MaxPasses && remaining.Count > 0; pass++)
            {
                var batch = await market.GetQuotesAsync(remaining, state, MarketCaller.Job, cancellationToken);
                foreach (var symbol in remaining.ToList())
                {
                    if (batch.Unknown.Contains(symbol))
                    {
                        remaining.Remove(symbol);
                        continue;
                    }
                    if (!batch.Quotes.TryGetValue(symbol, out var quote) || !quote.IsFresh) continue;

                    remaining.Remove(symbol);
                    if (MarketTime.NewYorkDate(quote.QuotedAt) != today)
                    {
                        // No trade today (a halted stock): there is no close to save for today
                        notTraded++;
                        continue;
                    }

                    platform.MarketCloses.Add(new MarketClose { Symbol = symbol, TradingDate = today, Close = quote.Price, Source = MarketClose.FromQuote, SavedAt = now });
                    saved++;
                    UsePreviousClose(symbol, quote.PreviousClose, today, recent.Where(c => c.Symbol == symbol).ToList(), splits, now);
                }
                await platform.SaveChangesAsync(cancellationToken);

                if (remaining.Count == 0 || batch.Waiting.Count == 0) break;
                await pacing.WaitAsync(batch.RetryAfter ?? TimeSpan.FromMinutes(1), cancellationToken);
            }
            return (saved, notTraded);
        }

        /// <summary>What today's previous close says about the close saved before it</summary>
        private void UsePreviousClose(string symbol, decimal previousClose, DateOnly today, List<MarketClose> recent, List<string> splitsToday, DateTimeOffset now)
        {
            if (previousClose <= 0) return;
            var last = recent.OrderByDescending(c => c.TradingDate).FirstOrDefault();
            if (last == null) return;

            var ratio = last.Close / previousClose;
            if (SplitRatio(ratio) is decimal factor)
            {
                if (!splitsToday.Contains(symbol))
                {
                    platform.MarketSplits.Add(new MarketSplit { Symbol = symbol, EffectiveDate = today, Factor = factor, DetectedAt = now });
                    splitsToday.Add(symbol);
                }
                return;
            }

            var lastTradingDay = MarketTime.PreviousWeekday(today);
            if (last.TradingDate == lastTradingDay)
            {
                // The official close, which can settle a few cents from the price saved just after 4 PM. Massive's
                // bar is already the official close and wins over Finnhub's, so it is never corrected.
                if (last.Source != MarketClose.FromMassive && last.Close != previousClose && Math.Abs(ratio - 1) <= 0.02m) last.Close = previousClose;
                return;
            }

            // One weekday missed between two saved closes: today's previous close is that day's close. If the
            // missed day was a holiday nothing traded, the previous close equals the last one saved, and nothing
            // is filled in.
            if (last.TradingDate == MarketTime.PreviousWeekday(lastTradingDay) && previousClose != last.Close)
            {
                platform.MarketCloses.Add(new MarketClose { Symbol = symbol, TradingDate = lastTradingDay, Close = previousClose, Source = MarketClose.FromPreviousClose, SavedAt = now });
            }
        }

        /// <summary>
        /// The split ratio that old ÷ new is within 1.5% of, when that is far from 1 (a real 30% fall isn't a split)
        /// </summary>
        public static decimal? SplitRatio(decimal oldOverNew)
        {
            if (oldOverNew <= 0 || Math.Abs(oldOverNew - 1) <= 0.3m) return null;
            foreach (var ratio in SplitRatios)
            {
                foreach (var candidate in new[] { ratio, 1 / ratio })
                {
                    if (Math.Abs(oldOverNew / candidate - 1) <= 0.015m) return Math.Round(candidate, 8);
                }
            }
            return null;
        }

        /// <summary>Saved answers no one has asked about in 90 days: their symbols aren't held or watched any more</summary>
        private async Task ForgetOldMarketDataAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var before = now.AddDays(-90);
            var old = await platform.MarketData.Where(e => e.FetchedAt < before).ToListAsync(cancellationToken);
            if (old.Count == 0) return;
            platform.MarketData.RemoveRange(old);
            await platform.SaveChangesAsync(cancellationToken);
        }
    }
}
