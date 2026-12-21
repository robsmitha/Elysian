using System.Globalization;
using Elysian.Application.Features.Investments;

namespace Elysian.Application.Features.Scanners.Engine
{
    /// <summary>What is known about a stock besides its bars, as of the day being judged. A list that is null couldn't be read.</summary>
    /// <param name="EarningsDates">Days it reported or is due to report results</param>
    /// <param name="CurrentReports">Days it filed an 8-K</param>
    /// <param name="ResultsFirstDays">
    /// The first market day anyone could trade on each set of results: the day itself when they came out before the
    /// open, the next market day when after the close, and both when the time of day isn't given
    /// </param>
    /// <param name="InsiderBuys">Officers' and directors' open-market purchases outside any pre-arranged plan, from the Form 4s saved</param>
    public sealed record SymbolFacts(IReadOnlyList<DateOnly>? EarningsDates, IReadOnlyList<DateOnly>? CurrentReports,
        IReadOnlyList<DateOnly>? ResultsFirstDays = null, IReadOnlyList<InsiderBuy>? InsiderBuys = null);

    /// <param name="Person">The name as filed</param>
    /// <param name="Filed">The day the form was filed, which is when anyone could know of it</param>
    public sealed record InsiderBuy(string Person, DateOnly Filed);

    /// <param name="Bars">The stock's bars, ending at the bar being judged: nothing later is in it</param>
    /// <param name="Spy">SPY's bars to the same day, when saved</param>
    /// <param name="Sector">The stock's sector fund's bars to the same day, when it has one</param>
    /// <param name="Funds">The sector funds' bars to the same day, by symbol, for a rule that ranks among them</param>
    public sealed record ScanInput(BarSeries Bars, BarSeries? Spy = null, BarSeries? Sector = null, SymbolFacts? Facts = null,
        IReadOnlyDictionary<string, BarSeries>? Funds = null);

    /// <param name="Name">The condition in a few words</param>
    /// <param name="Explain">A line saying what it means</param>
    /// <param name="Values">The figures it was judged on, by code, with the bar they are from</param>
    public sealed record ConditionResult(string Name, string Explain, IReadOnlyDictionary<string, double> Values);

    /// <summary>One standard deviation of the stock's recent moves over the horizon</summary>
    /// <param name="TargetIs">The target's distance as a share of it</param>
    public sealed record ExpectedMove(decimal Percent, decimal Dollars, string Method, decimal TargetIs);

    /// <param name="Trigger">Null for "next open": the signal always counts, from the next bar's open</param>
    public sealed record SignalLevels(decimal Close, decimal Atr, string TriggerKind, decimal? Trigger, string TriggerMethod, int ValidBars,
        decimal Invalidation, string InvalidationMethod, decimal Target, string TargetMethod, int HorizonBars, decimal RewardToRisk, ExpectedMove? Expected);

    /// <param name="Skipped">Why the stock couldn't be judged at all (too little history, too thin, something unread), in plain words</param>
    /// <param name="Conditions">When it fired: each condition that held</param>
    public sealed record ScanResult(bool Fired, string? Skipped, IReadOnlyList<ConditionResult> Conditions, SignalLevels? Levels)
    {
        public static readonly ScanResult Nothing = new(false, null, [], null);
    }

    /// <summary>
    /// Judges one rule on one stock at the last bar it is given (robsmitha.com docs/market-scanners-plan.md). Code
    /// decides whether a signal exists, and works out every level: nothing here asks a model anything. It only ever
    /// sees bars up to the one it is judging, so the same call made later, with more bars saved, gives the same answer.
    /// </summary>
    public static class ScanEvaluator
    {
        public const string FilingsUnread = "its filings couldn't be read";
        public const string ResultsUnread = "its results dates couldn't be read";
        public const string InsidersUnread = "its insiders' forms aren't saved";

        /// <summary>The stock was skipped only because a fact about it wasn't given: worth asking for, then judging again</summary>
        public static bool IsUnreadFact(string? skipped) => skipped is FilingsUnread or ResultsUnread or InsidersUnread;

        public const string NoSector = "it has no sector fund to be compared with";
        public const string SectorUnread = "its sector couldn't be read";
        public const string SectorBarsMissing = "its sector fund's bars aren't saved for that day";
        public const string FundsUnread = "the sector funds' bars aren't saved for that day";
        public const string MarketUnread = "the market's own bars aren't saved for that day";

        public const int SwingSide = ScanRuleFormat.SwingSide;
        public const int SwingWithin = ScanRuleFormat.SwingWithin;
        public const int VolatilityDays = 20;

