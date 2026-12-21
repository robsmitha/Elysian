using Elysian.Application.Features.Scanners.Engine;
using Skender.Stock.Indicators;

namespace Elysian.Tests.Scanners
{
    /// <summary>
    /// The indicator maths (robsmitha.com docs/market-scanners-plan.md, "Indicators: our own, or Skender's library?").
    /// The code is our own; a well-used open-source library is in this test project only, as a second opinion on every
    /// value over 400 made-up bars. The simple ones are also checked against figures worked out by hand.
    /// </summary>
    public class IndicatorTests
    {
        private static readonly BarSeries Bars = BarSeries.From(ScanKit.Walk(400, ScanKit.Monday, seed: 7));

        private static readonly List<Quote> Quotes = [.. ScanKit.Walk(400, ScanKit.Monday, seed: 7).Select(b => new Quote
        {
            Date = b.Date.ToDateTime(TimeOnly.MinValue), Open = b.Open, High = b.High, Low = b.Low, Close = b.Close, Volume = b.Volume,
        })];

        /// <summary>Every value agrees, and both start being defined on the same bar</summary>
        private static void Same(double[] ours, IEnumerable<double?> theirs, string what)
        {
            var reference = theirs.ToList();
            Assert.Equal(reference.Count, ours.Length);
            var compared = 0;
            for (var i = 0; i < ours.Length; i++)
            {
                var defined = !double.IsNaN(ours[i]);
                Assert.True(defined == (reference[i] != null), $"{what}: bar {i} is {(defined ? "defined" : "blank")} here and {(reference[i] != null ? "defined" : "blank")} in the library");
                if (!defined) continue;
                var tolerance = 1e-8 * Math.Max(1, Math.Abs(reference[i]!.Value));
                Assert.True(Math.Abs(ours[i] - reference[i]!.Value) <= tolerance, $"{what}: bar {i} is {ours[i]} here and {reference[i]} in the library");
                compared++;
            }
            Assert.True(compared > 150, $"{what}: only {compared} bars were compared");
        }

        [Theory]
        [InlineData(5)]
        [InlineData(20)]
        [InlineData(200)]
        public void The_simple_average_matches_the_library(int n) => Same(Indicators.Sma(Bars.Close, n), Quotes.GetSma(n).Select(r => r.Sma), $"SMA {n}");

        [Theory]
        [InlineData(10)]
        [InlineData(20)]
        [InlineData(50)]
        public void The_exponential_average_matches_the_library(int n) => Same(Indicators.Ema(Bars.Close, n), Quotes.GetEma(n).Select(r => r.Ema), $"EMA {n}");

        [Theory]
        [InlineData(2)]
        [InlineData(14)]
        public void Rsi_matches_the_library(int n) => Same(Indicators.Rsi(Bars.Close, n), Quotes.GetRsi(n).Select(r => r.Rsi), $"RSI {n}");

        [Theory]
        [InlineData(10)]
        [InlineData(14)]
        public void Atr_matches_the_library(int n) =>
            Same(Indicators.Atr(Bars.High, Bars.Low, Bars.Close, n), Quotes.GetAtr(n).Select(r => r.Atr), $"ATR {n}");

        [Fact]
        public void Adx_matches_the_library() =>
            Same(Indicators.Adx(Bars.High, Bars.Low, Bars.Close, 14), Quotes.GetAdx(14).Select(r => r.Adx), "ADX 14");

        [Fact]
        public void Macd_matches_the_library()
        {
            var (macd, signal) = Indicators.Macd(Bars.Close, 12, 26, 9);
            var reference = Quotes.GetMacd(12, 26, 9).ToList();
            Same(macd, reference.Select(r => r.Macd), "MACD");
            Same(signal, reference.Select(r => r.Signal), "MACD signal");
        }

