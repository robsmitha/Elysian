using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Domain.Data;

namespace Elysian.Tests.Scanners
{
    /// <summary>
    /// The parts of a rule added for the later scanners (robsmitha.com docs/market-scanners-plan.md, Part 1): "the first
    /// day", "the weekly trend agrees", the candle shapes, the distance to a level, and a place among the sector funds.
    /// Every bar is made up.
    /// </summary>
    public class RuleExtrasTests
    {
        private static readonly DateOnly Friday = new(2026, 12, 11);
        private static readonly DateOnly Monday = ScanKit.Monday;

        private static string Rule(string condition, string extra = "", string direction = "up") => $$"""
            {
              "format": 1, "name": "A made-up rule", "timeframe": "day", "direction": "{{direction}}"{{extra}},
              "when": { "all": [ {{condition}} ] },
              "trigger": { "kind": "next_open" },
              "invalidation": { "kind": "atr_from_entry", "times": 2 },
              "target": { "kind": "atr_from_entry", "times": 2 },
              "horizon_bars": 10
            }
            """;

        private const string AboveItsFiveDay = """{ "left": { "ind": "close" }, "op": ">", "right": { "ind": "sma", "n": 5 } }""";
        private const string AnyPrice = """{ "left": { "ind": "close" }, "op": ">", "right": { "value": 1 } }""";

        private static ScanRule Read(string json)
        {
            var rule = ScanRuleFormat.Parse(json, out var errors);
            Assert.True(rule != null, string.Join(" ", errors));
            return rule!;
        }

        private static ScanResult On(string json, List<PriceBar> bars, ScanInput? with = null) =>
            ScanEvaluator.Evaluate(Read(json), (with ?? new ScanInput(BarSeries.From(bars))) with { Bars = BarSeries.From(bars) });

        // ---- The format

        [Fact]
        public void The_two_switches_are_true_or_false_and_off_unless_given()
        {
            var plain = Read(Rule(AboveItsFiveDay));
            Assert.False(plain.FirstDay || plain.WeeklyAgrees);
            var both = Read(Rule(AboveItsFiveDay, """, "first_day": true, "weekly_agrees": true"""));
            Assert.True(both.FirstDay && both.WeeklyAgrees);

            Assert.Null(ScanRuleFormat.Parse(Rule(AboveItsFiveDay, """, "first_day": "yes" """), out var errors));
            Assert.Contains("The rule: \"first_day\" must be true or false.", errors);
            Assert.Null(ScanRuleFormat.Parse(Rule(AboveItsFiveDay, """, "weekly_agrees": 1"""), out errors));
            Assert.Contains("The rule: \"weekly_agrees\" must be true or false.", errors);
        }

        [Fact]
        public void A_rule_says_both_in_its_sentences_and_asks_for_the_bars_they_need()
        {
            var plain = Read(Rule(AboveItsFiveDay));
            var first = Read(Rule(AboveItsFiveDay, """, "first_day": true"""));
            var weekly = Read(Rule(AboveItsFiveDay, """, "weekly_agrees": true"""));
            Assert.Equal(ScanRuleFormat.BarsNeeded(plain) + 1, ScanRuleFormat.BarsNeeded(first));
            // 30 full weeks, the one before them, and a part week at each end
            Assert.Equal(160, ScanRuleFormat.BarsNeeded(weekly));

            Assert.Equal(["The close is above the 5-day average", RuleWords.FirstDay], RuleWords.Sentences(first));
            Assert.Equal("The weekly trend agrees: the last full week closed above its 30-week average, and that average rose", RuleWords.Sentences(weekly)[^1]);
            Assert.Contains("closed below its 30-week average, and that average fell",
                RuleWords.Sentences(Read(Rule(AboveItsFiveDay, """, "weekly_agrees": true""", "down")))[^1]);
        }

        // ---- The first day

        [Fact]
        public void A_first_day_rule_fires_the_day_its_conditions_start_to_hold_and_not_the_day_after()
        {
            var json = Rule(AboveItsFiveDay, """, "first_day": true""");
            // Falling: under its 5-day average every day
            var falling = ScanKit.Climb(200, Friday, step: -0.002);
            Assert.False(On(json, falling).Fired);

            var turned = falling.Then(0.03);
            var first = On(json, turned);
            Assert.True(first.Fired);
            Assert.Equal("The close is above the 5-day average", Assert.Single(first.Conditions).Name);

            // Still above it the next day: the same rule without the switch fires again, with it it doesn't
            var after = turned.Then(0.01);
            Assert.True(On(Rule(AboveItsFiveDay), after).Fired);
            Assert.Equal(ScanResult.Nothing, On(json, after));
        }

