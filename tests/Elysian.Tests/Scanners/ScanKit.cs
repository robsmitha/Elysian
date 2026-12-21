using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners.Engine;

namespace Elysian.Tests.Scanners
{
    /// <summary>
    /// Made-up bars for made-up stocks (ACME, OTHR): a seeded walk, or a shape built bar by bar. Nothing here is market
    /// data, and the same call always gives the same bars.
    /// </summary>
    public static class ScanKit
    {
        /// <summary>A Monday, with a whole week of market days after it</summary>
        public static readonly DateOnly Monday = new(2026, 12, 14);

        /// <summary>The last <paramref name="count"/> market days up to and including <paramref name="last"/>, oldest first</summary>
        public static List<DateOnly> MarketDays(DateOnly last, int count)
        {
            var days = new List<DateOnly>();
            for (var day = last; days.Count < count; day = day.AddDays(-1))
            {
                if (MarketCalendar.IsMarketDay(day)) days.Add(day);
            }
            days.Reverse();
            return days;
        }

        public static PriceBar Bar(DateOnly day, decimal open, decimal high, decimal low, decimal close, decimal volume = 2_000_000m) =>
            new(day, open, high, low, close, volume);

        /// <summary>A walk with a drift: each close moves by the drift and a random swing, with a range around it and a volume that varies</summary>
        public static List<PriceBar> Walk(int count, DateOnly last, int seed, double start = 50, double drift = 0.0005, double swing = 0.012)
        {
            var random = new Random(seed);
            var days = MarketDays(last, count);
            var bars = new List<PriceBar>(count);
            var close = start;
            foreach (var day in days)
            {
                var before = close;
                var move = drift + swing * (random.NextDouble() + random.NextDouble() + random.NextDouble() - 1.5);
                close = Math.Max(1, before * (1 + move));
                var open = before * (1 + swing * 0.3 * (random.NextDouble() - 0.5));
                var high = Math.Max(open, close) * (1 + swing * 0.5 * random.NextDouble());
                var low = Math.Min(open, close) * (1 - swing * 0.5 * random.NextDouble());
                var volume = 2_000_000 * (0.6 + 0.8 * random.NextDouble()) * (random.Next(40) == 0 ? 4 : 1);
                bars.Add(new PriceBar(day, Cents(open), Cents(high), Cents(low), Cents(close), Math.Round((decimal)volume)));
            }
            return bars;
        }

        /// <summary>A steady climb: each close a fixed step above the last, in a narrow range, on even volume</summary>
        public static List<PriceBar> Climb(int count, DateOnly last, double start = 50, double step = 0.002, double range = 0.004, decimal volume = 2_000_000m)
        {
            var bars = new List<PriceBar>(count);
            var close = start;
            foreach (var day in MarketDays(last, count))
            {
                var open = close;
                close *= 1 + step;
                bars.Add(new PriceBar(day, Cents(open), Cents(Math.Max(open, close) * (1 + range / 2)), Cents(Math.Min(open, close) * (1 - range / 2)), Cents(close), volume));
            }
            return bars;
        }

        /// <summary>The same bars with one more: a day whose close is <paramref name="change"/> from the last, opening at the last close</summary>
        public static List<PriceBar> Then(this List<PriceBar> bars, double change, decimal? volume = null, double range = 0.004)
        {
            var last = bars[^1];
            var open = (double)last.Close;
            var close = open * (1 + change);
            bars.Add(new PriceBar(MarketCalendar.NextMarketDay(last.Date), Cents(open), Cents(Math.Max(open, close) * (1 + range / 2)),
                Cents(Math.Min(open, close) * (1 - range / 2)), Cents(close), volume ?? last.Volume));
            return bars;
        }

        public static decimal Cents(double value) => Math.Round((decimal)value, 2, MidpointRounding.AwayFromZero);

        public static ScanRule Rule(string key)
        {
            var rule = ScanRuleFormat.Parse(ReadyMadeScanners.Find(key)!.RuleJson, out var errors);
            Assert.True(rule != null, string.Join(" ", errors));
            return rule!;
        }

        public const string Pullback = "uptrend-pullback";
        public const string Oversold = "oversold-in-uptrend";
        public const string NewHigh = "new-high-volume";
        public const string UnusualVolume = "unusual-volume";
        public const string TrendBreak = "trend-break";

        /// <summary>260 days of steady climb, then two sharp falls that leave it above its 200-day average: "Oversold in an uptrend" holds on the last day</summary>
        public static List<PriceBar> OversoldOn(DateOnly day) =>
            Climb(260, MarketCalendar.PreviousMarketDay(MarketCalendar.PreviousMarketDay(day))).Then(-0.03).Then(-0.03);
    }
}
