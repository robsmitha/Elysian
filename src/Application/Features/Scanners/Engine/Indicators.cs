namespace Elysian.Application.Features.Scanners.Engine
{
    /// <summary>
    /// The indicator maths, each as its author defined it, one value a bar. A value is NaN until there are enough
    /// bars to work it out; nothing here ever reads a bar after the one it is giving a value for. The tests hold
    /// each one to a published indicator library's answers on the same bars.
    ///
    /// A change to any of these changes what scanners find, so it is a new <see cref="Version"/>: every signal
    /// records the number it was found with.
    /// </summary>
    public static class Indicators
    {
        /// <summary>The engine number saved with each scanner version and signal</summary>
        public const int Version = 1;

        private static double[] Blank(int n)
        {
            var values = new double[n];
            Array.Fill(values, double.NaN);
            return values;
        }

        /// <summary>Simple moving average</summary>
        public static double[] Sma(double[] values, int n)
        {
            var result = Blank(values.Length);
            double sum = 0;
            var run = 0;
            for (var i = 0; i < values.Length; i++)
            {
                if (double.IsNaN(values[i]))
                {
                    sum = 0;
                    run = 0;
                    continue;
                }
                sum += values[i];
                run++;
                if (run > n) sum -= values[i - n];
                if (run >= n) result[i] = sum / n;
            }
            return result;
        }

        /// <summary>Exponential moving average, started from the simple average of the first <paramref name="n"/> values</summary>
        public static double[] Ema(double[] values, int n)
        {
            var result = Blank(values.Length);
            var first = Array.FindIndex(values, v => !double.IsNaN(v));
            if (first < 0 || values.Length - first < n) return result;

            var k = 2.0 / (n + 1);
            double seed = 0;
            for (var i = first; i < first + n; i++) seed += values[i];
            var ema = seed / n;
            result[first + n - 1] = ema;
            for (var i = first + n; i < values.Length; i++)
            {
                ema += (values[i] - ema) * k;
                result[i] = ema;
            }
            return result;
        }

        /// <summary>Wilder's relative strength index: average gain over average loss, each smoothed his way</summary>
        public static double[] Rsi(double[] close, int n)
        {
            var result = Blank(close.Length);
            if (close.Length <= n) return result;

            double gain = 0, loss = 0;
            for (var i = 1; i <= n; i++)
            {
                var change = close[i] - close[i - 1];
                if (change > 0) gain += change;
                else loss -= change;
            }
            gain /= n;
            loss /= n;
            result[n] = Strength(gain, loss);
            for (var i = n + 1; i < close.Length; i++)
            {
                var change = close[i] - close[i - 1];
                gain = (gain * (n - 1) + Math.Max(change, 0)) / n;
                loss = (loss * (n - 1) + Math.Max(-change, 0)) / n;
                result[i] = Strength(gain, loss);
            }
            return result;
        }

        private static double Strength(double gain, double loss) => loss > 0 ? 100 - 100 / (1 + gain / loss) : 100;

        /// <summary>The day's range, counting a gap from the close before</summary>
        public static double[] TrueRange(double[] high, double[] low, double[] close)
        {
            var result = Blank(close.Length);
            for (var i = 1; i < close.Length; i++)
            {
                result[i] = Math.Max(high[i] - low[i], Math.Max(Math.Abs(high[i] - close[i - 1]), Math.Abs(low[i] - close[i - 1])));
            }
            return result;
        }

        /// <summary>Wilder's average true range: the stock's usual daily range</summary>
        public static double[] Atr(double[] high, double[] low, double[] close, int n)
        {
            var result = Blank(close.Length);
            if (close.Length <= n) return result;

            var range = TrueRange(high, low, close);
            double sum = 0;
            for (var i = 1; i <= n; i++) sum += range[i];
            var atr = sum / n;
            result[n] = atr;
            for (var i = n + 1; i < close.Length; i++)
            {
                atr = (atr * (n - 1) + range[i]) / n;
                result[i] = atr;
            }
            return result;
        }

        /// <summary>Wilder's average directional index: whether there is a trend at all, either way</summary>
        public static double[] Adx(double[] high, double[] low, double[] close, int n)
        {
            var result = Blank(close.Length);
            if (close.Length < 2 * n) return result;

            var range = TrueRange(high, low, close);
            double tr = 0, plus = 0, minus = 0, dxSum = 0, adx = 0;
            for (var i = 1; i < close.Length; i++)
            {
                var up = high[i] - high[i - 1];
                var down = low[i - 1] - low[i];
                var plusMove = up > down && up > 0 ? up : 0;
                var minusMove = down > up && down > 0 ? down : 0;
                if (i <= n)
                {
                    tr += range[i];
                    plus += plusMove;
                    minus += minusMove;
                    if (i < n) continue;
                }
                else
                {
                    tr = tr - tr / n + range[i];
                    plus = plus - plus / n + plusMove;
                    minus = minus - minus / n + minusMove;
                }

                var plusDi = tr > 0 ? 100 * plus / tr : 0;
                var minusDi = tr > 0 ? 100 * minus / tr : 0;
                var dx = plusDi + minusDi > 0 ? 100 * Math.Abs(plusDi - minusDi) / (plusDi + minusDi) : 0;
                if (i < 2 * n - 1)
                {
                    dxSum += dx;
                }
                else if (i == 2 * n - 1)
                {
                    adx = (dxSum + dx) / n;
                    result[i] = adx;
                }
                else
                {
                    adx = (adx * (n - 1) + dx) / n;
                    result[i] = adx;
                }
            }
            return result;
        }

        /// <summary>Appel's MACD: the fast average less the slow one, and the average of that (the signal line)</summary>
        public static (double[] Macd, double[] Signal) Macd(double[] close, int fast, int slow, int signal)
        {
            var fastEma = Ema(close, fast);
            var slowEma = Ema(close, slow);
            var macd = Blank(close.Length);
            for (var i = 0; i < close.Length; i++) macd[i] = fastEma[i] - slowEma[i];
            return (macd, Ema(macd, signal));
        }

        /// <summary>The standard deviation of the last <paramref name="n"/> values, over the whole of them (not a sample)</summary>
        public static double[] Deviation(double[] values, int n)
        {
            var result = Blank(values.Length);
            for (var i = n - 1; i < values.Length; i++)
            {
                double sum = 0;
                for (var j = i - n + 1; j <= i; j++) sum += values[j];
                var mean = sum / n;
                double squares = 0;
                for (var j = i - n + 1; j <= i; j++) squares += (values[j] - mean) * (values[j] - mean);
                result[i] = Math.Sqrt(squares / n);
            }
            return result;
        }

        /// <summary>Bollinger's bands: the average, and <paramref name="k"/> standard deviations each side of it</summary>
        public static (double[] Upper, double[] Middle, double[] Lower, double[] Width) Bollinger(double[] close, int n, double k)
        {
            var middle = Sma(close, n);
            var deviation = Deviation(close, n);
            var (upper, lower, width) = (Blank(close.Length), Blank(close.Length), Blank(close.Length));
            for (var i = 0; i < close.Length; i++)
            {
                upper[i] = middle[i] + k * deviation[i];
                lower[i] = middle[i] - k * deviation[i];
                width[i] = middle[i] > 0 ? (upper[i] - lower[i]) / middle[i] : double.NaN;
            }
            return (upper, middle, lower, width);
        }

        /// <summary>
        /// Where today's Bollinger width sits among the last <paramref name="lookback"/> bars' widths: 0 is the
        /// narrowest of them, 1 the widest. "In its lowest fifth" is 0.2 or under.
        /// </summary>
        public static double[] WidthRank(double[] close, int n, double k, int lookback)
        {
            var width = Bollinger(close, n, k).Width;
            var result = Blank(close.Length);
            for (var i = n - 1 + lookback - 1; i < close.Length; i++)
            {
                var narrower = 0;
                for (var j = i - lookback + 1; j < i; j++)
                {
                    if (width[j] < width[i]) narrower++;
                }
                result[i] = (double)narrower / (lookback - 1);
            }
            return result;
        }

        /// <summary>Keltner's channel: an exponential average, and a multiple of the average true range each side of it</summary>
        public static (double[] Upper, double[] Lower) Keltner(double[] high, double[] low, double[] close, int n, double times, int atrN)
        {
            var middle = Ema(close, n);
            var atr = Atr(high, low, close, atrN);
            var (upper, lower) = (Blank(close.Length), Blank(close.Length));
            for (var i = 0; i < close.Length; i++)
            {
                upper[i] = middle[i] + times * atr[i];
                lower[i] = middle[i] - times * atr[i];
            }
            return (upper, lower);
        }

        /// <summary>
        /// Lane's stochastic, the slow kind: where the close sits in the last <paramref name="n"/> bars' range (0 to
        /// 100), averaged over <paramref name="smooth"/> bars (%K), and that averaged over <paramref name="d"/> (%D)
        /// </summary>
        public static (double[] K, double[] D) Stochastic(double[] high, double[] low, double[] close, int n, int smooth, int d)
        {
            var raw = Blank(close.Length);
            var top = Highest(high, n);
            var bottom = Lowest(low, n);
            for (var i = n - 1; i < close.Length; i++)
            {
                raw[i] = top[i] > bottom[i] ? 100 * (close[i] - bottom[i]) / (top[i] - bottom[i]) : 0;
            }
            var k = Sma(raw, smooth);
            return (k, Sma(k, d));
        }

        /// <summary>Granville's on-balance volume: a running total, the day's volume added on an up close and taken off on a down one</summary>
        public static double[] Obv(double[] close, double[] volume)
        {
            var result = Blank(close.Length);
            if (close.Length == 0) return result;
            double total = 0;
            result[0] = 0;
            for (var i = 1; i < close.Length; i++)
            {
                if (close[i] > close[i - 1]) total += volume[i];
                else if (close[i] < close[i - 1]) total -= volume[i];
                result[i] = total;
            }
            return result;
        }

        /// <summary>The highest of the last <paramref name="n"/> values, today's included</summary>
        public static double[] Highest(double[] values, int n)
        {
            var result = Blank(values.Length);
            for (var i = n - 1; i < values.Length; i++)
            {
                var most = values[i];
                for (var j = i - n + 1; j < i; j++) most = Math.Max(most, values[j]);
                result[i] = most;
            }
            return result;
        }

        /// <summary>The lowest of the last <paramref name="n"/> values, today's included</summary>
        public static double[] Lowest(double[] values, int n)
        {
            var result = Blank(values.Length);
            for (var i = n - 1; i < values.Length; i++)
            {
                var least = values[i];
                for (var j = i - n + 1; j < i; j++) least = Math.Min(least, values[j]);
                result[i] = least;
            }
            return result;
        }

        /// <summary>The change over <paramref name="n"/> bars, in percent</summary>
        public static double[] Return(double[] close, int n)
        {
            var result = Blank(close.Length);
            for (var i = n; i < close.Length; i++)
            {
                result[i] = close[i - n] > 0 ? (close[i] / close[i - n] - 1) * 100 : double.NaN;
            }
            return result;
        }

        /// <summary>Where the close sits in the day's own range: 0 at the low, 1 at the high, a half when the day had no range</summary>
        public static double[] RangePosition(double[] high, double[] low, double[] close)
        {
            var result = Blank(close.Length);
            for (var i = 0; i < close.Length; i++)
            {
                result[i] = high[i] > low[i] ? (close[i] - low[i]) / (high[i] - low[i]) : 0.5;
            }
            return result;
        }

        /// <summary>
        /// The standard deviation of the last <paramref name="n"/> daily changes, in percent (a sample's, as volatility
        /// is usually quoted): how far the close usually moves in a day
        /// </summary>
        public static double DailyVolatility(double[] close, int n)
        {
            if (close.Length <= n) return double.NaN;
            var changes = new double[n];
            for (var i = 0; i < n; i++)
            {
                var at = close.Length - n + i;
                changes[i] = (close[at] / close[at - 1] - 1) * 100;
            }
            var mean = changes.Average();
            return Math.Sqrt(changes.Sum(c => (c - mean) * (c - mean)) / (n - 1));
        }

        /// <summary>
        /// 1 on a hammer, 0 otherwise: the lower shadow is at least twice the body, the upper shadow no longer than the
        /// body, and the body sits in the top third of the day's range
        /// </summary>
        public static double[] Hammer(double[] open, double[] high, double[] low, double[] close)
        {
            var result = new double[close.Length];
            for (var i = 0; i < close.Length; i++)
            {
                var range = high[i] - low[i];
                var body = Math.Abs(close[i] - open[i]);
                var lower = Math.Min(open[i], close[i]) - low[i];
                var upper = high[i] - Math.Max(open[i], close[i]);
                result[i] = range > 0 && lower > 0 && lower >= 2 * body && upper <= body && Math.Min(open[i], close[i]) >= high[i] - range / 3 ? 1 : 0;
            }
            return result;
        }

        /// <summary>
        /// 1 on an engulfing candle, 0 otherwise. Bullish: the bar before closed down, today closed up, and today's
        /// body covers the whole of the body before. Bearish is the mirror.
        /// </summary>
        public static double[] Engulfing(double[] open, double[] close, bool bullish)
        {
            var result = new double[close.Length];
            for (var i = 1; i < close.Length; i++)
            {
                var (before, today) = (close[i - 1] - open[i - 1], close[i] - open[i]);
                result[i] = bullish
                    ? before < 0 && today > 0 && open[i] <= close[i - 1] && close[i] >= open[i - 1] ? 1 : 0
                    : before > 0 && today < 0 && open[i] >= close[i - 1] && close[i] <= open[i - 1] ? 1 : 0;
            }
            return result;
        }

        /// <summary>
        /// How far each bar's low (or high) is from the nearest earlier turning point of the same kind, as a multiple
        /// of that bar's ATR. A turning point is a bar no bar within <paramref name="side"/> on either side beats; it
        /// only counts once those later bars have closed, and for <paramref name="within"/> bars. NaN where there is none.
        /// </summary>
        public static double[] LevelDistance(double[] prices, double[] atr, int side, int within, bool lows)
        {
            var result = Blank(prices.Length);
            var turns = new List<int>();
            for (var i = side; i < prices.Length - side; i++)
            {
                var turn = true;
                for (var j = i - side; j <= i + side && turn; j++)
                {
                    if (j != i && (lows ? prices[j] < prices[i] : prices[j] > prices[i])) turn = false;
                }
                if (turn) turns.Add(i);
            }
            for (var i = 0; i < prices.Length; i++)
            {
                if (!(atr[i] > 0)) continue;
                var nearest = double.NaN;
                foreach (var turn in turns)
                {
                    if (turn > i - side) break;
                    if (turn < i - within) continue;
                    var distance = Math.Abs(prices[i] - prices[turn]);
                    if (double.IsNaN(nearest) || distance < nearest) nearest = distance;
                }
                if (!double.IsNaN(nearest)) result[i] = nearest / atr[i];
            }
            return result;
        }

        /// <summary>
        /// Swing highs that were known by the last bar: a bar whose high is the highest of <paramref name="side"/> bars
        /// each side of it. One isn't known until those later bars have closed, so the last <paramref name="side"/>
        /// bars can never be one.
        /// </summary>
        public static List<(int Index, double Price)> SwingHighs(double[] high, int side, int within)
        {
            var swings = new List<(int, double)>();
            for (var i = Math.Max(side, high.Length - within); i < high.Length - side; i++)
            {
                var top = true;
                for (var j = i - side; j <= i + side && top; j++)
                {
                    if (j != i && high[j] > high[i]) top = false;
                }
                if (top) swings.Add((i, high[i]));
            }
            return swings;
        }

        public static List<(int Index, double Price)> SwingLows(double[] low, int side, int within)
        {
            var swings = new List<(int, double)>();
            for (var i = Math.Max(side, low.Length - within); i < low.Length - side; i++)
            {
                var bottom = true;
                for (var j = i - side; j <= i + side && bottom; j++)
                {
                    if (j != i && low[j] < low[i]) bottom = false;
                }
                if (bottom) swings.Add((i, low[i]));
            }
            return swings;
        }
    }
}