        // ---- The weekly trend

        [Fact]
        public void A_week_still_under_way_is_never_read()
        {
            // The same climb, read on a Friday and on the Wednesday after it: the Wednesday reads the week that ended on the Friday
            var friday = ScanEvaluator.Weekly(BarSeries.From(ScanKit.Climb(200, Friday)));
            var wednesday = ScanEvaluator.Weekly(BarSeries.From(ScanKit.Climb(203, Friday.AddDays(5))));
            Assert.NotNull(friday);
            Assert.Equal(friday, wednesday);

            // On the next Friday the new week counts, and its close is that day's
            var next = ScanKit.Climb(205, Friday.AddDays(7));
            var week = ScanEvaluator.Weekly(BarSeries.From(next));
            Assert.Equal((double)next[^1].Close, week!.Value.Close);
            Assert.True(week.Value.Close > friday!.Value.Close && week.Value.Average > friday.Value.Average);
            Assert.Equal(friday.Value.Average, week.Value.Before, 10);
        }

        [Fact]
        public void A_week_cut_short_by_a_holiday_ends_on_its_last_market_day()
        {
            // Christmas 2026 is a Friday, so that week's last market day is Thursday the 24th
            var thursday = new DateOnly(2026, 12, 24);
            Assert.False(MarketCalendar.IsMarketDay(thursday.AddDays(1)));
            var bars = ScanKit.Climb(209, thursday);
            Assert.Equal((double)bars[^1].Close, ScanEvaluator.Weekly(BarSeries.From(bars))!.Value.Close);
        }

        [Fact]
        public void With_too_few_full_weeks_there_is_no_weekly_reading()
        {
            Assert.Null(ScanEvaluator.Weekly(BarSeries.From(ScanKit.Climb(100, Friday))));
        }

        [Fact]
        public void Weekly_agrees_holds_only_on_the_rules_own_side()
        {
            var (rising, falling) = (ScanKit.Climb(200, Friday), ScanKit.Climb(200, Friday, step: -0.002));
            var up = Rule(AnyPrice, """, "weekly_agrees": true""");
            var down = Rule(AnyPrice, """, "weekly_agrees": true""", "down");

            var agreed = On(up, rising);
            Assert.True(agreed.Fired);
            var weekly = agreed.Conditions[^1];
            Assert.Equal("The weekly trend agrees", weekly.Name);
            Assert.Equal(["weekly_close", "weekly_sma_30", "weekly_sma_30_before"], weekly.Values.Keys.Order());
            Assert.True(weekly.Values["weekly_close"] > weekly.Values["weekly_sma_30"] && weekly.Values["weekly_sma_30"] > weekly.Values["weekly_sma_30_before"]);

            Assert.Equal(ScanResult.Nothing, On(up, falling));
            Assert.True(On(down, falling).Fired);
            Assert.Equal(ScanResult.Nothing, On(down, rising));
        }

        // ---- Candles and levels

        [Fact]
        public void A_hammer_has_a_long_lower_shadow_a_short_upper_one_and_its_body_at_the_top()
        {
            //                      a hammer  upper too long  no range  body low in the range
            double[] open = [10, 10, 10, 9.0];
            double[] high = [10.15, 11, 10, 10.15];
            double[] low = [8.8, 9.9, 10, 8.8];
            double[] close = [10.1, 10.1, 10, 9.05];
            Assert.Equal([1, 0, 0, 0], Indicators.Hammer(open, high, low, close));
        }

        [Fact]
        public void An_engulfing_candle_covers_the_whole_body_before_it_the_other_way()
        {
            // A down day, then: an up day covering it; an up day that opens inside it; another down day
            double[] open = [10, 9.4, 10, 9.6, 10, 9.9];
            double[] close = [9.5, 10.2, 9.5, 10.2, 9.5, 9.0];
            Assert.Equal([0, 1, 0, 0, 0, 0], Indicators.Engulfing(open, close, bullish: true));

            // The mirror: an up day, then a down day covering it
            Assert.Equal([0, 1], Indicators.Engulfing([9.5, 10.1], [10, 9.4], bullish: false));
            Assert.Equal([0, 0], Indicators.Engulfing([9.5, 10.1], [10, 9.4], bullish: true));
        }

