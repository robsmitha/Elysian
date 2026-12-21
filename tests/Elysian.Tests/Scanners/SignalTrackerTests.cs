using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Domain.Data;

namespace Elysian.Tests.Scanners
{
    /// <summary>
    /// How a signal's outcome is worked out from the bars after it (robsmitha.com docs/market-scanners-plan.md, Part 5,
    /// "The awkward cases, decided now"). The signals here fired on Monday Dec 14, 2026 with the close at $100.
    /// </summary>
    public class SignalTrackerTests
    {
        private static readonly DateOnly Fired = ScanKit.Monday;

        /// <summary>Up from the next open: wrong at $95, target $110, 5 market days</summary>
        private static TrackedSignal NextOpen(int horizon = 5) => new(true, Fired, "next_open", null, 1, 95m, 110m, horizon);

        /// <summary>Up once $101 trades, within 3 market days</summary>
        private static TrackedSignal AtTrigger(int horizon = 5) => new(true, Fired, "above_high", 101m, 3, 95m, 110m, horizon);

        /// <summary>Down from the next open: wrong at $105, target $90</summary>
        private static TrackedSignal Down() => new(false, Fired, "next_open", null, 1, 105m, 90m, 5);

        private static readonly (decimal Open, decimal High, decimal Low, decimal Close)? Quiet = (100.5m, 102m, 100m, 101m);

        /// <summary>The last day each outcome was moved to: an unsettled one keeps its own "last day" on the day it couldn't read</summary>
        private readonly Dictionary<SignalOutcome, DateOnly> reached = [];

        /// <summary>Moves a new outcome through one market day for each bar given; null is a day with no bar</summary>
        private SignalOutcome After(TrackedSignal signal, params (decimal Open, decimal High, decimal Low, decimal Close)?[] bars)
        {
            var outcome = new SignalOutcome { State = OutcomeStates.Waiting, LastDay = signal.FiredOn };
            reached[outcome] = signal.FiredOn;
            return Then(signal, outcome, bars);
        }

        private SignalOutcome Then(TrackedSignal signal, SignalOutcome outcome, params (decimal Open, decimal High, decimal Low, decimal Close)?[] bars)
        {
            var day = reached[outcome];
            foreach (var bar in bars)
            {
                day = MarketCalendar.NextMarketDay(day);
                SignalTracker.Advance(signal, outcome, day, bar is { } b ? new PriceBar(day, b.Open, b.High, b.Low, b.Close, 1_000_000m) : null);
            }
            reached[outcome] = day;
            return outcome;
        }

        // ---- Entry

        [Fact]
        public void Entry_is_the_next_bar_s_open_never_the_firing_bar_s_close()
        {
            var outcome = After(NextOpen(), Quiet);

            Assert.Equal(OutcomeStates.Open, outcome.State);
            Assert.Equal(new DateOnly(2026, 12, 15), outcome.EntryDate);
            Assert.Equal(100.5m, outcome.EntryPrice);
            Assert.True(outcome.EnteredAtOpen);
            Assert.Null(outcome.Outcome);
        }

        [Fact]
        public void A_trigger_is_entered_at_its_level_when_the_price_trades_through_it()
        {
            var outcome = After(AtTrigger(), (100m, 102m, 99.5m, 101.5m));

            Assert.Equal(OutcomeStates.Open, outcome.State);
            Assert.Equal(101m, outcome.EntryPrice);
            Assert.False(outcome.EnteredAtOpen);
        }

        [Fact]
        public void A_bar_that_opens_beyond_the_trigger_is_entered_at_its_open()
        {
            var outcome = After(AtTrigger(), (103m, 104m, 102.5m, 103.5m));

            Assert.Equal(103m, outcome.EntryPrice);
            Assert.True(outcome.EnteredAtOpen);
        }

        [Fact]
        public void A_trigger_that_doesn_t_trade_within_its_valid_bars_never_triggered()
        {
            (decimal, decimal, decimal, decimal)? under = (99m, 100.9m, 98m, 100m);

            var waiting = After(AtTrigger(), under, under);
            Assert.Equal(OutcomeStates.Waiting, waiting.State);

            var outcome = After(AtTrigger(), under, under, under);
            Assert.Equal(OutcomeStates.Closed, outcome.State);
            Assert.Equal(Outcomes.NeverTriggered, outcome.Outcome);
            Assert.Equal(SignalTracker.NotTraded, outcome.Note);
            Assert.Null(outcome.EntryPrice);
            Assert.Null(outcome.ResultPercent);
            Assert.True(outcome.Complete);
            // Its own column: never part of a hit rate
            Assert.False(Outcomes.Counts(outcome.Outcome));
        }

