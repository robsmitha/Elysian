using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners.Engine;

namespace Elysian.Tests.Scanners
{
    /// <summary>
    /// The ready-made scanners added after the first five (robsmitha.com docs/market-scanners-plan.md, Part 1, numbers
    /// 4 and 11), each side as its own rule so each keeps its own record. All bars are made up.
    /// </summary>
    public class MoreScannersTests
    {
        private const string SqueezeUp = "squeeze-breakout-up";
        private const string SqueezeDown = "squeeze-breakout-down";
        private const string TurningUp = "trend-turning-up";
        private const string TurningDown = "trend-turning-down";

        private static ScanResult On(string key, List<PriceBar> bars) => ScanEvaluator.Evaluate(ScanKit.Rule(key), new ScanInput(BarSeries.From(bars)));

        /// <summary>Eight months of ordinary swings, then five weeks in which it barely moves</summary>
        private static List<PriceBar> Quiet()
        {
            var bars = ScanKit.Walk(240, new DateOnly(2026, 11, 6), seed: 3, swing: 0.02);
            for (var i = 0; i < 25; i++) bars.Then(i % 2 == 0 ? 0.0005 : -0.0005, range: 0.002);
            return bars;
        }

        [Fact]
        public void The_catalog_lists_them_in_its_own_order_with_the_caution_where_it_applies()
        {
            Assert.Equal(ReadyMadeScanners.All.Select(s => s.Number).Order(), ReadyMadeScanners.All.Select(s => s.Number));
            Assert.Equal([1, 2, 3, 4, 4, 5, 6, 6, 7, 8, 9, 10, 11, 11, 12], ReadyMadeScanners.All.Select(s => s.Number));
            Assert.All(ReadyMadeScanners.All, s => Assert.Equal(s.Number switch
            {
                6 => ReadyMadeScanners.DriftDisputed,
                7 => ReadyMadeScanners.InsidersCounted,
                11 or 12 => ReadyMadeScanners.PopularNotSupported,
                _ => null,
            }, s.Caution));
            Assert.Equal(("up", "down", "up", "down"), (ScanKit.Rule(SqueezeUp).Direction, ScanKit.Rule(SqueezeDown).Direction,
                ScanKit.Rule(TurningUp).Direction, ScanKit.Rule(TurningDown).Direction));
            // None asks for a fact, so each can be replayed
            Assert.All(new[] { SqueezeUp, SqueezeDown, TurningUp, TurningDown }, key => Assert.False(ScanRuleFormat.UsesFacts(ScanKit.Rule(key))));
        }

        [Fact]
        public void A_squeeze_breakout_fires_on_a_close_beyond_the_20_day_range_after_a_quiet_stretch_on_volume()
        {
            var up = On(SqueezeUp, Quiet().Then(0.05, volume: 8_000_000m));
            Assert.True(up.Fired);
            Assert.Equal(3, up.Conditions.Count);
            Assert.Equal((10, "next_open"), (up.Levels!.HorizonBars, up.Levels.TriggerKind));
            Assert.True(up.Levels.Invalidation < up.Levels.Close && up.Levels.Close < up.Levels.Target);

            var down = On(SqueezeDown, Quiet().Then(-0.05, volume: 8_000_000m));
            Assert.True(down.Fired);
            Assert.True(down.Levels!.Target < down.Levels.Close && down.Levels.Close < down.Levels.Invalidation);

            // Each side only its own way
            Assert.False(On(SqueezeUp, Quiet().Then(-0.05, volume: 8_000_000m)).Fired);
            Assert.False(On(SqueezeDown, Quiet().Then(0.05, volume: 8_000_000m)).Fired);
        }

        [Fact]
        public void A_squeeze_breakout_needs_the_quiet_the_break_and_the_volume()
        {
            // On ordinary volume
            Assert.False(On(SqueezeUp, Quiet().Then(0.05)).Fired);
            // Still inside the range
            Assert.False(On(SqueezeUp, Quiet().Then(0.0005, volume: 8_000_000m)).Fired);
            // A break from a stretch that was getting wilder, not quieter
            var busy = ScanKit.Walk(225, new DateOnly(2026, 10, 16), seed: 3, swing: 0.01);
            for (var i = 0; i < 40; i++) busy.Then((i % 2 == 0 ? 1 : -1) * (0.01 + 0.0015 * i), range: 0.01 + 0.001 * i);
            Assert.False(On(SqueezeUp, busy.Then(0.25, volume: 8_000_000m)).Fired);
            // The same break after the quiet stretch does fire, so it was the quiet that was missing
            Assert.True(On(SqueezeUp, Quiet().Then(0.25, volume: 8_000_000m)).Fired);
            // The quiet was too long ago: 5 more ordinary days first
            var late = Quiet();
            var random = new Random(8);
            for (var i = 0; i < 30; i++) late.Then((random.NextDouble() - 0.5) * 0.06, range: 0.03);
            Assert.False(On(SqueezeUp, late.Then(0.12, volume: 8_000_000m)).Fired);
        }

        [Theory]
        [InlineData(TurningUp, -0.0015, 0.006)]
        [InlineData(TurningDown, 0.0015, -0.006)]
        public void The_long_term_trend_turning_fires_on_the_day_the_averages_cross_and_only_then(string key, double before, double after)
        {
            // A year one way, then five months the other
            var bars = ScanKit.Climb(300, new DateOnly(2026, 6, 30), start: 80, step: before);
            var up = key == TurningUp;
            var fired = new List<int>();
            for (var i = 0; i < 110; i++)
            {
                bars.Then(after);
                if (On(key, bars).Fired) fired.Add(bars.Count);
            }

            var count = Assert.Single(fired);
            var closes = bars.Take(count).Select(b => (double)b.Close).ToArray();
            var (fast, slow) = (Indicators.Sma(closes, 50), Indicators.Sma(closes, 200));
            Assert.True(up ? fast[^1] > slow[^1] : fast[^1] < slow[^1]);
            Assert.True(up ? fast[^2] <= slow[^2] : fast[^2] >= slow[^2]);

            var result = On(key, [.. bars.Take(count)]);
            Assert.Equal(60, result.Levels!.HorizonBars);
            Assert.True(up ? result.Levels.Invalidation < result.Levels.Close : result.Levels.Invalidation > result.Levels.Close);
            // The other side says nothing of it
            Assert.False(On(up ? TurningDown : TurningUp, [.. bars.Take(count)]).Fired);
        }
    }
}
