using System.Text.Json;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;

namespace Elysian.Tests.Scanners
{
    /// <summary>
    /// The rule format and the code that judges a rule on a stock (robsmitha.com docs/market-scanners-plan.md, Part 1
    /// and "No look-ahead"). Every stock and bar here is made up.
    /// </summary>
    public class ScanRuleTests
    {
        private const string Base = """
            {"format":1,"name":"Mine","timeframe":"day","direction":"up",
             "when":{"all":[{"left":{"ind":"close"},"op":">","right":{"ind":"sma","n":50}}]},
             "trigger":{"kind":"next_open"},"invalidation":{"kind":"atr_from_entry","times":2},
             "target":{"kind":"atr_from_entry","times":3},"horizon_bars":10}
            """;

        private static List<string> Errors(string json)
        {
            var rule = ScanRuleFormat.Parse(json, out var errors);
            Assert.True(rule == null == errors.Count > 0, "A rule is given exactly when there is nothing wrong with it");
            return errors;
        }

        // ---- The format

        [Fact]
        public void A_plain_rule_passes() => Assert.Empty(Errors(Base));

        [Fact]
        public void Every_ready_made_scanner_passes_the_same_check_a_custom_one_would()
        {
            Assert.Equal(ReadyMadeScanners.All.Count, ReadyMadeScanners.All.Select(s => s.Key).Distinct().Count());
            foreach (var scanner in ReadyMadeScanners.All)
            {
                var rule = ScanRuleFormat.Parse(scanner.RuleJson, out var errors);
                Assert.True(rule != null, $"{scanner.Key}: {string.Join(" ", errors)}");
                Assert.Equal(scanner.Name, rule!.Name);
                Assert.NotEmpty(RuleWords.Sentences(rule));
                Assert.InRange(ScanRuleFormat.BarsNeeded(rule), 21, 520);
                // The floor every scanner applies: $5 a share and $5 million a day
                Assert.Equal(5, rule.Floor.MinPrice);
                Assert.Equal(5_000_000, rule.Floor.MinDollarVolume);
            }
            Assert.True(ScanRuleFormat.BarsNeeded(ScanKit.Rule(ScanKit.Pullback)) >= 200);
            Assert.True(ScanRuleFormat.BarsNeeded(ScanKit.Rule(ScanKit.NewHigh)) >= 252);
        }

        [Theory]
        [InlineData("\"horizon_bars\":10", "\"horizon_bars\":10,\"notes\":\"mine\"", "notes")]
        [InlineData("\"ind\":\"sma\"", "\"ind\":\"magic\"", "magic")]
        [InlineData("\"op\":\">\"", "\"op\":\"~\"", "~")]
        [InlineData("\"timeframe\":\"day\"", "\"timeframe\":\"week\"", "day")]
        [InlineData("\"direction\":\"up\"", "\"direction\":\"sideways\"", "up")]
        [InlineData("\"n\":50", "\"n\":300", "252")]
        [InlineData("\"n\":50", "\"n\":50,\"colour\":\"red\"", "colour")]
        [InlineData("\"kind\":\"next_open\"", "\"kind\":\"at_noon\"", "at_noon")]
        [InlineData("\"horizon_bars\":10", "\"horizon_bars\":0", "horizon")]
        [InlineData("\"format\":1", "\"format\":7", "format")]
        public void What_the_format_doesn_t_know_is_refused_in_plain_words(string from, string to, string named)
        {
            var errors = Errors(Base.Replace(from, to));
            Assert.Contains(errors, e => e.Contains(named, StringComparison.OrdinalIgnoreCase));
            // Words for a person, not a stack trace
            Assert.All(errors, e => Assert.DoesNotContain("Exception", e));
        }

        [Fact]
        public void A_rule_needs_a_price_at_which_it_is_wrong()
        {
            var errors = Errors(Base.Replace("\"invalidation\":{\"kind\":\"atr_from_entry\",\"times\":2},", ""));
            Assert.Contains(errors, e => e.Contains("invalidation"));
        }

