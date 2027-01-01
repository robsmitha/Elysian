using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Elysian.Application.Features.Scanners.Engine
{
    // A scanner's rule (robsmitha.com docs/market-scanners-plan.md, "Custom scanners: the rule format"). A rule is
    // data: a JSON document read against the fixed lists below. There is no formula language, nothing in it is ever
    // run as code, and a key, indicator or operator that isn't on a list is refused. The ready-made scanners are
    // written in the same format and read by the same code.

    /// <param name="FirstDay">Only on the first day all of "when" holds: it didn't all hold on the bar before</param>
    /// <param name="WeeklyAgrees">Only when the last full week closed on the rule's side of its 30-week average, and that average moved the same way</param>
    public sealed record ScanRule(int Format, string Name, string Timeframe, string Direction, RuleFloor Floor, RuleRegime? Regime, RuleNode When,
        RuleTrigger Trigger, RuleLevel Invalidation, RuleLevel Target, int HorizonBars, bool FirstDay = false, bool WeeklyAgrees = false)
    {
        public bool Up => Direction == ScanRuleFormat.Up;
    }

    /// <summary>Stocks under these are skipped, so thin ones don't make noise</summary>
    public sealed record RuleFloor(double MinPrice, double MinDollarVolume);

    /// <param name="SpyAboveSma">Only fires while SPY closes above its average of this many days</param>
    public sealed record RuleRegime(int? SpyAboveSma);

    public abstract record RuleNode;

    /// <param name="All">True: every part must hold. False: any one of them.</param>
    public sealed record RuleGroup(bool All, IReadOnlyList<RuleNode> Nodes) : RuleNode;

    /// <param name="By">The percent of "within_percent", or the multiple of ATR of "within_atr"</param>
    /// <param name="WithinBars">1: today. More: true if it held on any of the last so many bars.</param>
    /// <param name="ForBars">1: today. More: true only if it held on every one of the last so many bars.</param>
    public sealed record RuleCondition(RuleOperand Left, string Op, RuleOperand Right, double By, int WithinBars, int ForBars, string? Name, string? Explain) : RuleNode;

    /// <param name="Bars">Market days, the firing day included; calendar days for insider_buyers</param>
    /// <param name="Count">insider_buyers only: how many different people at least</param>
    public sealed record RuleFact(string Fact, int Bars, string? Name, string? Explain, int Count = 0) : RuleNode;

    /// <summary>One side of a comparison: a plain number, or an indicator with its settings</summary>
    public sealed record RuleOperand(string? Ind, double Value, int N, int Fast, int Slow, int Signal, double K, int Smooth, int D, int Lookback, int AtrN,
        string Source, string Versus, int BarsAgo, double Times, double PlusAtr);

    public sealed record RuleTrigger(string Kind, int ValidBars);

    /// <param name="Atr">"minus_atr" or "plus_atr": how much further than the level found, in ATR</param>
    public sealed record RuleLevel(string Kind, int Bars, double Atr, double Times);

    public static class ScanRuleFormat
    {
        public const int Format = 1;
        public const string Up = "up";
        public const string Down = "down";
        public const string Day = "day";

        public const int MaxDepth = 3;
        public const int MaxConditions = 12;
        public const int MaxLookBack = 252;
        public const int MaxBytes = 16_000;

        /// <summary>The period of the ATR that sizes every level and every "plus_atr"</summary>
        public const int LevelAtr = 14;

        /// <summary>A turning point is a bar whose high (or low) no bar within this many on either side beats, looked for this many bars back</summary>
        public const int SwingSide = 5;
        public const int SwingWithin = 120;

        /// <summary>"Weekly agrees" is judged against the average of this many weekly closes</summary>
        public const int WeeklyAverage = 30;

        /// <summary>The sector funds a "sector_rank" is a place among</summary>
        public const int SectorFundCount = 11;

        public static readonly string[] Operators = [">", ">=", "<", "<=", "crosses_above", "crosses_below", "within_percent", "within_atr"];
        public static readonly string[] Facts = ["earnings_within", "no_earnings_within", "no_8k_within", "first_day_after_results", "insider_buyers"];

        /// <summary>A fact looks back this far at most</summary>
        public const int MostFactDays = 30;

        public const string InsiderBuyers = "insider_buyers";
        public const string FirstDayAfterResults = "first_day_after_results";
        public static readonly string[] Triggers = ["next_open", "above_high", "below_low"];
        public static readonly string[] Invalidations = ["below_lowest_low", "above_highest_high", "atr_from_entry"];
        public static readonly string[] Targets = ["atr_from_entry", "range_height", "next_level"];
        public static readonly string[] Sources = ["open", "high", "low", "close"];
        public static readonly string[] Comparisons = ["spy", "sector"];

        /// <param name="Settings">The named settings it takes; any other is refused</param>
        public sealed record Indicator(string Name, string[] Settings);

        public static readonly IReadOnlyDictionary<string, Indicator> IndicatorList = new[]
        {
            new Indicator("open", []), new Indicator("high", []), new Indicator("low", []), new Indicator("close", []), new Indicator("volume", []),
            new Indicator("sma", ["n"]), new Indicator("ema", ["n"]), new Indicator("rsi", ["n"]), new Indicator("atr", ["n"]), new Indicator("adx", ["n"]),
            new Indicator("macd", ["fast", "slow", "signal"]), new Indicator("macd_signal", ["fast", "slow", "signal"]),
            new Indicator("bb_upper", ["n", "k"]), new Indicator("bb_lower", ["n", "k"]), new Indicator("bb_width_rank", ["n", "k", "lookback"]),
            new Indicator("keltner_upper", ["n", "k", "atr_n"]), new Indicator("keltner_lower", ["n", "k", "atr_n"]),
            new Indicator("stoch_k", ["n", "smooth", "d"]), new Indicator("stoch_d", ["n", "smooth", "d"]),
            new Indicator("obv", []), new Indicator("volume_sma", ["n"]),
            new Indicator("highest", ["n", "source"]), new Indicator("lowest", ["n", "source"]),
            new Indicator("return", ["n"]), new Indicator("return_vs", ["n", "versus"]), new Indicator("range_position", []),
            new Indicator("sector_rank", ["n"]),
            new Indicator("hammer", []), new Indicator("bullish_engulfing", []), new Indicator("bearish_engulfing", []),
            new Indicator("support_atr", []), new Indicator("resistance_atr", []),
        }.ToDictionary(i => i.Name, StringComparer.Ordinal);

        private static readonly string[] TopKeys = ["format", "name", "timeframe", "direction", "floor", "regime", "when", "trigger", "invalidation", "target", "horizon_bars",
            "first_day", "weekly_agrees"];
        private static readonly string[] ConditionKeys = ["left", "op", "right", "percent", "atr", "within_bars", "for_bars", "name", "explain"];
        private static readonly string[] FactKeys = ["fact", "bars", "name", "explain", "count"];
        private static readonly string[] ShiftKeys = ["bars_ago", "times", "plus_atr"];

        /// <summary>
        /// Reads a rule. Either the rule comes back and <paramref name="errors"/> is empty, or it is null and each
        /// error says, in plain words, what to change.
        /// </summary>
        public static ScanRule? Parse(string? json, out List<string> errors)
        {
            errors = [];
            if (string.IsNullOrWhiteSpace(json))
            {
                errors.Add("The rule is empty.");
                return null;
            }
            if (Encoding.UTF8.GetByteCount(json) > MaxBytes)
            {
                errors.Add("The rule is too long.");
                return null;
            }

            JsonDocument document;
            try
            {
                document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 16 });
            }
            catch (JsonException)
            {
                errors.Add("The rule isn't valid JSON.");
                return null;
            }
            using (document)
            {
                var reader = new Reader(errors);
                var rule = reader.Rule(document.RootElement);
                return errors.Count == 0 ? rule : null;
            }
        }

        /// <summary>
        /// The rule as it is stored and fingerprinted: the same JSON with every object's keys in order and no spacing,
        /// so two rules that say the same thing are the same text
        /// </summary>
        public static string Canonical(string json)
        {
            using var document = JsonDocument.Parse(json);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                Sorted(document.RootElement, writer);
            }
            return Encoding.UTF8.GetString(stream.ToArray());
        }

        private static void Sorted(JsonElement element, Utf8JsonWriter writer)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    writer.WriteStartObject();
                    foreach (var property in element.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal))
                    {
                        writer.WritePropertyName(property.Name);
                        Sorted(property.Value, writer);
                    }
                    writer.WriteEndObject();
                    break;
                case JsonValueKind.Array:
                    writer.WriteStartArray();
                    foreach (var item in element.EnumerateArray()) Sorted(item, writer);
                    writer.WriteEndArray();
                    break;
                default:
                    element.WriteTo(writer);
                    break;
            }
        }

        public static string Hash(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

        /// <summary>
        /// How many bars a stock needs before this rule can be judged on it: the longest look-back in the rule, with
        /// room for the averages that take a while to settle, and never fewer than the levels' own ATR needs
        /// </summary>
        public static int BarsNeeded(ScanRule rule)
        {
            var most = Settle(LevelAtr);
            if (rule.Regime?.SpyAboveSma is int spy) most = Math.Max(most, spy);
            foreach (var condition in Conditions(rule.When).OfType<RuleCondition>())
            {
                var reach = Math.Max(condition.WithinBars, condition.ForBars) - 1 + (condition.Op.StartsWith("crosses", StringComparison.Ordinal) ? 1 : 0);
                most = Math.Max(most, Math.Max(Needs(condition.Left), Needs(condition.Right)) + reach);
            }
            if (rule.FirstDay) most++;
            // 30 full weeks and the one before them, with room for a part week at each end
            if (rule.WeeklyAgrees) most = Math.Max(most, (WeeklyAverage + 2) * 5);
            foreach (var level in new[] { rule.Invalidation, rule.Target }) most = Math.Max(most, level.Bars + 1);
            // The floor's 20-day dollar volume and the expected move's 20 daily changes
            return Math.Max(most, 21);
        }

        /// <summary>Wilder's smoothing starts from a plain average and takes about ten periods to forget where it started</summary>
        private static int Settle(int n) => Math.Min(n * 10, MaxLookBack);

        private static int Needs(RuleOperand o)
        {
            var own = o.Ind switch
            {
                null or "open" or "high" or "low" or "close" or "volume" or "range_position" => 1,
                "sma" or "volume_sma" or "highest" or "lowest" or "bb_upper" or "bb_lower" => o.N,
                "ema" => Math.Min(o.N * 3, Math.Max(o.N, MaxLookBack)),
                "rsi" or "atr" => Math.Max(Settle(o.N), o.N + 1),
                "adx" => Math.Max(Settle(o.N), o.N * 2),
                "macd" => o.Slow * 3,
                "macd_signal" => o.Slow * 3 + o.Signal,
                "bb_width_rank" => o.N + o.Lookback,
                "keltner_upper" or "keltner_lower" => Math.Max(o.N * 3, Settle(o.AtrN)),
                "stoch_k" => o.N + o.Smooth,
                "stoch_d" => o.N + o.Smooth + o.D,
                "obv" => 2,
                "return" or "return_vs" or "sector_rank" => o.N + 1,
                "bullish_engulfing" or "bearish_engulfing" => 2,
                "support_atr" or "resistance_atr" => Math.Max(Settle(LevelAtr), SwingWithin + SwingSide + 1),
                _ => 1,
            };
            if (o.PlusAtr != 0) own = Math.Max(own, Settle(LevelAtr));
            return own + o.BarsAgo;
        }

        public static IEnumerable<RuleNode> Conditions(RuleNode node) =>
            node is RuleGroup group ? group.Nodes.SelectMany(Conditions) : [node];

        public static bool UsesSector(ScanRule rule) =>
            Conditions(rule.When).OfType<RuleCondition>().Any(c => c.Left.Versus == "sector" && c.Left.Ind == "return_vs" || c.Right.Versus == "sector" && c.Right.Ind == "return_vs");

        /// <summary>It ranks a symbol among the sector funds, so it needs every fund's bars</summary>
        public static bool UsesFunds(ScanRule rule) =>
            Conditions(rule.When).OfType<RuleCondition>().Any(c => c.Left.Ind == "sector_rank" || c.Right.Ind == "sector_rank");

        public static bool UsesFacts(ScanRule rule) => Conditions(rule.When).OfType<RuleFact>().Any();

        /// <summary>Whether it asks about something not kept for past days: 8-Ks, or insiders' forms. Results dates are kept.</summary>
        public static bool CantReplay(ScanRule rule) => UsesFact(rule, "no_8k_within", InsiderBuyers);

        public static bool UsesFact(ScanRule rule, params string[] facts) => Conditions(rule.When).OfType<RuleFact>().Any(f => facts.Contains(f.Fact));

        private sealed class Reader(List<string> errors)
        {
            private int conditions;

            private void Add(string error)
            {
                if (errors.Count < 20 && !errors.Contains(error)) errors.Add(error);
            }

            private bool Keys(JsonElement element, string what, IEnumerable<string> allowed)
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    Add($"{what} must be an object.");
                    return false;
                }
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in element.EnumerateObject())
                {
                    if (!allowed.Contains(property.Name, StringComparer.Ordinal)) Add($"{what} has a setting that isn't known: \"{Short(property.Name)}\".");
                    if (!seen.Add(property.Name)) Add($"{what} has \"{Short(property.Name)}\" twice.");
                }
                return true;
            }

            private static string Short(string text) => text.Length <= 40 ? text : text[..40] + "...";

            private static bool Has(JsonElement element, string key, out JsonElement value) => element.TryGetProperty(key, out value);

            private string? Text(JsonElement element, string key, string what, IReadOnlyCollection<string>? oneOf = null, int maxLength = 80, bool required = true)
            {
                if (!Has(element, key, out var value))
                {
                    if (required) Add($"{what} needs \"{key}\".");
                    return null;
                }
                if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } text)
                {
                    Add($"{what}: \"{key}\" must be text.");
                    return null;
                }
                if (oneOf != null && !oneOf.Contains(text, StringComparer.Ordinal))
                {
                    Add($"{what}: \"{key}\" can't be \"{(text.Length > 40 ? text[..40] : text)}\". It is one of {string.Join(", ", oneOf)}.");
                    return null;
                }
                if (text.Length > maxLength || text.Any(char.IsControl))
                {
                    Add($"{what}: \"{key}\" is {maxLength} characters at most, on one line.");
                    return null;
                }
                return text.Trim();
            }

            private double Number(JsonElement element, string key, string what, double least, double most, double? fallback)
            {
                if (!Has(element, key, out var value))
                {
                    if (fallback == null) Add($"{what} needs \"{key}\".");
                    return fallback ?? least;
                }
                if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number))
                {
                    Add($"{what}: \"{key}\" must be a number.");
                    return fallback ?? least;
                }
                if (number < least || number > most)
                {
                    Add($"{what}: \"{key}\" is from {Plain(least)} to {Plain(most)}.");
                    return fallback ?? least;
                }
                return number;
            }

            private bool Flag(JsonElement element, string key, string what)
            {
                if (!Has(element, key, out var value)) return false;
                if (value.ValueKind is JsonValueKind.True or JsonValueKind.False) return value.GetBoolean();
                Add($"{what}: \"{key}\" must be true or false.");
                return false;
            }

            private int Whole(JsonElement element, string key, string what, int least, int most, int? fallback)
            {
                var number = Number(element, key, what, least, most, fallback);
                if (number != Math.Floor(number))
                {
                    Add($"{what}: \"{key}\" must be a whole number.");
                    return fallback ?? least;
                }
                return (int)number;
            }

            public ScanRule? Rule(JsonElement root)
            {
                if (!Keys(root, "The rule", TopKeys)) return null;
                var format = Whole(root, "format", "The rule", Format, Format, null);
                var name = Text(root, "name", "The rule") ?? "";
                if (name.Length == 0 && errors.Count == 0) Add("The rule needs a name.");
                Text(root, "timeframe", "The rule", [Day]);
                var direction = Text(root, "direction", "The rule", [Up, Down]) ?? Up;

                var floor = new RuleFloor(5, 5_000_000);
                if (Has(root, "floor", out var floorElement) && Keys(floorElement, "The floor", ["min_price", "min_dollar_volume"]))
                {
                    floor = new RuleFloor(Number(floorElement, "min_price", "The floor", 1, 100_000, 5),
                        Number(floorElement, "min_dollar_volume", "The floor", 100_000, 1e12, 5_000_000));
                }

                RuleRegime? regime = null;
                if (Has(root, "regime", out var regimeElement) && Keys(regimeElement, "The market condition", ["spy_above_sma"]))
                {
                    regime = new RuleRegime(Has(regimeElement, "spy_above_sma", out _) ? Whole(regimeElement, "spy_above_sma", "The market condition", 2, MaxLookBack, null) : null);
                }

                RuleNode when = new RuleGroup(true, []);
                if (!Has(root, "when", out var whenElement)) Add("The rule needs \"when\": the conditions that must hold.");
                else when = Node(whenElement, 1) ?? when;
                if (conditions == 0 && errors.Count == 0) Add("The rule needs at least one condition.");

                var up = direction == Up;
                var trigger = new RuleTrigger("next_open", 0);
                if (!Has(root, "trigger", out var triggerElement)) Add("The rule needs a \"trigger\".");
                else if (Keys(triggerElement, "The trigger", ["kind", "valid_bars"]))
                {
                    var kind = Text(triggerElement, "kind", "The trigger", Triggers) ?? "next_open";
                    if (kind == (up ? "below_low" : "above_high")) Add($"The trigger of a rule that points {direction} is next_open or {(up ? "above_high" : "below_low")}.");
                    if (kind == "next_open" && Has(triggerElement, "valid_bars", out _)) Add("The trigger: \"valid_bars\" goes with above_high or below_low only.");
                    trigger = new RuleTrigger(kind, kind == "next_open" ? 0 : Whole(triggerElement, "valid_bars", "The trigger", 1, 10, 3));
                }

                var invalidation = new RuleLevel("atr_from_entry", 0, 0, 2);
                if (!Has(root, "invalidation", out var invalidationElement)) Add("The rule needs an \"invalidation\": the price at which the setup is taken to be wrong.");
                else
                {
                    var kind = invalidationElement.ValueKind == JsonValueKind.Object ? Text(invalidationElement, "kind", "The invalidation", Invalidations) : null;
                    var far = up ? "minus_atr" : "plus_atr";
                    switch (kind)
                    {
                        case "atr_from_entry" when Keys(invalidationElement, "The invalidation", ["kind", "times"]):
                            invalidation = new RuleLevel(kind, 0, 0, Number(invalidationElement, "times", "The invalidation", 0.25, 10, null));
                            break;
                        case "below_lowest_low" or "above_highest_high" when Keys(invalidationElement, "The invalidation", ["kind", "bars", far]):
                            if (kind == (up ? "above_highest_high" : "below_lowest_low"))
                            {
                                Add($"The invalidation of a rule that points {direction} is {(up ? "below_lowest_low" : "above_highest_high")} or atr_from_entry.");
                            }
                            invalidation = new RuleLevel(kind, Whole(invalidationElement, "bars", "The invalidation", 1, 60, null),
                                Number(invalidationElement, far, "The invalidation", 0, 5, 0), 0);
                            break;
                        case null:
                            Keys(invalidationElement, "The invalidation", ["kind", "bars", "minus_atr", "plus_atr", "times"]);
                            break;
                    }
                }

                var target = new RuleLevel("atr_from_entry", 0, 0, 2);
                if (!Has(root, "target", out var targetElement)) Add("The rule needs a \"target\".");
                else
                {
                    var kind = targetElement.ValueKind == JsonValueKind.Object ? Text(targetElement, "kind", "The target", Targets) : null;
                    switch (kind)
                    {
                        case "atr_from_entry" when Keys(targetElement, "The target", ["kind", "times"]):
                            target = new RuleLevel(kind, 0, 0, Number(targetElement, "times", "The target", 0.25, 20, null));
                            break;
                        case "range_height" when Keys(targetElement, "The target", ["kind", "bars"]):
                            target = new RuleLevel(kind, Whole(targetElement, "bars", "The target", 5, MaxLookBack, null), 0, 0);
                            break;
                        case "next_level" when Keys(targetElement, "The target", ["kind"]):
                            target = new RuleLevel(kind, 0, 0, 0);
                            break;
                        case null:
                            Keys(targetElement, "The target", ["kind", "times", "bars"]);
                            break;
                    }
                }

                var horizon = Whole(root, "horizon_bars", "The rule", 1, 120, null);
                return new ScanRule(format, name, Day, direction, floor, regime, when, trigger, invalidation, target, horizon,
                    Flag(root, "first_day", "The rule"), Flag(root, "weekly_agrees", "The rule"));
            }

            private RuleNode? Node(JsonElement element, int depth)
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    Add("Each condition must be an object.");
                    return null;
                }
                var all = Has(element, "all", out var parts);
                if (all || Has(element, "any", out parts))
                {
                    Keys(element, "A group", [all ? "all" : "any"]);
                    if (depth > MaxDepth)
                    {
                        Add($"Groups can be nested {MaxDepth} deep at most.");
                        return null;
                    }
                    if (parts.ValueKind != JsonValueKind.Array || parts.GetArrayLength() == 0)
                    {
                        Add("A group needs a list of at least one condition.");
                        return null;
                    }
                    var nodes = new List<RuleNode>();
                    foreach (var part in parts.EnumerateArray())
                    {
                        if (Node(part, depth + 1) is { } node) nodes.Add(node);
                    }
                    return new RuleGroup(all, nodes);
                }

                if (++conditions > MaxConditions)
                {
                    Add($"A rule has {MaxConditions} conditions at most.");
                    return null;
                }
                if (Has(element, "fact", out _))
                {
                    Keys(element, "A fact", FactKeys);
                    var fact = Text(element, "fact", "A fact", Facts);
                    var count = 0;
                    if (fact == InsiderBuyers) count = Whole(element, "count", "A fact", 1, 20, 3);
                    else if (Has(element, "count", out _)) Add("A fact: only \"insider_buyers\" takes a \"count\".");
                    return new RuleFact(fact ?? Facts[0], Whole(element, "bars", "A fact", 1, MostFactDays, null), Text(element, "name", "A fact", required: false),
                        Text(element, "explain", "A fact", maxLength: 160, required: false), count);
                }

                Keys(element, "A condition", ConditionKeys);
                var op = Text(element, "op", "A condition", Operators) ?? ">";
                var left = Has(element, "left", out var leftElement) ? Operand(leftElement) : null;
                var right = Has(element, "right", out var rightElement) ? Operand(rightElement) : null;
                if (left == null || right == null)
                {
                    Add("A condition needs a \"left\", an \"op\" and a \"right\".");
                    return null;
                }
                if (left.Ind == null && right.Ind == null) Add("A condition compares at least one indicator: both sides are plain numbers.");

                double by = 0;
                if (op == "within_percent") by = Number(element, "percent", "A condition with within_percent", 0.1, 50, null);
                else if (Has(element, "percent", out _)) Add("A condition: \"percent\" goes with within_percent only.");
                if (op == "within_atr") by = Number(element, "atr", "A condition with within_atr", 0.05, 10, null);
                else if (Has(element, "atr", out _)) Add("A condition: \"atr\" goes with within_atr only.");

                var within = Whole(element, "within_bars", "A condition", 1, 60, 1);
                var every = Whole(element, "for_bars", "A condition", 1, 60, 1);
                if (within > 1 && every > 1) Add("A condition takes \"within_bars\" or \"for_bars\", not both.");
                return new RuleCondition(left, op, right, by, within, every,
                    Text(element, "name", "A condition", required: false), Text(element, "explain", "A condition", maxLength: 160, required: false));
            }

            private RuleOperand? Operand(JsonElement element)
            {
                if (element.ValueKind != JsonValueKind.Object)
                {
                    Add("Each side of a condition must be an object.");
                    return null;
                }
                if (Has(element, "value", out _))
                {
                    Keys(element, "A plain number", ["value"]);
                    return Blank(null) with { Value = Number(element, "value", "A plain number", -1e12, 1e12, null) };
                }

                var name = Text(element, "ind", "One side of a condition", [.. IndicatorList.Keys]);
                if (name == null) return null;
                var indicator = IndicatorList[name];
                var what = $"\"{name}\"";
                Keys(element, what, ["ind", .. indicator.Settings, .. ShiftKeys]);

                var o = Blank(name);
                bool Takes(string setting) => indicator.Settings.Contains(setting);
                if (Takes("n"))
                {
                    var (least, most, fallback) = NLimits(name);
                    o = o with { N = Whole(element, "n", what, least, most, fallback) };
                }
                if (Takes("fast"))
                {
                    o = o with { Fast = Whole(element, "fast", what, 2, 100, 12), Slow = Whole(element, "slow", what, 3, 84, 26), Signal = Whole(element, "signal", what, 2, 50, 9) };
                    if (o.Fast >= o.Slow) Add($"{what}: \"fast\" must be under \"slow\".");
                }
                if (Takes("k")) o = o with { K = Number(element, "k", what, 0.5, 4, name.StartsWith("keltner", StringComparison.Ordinal) ? 1.5 : 2) };
                if (Takes("lookback")) o = o with { Lookback = Whole(element, "lookback", what, 20, MaxLookBack - 100, 120) };
                if (Takes("atr_n")) o = o with { AtrN = Whole(element, "atr_n", what, 2, 25, 10) };
                if (Takes("smooth")) o = o with { Smooth = Whole(element, "smooth", what, 1, 10, 3), D = Whole(element, "d", what, 1, 10, 3) };
                if (Takes("source")) o = o with { Source = Text(element, "source", what, Sources, required: false) ?? (name == "lowest" ? "low" : "high") };
                if (Takes("versus")) o = o with { Versus = Text(element, "versus", what, Comparisons) ?? "spy" };
                return o with
                {
                    BarsAgo = Whole(element, "bars_ago", what, 0, 60, 0),
                    Times = Number(element, "times", what, 0.1, 10, 1),
                    PlusAtr = Number(element, "plus_atr", what, -10, 10, 0),
                };
            }

            private static RuleOperand Blank(string? ind) => new(ind, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, "", "", 0, 1, 0);
        }

        /// <summary>An indicator's look-back: the least, the most, and what is used when none is given (null: one has to be given)</summary>
        public static (int Least, int Most, int? Fallback) NLimits(string indicator) => indicator switch
        {
            "rsi" or "atr" => (2, 100, indicator == "atr" ? 14 : null),
            "adx" => (2, 50, 14),
            "bb_upper" or "bb_lower" or "bb_width_rank" or "keltner_upper" or "keltner_lower" => (5, 100, 20),
            "stoch_k" or "stoch_d" => (2, 100, 14),
            "volume_sma" => (2, MaxLookBack, 50),
            "return" or "return_vs" => (1, MaxLookBack, null),
            _ => (2, MaxLookBack, null),
        };

        public static string Plain(double value) => value.ToString(Math.Abs(value) >= 1000 ? "#,0.##" : "0.####", CultureInfo.InvariantCulture);
    }
}