        public static ScanResult Evaluate(ScanRule rule, ScanInput input)
        {
            var bars = input.Bars;
            var needed = ScanRuleFormat.BarsNeeded(rule);
            if (bars.Count < needed) return Skip($"{bars.Count} bars, needs {needed}");

            var i = bars.Last;
            if (bars.Close[i] < rule.Floor.MinPrice) return Skip($"under {RuleWords.Dollars(rule.Floor.MinPrice)} a share");
            double traded = 0;
            for (var j = i - 19; j <= i; j++) traded += bars.Close[j] * bars.Volume[j];
            if (traded / 20 < rule.Floor.MinDollarVolume) return Skip($"trades under {RuleWords.Dollars(rule.Floor.MinDollarVolume)} a day");

            var run = new Run(rule, input);
            var held = new List<ConditionResult>();
            if (rule.Regime?.SpyAboveSma is int days)
            {
                if (input.Spy == null || input.Spy.Count < days || input.Spy.LastDate != bars.LastDate) return Skip(MarketUnread);
                var average = Indicators.Sma(input.Spy.Close, days)[input.Spy.Last];
                if (!(input.Spy.Close[input.Spy.Last] > average)) return ScanResult.Nothing;
                held.Add(new ConditionResult($"The market is above its {days}-day average", "SPY closed above its own long-run average.",
                    new Dictionary<string, double> { ["spy_close"] = Round(input.Spy.Close[input.Spy.Last]), [$"spy_sma_{days}"] = Round(average) }));
            }

            var passed = run.Holds(rule.When, held, bars.Last);
            if (run.Unread != null) return Skip(run.Unread);
            if (!passed) return ScanResult.Nothing;
            // "The first day": the same conditions, judged on the bar before, must not all have held
            if (rule.FirstDay && run.Holds(rule.When, [], bars.Last - 1)) return ScanResult.Nothing;

            if (rule.WeeklyAgrees)
            {
                if (Weekly(bars) is not var (week, average, before)) return Skip("too few full weeks of bars");
                var agrees = rule.Up ? week > average && average > before : week < average && average < before;
                if (!agrees) return ScanResult.Nothing;
                held.Add(new ConditionResult("The weekly trend agrees",
                    $"The last full week closed {(rule.Up ? "above" : "below")} its {ScanRuleFormat.WeeklyAverage}-week average, and that average {(rule.Up ? "rose" : "fell")}.",
                    new Dictionary<string, double>
                    {
                        ["weekly_close"] = Round(week), [$"weekly_sma_{ScanRuleFormat.WeeklyAverage}"] = Round(average),
                        [$"weekly_sma_{ScanRuleFormat.WeeklyAverage}_before"] = Round(before),
                    }));
            }

            var levels = Levels(rule, bars, run.LevelAtr);
            return levels == null ? Skip("its levels didn't make sense") : new ScanResult(true, null, held, levels);
        }

        private static ScanResult Skip(string reason) => new(false, reason, [], null);

        /// <summary>
        /// The close of the last full week, the average of the last 30 weekly closes, and that average a week earlier.
        /// Weeks run Monday to Friday and are built from the daily bars. The week of the bar being judged counts only
        /// if that bar is its last market day, so a week still under way is never read. Null with too few weeks.
        /// </summary>
        public static (double Close, double Average, double Before)? Weekly(BarSeries bars)
        {
            static DateOnly Monday(DateOnly day) => day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
            var closes = new List<double>();
            for (var i = 0; i < bars.Count; i++)
            {
                var last = i == bars.Last
                    ? Monday(MarketCalendar.NextMarketDay(bars.Dates[i])) != Monday(bars.Dates[i])
                    : Monday(bars.Dates[i + 1]) != Monday(bars.Dates[i]);
                if (last) closes.Add(bars.Close[i]);
            }
            // The first week in the bars may have started before them: it is left out
            if (closes.Count > 0) closes.RemoveAt(0);
            var n = ScanRuleFormat.WeeklyAverage;
            if (closes.Count < n + 1) return null;
            double now = 0, before = 0;
            for (var i = closes.Count - n; i < closes.Count; i++) now += closes[i];
            for (var i = closes.Count - n - 1; i < closes.Count - 1; i++) before += closes[i];
            return (closes[^1], now / n, before / n);
        }

        private static double Round(double value) => Math.Round(value, 4, MidpointRounding.AwayFromZero);

        private static decimal Cents(double value) => Math.Round((decimal)value, 2, MidpointRounding.AwayFromZero);