        [Fact]
        public void An_up_rule_can_t_be_wrong_above_the_entry()
        {
            var errors = Errors(Base.Replace("{\"kind\":\"atr_from_entry\",\"times\":2}", "{\"kind\":\"above_highest_high\",\"bars\":5}"));
            Assert.NotEmpty(errors);
        }

        [Fact]
        public void Groups_nest_three_deep_and_no_deeper()
        {
            const string condition = "{\"left\":{\"ind\":\"close\"},\"op\":\">\",\"right\":{\"ind\":\"sma\",\"n\":50}}";
            string Nested(int depth) => depth == 1 ? $"{{\"all\":[{condition}]}}" : $"{{\"any\":[{Nested(depth - 1)}]}}";
            string With(int depth) => Base.Replace($"{{\"all\":[{condition}]}}", Nested(depth));

            Assert.Empty(Errors(With(3)));
            Assert.NotEmpty(Errors(With(4)));
        }

        [Fact]
        public void A_rule_has_twelve_conditions_at_most()
        {
            const string condition = "{\"left\":{\"ind\":\"close\"},\"op\":\">\",\"right\":{\"ind\":\"sma\",\"n\":50}}";
            string With(int count) => Base.Replace(condition, string.Join(",", Enumerable.Repeat(condition, count)));

            Assert.Empty(Errors(With(12)));
            Assert.NotEmpty(Errors(With(13)));
        }

        [Fact]
        public void A_condition_looks_back_for_any_bar_or_for_every_bar_never_both()
        {
            Assert.Empty(Errors(Base.Replace("\"op\":\">\"", "\"op\":\">\",\"within_bars\":5")));
            Assert.Empty(Errors(Base.Replace("\"op\":\">\"", "\"op\":\">\",\"for_bars\":5")));
            Assert.NotEmpty(Errors(Base.Replace("\"op\":\">\"", "\"op\":\">\",\"within_bars\":5,\"for_bars\":5")));
        }

        [Theory]
        [InlineData("")]
        [InlineData("not a rule")]
        [InlineData("[1,2,3]")]
        [InlineData("{\"format\":1}")]
        public void Something_that_isn_t_a_rule_is_refused_without_an_error(string json) => Assert.NotEmpty(Errors(json));

        [Fact]
        public void The_same_rule_written_differently_is_the_same_version()
        {
            var spaced = Base.Replace(",", " ,\n ").Replace(":", " : ");
            var reordered = """
                {"horizon_bars":10,"target":{"times":3,"kind":"atr_from_entry"},"invalidation":{"times":2,"kind":"atr_from_entry"},
                 "trigger":{"kind":"next_open"},"when":{"all":[{"right":{"n":50,"ind":"sma"},"op":">","left":{"ind":"close"}}]},
                 "direction":"up","timeframe":"day","name":"Mine","format":1}
                """;
            var canonical = ScanRuleFormat.Canonical(Base);
            Assert.Equal(canonical, ScanRuleFormat.Canonical(spaced));
            Assert.Equal(canonical, ScanRuleFormat.Canonical(reordered));
            Assert.DoesNotContain(" ", canonical.Replace("\"Mine\"", ""));
            Assert.Equal(64, ScanRuleFormat.Hash(canonical).Length);
            Assert.NotEqual(ScanRuleFormat.Hash(canonical), ScanRuleFormat.Hash(ScanRuleFormat.Canonical(Base.Replace("\"n\":50", "\"n\":51"))));
        }

        // ---- Judging a stock

        private static ScanResult On(string key, List<PriceBar> bars, SymbolFacts? facts = null) =>
            ScanEvaluator.Evaluate(ScanKit.Rule(key), new ScanInput(BarSeries.From(bars), null, null, facts));