        [Fact]
        public void The_distance_to_a_level_counts_a_turning_point_only_once_it_is_known_and_never_looks_ahead()
        {
            // Lows that rise a cent a bar, with one dip to 8 at bar 20: the only turning-point low there is
            var lows = Enumerable.Range(0, 160).Select(i => i == 20 ? 8.0 : 10 + 0.01 * i).ToArray();
            var atr = Enumerable.Repeat(0.5, lows.Length).ToArray();
            var distance = Indicators.LevelDistance(lows, atr, side: 5, within: 120, lows: true);

            // Not known until 5 later bars have closed
            Assert.All(Enumerable.Range(0, 25), i => Assert.True(double.IsNaN(distance[i])));
            Assert.Equal((10.25 - 8) / 0.5, distance[25], 10);
            Assert.Equal((11.40 - 8) / 0.5, distance[140], 10);
            // And forgotten after 120 bars
            Assert.True(double.IsNaN(distance[141]));

            // The same bars cut off at any day give that day the same answer: nothing later is used
            foreach (var count in new[] { 22, 25, 26, 60, 141 })
            {
                var cut = Indicators.LevelDistance(lows[..count], atr[..count], 5, 120, lows: true);
                Assert.Equal(distance[..count], cut);
            }
        }

        // ---- A place among the sector funds

        /// <summary>Eleven made-up funds, each climbing a little faster than the one before: F10 is the strongest</summary>
        private static Dictionary<string, List<PriceBar>> Funds(DateOnly last, int count = 200) =>
            Enumerable.Range(0, ScanRuleFormat.SectorFundCount).ToDictionary(k => $"F{k:00}", k => ScanKit.Climb(count, last, start: 100, step: 0.0001 * (k + 1)));

        private static ScanInput Among(Dictionary<string, List<PriceBar>> funds) =>
            new(BarSeries.From(funds.Values.First()), Funds: funds.ToDictionary(f => f.Key, f => BarSeries.From(f.Value)));

        private const string InTheTopThree = """{ "left": { "ind": "sector_rank", "n": 126 }, "op": "<=", "right": { "value": 3 } }""";

        [Fact]
        public void A_funds_place_is_one_more_than_the_funds_that_rose_more()
        {
            var funds = Funds(Friday);
            var third = On(Rule(InTheTopThree), funds["F08"], Among(funds));
            Assert.True(third.Fired);
            Assert.Equal(3, Assert.Single(third.Conditions).Values["sector_rank_126"]);
            Assert.Equal(ScanResult.Nothing, On(Rule(InTheTopThree), funds["F07"], Among(funds)));

            // A stock that isn't one of the funds gets the place it would take among them
            var stock = ScanKit.Climb(200, Friday, step: 0.002);
            Assert.Equal(1, Assert.Single(On(Rule(InTheTopThree), stock, Among(funds)).Conditions).Values["sector_rank_126"]);
        }

        [Fact]
        public void Without_every_funds_bars_the_stock_is_skipped_and_says_why()
        {
            var funds = Funds(Friday);
            Assert.Equal(ScanEvaluator.FundsUnread, On(Rule(InTheTopThree), funds["F08"]).Skipped);

            var ten = funds.Where(f => f.Key != "F03").ToDictionary(f => f.Key, f => f.Value);
            Assert.Equal(ScanEvaluator.FundsUnread, On(Rule(InTheTopThree), funds["F08"], Among(ten)).Skipped);

            // One fund with no bar on the day being judged
            funds["F03"] = [.. funds["F03"].Take(199)];
            Assert.Equal(ScanEvaluator.FundsUnread, On(Rule(InTheTopThree), funds["F08"], Among(funds)).Skipped);
        }

