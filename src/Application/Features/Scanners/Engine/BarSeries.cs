using Elysian.Application.Features.Investments;

namespace Elysian.Application.Features.Scanners.Engine
{
    /// <summary>
    /// A symbol's bars, oldest first, adjusted for splits, as arrays the indicator maths can walk. A scanner is always
    /// handed a series that ends at the bar it is judging (<see cref="Upto"/>): it has no later bar to look at, so it
    /// can't use one by mistake (robsmitha.com docs/market-scanners-plan.md, "No look-ahead").
    /// </summary>
    public sealed class BarSeries
    {
        public DateOnly[] Dates { get; }
        public double[] Open { get; }
        public double[] High { get; }
        public double[] Low { get; }
        public double[] Close { get; }
        public double[] Volume { get; }

        public int Count => Dates.Length;
        public int Last => Dates.Length - 1;
        public DateOnly LastDate => Dates[^1];

        private BarSeries(DateOnly[] dates, double[] open, double[] high, double[] low, double[] close, double[] volume)
        {
            (Dates, Open, High, Low, Close, Volume) = (dates, open, high, low, close, volume);
        }

        public static BarSeries From(IReadOnlyList<PriceBar> bars)
        {
            var n = bars.Count;
            var series = new BarSeries(new DateOnly[n], new double[n], new double[n], new double[n], new double[n], new double[n]);
            for (var i = 0; i < n; i++)
            {
                series.Dates[i] = bars[i].Date;
                series.Open[i] = (double)bars[i].Open;
                series.High[i] = (double)bars[i].High;
                series.Low[i] = (double)bars[i].Low;
                series.Close[i] = (double)bars[i].Close;
                series.Volume[i] = (double)bars[i].Volume;
            }
            return series;
        }

        /// <summary>The first <paramref name="count"/> bars, copied: what was known when the last of them closed</summary>
        public BarSeries Upto(int count)
        {
            if (count >= Count) return this;
            return new BarSeries(Dates[..count], Open[..count], High[..count], Low[..count], Close[..count], Volume[..count]);
        }

        /// <summary>The bars up to and including <paramref name="day"/>, or null when there are none</summary>
        public BarSeries? AsOf(DateOnly day)
        {
            var count = Array.BinarySearch(Dates, day);
            count = count >= 0 ? count + 1 : ~count;
            return count == 0 ? null : Upto(count);
        }

        public int IndexOf(DateOnly day)
        {
            var i = Array.BinarySearch(Dates, day);
            return i >= 0 ? i : -1;
        }
    }
}