        /// <summary>
        /// The trigger, the invalidation and the target, each by the rule's named method, in the prices of the firing
        /// day. Null when they don't make sense together (an invalidation on the wrong side of the entry, say), which
        /// is treated as no signal rather than a signal with made-up levels.
        /// </summary>
        public static SignalLevels? Levels(ScanRule rule, BarSeries bars, double[] atrSeries)
        {
            var i = bars.Last;
            var atr = atrSeries[i];
            if (!(atr > 0)) return null;
            var up = rule.Up;
            var side = up ? 1 : -1;

            decimal? trigger = null;
            string triggerMethod;
            switch (rule.Trigger.Kind)
            {
                case "above_high":
                    trigger = Cents(bars.High[i]) + 0.01m;
                    triggerMethod = $"1 cent above the high of the day it fired ({RuleWords.Dollars(bars.High[i])})";
                    break;
                case "below_low":
                    trigger = Cents(bars.Low[i]) - 0.01m;
                    triggerMethod = $"1 cent below the low of the day it fired ({RuleWords.Dollars(bars.Low[i])})";
                    break;
                default:
                    triggerMethod = "the next day's open";
                    break;
            }
            var from = trigger is decimal level ? (double)level : bars.Close[i];
            var fromName = trigger != null ? "the trigger" : "the close on the day it fired";

            double invalidation;
            string invalidationMethod;
            var wrong = rule.Invalidation;
            switch (wrong.Kind)
            {
                case "below_lowest_low":
                    var low = Indicators.Lowest(bars.Low, wrong.Bars)[i];
                    invalidation = low - wrong.Atr * atr;
                    invalidationMethod = $"{(wrong.Bars == 1 ? "this bar's low" : $"the lowest low of the last {wrong.Bars} bars")} ({RuleWords.Dollars(low)})" + (wrong.Atr > 0 ? $" less {RuleWords.Atr(wrong.Atr)}" : "");
                    break;
                case "above_highest_high":
                    var high = Indicators.Highest(bars.High, wrong.Bars)[i];
                    invalidation = high + wrong.Atr * atr;
                    invalidationMethod = $"{(wrong.Bars == 1 ? "this bar's high" : $"the highest high of the last {wrong.Bars} bars")} ({RuleWords.Dollars(high)})" + (wrong.Atr > 0 ? $" plus {RuleWords.Atr(wrong.Atr)}" : "");
                    break;
                default:
                    invalidation = from - side * wrong.Times * atr;
                    invalidationMethod = $"{RuleWords.Atr(wrong.Times)} {(up ? "under" : "over")} {fromName}";
                    break;
            }

            double target;
            string targetMethod;
            var goal = rule.Target;
            switch (goal.Kind)
            {
                case "range_height":
                    var height = Indicators.Highest(bars.High, goal.Bars)[i] - Indicators.Lowest(bars.Low, goal.Bars)[i];
                    target = from + side * height;
                    targetMethod = $"the height of the last {goal.Bars} bars' range ({RuleWords.Dollars(height)}) {(up ? "above" : "below")} {fromName}";
                    break;
                case "next_level":
                    // The nearest earlier turning point beyond the entry and at least half an ATR from it. A swing is
                    // only one once 5 later bars have closed, so nothing from the last 5 bars can be picked.
                    var swings = up ? Indicators.SwingHighs(bars.High, SwingSide, SwingWithin) : Indicators.SwingLows(bars.Low, SwingSide, SwingWithin);
                    var beyond = swings.Where(s => side * (s.Price - from) >= 0.5 * atr).OrderBy(s => side * s.Price).ToList();
                    if (beyond.Count > 0)
                    {
                        target = beyond[0].Price;
                        targetMethod = $"the nearest earlier {(up ? "high" : "low")} beyond it, from {bars.Dates[beyond[0].Index].ToString("MMM d", CultureInfo.InvariantCulture)}";
                    }
                    else
                    {
                        target = from + side * 2 * atr;
                        targetMethod = $"no earlier {(up ? "high above" : "low below")} it in {SwingWithin} bars, so {RuleWords.Atr(2)} {(up ? "above" : "below")} {fromName}";
                    }
                    break;
                default:
                    target = from + side * goal.Times * atr;
                    targetMethod = $"{RuleWords.Atr(goal.Times)} {(up ? "above" : "below")} {fromName}";
                    break;
            }

            var (wrongAt, goalAt) = (Cents(invalidation), Cents(target));
            var entry = trigger ?? Cents(bars.Close[i]);
            var risk = side * (entry - wrongAt);
            var reward = side * (goalAt - entry);
            if (wrongAt <= 0 || goalAt <= 0 || risk <= 0 || reward <= 0) return null;

            ExpectedMove? expected = null;
            var volatility = Indicators.DailyVolatility(bars.Close, VolatilityDays);
            if (volatility > 0)
            {
                var percent = volatility * Math.Sqrt(rule.HorizonBars);
                var dollars = bars.Close[i] * percent / 100;
                expected = new ExpectedMove(Math.Round((decimal)percent, 1), Cents(dollars),
                    $"{VolatilityDays}-day volatility of daily changes ({volatility.ToString("0.0", CultureInfo.InvariantCulture)}%) over {rule.HorizonBars} days",
                    Cents(dollars) > 0 ? Math.Round(reward / Cents(dollars), 1) : 0);
            }
            return new SignalLevels(Cents(bars.Close[i]), Cents(atr), rule.Trigger.Kind, trigger, triggerMethod, rule.Trigger.ValidBars, wrongAt, invalidationMethod,
                goalAt, targetMethod, rule.HorizonBars, Math.Round(reward / risk, 2), expected);
        }

