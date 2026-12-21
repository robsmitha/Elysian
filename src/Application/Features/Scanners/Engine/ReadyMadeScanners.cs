namespace Elysian.Application.Features.Scanners.Engine
{
    /// <param name="Key">Never changes: a person's copy of the scanner is found by it</param>
    /// <param name="Why">Why traders use it, as a fact about traders, never a promise</param>
    /// <param name="Caution">Set for one that is popular but not well supported by research</param>
    /// <param name="Lists">The lists it runs over when first turned on; null for what the person holds and watches</param>
    public sealed record ReadyMadeScanner(string Key, int Number, string Name, string Why, string? Caution, string RuleJson, string? Lists = null);

    /// <summary>
    /// The ready-made scanners (robsmitha.com docs/market-scanners-plan.md, Part 1). Each is a rule in the same format
    /// a custom scanner uses, read by the same code. Changing a rule here changes nobody's saved scanner: a person's
    /// copy keeps the version it was made with until they choose to take the new one, which is a new version.
    /// </summary>
    public static class ReadyMadeScanners
    {
        /// <summary>Said of a scanner that many traders use though research gives it little support</summary>
        public const string DriftDisputed = "Disputed: the drift after results is the best-known effect of its kind, but a 2022 study found it gone in larger stocks "
            + "since 2006, and later papers disagree with that study. It can't be replayed over old bars either, because past results dates aren't kept.";

        public const string InsidersCounted = "It counts buyers and nothing more: whether a purchase is unusual for that person isn't judged. Form 4s are read only "
            + "for the stocks you hold or watch, and only while your briefings follow insiders, so other stocks are skipped.";

        public const string PopularNotSupported = "Popular, not well supported: studies of this signal find little edge once costs are counted. "
            + "It is here because many traders watch it, and its record is kept like any other.";

        /// <summary>In the catalog's order</summary>
        public static readonly IReadOnlyList<ReadyMadeScanner> All = [.. Made().OrderBy(s => s.Number)];

        private static ReadyMadeScanner[] Made() =>
        [
            new("uptrend-pullback", 1, "Uptrend pullback", "A rising stock on a dip, with a clear price at which the idea is wrong.", null, """
                {
                  "format": 1, "name": "Uptrend pullback", "timeframe": "day", "direction": "up",
                  "when": { "all": [
                    { "left": { "ind": "close" }, "op": ">", "right": { "ind": "sma", "n": 200 },
                      "name": "Above its 200-day average", "explain": "The long-run trend is up." },
                    { "left": { "ind": "sma", "n": 50 }, "op": ">", "right": { "ind": "sma", "n": 200 },
                      "name": "50-day above 200-day", "explain": "The medium trend agrees." },
                    { "left": { "ind": "close" }, "op": ">", "right": { "ind": "ema", "n": 20, "plus_atr": 1 }, "within_bars": 10,
                      "name": "Was well above its 20-day average", "explain": "Within the last 10 bars it closed more than 1 ATR above the average, so this is a dip and not a drift." },
                    { "left": { "ind": "low" }, "op": "within_atr", "atr": 0.25, "right": { "ind": "ema", "n": 20 },
                      "name": "Pulled back to its 20-day average", "explain": "Today's low came within a quarter of its usual daily range of the average." },
                    { "left": { "ind": "range_position" }, "op": ">=", "right": { "value": 0.5 },
                      "name": "Closed in the upper half of the day", "explain": "Buyers took over before the close." }
                  ] },
                  "trigger": { "kind": "above_high", "valid_bars": 3 },
                  "invalidation": { "kind": "below_lowest_low", "bars": 5, "minus_atr": 0.5 },
                  "target": { "kind": "atr_from_entry", "times": 2 },
                  "horizon_bars": 10
                }
                """),
            new("oversold-in-uptrend", 2, "Oversold in an uptrend", "Sharp dips in strong stocks have tended to bounce quickly.", null, """
                {
                  "format": 1, "name": "Oversold in an uptrend", "timeframe": "day", "direction": "up",
                  "when": { "all": [
                    { "left": { "ind": "close" }, "op": ">", "right": { "ind": "sma", "n": 200 },
                      "name": "Above its 200-day average", "explain": "The long-run trend is up." },
                    { "left": { "ind": "rsi", "n": 2 }, "op": "<", "right": { "value": 10 },
                      "name": "2-day RSI under 10", "explain": "The last two closes were about as one-sided, downward, as they get." }
                  ] },
                  "trigger": { "kind": "next_open" },
                  "invalidation": { "kind": "atr_from_entry", "times": 2 },
                  "target": { "kind": "atr_from_entry", "times": 1.5 },
                  "horizon_bars": 5
                }
                """),
            new("new-high-volume", 3, "New high on strong volume", "Stocks at new highs have tended to keep going; volume shows others agree.", null, """
                {
                  "format": 1, "name": "New high on strong volume", "timeframe": "day", "direction": "up",
                  "when": { "all": [
                    { "left": { "ind": "close" }, "op": ">=", "right": { "ind": "highest", "source": "close", "n": 252 },
                      "name": "Highest close in 252 days", "explain": "No close in the last year of trading was higher." },
                    { "left": { "ind": "volume" }, "op": ">", "right": { "ind": "volume_sma", "n": 50, "bars_ago": 1, "times": 1.5 },
                      "name": "Volume 1.5 times usual", "explain": "More shares traded than one and a half times the 50-day average." },
                    { "left": { "ind": "range_position" }, "op": ">=", "right": { "value": 0.75 },
                      "name": "Closed in the top quarter of the day", "explain": "It finished near its high." }
                  ] },
                  "trigger": { "kind": "next_open" },
                  "invalidation": { "kind": "atr_from_entry", "times": 2 },
                  "target": { "kind": "atr_from_entry", "times": 3 },
                  "horizon_bars": 20
                }
                """),
            new("unusual-volume", 5, "Unusual volume, no news", "Someone is trading it heavily and nothing public says why.", null, """
                {
                  "format": 1, "name": "Unusual volume, no news", "timeframe": "day", "direction": "up",
                  "when": { "all": [
                    { "left": { "ind": "volume" }, "op": ">", "right": { "ind": "volume_sma", "n": 50, "bars_ago": 1, "times": 3 },
                      "name": "Volume 3 times usual", "explain": "More shares traded than three times the 50-day average." },
                    { "left": { "ind": "close" }, "op": "within_atr", "atr": 1, "right": { "ind": "close", "bars_ago": 1 },
                      "name": "Price moved less than 1 ATR", "explain": "The close was within its usual daily range of the close before." },
                    { "fact": "no_8k_within", "bars": 2 },
                    { "fact": "no_earnings_within", "bars": 2 }
                  ] },
                  "trigger": { "kind": "next_open" },
                  "invalidation": { "kind": "atr_from_entry", "times": 2 },
                  "target": { "kind": "atr_from_entry", "times": 3 },
                  "horizon_bars": 20
                }
                """),
            new("trend-break", 9, "Trend break", "For stocks you hold: the long trend you were riding has changed.", null, """
                {
                  "format": 1, "name": "Trend break", "timeframe": "day", "direction": "down",
                  "when": { "all": [
                    { "left": { "ind": "close" }, "op": "<", "right": { "ind": "sma", "n": 200 },
                      "name": "Closed under its 200-day average", "explain": "The long-run trend line was broken today." },
                    { "left": { "ind": "close", "bars_ago": 1 }, "op": ">", "right": { "ind": "sma", "n": 200, "bars_ago": 1 }, "for_bars": 20,
                      "name": "After 20 closes above it", "explain": "Each of the 20 closes before today was above the average, so this is a break and not a stock already under it." },
                    { "left": { "ind": "volume" }, "op": ">", "right": { "ind": "volume_sma", "n": 50, "bars_ago": 1, "times": 1.5 },
                      "name": "Volume 1.5 times usual", "explain": "More shares traded than one and a half times the 50-day average." }
                  ] },
                  "trigger": { "kind": "next_open" },
                  "invalidation": { "kind": "atr_from_entry", "times": 2 },
                  "target": { "kind": "atr_from_entry", "times": 3 },
                  "horizon_bars": 20
                }
                """),
            new("squeeze-breakout-up", 4, "Squeeze breakout, upward", "Quiet stretches end; the bet is that the first move out continues.", null, """
                {
                  "format": 1, "name": "Squeeze breakout, upward", "timeframe": "day", "direction": "up",
                  "when": { "all": [
                    { "left": { "ind": "bb_width_rank", "n": 20, "k": 2, "lookback": 120 }, "op": "<=", "right": { "value": 0.2 }, "within_bars": 5,
                      "name": "Was unusually quiet", "explain": "Within the last 5 bars its Bollinger bands were among the narrowest fifth of the last 120 bars." },
                    { "left": { "ind": "close" }, "op": ">", "right": { "ind": "highest", "n": 20, "source": "high", "bars_ago": 1 },
                      "name": "Closed above its 20-day high", "explain": "Today's close is over every high of the 20 bars before it." },
                    { "left": { "ind": "volume" }, "op": ">", "right": { "ind": "volume_sma", "n": 50, "bars_ago": 1, "times": 1.5 },
                      "name": "Volume 1.5 times usual", "explain": "More shares traded than one and a half times the 50-day average." }
                  ] },
                  "trigger": { "kind": "next_open" },
                  "invalidation": { "kind": "below_lowest_low", "bars": 10 },
                  "target": { "kind": "range_height", "bars": 20 },
                  "horizon_bars": 10
                }
                """),
            new("squeeze-breakout-down", 4, "Squeeze breakout, downward", "Quiet stretches end; the bet is that the first move out continues.", null, """
                {
                  "format": 1, "name": "Squeeze breakout, downward", "timeframe": "day", "direction": "down",
                  "when": { "all": [
                    { "left": { "ind": "bb_width_rank", "n": 20, "k": 2, "lookback": 120 }, "op": "<=", "right": { "value": 0.2 }, "within_bars": 5,
                      "name": "Was unusually quiet", "explain": "Within the last 5 bars its Bollinger bands were among the narrowest fifth of the last 120 bars." },
                    { "left": { "ind": "close" }, "op": "<", "right": { "ind": "lowest", "n": 20, "source": "low", "bars_ago": 1 },
                      "name": "Closed under its 20-day low", "explain": "Today's close is under every low of the 20 bars before it." },
                    { "left": { "ind": "volume" }, "op": ">", "right": { "ind": "volume_sma", "n": 50, "bars_ago": 1, "times": 1.5 },
                      "name": "Volume 1.5 times usual", "explain": "More shares traded than one and a half times the 50-day average." }
                  ] },
                  "trigger": { "kind": "next_open" },
                  "invalidation": { "kind": "above_highest_high", "bars": 10 },
                  "target": { "kind": "range_height", "bars": 20 },
                  "horizon_bars": 10
                }
                """),
            new("trend-turning-up", 11, "Long-term trend turning up", "The best-known trend signal, and a slow one.", ReadyMadeScanners.PopularNotSupported, """
                {
                  "format": 1, "name": "Long-term trend turning up", "timeframe": "day", "direction": "up",
                  "when": { "all": [
                    { "left": { "ind": "sma", "n": 50 }, "op": "crosses_above", "right": { "ind": "sma", "n": 200 },
                      "name": "50-day crossed above 200-day", "explain": "Today the 50-day average closed over the 200-day average, having been at or under it the day before." }
                  ] },
                  "trigger": { "kind": "next_open" },
                  "invalidation": { "kind": "atr_from_entry", "times": 3 },
                  "target": { "kind": "atr_from_entry", "times": 4 },
                  "horizon_bars": 60
                }
                """),
            new("trend-turning-down", 11, "Long-term trend turning down", "The best-known trend signal, and a slow one.", ReadyMadeScanners.PopularNotSupported, """
                {
                  "format": 1, "name": "Long-term trend turning down", "timeframe": "day", "direction": "down",
                  "when": { "all": [
                    { "left": { "ind": "sma", "n": 50 }, "op": "crosses_below", "right": { "ind": "sma", "n": 200 },
                      "name": "50-day crossed below 200-day", "explain": "Today the 50-day average closed under the 200-day average, having been at or over it the day before." }
                  ] },
                  "trigger": { "kind": "next_open" },
                  "invalidation": { "kind": "atr_from_entry", "times": 3 },
                  "target": { "kind": "atr_from_entry", "times": 4 },
                  "horizon_bars": 60
                }
                """),
            new("earnings-gap-up", 6, "Earnings gap that holds", "Results that surprise are absorbed over days, not at the open.", ReadyMadeScanners.DriftDisputed, """
                {
                  "format": 1, "name": "Earnings gap that holds", "timeframe": "day", "direction": "up",
                  "when": { "all": [
                    { "left": { "ind": "open" }, "op": ">=", "right": { "ind": "close", "bars_ago": 1, "times": 1.03 },
                      "name": "Opened at least 3% above the last close", "explain": "The first trade of the day was 3% or more over the close before it." },
                    { "left": { "ind": "close" }, "op": ">", "right": { "ind": "open" },
                      "name": "Closed above its open", "explain": "The gap wasn't sold back during the day." },
                    { "left": { "ind": "volume" }, "op": ">", "right": { "ind": "volume_sma", "n": 50, "bars_ago": 1, "times": 2 },
                      "name": "Volume twice usual", "explain": "More shares traded than twice the 50-day average." },
                    { "fact": "first_day_after_results", "bars": 1,
                      "name": "The first trading day after results", "explain": "Results came out before this bar or the evening before. With no time of day given, the results day and the day after both count." }
                  ] },
                  "trigger": { "kind": "next_open" },
                  "invalidation": { "kind": "below_lowest_low", "bars": 1, "minus_atr": 0.25 },
                  "target": { "kind": "atr_from_entry", "times": 3 },
                  "horizon_bars": 20
                }
                """),
            new("earnings-gap-down", 6, "Earnings gap down that holds", "Results that disappoint are absorbed over days, not at the open.", ReadyMadeScanners.DriftDisputed, """
                {
                  "format": 1, "name": "Earnings gap down that holds", "timeframe": "day", "direction": "down",
                  "when": { "all": [
                    { "left": { "ind": "open" }, "op": "<=", "right": { "ind": "close", "bars_ago": 1, "times": 0.97 },
                      "name": "Opened at least 3% below the last close", "explain": "The first trade of the day was 3% or more under the close before it." },
                    { "left": { "ind": "close" }, "op": "<", "right": { "ind": "open" },
                      "name": "Closed below its open", "explain": "The gap wasn't bought back during the day." },
                    { "left": { "ind": "volume" }, "op": ">", "right": { "ind": "volume_sma", "n": 50, "bars_ago": 1, "times": 2 },
                      "name": "Volume twice usual", "explain": "More shares traded than twice the 50-day average." },
                    { "fact": "first_day_after_results", "bars": 1,
                      "name": "The first trading day after results", "explain": "Results came out before this bar or the evening before. With no time of day given, the results day and the day after both count." }
                  ] },
                  "trigger": { "kind": "next_open" },
                  "invalidation": { "kind": "above_highest_high", "bars": 1, "plus_atr": 0.25 },
                  "target": { "kind": "atr_from_entry", "times": 3 },
                  "horizon_bars": 20
                }
                """),
            new("insider-purchases", 7, "Several insiders bought", "People who know the company best are spending their own money.", ReadyMadeScanners.InsidersCounted, """
                {
                  "format": 1, "name": "Several insiders bought", "timeframe": "day", "direction": "up", "first_day": true,
                  "when": { "all": [
                    { "fact": "insider_buyers", "bars": 30, "count": 3,
                      "name": "3 or more officers or directors bought in the last 30 days", "explain": "Open-market purchases (code P) on Form 4s filed in that time, outside any pre-arranged plan. Awards, exercises and gifts aren't counted." }
                  ] },
                  "trigger": { "kind": "next_open" },
                  "invalidation": { "kind": "atr_from_entry", "times": 3 },
                  "target": { "kind": "atr_from_entry", "times": 4 },
                  "horizon_bars": 60
                }
                """),
            new("stronger-than-market", 8, "Stronger than the market", "Leaders have tended to keep leading for months.", null, """
                {
                  "format": 1, "name": "Stronger than the market", "timeframe": "day", "direction": "up", "first_day": true,
                  "when": { "all": [
                    { "left": { "ind": "return_vs", "n": 126, "versus": "spy" }, "op": ">=", "right": { "value": 10 },
                      "name": "10 points ahead of the market over 126 days", "explain": "Its change over about six months is at least 10 percentage points more than SPY's." },
                    { "left": { "ind": "return_vs", "n": 126, "versus": "sector" }, "op": ">", "right": { "value": 0 },
                      "name": "Ahead of its sector fund over 126 days", "explain": "It also did better than the fund for its own sector, so this isn't the whole sector rising." },
                    { "left": { "ind": "close" }, "op": ">", "right": { "ind": "sma", "n": 50 },
                      "name": "Above its 50-day average", "explain": "The medium trend is up." }
                  ] },
                  "trigger": { "kind": "next_open" },
                  "invalidation": { "kind": "atr_from_entry", "times": 3 },
                  "target": { "kind": "atr_from_entry", "times": 4 },
                  "horizon_bars": 60
                }
                """),
            new("sector-leaders", 10, "Sector leaders", "Money rotates between sectors over months.", null, """
                {
                  "format": 1, "name": "Sector leaders", "timeframe": "day", "direction": "up", "first_day": true,
                  "when": { "all": [
                    { "left": { "ind": "sector_rank", "n": 126 }, "op": "<=", "right": { "value": 3 },
                      "name": "In the top 3 sector funds over 126 days", "explain": "Of the 11 sector funds, at most two rose more over about six months." }
                  ] },
                  "trigger": { "kind": "next_open" },
                  "invalidation": { "kind": "atr_from_entry", "times": 2 },
                  "target": { "kind": "atr_from_entry", "times": 3 },
                  "horizon_bars": 20
                }
                """, "sectors"),
            new("reversal-candle", 12, "Reversal candle at a level", "A failed push lower at a price that held before.", ReadyMadeScanners.PopularNotSupported, """
                {
                  "format": 1, "name": "Reversal candle at a level", "timeframe": "day", "direction": "up",
                  "when": { "all": [
                    { "any": [
                      { "left": { "ind": "hammer" }, "op": ">=", "right": { "value": 1 },
                        "name": "A hammer", "explain": "A long lower shadow, at least twice the body, with the body in the top third of the day's range." },
                      { "left": { "ind": "bullish_engulfing" }, "op": ">=", "right": { "value": 1 },
                        "name": "A bullish engulfing candle", "explain": "The day before closed down; today closed up and its body covers the whole of that body." }
                    ] },
                    { "left": { "ind": "close" }, "op": "<", "right": { "ind": "close", "bars_ago": 10, "plus_atr": -1.5 },
                      "name": "Fell at least 1.5 ATR over 10 days", "explain": "The close is more than one and a half times its usual daily range under the close 10 bars ago." },
                    { "left": { "ind": "support_atr" }, "op": "<=", "right": { "value": 1 },
                      "name": "At a price that held before", "explain": "Today's low is within 1 ATR of an earlier turning-point low from the last 120 bars." },
                    { "left": { "ind": "volume" }, "op": ">", "right": { "ind": "volume_sma", "n": 50, "bars_ago": 1, "times": 1.2 },
                      "name": "Volume 1.2 times usual", "explain": "More shares traded than 1.2 times the 50-day average." }
                  ] },
                  "trigger": { "kind": "above_high", "valid_bars": 3 },
                  "invalidation": { "kind": "below_lowest_low", "bars": 5, "minus_atr": 0.25 },
                  "target": { "kind": "atr_from_entry", "times": 2 },
                  "horizon_bars": 5
                }
                """),
        ];

        public static ReadyMadeScanner? Find(string? key) => All.FirstOrDefault(s => s.Key == key);
    }
}