        [Fact]
        public void Bollinger_bands_match_the_library()
        {
            var (upper, middle, lower, width) = Indicators.Bollinger(Bars.Close, 20, 2);
            var reference = Quotes.GetBollingerBands(20, 2).ToList();
            Same(upper, reference.Select(r => r.UpperBand), "Bollinger upper");
            Same(middle, reference.Select(r => r.Sma), "Bollinger middle");
            Same(lower, reference.Select(r => r.LowerBand), "Bollinger lower");
            Same(width, reference.Select(r => r.Width), "Bollinger width");
            Same(Indicators.Deviation(Bars.Close, 20), Quotes.GetStdDev(20).Select(r => r.StdDev), "Deviation");
        }

        [Fact]
        public void Keltner_channels_match_the_library()
        {
            var (upper, lower) = Indicators.Keltner(Bars.High, Bars.Low, Bars.Close, 20, 2, 10);
            var reference = Quotes.GetKeltner(20, 2, 10).ToList();
            Same(upper, reference.Select(r => r.UpperBand), "Keltner upper");
            Same(lower, reference.Select(r => r.LowerBand), "Keltner lower");
        }

        [Fact]
        public void The_slow_stochastic_matches_the_library()
        {
            var (k, d) = Indicators.Stochastic(Bars.High, Bars.Low, Bars.Close, 14, 3, 3);
            var reference = Quotes.GetStoch(14, 3, 3).ToList();
            Same(k, reference.Select(r => r.Oscillator), "Stochastic %K");
            Same(d, reference.Select(r => r.Signal), "Stochastic %D");
        }

        [Fact]
        public void On_balance_volume_moves_as_the_library_s_does()
        {
            // Where a running total starts is a convention: what must agree is how it moves from one bar to the next
            var ours = Indicators.Obv(Bars.Close, Bars.Volume);
            var reference = Quotes.GetObv().Select(r => r.Obv).ToList();
            for (var i = 1; i < ours.Length; i++)
            {
                Assert.Equal(reference[i] - reference[i - 1], ours[i] - ours[i - 1], 3);
            }
        }

        // ---- By hand

        [Fact]
        public void A_simple_average_is_blank_until_it_has_its_bars()
        {
            var sma = Indicators.Sma([1, 2, 3, 4, 5], 3);
            Assert.True(double.IsNaN(sma[0]) && double.IsNaN(sma[1]));
            Assert.Equal([2, 3, 4], sma[2..]);
        }

        [Fact]
        public void An_exponential_average_starts_from_the_simple_one()
        {
            // 3 bars: the seed is their average, 2. Then 2 + (4 - 2) x 2/4 = 3, and 3 + (5 - 3) x 2/4 = 4.
            var ema = Indicators.Ema([1, 2, 3, 4, 5], 3);
            Assert.True(double.IsNaN(ema[1]));
            Assert.Equal([2, 3, 4], ema[2..]);
        }

        [Fact]
        public void Rsi_is_100_when_nothing_fell_and_0_when_nothing_rose()
        {
            Assert.Equal(100, Indicators.Rsi([1, 2, 3, 4, 5, 6], 3)[^1]);
            Assert.Equal(0, Indicators.Rsi([6, 5, 4, 3, 2, 1], 3)[^1]);
        }

        [Fact]
        public void True_range_counts_a_gap_from_the_close_before()
        {
            // The bar's own range is 1, but it opened 4 above the last close of 10: the true range reaches back to it.
            // The first bar has no close before it, so it has none.
            var range = Indicators.TrueRange([11, 15], [9, 14], [10, 14.5]);
            Assert.True(double.IsNaN(range[0]));
            Assert.Equal(5, range[1]);
        }

        [Fact]
        public void The_highest_and_lowest_include_today()
        {
            Assert.Equal(9, Indicators.Highest([5, 7, 9], 3)[^1]);
            Assert.Equal(5, Indicators.Lowest([5, 7, 9], 3)[^1]);
            Assert.True(double.IsNaN(Indicators.Highest([5, 7, 9], 3)[1]));
        }