        /// <summary>One rule judged on one series: indicator series are worked out once each and kept for the run</summary>
        private sealed class Run(ScanRule rule, ScanInput input)
        {
            private readonly BarSeries bars = input.Bars;
            private readonly Dictionary<string, double[]> series = new(StringComparer.Ordinal);
            private double[]? levelAtr;

            /// <summary>Set when something the rule needs couldn't be read: the stock is skipped, not passed over in silence</summary>
            public string? Unread { get; private set; }

            public double[] LevelAtr => levelAtr ??= Indicators.Atr(bars.High, bars.Low, bars.Close, ScanRuleFormat.LevelAtr);

            /// <param name="at">The bar it is judged on: the last one, or the one before for "the first day"</param>
            public bool Holds(RuleNode node, List<ConditionResult> held, int at)
            {
                if (at < 0) return false;
                switch (node)
                {
                    case RuleGroup { All: true } group:
                        // Every comparison is looked at even after one fails, so bars that couldn't be read are always noticed.
                        // A fact about the company is asked only once the rest holds: nothing is read for a stock that
                        // was never going to match.
                        // The same goes for the stock's sector, which has to be looked up: it is compared only once
                        // everything read from the stock's own bars holds.
                        var all = true;
                        foreach (var part in group.Nodes.Where(n => n is not RuleFact && !AsksSector(n))) all &= Holds(part, held, at);
                        if (!all) return false;
                        foreach (var part in group.Nodes.Where(AsksSector)) all &= Holds(part, held, at);
                        if (!all) return false;
                        foreach (var part in group.Nodes.Where(n => n is RuleFact)) all &= Holds(part, held, at);
                        return all;
                    case RuleGroup group:
                        var any = false;
                        foreach (var part in group.Nodes) any |= Holds(part, held, at);
                        return any;
                    case RuleFact fact:
                        return Fact(fact, held, bars.Dates[at]);
                    case RuleCondition { ForBars: > 1 } condition:
                        for (var j = at; j > at - condition.ForBars; j--)
                        {
                            if (j < 0 || !At(condition, j)) return false;
                        }
                        held.Add(new ConditionResult(condition.Name ?? RuleWords.Sentence(condition), condition.Explain ?? "", Values(condition, at, at)));
                        return true;
                    case RuleCondition condition:
                        for (var j = at; j > at - condition.WithinBars && j >= 0; j--)
                        {
                            if (!At(condition, j)) continue;
                            held.Add(new ConditionResult(condition.Name ?? RuleWords.Sentence(condition), condition.Explain ?? "", Values(condition, j, at)));
                            return true;
                        }
                        return false;
                    default:
                        return false;
                }
            }

            private static bool AsksSector(RuleNode node) => node is RuleCondition c
                && (c.Left is { Ind: "return_vs", Versus: "sector" } || c.Right is { Ind: "return_vs", Versus: "sector" });

            private bool At(RuleCondition c, int j)
            {
                var (left, right) = (Value(c.Left, j), Value(c.Right, j));
                if (double.IsNaN(left) || double.IsNaN(right)) return false;
                switch (c.Op)
                {
                    case ">": return left > right;
                    case ">=": return left >= right;
                    case "<": return left < right;
                    case "<=": return left <= right;
                    case "within_percent": return right != 0 && Math.Abs(left - right) / Math.Abs(right) * 100 <= c.By;
                    case "within_atr": return Math.Abs(left - right) <= c.By * LevelAtr[j];
                    case "crosses_above" or "crosses_below":
                        if (j < 1) return false;
                        var (before, beforeRight) = (Value(c.Left, j - 1), Value(c.Right, j - 1));
                        if (double.IsNaN(before) || double.IsNaN(beforeRight)) return false;
                        return c.Op == "crosses_above" ? before <= beforeRight && left > right : before >= beforeRight && left < right;
                    default: return false;
                }
            }