        [Fact]
        public void Oversold_in_an_uptrend_fires_with_levels_worked_out_from_the_bars()
        {
            var bars = ScanKit.Climb(261, MarketCalendar.PreviousMarketDay(ScanKit.Monday)).Then(-0.03);
            var result = On(ScanKit.Oversold, bars);

            Assert.True(result.Fired);
            var levels = result.Levels!;
            var series = BarSeries.From(bars);
            var atr = Indicators.Atr(series.High, series.Low, series.Close, 14)[^1];
            Assert.Equal(bars[^1].Close, levels.Close);
            Assert.Equal(ScanKit.Cents(atr), levels.Atr);
            // "Next open": no price has to trade, and the two levels are measured from the firing day's close
            Assert.Equal("next_open", levels.TriggerKind);
            Assert.Null(levels.Trigger);
            Assert.Equal(ScanKit.Cents((double)bars[^1].Close - 2 * atr), levels.Invalidation);
            Assert.Equal(ScanKit.Cents((double)bars[^1].Close + 1.5 * atr), levels.Target);
            Assert.Equal(5, levels.HorizonBars);
            Assert.InRange(levels.RewardToRisk, 0.7m, 0.8m);
            Assert.All([levels.TriggerMethod, levels.InvalidationMethod, levels.TargetMethod], method => Assert.False(string.IsNullOrWhiteSpace(method)));

            // What matched, each with the figures it was judged on
            Assert.Equal(["Above its 200-day average", "2-day RSI under 10"], result.Conditions.Select(c => c.Name));
            Assert.All(result.Conditions, c => Assert.NotEmpty(c.Values));
            Assert.All(result.Conditions, c => Assert.False(string.IsNullOrWhiteSpace(c.Explain)));
        }

        [Fact]
        public void It_doesn_t_fire_the_day_before_or_the_day_after()
        {
            var before = ScanKit.Climb(261, MarketCalendar.PreviousMarketDay(ScanKit.Monday));
            Assert.False(On(ScanKit.Oversold, before).Fired);
            Assert.Null(On(ScanKit.Oversold, before).Skipped);

            var after = ScanKit.Climb(261, MarketCalendar.PreviousMarketDay(ScanKit.Monday)).Then(-0.03).Then(0.002);
            Assert.False(On(ScanKit.Oversold, after).Fired);
        }

        [Fact]
        public void A_stock_with_too_little_history_is_skipped_and_says_how_many_bars_it_has()
        {
            var result = On(ScanKit.Oversold, ScanKit.Climb(140, ScanKit.Monday));
            Assert.False(result.Fired);
            Assert.StartsWith("140 bars, needs ", result.Skipped);
        }

        [Fact]
        public void A_thin_or_cheap_stock_is_skipped_with_the_reason()
        {
            var cheap = On(ScanKit.Oversold, ScanKit.Climb(261, ScanKit.Monday, start: 1).Then(-0.03));
            Assert.Equal("under $5.00 a share", cheap.Skipped);

            var thin = On(ScanKit.Oversold, ScanKit.Climb(261, ScanKit.Monday, volume: 20_000m).Then(-0.03));
            Assert.Equal("trades under $5,000,000 a day", thin.Skipped);
        }

        [Fact]
        public void A_trend_break_points_down_and_fires_only_on_the_day_of_the_break()
        {
            var bars = ScanKit.Climb(260, MarketCalendar.PreviousMarketDay(ScanKit.Monday), step: 0.0005).Then(-0.08, volume: 6_000_000m);
            var result = On(ScanKit.TrendBreak, bars);

            Assert.True(result.Fired);
            var levels = result.Levels!;
            // Down: wrong above, target below
            Assert.True(levels.Invalidation > levels.Close && levels.Target < levels.Close);
            Assert.Equal(3, result.Conditions.Count);

            // The next day it is still under its average, but it wasn't above it for the 20 closes before
            Assert.False(On(ScanKit.TrendBreak, bars.Then(0)).Fired);
        }