        [Theory]
        [InlineData(111, SignalTracker.OpenedBeyondTarget)]
        [InlineData(94, SignalTracker.OpenedBeyondInvalidation)]
        public void A_signal_whose_entry_bar_opens_past_a_level_never_was_the_setup_it_described(int open, string note)
        {
            var outcome = After(NextOpen(), (open, open + 1, open - 1, open));

            Assert.Equal(Outcomes.NeverTriggered, outcome.Outcome);
            Assert.Equal(note, outcome.Note);
            Assert.Null(outcome.EntryPrice);
        }

        // ---- Exits

        [Fact]
        public void A_high_that_reaches_the_target_is_a_hit_at_the_target()
        {
            var outcome = After(NextOpen(), Quiet, (101m, 111m, 100.5m, 110.5m));

            Assert.Equal(OutcomeStates.Closed, outcome.State);
            Assert.Equal(Outcomes.HitTarget, outcome.Outcome);
            Assert.Equal(new DateOnly(2026, 12, 16), outcome.ExitDate);
            Assert.Equal(110m, outcome.ExitPrice);
            Assert.Equal(2, outcome.BarsHeld);
            Assert.Equal(9.45m, outcome.ResultPercent);
            // The target was 9.5 away and the invalidation 5.5: 1.73 times the risk
            Assert.Equal(1.73m, outcome.ResultR);
            Assert.Null(outcome.Note);
        }

        [Fact]
        public void A_low_that_reaches_the_invalidation_is_a_miss_of_exactly_the_risk()
        {
            var outcome = After(NextOpen(), Quiet, (101m, 101.5m, 94m, 96m));

            Assert.Equal(Outcomes.Invalidated, outcome.Outcome);
            Assert.Equal(95m, outcome.ExitPrice);
            Assert.Equal(-5.47m, outcome.ResultPercent);
            Assert.Equal(-1m, outcome.ResultR);
        }

        [Fact]
        public void A_gap_under_the_invalidation_costs_what_the_open_cost_not_what_the_level_implied()
        {
            var outcome = After(NextOpen(), Quiet, (93m, 94m, 92m, 93.5m));

            Assert.Equal(Outcomes.Invalidated, outcome.Outcome);
            Assert.Equal(93m, outcome.ExitPrice);
            Assert.Equal(-1.36m, outcome.ResultR);
            Assert.Equal(SignalTracker.GappedThrough, outcome.Note);
        }

        [Fact]
        public void A_gap_over_the_target_gains_what_the_open_gave()
        {
            var outcome = After(NextOpen(), Quiet, (112m, 113m, 111m, 112.5m));

            Assert.Equal(Outcomes.HitTarget, outcome.Outcome);
            Assert.Equal(112m, outcome.ExitPrice);
            Assert.Equal(SignalTracker.GappedThrough, outcome.Note);
        }

        [Fact]
        public void A_signal_entered_at_the_open_can_be_invalidated_the_same_day()
        {
            var outcome = After(NextOpen(), (100.5m, 101m, 94m, 95.5m));

            Assert.Equal(Outcomes.Invalidated, outcome.Outcome);
            Assert.Equal(new DateOnly(2026, 12, 15), outcome.ExitDate);
            Assert.Equal(1, outcome.BarsHeld);
        }

        [Fact]
        public void A_trigger_and_the_target_in_one_bar_is_a_hit_because_the_trigger_is_on_the_way()
        {
            var outcome = After(AtTrigger(), (100m, 111m, 99.5m, 110m));

            Assert.Equal(Outcomes.HitTarget, outcome.Outcome);
            Assert.Equal(101m, outcome.EntryPrice);
            Assert.Equal(110m, outcome.ExitPrice);
        }

