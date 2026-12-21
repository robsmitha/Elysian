using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.Scanners
{
    /// <summary>The four options facts: every figure from code, on made-up closes and a made-up record</summary>
    public class OptionsFactRuleTests
    {
        private static readonly DateOnly Monday = ScanKit.Monday;

        // ---- The monthly expiry

        [Theory]
        [InlineData(2026, 12, 18)]
        [InlineData(2027, 1, 15)]
        [InlineData(2027, 2, 19)]
        [InlineData(2028, 4, 21)]
        // Juneteenth is the third Friday of June in 2026, and is observed on it in 2027: those months' options stop on the Thursday
        [InlineData(2026, 6, 18)]
        [InlineData(2027, 6, 17)]
        public void A_months_standard_options_stop_on_its_third_Friday_or_the_Thursday_when_that_is_a_holiday(int year, int month, int day)
        {
            Assert.Equal(new DateOnly(year, month, day), OptionsFacts.MonthlyExpiry(year, month));
        }

        [Fact]
        public void The_next_expiries_are_after_the_firing_day_which_has_closed_by_then()
        {
            Assert.Equal([new DateOnly(2026, 12, 18), new DateOnly(2027, 1, 15)], OptionsFacts.NextExpiries(Monday, 2));
            Assert.Equal([new DateOnly(2027, 1, 15), new DateOnly(2027, 2, 19)], OptionsFacts.NextExpiries(new DateOnly(2026, 12, 18), 2));
            Assert.Equal([new DateOnly(2027, 1, 15)], OptionsFacts.NextExpiries(new DateOnly(2026, 12, 31), 1));
        }

        // ---- The median

        [Fact]
        public void The_usual_time_is_a_median_not_a_mean()
        {
            Assert.Null(OptionsFacts.Median([]));
            Assert.Equal(3m, OptionsFacts.Median([3]));
            Assert.Equal(4m, OptionsFacts.Median([2, 30, 4]));
            Assert.Equal(3.5m, OptionsFacts.Median([5, 2]));
        }

        // ---- Volatility in its own range

        /// <summary>Closes that move by <paramref name="step"/> percent a day, up one day and down the next</summary>
        private static List<double> Swing(int days, double step, double from = 100)
        {
            var closes = new List<double> { from };
            for (var i = 0; i < days; i++) closes.Add(closes[^1] * (1 + (i % 2 == 0 ? step : -step) / 100));
            return closes;
        }

        [Fact]
        public void A_wild_month_after_a_quiet_year_ranks_at_the_top_and_a_quiet_month_after_a_wild_year_at_the_bottom()
        {
            var quietThenWild = Swing(300, 1);
            quietThenWild.AddRange(Swing(20, 3, quietThenWild[^1]).Skip(1));
            var top = OptionsFacts.Rank([.. quietThenWild])!;

            Assert.Equal((100, OptionsFacts.RankDays), (top.Percent, top.Days));
            Assert.True(top.Lowest < top.Now && top.Highest < top.Now);
            // The figure is the sample standard deviation of the last 20 daily changes, worked out here another way
            var last = quietThenWild.Skip(quietThenWild.Count - 21).ToList();
            var changes = Enumerable.Range(1, 20).Select(i => (last[i] / last[i - 1] - 1) * 100).ToList();
            var mean = changes.Average();
            Assert.Equal(Math.Sqrt(changes.Sum(c => Math.Pow(c - mean, 2)) / 19), top.Now, 9);

            var wildThenQuiet = Swing(300, 3);
            wildThenQuiet.AddRange(Swing(20, 1, wildThenQuiet[^1]).Skip(1));
            Assert.Equal(0, OptionsFacts.Rank([.. wildThenQuiet])!.Percent);
        }

        [Fact]
        public void A_day_is_ranked_against_the_days_before_it_only_and_not_at_all_with_too_few()
        {
            // 20 changes need 21 closes; 60 earlier days need 60 more
            Assert.Null(OptionsFacts.Rank([.. Swing(79, 1)]));
            var least = OptionsFacts.Rank([.. Swing(80, 1)])!;
            Assert.Equal(OptionsFacts.FewestRankDays, least.Days);

            // Adding a later day changes nothing about how an earlier day ranked
            var closes = Swing(200, 1);
            closes.AddRange(Swing(30, 2, closes[^1]).Skip(1));
            var then = OptionsFacts.Rank([.. closes.Take(215)])!;
            var later = closes.Append(closes[^1] * 1.2).ToArray();
            Assert.Equal(then, OptionsFacts.Rank([.. later.Take(215)]));
        }

        // ---- The lines

        private static IReadOnlyList<OptionsFact> Build(IReadOnlyCollection<int>? held = null, ExpectedMove? expected = null, bool noExpected = false,
            (string, string, DateOnly?)? results = null, double[]? close = null) =>
            OptionsFacts.Build(Monday, 82.40m, 85.23m, 1, 10,
                noExpected ? null : expected ?? new ExpectedMove(6.2m, 5.11m, "20-day volatility of daily changes (2.0%) over 10 days", 0.6m),
                held ?? [3, 8, 5], results, close ?? []);

        [Fact]
        public void The_four_facts_come_in_one_order_each_with_where_its_figures_are_from()
        {
            var facts = Build();

            Assert.Equal([OptionsFacts.ExpectedMove, OptionsFacts.TimeToTarget, OptionsFacts.Results, OptionsFacts.VolatilityRange], facts.Select(f => f.Kind));
            Assert.All(facts, f => Assert.False(string.IsNullOrWhiteSpace(f.Source)));
            Assert.Equal("One standard deviation of its recent moves over 10 market days is about 6.2% ($5.11). The target is $2.83 (3.4%) from the close of "
                + "the firing day: 0.6 times that move.", facts[0].Line);
            Assert.Equal("Saved daily bars: 20-day volatility of daily changes (2.0%) over 10 days", facts[0].Source);
            // 1 bar for the trigger and 10 for the horizon end on Dec 30: Christmas Day is no market day
            Assert.Equal("3 signals from this scanner have reached the target so far, in a median of 5 market days from entry: too few to call usual. "
                + "This signal's time runs out on Dec 30. The next standard monthly expiries are Dec 18 (4 market days after it fired) and Jan 15 (22).", facts[1].Line);
            Assert.Equal(OptionsWords.NoResultsDue, facts[2].Line);
            Assert.Equal($"Too few bars are saved to place its volatility in a range (0 earlier days of the 60 needed). {OptionsWords.NotImplied}", facts[3].Line);
        }

        [Fact]
        public void A_fact_that_cant_be_worked_out_says_so_instead_of_giving_a_figure()
        {
            Assert.Equal(OptionsWords.NoExpected, Build(noExpected: true)[0].Line);
            Assert.StartsWith(OptionsWords.NoneReached + " This signal's time runs out on Dec 30.", Build(held: [])[1].Line);
            Assert.StartsWith("1 signal from this scanner has reached the target so far, in a median of 1 market day from entry: too few to call usual.", Build(held: [1])[1].Line);
            // Ten is enough to drop the warning, and a median between two whole days keeps its half
            Assert.StartsWith("10 signals from this scanner have reached the target so far, in a median of 4.5 market days from entry. ",
                Build(held: [1, 2, 3, 4, 4, 5, 6, 7, 8, 9])[1].Line);
        }

        [Fact]
        public void Results_inside_the_window_are_the_line_saved_that_night_and_volatility_is_said_to_be_realised()
        {
            var closes = Swing(300, 1);
            closes.AddRange(Swing(20, 3, closes[^1]).Skip(1));
            var facts = Build(results: ("Results are due on Dec 22 before the open, inside this signal's window.", "Finnhub", new DateOnly(2026, 12, 22)), close: [.. closes]);

            Assert.Equal(("Results are due on Dec 22 before the open, inside this signal's window.", "Finnhub \u00b7 Dec 22"), (facts[2].Line, facts[2].Source));
            Assert.StartsWith("Its 20-day volatility on Dec 14 was 3.1% a day, higher than on 100% of the 252 market days before it (which ran from 1.0% to 3.0%).", facts[3].Line);
            Assert.EndsWith(OptionsWords.NotImplied, facts[3].Line);
            Assert.Contains("not implied volatility", facts[3].Line);
        }

        [Fact]
        public void The_fixed_text_names_six_ways_to_lose_and_no_contract_strategy_or_size()
        {
            Assert.Equal(["Time", "The move was already priced", "Volatility falls after news", "The strike", "Too late", "The spread"], OptionsWords.Ways.Select(w => w.Name));
            var all = string.Join(" ", OptionsWords.Ways.Select(w => w.Line).Concat([OptionsWords.About, OptionsWords.RecordIsThePrice, OptionsWords.CanLose, OptionsWords.NotImplied]));
            Assert.DoesNotMatch(@"(?i)\b(a call|a put|calls|puts|spread strategy|contracts?\b.*\bto\b|per trade|position size)", all);
        }
    }

    public class OptionsFactPageTests : ScanTestBase
    {
        [Fact]
        public async Task A_live_signals_page_carries_the_four_facts_and_the_fixed_text()
        {
            onRecord.OnRecord["ACME"] = new ContextFacts(Earnings: [new EarningsDate(new DateOnly(2026, 12, 22), EarningsHours.BeforeOpen, 1.00m, null)]);
            await TurnAsync(ScanKit.Oversold);
            await Scans().ScanAsync(Me, default);
            var signal = Assert.Single(Live()).Signal;

            var page = await Pages().SignalAsync(signal.SignalId, default);

            var options = page.Options!;
            Assert.Equal((OptionsWords.About, OptionsWords.CanLose, OptionsWords.RecordIsThePrice), (options.About, options.WaysTitle, options.RecordNote));
            Assert.Equal(6, options.Ways.Count);
            Assert.Equal([OptionsFacts.ExpectedMove, OptionsFacts.TimeToTarget, OptionsFacts.Results, OptionsFacts.VolatilityRange], options.Facts.Select(f => f.Kind));
            // The expected move is the one saved with the signal, and the results date is the row saved that night
            Assert.Contains($"is about {page.Expected!.Percent:0.#}% ({ScannerWords.Dollars(page.Expected.Dollars)})", options.Facts[0].Line);
            Assert.StartsWith(OptionsWords.NoneReached, options.Facts[1].Line);
            Assert.Equal(page.InWindow!.Single(c => c.Kind == ContextKinds.EarningsDate).Line, options.Facts[2].Line);
            Assert.StartsWith("Its 20-day volatility on Dec 14 was ", options.Facts[3].Line);
            // Reading a year of bars for the rank leaves the chart where it was
            var chartFrom = signal.FiredOn.AddDays(-ScannerPages.ChartBarsBefore * 3 / 2);
            Assert.InRange(page.Bars[0].Date, chartFrom, chartFrom.AddDays(4));
            Assert.True(bars["ACME"][0].Date < chartFrom.AddDays(-150));
        }

        [Fact]
        public async Task The_usual_time_counts_this_scanners_live_hits_and_nothing_else()
        {
            await TurnAsync(ScanKit.Oversold);
            await Scans().ScanAsync(Me, default);
            var id = Assert.Single(Live()).SignalId;
            var outcome = await host.Context.SignalOutcomes.SingleAsync(o => o.SignalId == id);
            outcome.State = OutcomeStates.Closed;
            outcome.Outcome = Outcomes.HitTarget;
            outcome.BarsHeld = 4;
            await host.Context.SaveChangesAsync();
            Assert.StartsWith("1 signal from this scanner has reached the target so far, in a median of 4 market days from entry: too few to call usual.",
                (await Pages().SignalAsync(id, default)).Options!.Facts[1].Line);

            // One that was invalidated took time too, but not time to the target
            outcome.Outcome = Outcomes.Invalidated;
            await host.Context.SaveChangesAsync();
            Assert.StartsWith(OptionsWords.NoneReached, (await Pages().SignalAsync(id, default)).Options!.Facts[1].Line);
        }

        [Fact]
        public async Task A_backtests_match_has_no_options_facts()
        {
            await TurnAsync(ScanKit.Oversold);
            await RunAsync();
            var match = Replayed()[0];

            Assert.Null((await Pages().SignalAsync(match.SignalId, default)).Options);
        }
    }
}