        [Fact]
        public void A_new_high_needs_the_volume_and_the_strong_close()
        {
            var quiet = ScanKit.Climb(261, MarketCalendar.PreviousMarketDay(ScanKit.Monday)).Then(0.02);
            Assert.False(On(ScanKit.NewHigh, quiet).Fired);

            var loud = ScanKit.Climb(261, MarketCalendar.PreviousMarketDay(ScanKit.Monday)).Then(0.02, volume: 4_000_000m);
            var result = On(ScanKit.NewHigh, loud);
            Assert.True(result.Fired);
            Assert.Equal(3, result.Conditions.Count);
            Assert.Equal(20, result.Levels!.HorizonBars);
        }

        [Fact]
        public void Unusual_volume_fires_only_when_nothing_public_explains_it()
        {
            var day = ScanKit.Monday;
            var bars = ScanKit.Climb(261, MarketCalendar.PreviousMarketDay(day)).Then(0.001, volume: 8_000_000m);

            Assert.True(On(ScanKit.UnusualVolume, bars, new SymbolFacts([], [])).Fired);
            // An 8-K the day before, or results the day after, explains it
            Assert.False(On(ScanKit.UnusualVolume, bars, new SymbolFacts([], [MarketCalendar.PreviousMarketDay(day)])).Fired);
            Assert.False(On(ScanKit.UnusualVolume, bars, new SymbolFacts([MarketCalendar.NextMarketDay(day)], [])).Fired);
            // Older ones don't
            Assert.True(On(ScanKit.UnusualVolume, bars, new SymbolFacts([day.AddDays(-30)], [day.AddDays(-30)])).Fired);
        }

        [Fact]
        public void What_couldn_t_be_read_skips_the_stock_rather_than_passing_it()
        {
            var bars = ScanKit.Climb(261, MarketCalendar.PreviousMarketDay(ScanKit.Monday)).Then(0.001, volume: 8_000_000m);

            var nothing = On(ScanKit.UnusualVolume, bars);
            Assert.False(nothing.Fired);
            Assert.Equal(ScanEvaluator.FilingsUnread, nothing.Skipped);
            Assert.True(ScanEvaluator.IsUnreadFact(nothing.Skipped));

            var noDates = On(ScanKit.UnusualVolume, bars, new SymbolFacts(null, []));
            Assert.Equal(ScanEvaluator.ResultsUnread, noDates.Skipped);

            // A stock that fails an earlier condition is never asked about: nothing is read for it
            var ordinary = On(ScanKit.UnusualVolume, ScanKit.Climb(262, ScanKit.Monday));
            Assert.False(ordinary.Fired);
            Assert.Null(ordinary.Skipped);
        }

        [Fact]
        public void An_uptrend_pullback_s_trigger_is_a_cent_over_the_day_s_high_with_the_levels_either_side()
        {
            var rule = ScanKit.Rule(ScanKit.Pullback);
            var fired = 0;
            for (var seed = 1; seed <= 40; seed++)
            {
                var bars = ScanKit.Walk(600, ScanKit.Monday, seed, drift: 0.0012);
                var series = BarSeries.From(bars);
                for (var count = 300; count <= bars.Count; count++)
                {
                    var result = ScanEvaluator.Evaluate(rule, new ScanInput(series.Upto(count)));
                    if (!result.Fired) continue;
                    fired++;
                    var levels = result.Levels!;
                    Assert.Equal("above_high", levels.TriggerKind);
                    Assert.Equal(bars[count - 1].High + 0.01m, levels.Trigger);
                    Assert.Equal(3, levels.ValidBars);
                    Assert.True(levels.Invalidation < levels.Trigger && levels.Trigger < levels.Target);
                    Assert.True(levels.Invalidation < bars.Skip(count - 5).Take(5).Min(b => b.Low));
                    Assert.True(levels.RewardToRisk > 0);
                    Assert.Equal(5, result.Conditions.Count);
                }
            }
            Assert.True(fired >= 5, $"The made-up walks matched {fired} times: too few to have tested anything");
        }