            private Dictionary<string, double> Values(RuleCondition c, int j, int at)
            {
                var values = new Dictionary<string, double>(StringComparer.Ordinal);
                var left = RuleWords.Label(c.Left);
                var right = RuleWords.Label(c.Right);
                if (right == left) right += "_2";
                values[left] = Round(Value(c.Left, j));
                values[right] = Round(Value(c.Right, j));
                if (c.Op == "within_atr") values["atr_14"] = Round(LevelAtr[j]);
                if (j != at) values["bars_ago"] = at - j;
                return values;
            }

            private double Value(RuleOperand o, int j)
            {
                var at = j - o.BarsAgo;
                if (at < 0) return double.NaN;
                if (o.Ind == null) return o.Value;
                var value = Series(o)[at] * o.Times;
                return o.PlusAtr != 0 ? value + o.PlusAtr * LevelAtr[at] : value;
            }

            private double[] Series(RuleOperand o)
            {
                var key = string.Create(CultureInfo.InvariantCulture,
                    $"{o.Ind}:{o.N}:{o.Fast}:{o.Slow}:{o.Signal}:{o.K}:{o.Smooth}:{o.D}:{o.Lookback}:{o.AtrN}:{o.Source}:{o.Versus}");
                if (series.TryGetValue(key, out var known)) return known;
                return series[key] = o.Ind switch
                {
                    "open" => bars.Open,
                    "high" => bars.High,
                    "low" => bars.Low,
                    "close" => bars.Close,
                    "volume" => bars.Volume,
                    "sma" => Indicators.Sma(bars.Close, o.N),
                    "ema" => Indicators.Ema(bars.Close, o.N),
                    "rsi" => Indicators.Rsi(bars.Close, o.N),
                    "atr" => Indicators.Atr(bars.High, bars.Low, bars.Close, o.N),
                    "adx" => Indicators.Adx(bars.High, bars.Low, bars.Close, o.N),
                    "macd" => Indicators.Macd(bars.Close, o.Fast, o.Slow, o.Signal).Macd,
                    "macd_signal" => Indicators.Macd(bars.Close, o.Fast, o.Slow, o.Signal).Signal,
                    "bb_upper" => Indicators.Bollinger(bars.Close, o.N, o.K).Upper,
                    "bb_lower" => Indicators.Bollinger(bars.Close, o.N, o.K).Lower,
                    "bb_width_rank" => Indicators.WidthRank(bars.Close, o.N, o.K, o.Lookback),
                    "keltner_upper" => Indicators.Keltner(bars.High, bars.Low, bars.Close, o.N, o.K, o.AtrN).Upper,
                    "keltner_lower" => Indicators.Keltner(bars.High, bars.Low, bars.Close, o.N, o.K, o.AtrN).Lower,
                    "stoch_k" => Indicators.Stochastic(bars.High, bars.Low, bars.Close, o.N, o.Smooth, o.D).K,
                    "stoch_d" => Indicators.Stochastic(bars.High, bars.Low, bars.Close, o.N, o.Smooth, o.D).D,
                    "obv" => Indicators.Obv(bars.Close, bars.Volume),
                    "volume_sma" => Indicators.Sma(bars.Volume, o.N),
                    "highest" => Indicators.Highest(Price(o.Source), o.N),
                    "lowest" => Indicators.Lowest(Price(o.Source), o.N),
                    "return" => Indicators.Return(bars.Close, o.N),
                    "return_vs" => Against(o),
                    "range_position" => Indicators.RangePosition(bars.High, bars.Low, bars.Close),
                    "sector_rank" => SectorRank(o),
                    "hammer" => Indicators.Hammer(bars.Open, bars.High, bars.Low, bars.Close),
                    "bullish_engulfing" => Indicators.Engulfing(bars.Open, bars.Close, bullish: true),
                    "bearish_engulfing" => Indicators.Engulfing(bars.Open, bars.Close, bullish: false),
                    "support_atr" => Indicators.LevelDistance(bars.Low, LevelAtr, SwingSide, SwingWithin, lows: true),
                    "resistance_atr" => Indicators.LevelDistance(bars.High, LevelAtr, SwingSide, SwingWithin, lows: false),
                    _ => Missing(),
                };
            }

            private double[] Price(string source) => source switch
            {
                "open" => bars.Open,
                "low" => bars.Low,
                "close" => bars.Close,
                _ => bars.High,
            };

            private double[] Missing()
            {
                var blank = new double[bars.Count];
                Array.Fill(blank, double.NaN);
                return blank;
            }