        [Fact]
        public void Sector_leaders_fires_the_day_a_fund_enters_the_top_three_and_runs_over_the_sector_funds()
        {
            var made = ReadyMadeScanners.Find("sector-leaders")!;
            Assert.Equal(Scanner.Sectors, made.Lists);
            var rule = ScanKit.Rule("sector-leaders");
            Assert.True(rule.FirstDay && ScanRuleFormat.UsesFunds(rule) && !ScanRuleFormat.UsesSector(rule) && !ScanRuleFormat.UsesFacts(rule));

            // F08 has been third for months: nothing new about it today
            var funds = Funds(Friday);
            Assert.Equal(ScanResult.Nothing, ScanEvaluator.Evaluate(rule, Among(funds) with { Bars = BarSeries.From(funds["F08"]) }));

            // On Monday F07, which was fourth, jumps past two of them; every other fund has an ordinary day
            foreach (var (key, bars) in funds) bars.Then(key == "F07" ? 0.03 : 0.0005);
            var entered = ScanEvaluator.Evaluate(rule, Among(funds) with { Bars = BarSeries.From(funds["F07"]) });
            Assert.True(entered.Fired);
            Assert.Equal(2, Assert.Single(entered.Conditions).Values["sector_rank_126"]);
            Assert.Equal(Monday, funds["F07"][^1].Date);
            // And F08, pushed out to fourth, doesn't fire
            Assert.Equal(ScanResult.Nothing, ScanEvaluator.Evaluate(rule, Among(funds) with { Bars = BarSeries.From(funds["F08"]) }));
        }

        // ---- Stronger than the market

        /// <summary>A stock a little short of 10 points ahead of the market over 126 days, which a 2% day then puts ahead</summary>
        private static (List<PriceBar> Stock, List<PriceBar> Spy, List<PriceBar> Sector) Leader()
        {
            var stock = ScanKit.Climb(261, Friday, step: 0.001).Then(0.02);
            return (stock, ScanKit.Climb(262, Monday, start: 400, step: 0.0003), ScanKit.Climb(262, Monday, start: 100, step: 0.0005));
        }

        [Fact]
        public void Stronger_than_the_market_fires_the_day_a_stock_first_leads_both_the_market_and_its_sector()
        {
            var rule = ScanKit.Rule("stronger-than-market");
            Assert.True(rule.FirstDay && ScanRuleFormat.UsesSector(rule) && !ScanRuleFormat.UsesFacts(rule));
            var (stock, spy, sector) = Leader();
            var result = ScanEvaluator.Evaluate(rule, new ScanInput(BarSeries.From(stock), BarSeries.From(spy), BarSeries.From(sector)));
            Assert.True(result.Fired);
            Assert.Equal(["10 points ahead of the market over 126 days", "Above its 50-day average", "Ahead of its sector fund over 126 days"],
                result.Conditions.Select(c => c.Name));
            Assert.True(result.Conditions[0].Values["return_126_vs_spy"] >= 10);
            Assert.Equal((60, "next_open"), (result.Levels!.HorizonBars, result.Levels.TriggerKind));

            // The day before it was under 10 points ahead; the day after it still leads, which is nothing new
            Assert.Equal(ScanResult.Nothing, ScanEvaluator.Evaluate(rule, new ScanInput(BarSeries.From([.. stock.Take(stock.Count - 1)]),
                BarSeries.From([.. spy.Take(spy.Count - 1)]), BarSeries.From([.. sector.Take(sector.Count - 1)]))));
            stock.Then(0.001);
            spy.Then(0.0003);
            sector.Then(0.0005);
            Assert.Equal(ScanResult.Nothing, ScanEvaluator.Evaluate(rule, new ScanInput(BarSeries.From(stock), BarSeries.From(spy), BarSeries.From(sector))));
        }

        [Fact]
        public void A_stock_behind_its_own_sector_doesnt_fire_however_far_ahead_of_the_market_it_is()
        {
            var (stock, spy, _) = Leader();
            var hotSector = ScanKit.Climb(262, Monday, start: 100, step: 0.002);
            Assert.Equal(ScanResult.Nothing, ScanEvaluator.Evaluate(ScanKit.Rule("stronger-than-market"),
                new ScanInput(BarSeries.From(stock), BarSeries.From(spy), BarSeries.From(hotSector))));
        }

        [Fact]
        public void The_sector_is_asked_about_only_once_the_stocks_own_bars_pass()
        {
            var rule = ScanKit.Rule("stronger-than-market");
            var (stock, spy, _) = Leader();
            // It passes everything else, and its sector isn't given: skipped, with the reason
            Assert.Equal(ScanEvaluator.NoSector, ScanEvaluator.Evaluate(rule, new ScanInput(BarSeries.From(stock), BarSeries.From(spy))).Skipped);
            // A stock that isn't ahead of the market was never going to match: no skip, and nothing to look up
            var ordinary = ScanKit.Climb(262, Monday, step: 0.0003);
            Assert.Equal(ScanResult.Nothing, ScanEvaluator.Evaluate(rule, new ScanInput(BarSeries.From(ordinary), BarSeries.From(spy))));
        }

