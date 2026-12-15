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
    /// Saves today's close for every symbol this tenant holds, and for the S&amp;P 500's stand-in. The free market
    /// data plan has no price history, so these closes are the only history the charts will ever have. Run as a
    /// tenant job several times each weekday evening; a run that finds the day done makes no calls.
    ///
    /// Closes are shared market data (no tenant), so a symbol another tenant's run already saved is skipped.
    /// The day's quote also carries the previous close, which mends a day the job missed, corrects a close saved
    /// a few cents off, and shows a split: on the day of a split the provider's previous close is adjusted, so it
    /// stops matching the one saved by about the split's ratio.
    /// </summary>
    /// <returns>What was done, in a line for the log</returns>
    public record SaveMarketClosesCommand : IRequest<string>;

    public class SaveMarketClosesCommandHandler(ElysianContext context, PlatformContext platform, IMarketData market,
        MarketJobPacing pacing, TimeProvider clock, ILogger<SaveMarketClosesCommandHandler> logger) : IRequestHandler<SaveMarketClosesCommand, string>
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

            var symbols = await HoldingLots.TenantSymbolsAsync(context, cancellationToken);
            var done = await platform.MarketCloses.Where(c => c.TradingDate == today && symbols.Contains(c.Symbol))
                .Select(c => c.Symbol).ToListAsync(cancellationToken);
            var remaining = symbols.Except(done).ToList();
            if (remaining.Count == 0) return "Today's closes are already saved";

            var recentFrom = today.AddDays(-10);
            var recent = await platform.MarketCloses.Where(c => remaining.Contains(c.Symbol) && c.TradingDate >= recentFrom && c.TradingDate < today)
                .ToListAsync(cancellationToken);
            var splits = await platform.MarketSplits.Where(s => remaining.Contains(s.Symbol) && s.EffectiveDate == today)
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

            await ForgetOldMarketDataAsync(now, cancellationToken);

            var line = $"Saved {saved} close(s)" + (remaining.Count > 0 ? $"; {remaining.Count} left for the next run" : "")
                + (notTraded > 0 ? $"; {notTraded} didn't trade today" : "");
            if (remaining.Count > 0) logger.LogInformation("Market closes: {Line}", line);
            return line;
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
                // The official close, which can settle a few cents from the price saved just after 4 PM
                if (last.Close != previousClose && Math.Abs(ratio - 1) <= 0.02m) last.Close = previousClose;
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