            /// <summary>The stock's change over n bars less the other's over the same days, in percentage points</summary>
            private double[] Against(RuleOperand o)
            {
                var other = o.Versus == "sector" ? input.Sector : input.Spy;
                var result = Missing();
                if (other == null || other.LastDate != bars.LastDate)
                {
                    Unread ??= o.Versus == "sector" ? NoSector : MarketUnread;
                    return result;
                }
                var own = Indicators.Return(bars.Close, o.N);
                for (var i = o.N; i < bars.Count; i++)
                {
                    // The same two days in both: a day either one didn't trade gives no figure
                    var (now, then) = (other.IndexOf(bars.Dates[i]), other.IndexOf(bars.Dates[i - o.N]));
                    if (now < 0 || then < 0 || !(other.Close[then] > 0)) continue;
                    result[i] = own[i] - (other.Close[now] / other.Close[then] - 1) * 100;
                }
                return result;
            }

            /// <summary>
            /// The symbol's place among the sector funds by its change over n bars: 1 when none of them did better. A
            /// fund is ranked among the funds; any other symbol gets the place it would take. Worked out for the bars a
            /// condition can reach, each from the same two days in every fund.
            /// </summary>
            private double[] SectorRank(RuleOperand o)
            {
                var result = Missing();
                var funds = input.Funds;
                if (funds == null || funds.Count < ScanRuleFormat.SectorFundCount)
                {
                    Unread ??= FundsUnread;
                    return result;
                }
                var own = Indicators.Return(bars.Close, o.N);
                for (var i = Math.Max(o.N, bars.Count - 125); i < bars.Count; i++)
                {
                    if (double.IsNaN(own[i])) continue;
                    var place = 1;
                    var every = true;
                    foreach (var fund in funds.Values)
                    {
                        var (now, then) = (fund.IndexOf(bars.Dates[i]), fund.IndexOf(bars.Dates[i - o.N]));
                        if (now < 0 || then < 0 || !(fund.Close[then] > 0))
                        {
                            every = false;
                            break;
                        }
                        if ((fund.Close[now] / fund.Close[then] - 1) * 100 > own[i]) place++;
                    }
                    if (every) result[i] = place;
                }
                if (double.IsNaN(result[bars.Last])) Unread ??= FundsUnread;
                return result;
            }

            private bool Fact(RuleFact fact, List<ConditionResult> held, DateOnly day)
            {
                var values = new Dictionary<string, double>();
                if (fact.Fact == ScanRuleFormat.InsiderBuyers)
                {
                    if (input.Facts?.InsiderBuys is not { } buys)
                    {
                        Unread ??= InsidersUnread;
                        return false;
                    }
                    // Counted by the day each form was filed: nobody could know of a purchase before that
                    var buyers = buys.Where(b => b.Filed <= day && b.Filed > day.AddDays(-fact.Bars)).Select(b => b.Person)
                        .Distinct(StringComparer.OrdinalIgnoreCase).Count();
                    if (buyers < fact.Count) return false;
                    values["buyers"] = buyers;
                    held.Add(new ConditionResult(fact.Name ?? RuleWords.Sentence(fact), fact.Explain
                        ?? "Officers and directors who bought shares on the open market, outside any pre-arranged plan, by the forms they filed with the SEC.", values));
                    return true;
                }

                var dates = fact.Fact switch
                {
                    "no_8k_within" => input.Facts?.CurrentReports,
                    ScanRuleFormat.FirstDayAfterResults => input.Facts?.ResultsFirstDays,
                    _ => input.Facts?.EarningsDates,
                };
                if (dates == null)
                {
                    Unread ??= fact.Fact == "no_8k_within" ? FilingsUnread : ResultsUnread;
                    return false;
                }
                bool holds;
                string name, explain;
                switch (fact.Fact)
                {
                    case ScanRuleFormat.FirstDayAfterResults:
                        holds = dates.Any(d => d <= day && MarketCalendar.MarketDaysBetween(d, day) < fact.Bars);
                        (name, explain) = (RuleWords.Sentence(fact), "The company's results came out just before this bar, by the day and time of day in the results calendar.");
                        break;
                    case "no_8k_within":
                        // The firing day and the market days before it
                        holds = !dates.Any(d => d <= day && MarketCalendar.MarketDaysBetween(d, day) < fact.Bars);
                        (name, explain) = ($"No 8-K in the last {RuleWords.Days(fact.Bars)}", "The company filed no report of a material event.");
                        break;
                    default:
                        var near = dates.Any(d => (d >= day ? MarketCalendar.MarketDaysBetween(day, d) : MarketCalendar.MarketDaysBetween(d, day)) <= fact.Bars);
                        holds = fact.Fact == "earnings_within" ? near : !near;
                        (name, explain) = fact.Fact == "earnings_within"
                            ? ($"Results within {RuleWords.Days(fact.Bars)}", "The company reported, or is due to report, close to this day.")
                            : ($"No results within {RuleWords.Days(fact.Bars)}", "The company didn't just report and isn't about to.");
                        break;
                }
                if (holds) held.Add(new ConditionResult(fact.Name ?? name, fact.Explain ?? explain, values));
                return holds;
            }
        }
    }