        // ---- A reversal candle at a level

        /// <summary>
        /// A climb, a dip that turns at a low, a recovery, then a slide back toward that low ending in a hammer on
        /// heavier volume. <paramref name="lastLow"/> is how far under its open the last day's low reaches.
        /// </summary>
        private static List<PriceBar> BackAtTheLow(double lastLow = 1.5, decimal volume = 3_000_000m, bool hammer = true)
        {
            var bars = ScanKit.Climb(200, new DateOnly(2026, 10, 1), step: 0.001, range: 0.01);
            for (var i = 0; i < 5; i++) bars.Then(-0.012, range: 0.01);
            for (var i = 0; i < 12; i++) bars.Then(0.006, range: 0.01);
            for (var i = 0; i < 9; i++) bars.Then(-0.007, range: 0.01);
            var last = bars[^1];
            var open = (double)last.Close;
            var day = MarketCalendar.NextMarketDay(last.Date);
            bars.Add(hammer
                ? ScanKit.Bar(day, ScanKit.Cents(open), ScanKit.Cents(open + 0.15), ScanKit.Cents(open - lastLow), ScanKit.Cents(open + 0.1), volume)
                : ScanKit.Bar(day, ScanKit.Cents(open), ScanKit.Cents(open + 0.05), ScanKit.Cents(open - lastLow), ScanKit.Cents(open - lastLow + 0.05), volume));
            return bars;
        }

        [Fact]
        public void A_reversal_candle_fires_only_with_a_fall_behind_it_a_level_under_it_and_volume()
        {
            var rule = ScanKit.Rule("reversal-candle");
            Assert.Equal(ReadyMadeScanners.PopularNotSupported, ReadyMadeScanners.Find("reversal-candle")!.Caution);

            var result = ScanEvaluator.Evaluate(rule, new ScanInput(BarSeries.From(BackAtTheLow())));
            Assert.True(result.Fired, result.Skipped);
            Assert.Equal(["A hammer", "Fell at least 1.5 ATR over 10 days", "At a price that held before", "Volume 1.2 times usual"], result.Conditions.Select(c => c.Name));
            Assert.True(result.Conditions[2].Values["support_atr"] <= 1);
            // Confirmed by a trade over the candle's high, wrong under its low
            Assert.Equal("above_high", result.Levels!.TriggerKind);
            Assert.True(result.Levels.Invalidation < result.Levels.Close && result.Levels.Trigger > result.Levels.Close);

            // The same day on ordinary volume, the same day closing at its low, and a hammer far from the earlier low: none is a signal
            Assert.Equal(ScanResult.Nothing, ScanEvaluator.Evaluate(rule, new ScanInput(BarSeries.From(BackAtTheLow(volume: 2_000_000m)))));
            Assert.Equal(ScanResult.Nothing, ScanEvaluator.Evaluate(rule, new ScanInput(BarSeries.From(BackAtTheLow(hammer: false)))));
            Assert.Equal(ScanResult.Nothing, ScanEvaluator.Evaluate(rule, new ScanInput(BarSeries.From(BackAtTheLow(lastLow: 6)))));
        }

        [Fact]
        public void A_hammer_in_a_steady_climb_is_not_a_signal()
        {
            // No fall behind it and no earlier low near it: the shape alone is nothing here
            var bars = ScanKit.Climb(260, Friday, step: 0.001, range: 0.01);
            var open = (double)bars[^1].Close;
            bars.Add(ScanKit.Bar(Monday, ScanKit.Cents(open), ScanKit.Cents(open + 0.15), ScanKit.Cents(open - 1.5), ScanKit.Cents(open + 0.1), 3_000_000m));
            Assert.Equal(1, Indicators.Hammer([open], [open + 0.15], [open - 1.5], [open + 0.1])[0]);
            Assert.Equal(ScanResult.Nothing, ScanEvaluator.Evaluate(ScanKit.Rule("reversal-candle"), new ScanInput(BarSeries.From(bars))));
        }
    }
}