        [Fact]
        public void A_down_signal_is_the_mirror_image()
        {
            var outcome = After(Down(), (99.5m, 100m, 98m, 99m), (99m, 99.5m, 89m, 90.5m));

            Assert.Equal(Outcomes.HitTarget, outcome.Outcome);
            Assert.Equal(99.5m, outcome.EntryPrice);
            Assert.Equal(90m, outcome.ExitPrice);
            Assert.Equal(9.55m, outcome.ResultPercent);
            Assert.Equal(1.73m, outcome.ResultR);

            var wrong = After(Down(), (99.5m, 100m, 98m, 99m), (99m, 106m, 98.5m, 105.5m));
            Assert.Equal(Outcomes.Invalidated, wrong.Outcome);
            Assert.Equal(105m, wrong.ExitPrice);
            Assert.Equal(-1m, wrong.ResultR);
        }

        // ---- A bar that can't say which came first

        [Fact]
        public void A_bar_that_touches_both_levels_is_never_a_hit_on_a_guess()
        {
            var signal = NextOpen(horizon: 10);
            var outcome = After(signal, Quiet, (101m, 111m, 94m, 100m));

            Assert.Equal(OutcomeStates.Unsettled, outcome.State);
            Assert.Equal(new DateOnly(2026, 12, 16), outcome.UnsettledOn);
            Assert.Null(outcome.Outcome);
            Assert.Null(outcome.ExitPrice);

            // Two market days on, still waiting for something to settle it
            Then(signal, outcome, Quiet, Quiet);
            Assert.Equal(OutcomeStates.Unsettled, outcome.State);

            // The third: invalidated, on the day it happened, and it says why
            Then(signal, outcome, Quiet);
            Assert.Equal(OutcomeStates.Closed, outcome.State);
            Assert.Equal(Outcomes.Invalidated, outcome.Outcome);
            Assert.Equal(SignalTracker.BothTouched, outcome.Note);
            Assert.Equal(new DateOnly(2026, 12, 16), outcome.ExitDate);
            Assert.Equal(95m, outcome.ExitPrice);
            Assert.Equal(-1m, outcome.ResultR);
        }

        [Fact]
        public void An_entry_bar_whose_low_reached_the_invalidation_can_t_say_which_came_first_either()
        {
            // $101 traded and so did $94: the low may have come before the entry or after it
            var outcome = After(AtTrigger(), (100m, 102m, 94m, 96m));

            Assert.Equal(OutcomeStates.Unsettled, outcome.State);
            Assert.Equal(101m, outcome.EntryPrice);
            Assert.Null(outcome.Outcome);
        }

        // ---- Time

        [Fact]
        public void Neither_level_within_the_horizon_expires_at_the_last_close_up_or_down()
        {
            var up = After(NextOpen(), Quiet, Quiet, Quiet, Quiet, (101m, 104m, 100m, 103.5m));
            Assert.Equal(Outcomes.Expired, up.Outcome);
            // Entered Tuesday; the fifth market day held is the next Monday
            Assert.Equal(new DateOnly(2026, 12, 21), up.ExitDate);
            Assert.Equal(5, up.BarsHeld);
            Assert.Equal(103.5m, up.ExitPrice);
            Assert.Equal(2.99m, up.ResultPercent);
            Assert.True(up.Complete);
            Assert.Equal(103.5m, up.HorizonClose);

            var down = After(NextOpen(), Quiet, Quiet, Quiet, Quiet, (101m, 101.5m, 96m, 97m));
            Assert.Equal(Outcomes.Expired, down.Outcome);
            Assert.Equal(-3.48m, down.ResultPercent);
            Assert.True(Outcomes.Counts(down.Outcome));

            var stillOpen = After(NextOpen(), Quiet, Quiet, Quiet, Quiet);
            Assert.Equal(OutcomeStates.Open, stillOpen.State);
        }

        [Fact]
        public void The_horizon_counts_market_days_so_a_holiday_and_a_weekend_don_t_use_it_up()
        {
            // Fired Tuesday Dec 22. Entered Wednesday; Thursday; Christmas Day and the weekend; the third market day is Monday Dec 28.
            var signal = new TrackedSignal(true, new DateOnly(2026, 12, 22), "next_open", null, 1, 95m, 110m, 3);
            var outcome = After(signal, Quiet, Quiet);
            Assert.Equal(OutcomeStates.Open, outcome.State);
            Assert.Equal(new DateOnly(2026, 12, 24), outcome.LastDay);

            Then(signal, outcome, Quiet);
            Assert.Equal(Outcomes.Expired, outcome.Outcome);
            Assert.Equal(new DateOnly(2026, 12, 28), outcome.ExitDate);
            Assert.Equal(3, outcome.BarsHeld);
        }