        [Fact]
        public void A_return_is_the_change_over_so_many_bars_in_percent()
        {
            var change = Indicators.Return([100, 105, 110, 121], 2);
            Assert.True(double.IsNaN(change[1]));
            Assert.Equal(10, change[2], 9);
            Assert.Equal(15.238095238, change[3], 6);
        }

        [Fact]
        public void Where_the_close_sits_in_the_day_s_range()
        {
            var position = Indicators.RangePosition([10, 10, 10, 10], [8, 8, 8, 10], [10, 8, 9.5, 10]);
            Assert.Equal(1, position[0]);
            Assert.Equal(0, position[1]);
            Assert.Equal(0.75, position[2]);
            // A day with no range has no top or bottom half: the middle
            Assert.Equal(0.5, position[3]);
        }

        [Fact]
        public void A_swing_high_counts_only_once_the_bars_after_it_have_closed()
        {
            // A peak of 9 with two lower bars each side is a swing high. The last bar's 12 isn't one yet: nothing has come after it.
            double[] high = [5, 6, 9, 6, 5, 6, 7, 12];
            var swings = Indicators.SwingHighs(high, 2, 100);
            Assert.Equal([(2, 9d)], swings);
        }

        // ---- Never the future

        [Fact]
        public void No_indicator_s_value_changes_when_later_bars_arrive()
        {
            // Each value on bar i from the whole series is the value on bar i from the bars up to i alone
            foreach (var i in new[] { 60, 150, 251, 333 })
            {
                var then = Bars.Upto(i + 1);
                void Same(Func<BarSeries, double[]> indicator, string what) =>
                    Assert.True(indicator(Bars)[i].Equals(indicator(then)[i]), $"{what} on bar {i} read later bars");

                Same(b => Indicators.Sma(b.Close, 20), "SMA");
                Same(b => Indicators.Ema(b.Close, 20), "EMA");
                Same(b => Indicators.Rsi(b.Close, 14), "RSI");
                Same(b => Indicators.Atr(b.High, b.Low, b.Close, 14), "ATR");
                Same(b => Indicators.Adx(b.High, b.Low, b.Close, 14), "ADX");
                Same(b => Indicators.Macd(b.Close, 12, 26, 9).Signal, "MACD");
                Same(b => Indicators.Bollinger(b.Close, 20, 2).Width, "Bollinger");
                Same(b => Indicators.WidthRank(b.Close, 20, 2, 30), "Width rank");
                Same(b => Indicators.Keltner(b.High, b.Low, b.Close, 20, 2, 10).Upper, "Keltner");
                Same(b => Indicators.Stochastic(b.High, b.Low, b.Close, 14, 3, 3).D, "Stochastic");
                Same(b => Indicators.Obv(b.Close, b.Volume), "OBV");
                Same(b => Indicators.Highest(b.High, 50), "Highest");
                Same(b => Indicators.Lowest(b.Low, 50), "Lowest");
                Same(b => Indicators.Return(b.Close, 20), "Return");
                Same(b => Indicators.RangePosition(b.High, b.Low, b.Close), "Range position");
                Assert.Equal(Indicators.SwingHighs(then.High, 5, 120), [.. Indicators.SwingHighs(Bars.High, 5, 400).Where(s => s.Index + 5 <= i && s.Index >= i - 120 + 1)]);
            }
        }

        // ---- How sure a rate is

        [Fact]
        public void Four_hits_of_nine_is_somewhere_from_19_to_73_percent()
        {
            Assert.Equal((19, 73), SignalMath.Range(4, 9));
            Assert.Null(SignalMath.Range(0, 0));
            Assert.Equal((0, 28), SignalMath.Range(0, 10));
            Assert.Equal((72, 100), SignalMath.Range(10, 10));
        }

        [Theory]
        [InlineData(0, "too few to say")]
        [InlineData(9, "too few to say")]
        [InlineData(10, "early")]
        [InlineData(29, "early")]
        [InlineData(30, null)]
        public void A_rate_on_few_signals_says_so(int closed, string? caution) => Assert.Equal(caution, SignalMath.Caution(closed));
    }
}