    /// <summary>
    /// The words for a rule, built by code from its parts, so the settings page can show a rule as sentences and a
    /// signal can say what matched. Facts only: what was compared with what.
    /// </summary>
    public static class RuleWords
    {
        public static string Dollars(double value) => "$" + value.ToString(Math.Abs(value) >= 1_000_000 ? "#,0" : "#,0.00", CultureInfo.InvariantCulture);

        public static string Atr(double times) =>
            (times == 0.5 ? "half an" : times == 0.25 ? "a quarter of an" : times.ToString("0.##", CultureInfo.InvariantCulture)) + " ATR";

        public static string Days(int n) => n == 1 ? "day" : $"{n} days";

        /// <summary>The short key a condition's figure is saved under: "close", "sma_200", "rsi_2"</summary>
        public static string Label(RuleOperand o)
        {
            if (o.Ind == null) return "value";
            var label = o.Ind switch
            {
                "sma" or "ema" or "rsi" or "atr" or "adx" or "volume_sma" or "return" or "sector_rank" => $"{o.Ind}_{o.N}",
                "highest" or "lowest" => $"{o.Ind}_{o.Source}_{o.N}",
                "return_vs" => $"return_{o.N}_vs_{o.Versus}",
                "bb_upper" or "bb_lower" or "bb_width_rank" or "keltner_upper" or "keltner_lower" or "stoch_k" or "stoch_d" => $"{o.Ind}_{o.N}",
                _ => o.Ind,
            };
            return o.BarsAgo > 0 ? $"{label}_{o.BarsAgo}_ago" : label;
        }

        public static string Operand(RuleOperand o)
        {
            if (o.Ind == null) return ScanRuleFormat.Plain(o.Value);
            var words = o.Ind switch
            {
                "open" => "the open",
                "high" => "the high",
                "low" => "the low",
                "close" => "the close",
                "volume" => "volume",
                "sma" => $"the {o.N}-day average",
                "ema" => $"the {o.N}-day exponential average",
                "rsi" => $"the {o.N}-day RSI",
                "atr" => $"the {o.N}-day ATR",
                "adx" => $"the {o.N}-day ADX",
                "macd" => $"MACD ({o.Fast}, {o.Slow})",
                "macd_signal" => $"MACD's signal line ({o.Fast}, {o.Slow}, {o.Signal})",
                "bb_upper" => $"the upper Bollinger band ({o.N} days)",
                "bb_lower" => $"the lower Bollinger band ({o.N} days)",
                "bb_width_rank" => $"how narrow the Bollinger bands are among the last {o.Lookback} bars (0 is the narrowest, 1 the widest)",
                "keltner_upper" => $"the upper Keltner channel ({o.N} days)",
                "keltner_lower" => $"the lower Keltner channel ({o.N} days)",
                "stoch_k" => $"the stochastic ({o.N} days)",
                "stoch_d" => $"the stochastic's signal line ({o.N} days)",
                "obv" => "on-balance volume",
                "volume_sma" => $"the {o.N}-day average volume",
                "highest" => $"the highest {o.Source} of the last {Days(o.N)}",
                "lowest" => $"the lowest {o.Source} of the last {Days(o.N)}",
                "return" => $"the {o.N}-day change in percent",
                "return_vs" => $"the {o.N}-day change less {(o.Versus == "sector" ? "its sector fund's" : "SPY's")}, in points",
                "range_position" => "where the close sits in the day's range (0 is the low, 1 the high)",
                "sector_rank" => $"its place among the {ScanRuleFormat.SectorFundCount} sector funds by {o.N}-day change (1 is the strongest)",
                "hammer" => "a hammer candle (1 when the day is one, 0 when not)",
                "bullish_engulfing" => "a bullish engulfing candle (1 when the day is one, 0 when not)",
                "bearish_engulfing" => "a bearish engulfing candle (1 when the day is one, 0 when not)",
                "support_atr" => "the distance from the low to the nearest earlier turning-point low, in ATR",
                "resistance_atr" => "the distance from the high to the nearest earlier turning-point high, in ATR",
                _ => o.Ind,
            };
            if (o.Times != 1) words = $"{ScanRuleFormat.Plain(o.Times)} times {words}";
            if (o.PlusAtr > 0) words += $" plus {Atr(o.PlusAtr)}";
            if (o.PlusAtr < 0) words += $" less {Atr(-o.PlusAtr)}";
            if (o.BarsAgo > 0) words += $", {Days(o.BarsAgo)} earlier";
            return words;
        }