        // ---- Never the future

        [Fact]
        public void A_day_is_judged_the_same_whatever_came_after_it()
        {
            // The whole history as it stands today: 600 bars, with a 2-for-1 split 40 bars from the end
            var real = ScanKit.Walk(600, ScanKit.Monday, seed: 11, drift: 0.001);
            var splitOn = real[560].Date;
            var stored = real.Select((b, i) => i < 560 ? b with { Open = b.Open * 2, High = b.High * 2, Low = b.Low * 2, Close = b.Close * 2, Volume = b.Volume / 2 } : b).ToList();
            var spy = ScanKit.Walk(600, ScanKit.Monday, seed: 12);
            var today = new ScanService.Night(new Dictionary<string, BarHistory>
            {
                ["ACME"] = new(stored, [new SplitFound(splitOn, 2)]),
                ["SPY"] = new(spy, []),
            }, []);

            var random = new Random(5);
            foreach (var key in ReadyMadeScanners.All.Select(s => s.Key))
            {
                var rule = ScanKit.Rule(key);
                for (var at = 300; at < 600; at += 3)
                {
                    var day = stored[at].Date;
                    // What was known that night: bars up to the day, no split that hadn't happened, and nonsense after
                    var known = stored.Take(at + 1).ToList();
                    var noise = stored.Skip(at + 1).Select(b => b with { Open = b.Open * 3, High = b.High * 9, Low = b.Low / 4, Close = b.Close * (decimal)(0.2 + random.NextDouble() * 5), Volume = 1 });
                    var then = new ScanService.Night(new Dictionary<string, BarHistory>
                    {
                        ["ACME"] = new([.. known, .. noise], day >= splitOn ? [new SplitFound(splitOn, 2)] : []),
                        ["SPY"] = new([.. spy.Take(at + 1)], []),
                    }, []);

                    var facts = new SymbolFacts([], []);
                    var now = ScanEvaluator.Evaluate(rule, new ScanInput(today.Series("ACME", day)!, today.Series("SPY", day), null, facts));
                    var before = ScanEvaluator.Evaluate(rule, new ScanInput(then.Series("ACME", day)!, then.Series("SPY", day), null, facts));
                    Assert.Equal(JsonSerializer.Serialize(before), JsonSerializer.Serialize(now));
                }
            }
        }

        [Fact]
        public void A_split_inside_the_look_back_doesn_t_look_like_a_crash()
        {
            // The same climb and the same fall, stored with a 4-for-1 split 30 bars back: the earlier bars are four times the price
            var plain = ScanKit.Climb(261, MarketCalendar.PreviousMarketDay(ScanKit.Monday)).Then(-0.03);
            var splitOn = plain[^30].Date;
            var stored = plain.Select(b => b.Date < splitOn ? b with { Open = b.Open * 4, High = b.High * 4, Low = b.Low * 4, Close = b.Close * 4, Volume = b.Volume / 4 } : b).ToList();
            var night = new ScanService.Night(new Dictionary<string, BarHistory> { ["ACME"] = new(stored, [new SplitFound(splitOn, 4)]) }, []);

            var result = ScanEvaluator.Evaluate(ScanKit.Rule(ScanKit.Oversold), new ScanInput(night.Series("ACME", ScanKit.Monday)!));
            Assert.True(result.Fired);
            Assert.Equal(On(ScanKit.Oversold, plain).Levels, result.Levels);

            // Read without the split, the 200-day average is far above the price and nothing matches
            var unadjusted = ScanEvaluator.Evaluate(ScanKit.Rule(ScanKit.Oversold), new ScanInput(BarSeries.From(stored)));
            Assert.False(unadjusted.Fired);
        }
    }
}