        [Fact]
        public void A_day_with_no_bar_counts_toward_the_horizon_and_nothing_is_judged_on_it()
        {
            var outcome = After(NextOpen(), Quiet, null, Quiet, null, null);

            Assert.Equal(Outcomes.Expired, outcome.Outcome);
            Assert.Equal(new DateOnly(2026, 12, 21), outcome.ExitDate);
            // The last close there was
            Assert.Equal(101m, outcome.ExitPrice);
        }

        [Fact]
        public void A_stock_with_no_bars_for_five_market_days_is_no_data_in_its_own_column()
        {
            var signal = NextOpen(horizon: 20);
            var four = After(signal, Quiet, null, null, null, null);
            Assert.Equal(OutcomeStates.Open, four.State);

            var outcome = Then(signal, four, [null]);
            Assert.Equal(OutcomeStates.Closed, outcome.State);
            Assert.Equal(Outcomes.NoData, outcome.Outcome);
            Assert.Equal(SignalTracker.NoBars, outcome.Note);
            Assert.True(outcome.Complete);
            Assert.False(Outcomes.Counts(outcome.Outcome));

            // A bar in between starts the count again
            var broken = After(signal, Quiet, null, null, null, null, Quiet, null, null, null, null);
            Assert.Equal(OutcomeStates.Open, broken.State);
        }

        // ---- What is kept, and what never changes

        [Fact]
        public void The_best_and_worst_prices_and_the_horizon_s_close_are_kept_whatever_the_exit()
        {
            var signal = NextOpen();
            var outcome = After(signal, Quiet, (101m, 111m, 100.5m, 110.5m));
            Assert.Equal(Outcomes.HitTarget, outcome.Outcome);
            Assert.False(outcome.Complete);
            Assert.Equal(111m, outcome.HighSince);
            Assert.Equal(100m, outcome.LowSince);

            // It went on to $118 and fell back to $97 before the horizon ended: the exit doesn't move, the record of the window does
            Then(signal, outcome, (110m, 118m, 109m, 117m), (117m, 117.5m, 97m, 98m));
            Assert.False(outcome.Complete);
            Then(signal, outcome, (98m, 99m, 97.5m, 98.5m));

            Assert.True(outcome.Complete);
            Assert.Equal(Outcomes.HitTarget, outcome.Outcome);
            Assert.Equal(110m, outcome.ExitPrice);
            Assert.Equal(new DateOnly(2026, 12, 16), outcome.ExitDate);
            Assert.Equal(9.45m, outcome.ResultPercent);
            Assert.Equal(118m, outcome.HighSince);
            Assert.Equal(97m, outcome.LowSince);
            Assert.Equal(98.5m, outcome.HorizonClose);
        }

        [Fact]
        public void Running_a_day_twice_changes_nothing()
        {
            var signal = NextOpen();
            var outcome = After(signal, Quiet, (101m, 104m, 100.5m, 103m));
            var before = System.Text.Json.JsonSerializer.Serialize(outcome);

            // The same day again, with a bar that would have hit the target, and an earlier day again
            SignalTracker.Advance(signal, outcome, outcome.LastDay, new PriceBar(outcome.LastDay, 101m, 120m, 100m, 119m, 1m));
            SignalTracker.Advance(signal, outcome, new DateOnly(2026, 12, 15), new PriceBar(new DateOnly(2026, 12, 15), 90m, 91m, 80m, 85m, 1m));

            Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(outcome));
        }

        [Fact]
        public void Nothing_moves_an_outcome_once_it_is_complete()
        {
            var signal = NextOpen();
            var outcome = After(signal, Quiet, Quiet, Quiet, Quiet, Quiet);
            Assert.True(outcome.Complete);
            var before = System.Text.Json.JsonSerializer.Serialize(outcome);

            Then(signal, outcome, (101m, 150m, 50m, 120m), (120m, 200m, 10m, 15m));

            Assert.Equal(before, System.Text.Json.JsonSerializer.Serialize(outcome));
        }
    }
}