        public static string Sentence(RuleCondition c)
        {
            var verb = c.Op switch
            {
                ">" => "is above",
                ">=" => "is at or above",
                "<" => "is below",
                "<=" => "is at or below",
                "crosses_above" => "crosses above",
                "crosses_below" => "crosses below",
                "within_percent" => $"is within {ScanRuleFormat.Plain(c.By)}% of",
                _ => $"is within {Atr(c.By)} of",
            };
            var sentence = $"{Operand(c.Left)} {verb} {Operand(c.Right)}";
            sentence = char.ToUpperInvariant(sentence[0]) + sentence[1..];
            if (c.ForBars > 1) return $"{sentence}, on each of the last {c.ForBars} bars";
            return c.WithinBars > 1 ? $"{sentence}, at some point in the last {c.WithinBars} bars" : sentence;
        }

        public static string Sentence(RuleFact f) => f.Fact switch
        {
            "no_8k_within" => $"No 8-K in the last {Days(f.Bars)}",
            "earnings_within" => $"Results within {Days(f.Bars)}",
            ScanRuleFormat.FirstDayAfterResults => f.Bars == 1 ? "The first trading day after results" : $"Results came out in the last {Days(f.Bars)}",
            ScanRuleFormat.InsiderBuyers => $"{f.Count} or more officers or directors bought in the last {Days(f.Bars)}",
            _ => $"No results within {Days(f.Bars)}",
        };

        public const string FirstDay = "Only on the first day all of this holds: a day after one it already held on doesn't count";

        public static string WeeklyAgrees(bool up) =>
            $"The weekly trend agrees: the last full week closed {(up ? "above" : "below")} its {ScanRuleFormat.WeeklyAverage}-week average, and that average {(up ? "rose" : "fell")}";

        /// <summary>The whole rule as the sentences a person reads, one a condition, in order</summary>
        public static List<string> Sentences(ScanRule rule)
        {
            var lines = new List<string>();
            if (rule.Regime?.SpyAboveSma is int days) lines.Add($"The market (SPY) is above its {days}-day average");
            Lines(rule.When, lines, "");
            if (rule.FirstDay) lines.Add(FirstDay);
            if (rule.WeeklyAgrees) lines.Add(WeeklyAgrees(rule.Up));
            return lines;
        }

        private static void Lines(RuleNode node, List<string> lines, string lead)
        {
            switch (node)
            {
                case RuleGroup { All: true } group:
                    foreach (var part in group.Nodes) Lines(part, lines, lead);
                    break;
                case RuleGroup group:
                    var any = new List<string>();
                    foreach (var part in group.Nodes) Lines(part, any, "");
                    lines.Add(lead + "Any of: " + string.Join("; or ", any));
                    break;
                case RuleCondition condition:
                    lines.Add(lead + (condition.Name ?? Sentence(condition)));
                    break;
                case RuleFact fact:
                    lines.Add(lead + (fact.Name ?? Sentence(fact)));
                    break;
            }
        }

        public static string Trigger(ScanRule rule) => rule.Trigger.Kind switch
        {
            "above_high" => $"Counts if it trades above that day's high within {Days(rule.Trigger.ValidBars)}",
            "below_low" => $"Counts if it trades below that day's low within {Days(rule.Trigger.ValidBars)}",
            _ => "Counts from the next day's open",
        };

        public static string Invalidation(ScanRule rule) => rule.Invalidation.Kind switch
        {
            "below_lowest_low" => (rule.Invalidation.Bars == 1 ? "Wrong under the firing bar's low" : $"Wrong under the lowest low of the last {rule.Invalidation.Bars} bars") + (rule.Invalidation.Atr > 0 ? $" less {Atr(rule.Invalidation.Atr)}" : ""),
            "above_highest_high" => (rule.Invalidation.Bars == 1 ? "Wrong over the firing bar's high" : $"Wrong over the highest high of the last {rule.Invalidation.Bars} bars") + (rule.Invalidation.Atr > 0 ? $" plus {Atr(rule.Invalidation.Atr)}" : ""),
            _ => $"Wrong {Atr(rule.Invalidation.Times)} {(rule.Up ? "under" : "over")} the entry",
        };

        /// <summary>Where the target is. Every page shows it under the word "Target", so it doesn't start with it.</summary>
        public static string Target(ScanRule rule) => rule.Target.Kind switch
        {
            "range_height" => $"The height of the last {rule.Target.Bars} bars' range {(rule.Up ? "above" : "below")} the entry",
            "next_level" => $"The nearest earlier {(rule.Up ? "high above" : "low below")} the entry",
            _ => $"{Atr(rule.Target.Times)} {(rule.Up ? "above" : "below")} the entry",
        };
    }
}
