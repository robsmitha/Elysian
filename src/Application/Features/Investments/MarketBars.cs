using Elysian.Application.Interfaces;

namespace Elysian.Application.Features.Investments
{
    /// <summary>A day's whole bar for one symbol: open, high, low, close and shares traded</summary>
    public readonly record struct PriceBar(DateOnly Date, decimal Open, decimal High, decimal Low, decimal Close, decimal Volume);

    /// <summary>
    /// Bars as anything that compares one day with another must read them. Saved bars are raw, as the market
    /// reported them each day (like closes), so a 4-for-1 split leaves a 75% drop in the middle of the series; an
    /// average or a range worked out across it would be wrong.
    /// </summary>
    public static class MarketBars
    {
        /// <summary>
        /// Bars oldest first, each with every split after it applied: prices are divided by the split's factor and
        /// volume multiplied by it, so the day before a 4-for-1 split reads as a quarter of the price on four times
        /// the shares. Only splits in effect on or before <paramref name="asOf"/> are applied: read "as of" a past
        /// day, the series is what could have been known that day and no later split has reached back into it.
        /// </summary>
        public static List<PriceBar> Adjusted(IEnumerable<PriceBar> raw, IReadOnlyCollection<SplitFound> splits, DateOnly asOf) =>
            InPricesOf(raw.Where(b => b.Date <= asOf), splits, asOf);

        /// <summary>
        /// Bars oldest first, every one in the share units of <paramref name="day"/>: a bar before it has the splits
        /// between them applied, and a bar after it has the splits between them undone. A signal's levels are kept
        /// in the prices of the day it fired, so the bars that follow are read this way to be judged against them.
        /// </summary>
        /// <summary>What a price on <paramref name="date"/> is divided by to be in the share units of <paramref name="day"/></summary>
        public static decimal FactorBetween(DateOnly date, DateOnly day, IReadOnlyCollection<SplitFound> splits)
        {
            var factor = 1m;
            foreach (var split in splits)
            {
                if (split.Factor <= 0) continue;
                if (split.Date > date && split.Date <= day) factor *= split.Factor;
                else if (split.Date > day && split.Date <= date) factor /= split.Factor;
            }
            return factor;
        }

        public static List<PriceBar> InPricesOf(IEnumerable<PriceBar> raw, IReadOnlyCollection<SplitFound> splits, DateOnly day)
        {
            var bars = new List<PriceBar>();
            foreach (var bar in raw.OrderBy(b => b.Date))
            {
                var factor = FactorBetween(bar.Date, day, splits);
                bars.Add(factor == 1m ? bar : new PriceBar(bar.Date, Price(bar.Open / factor), Price(bar.High / factor), Price(bar.Low / factor),
                    Price(bar.Close / factor), Math.Round(bar.Volume * factor, 0, MidpointRounding.AwayFromZero)));
            }
            return bars;
        }

        /// <summary>Six places: finer than any price is quoted, and the same every time it is worked out</summary>
        private static decimal Price(decimal value) => Math.Round(value, 6, MidpointRounding.AwayFromZero);
    }
}
