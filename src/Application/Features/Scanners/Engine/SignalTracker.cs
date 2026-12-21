using Elysian.Application.Features.Investments;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.Scanners.Engine
{
    /// <summary>What a signal offered when it fired: the levels an outcome is judged against, in the prices of the firing day</summary>
    public sealed record TrackedSignal(bool Up, DateOnly FiredOn, string TriggerKind, decimal? Trigger, int ValidBars, decimal Invalidation, decimal Target,
        int HorizonBars);

    public static class OutcomeStates
    {
        /// <summary>Fired, not yet entered: waiting for the next open, or for price to trade through the trigger</summary>
        public const string Waiting = "waiting";
        public const string Open = "open";

        /// <summary>A bar touched both levels and nothing says which came first</summary>
        public const string Unsettled = "unsettled";
        public const string Closed = "closed";
    }

    public static class Outcomes
    {
        public const string NeverTriggered = "never_triggered";
        public const string HitTarget = "hit_target";
        public const string Invalidated = "invalidated";
        public const string Expired = "expired";
        public const string NoData = "no_data";

        public static readonly string[] All = [NeverTriggered, HitTarget, Invalidated, Expired, NoData];

        /// <summary>The ones a hit rate is worked out over: the signal was entered and has an exit</summary>
        public static bool Counts(string? outcome) => outcome is HitTarget or Invalidated or Expired;
    }

    /// <summary>
    /// Moves a signal's outcome forward one market day at a time (robsmitha.com docs/market-scanners-plan.md, Part 5).
    /// Worked out from bars alone, so running it twice over the same days changes nothing. The rules that keep the
    /// record honest are all here:
    /// - Entry is never the firing bar. It is the next bar's open, or the trigger level, or the open of a bar that
    ///   opened beyond the trigger.
    /// - A bar that opens beyond a level is filled at its open, not at the level.
    /// - A bar that touches both levels is never counted as a hit on a guess: it waits (for minute bars, when they
    ///   are wired in) and after 3 market days counts as invalidated, marked "both touched".
    /// - A signal whose entry bar opens beyond its target or its invalidation never was the setup it described, and
    ///   is "never triggered", in its own column.
    /// </summary>
    public static class SignalTracker
    {
        public const int NoDataAfterDays = 5;
        public const int SettleWithinDays = 3;

        public const string GappedThrough = "opened beyond the level, so filled at the open";
        public const string BothTouched = "both touched";
        public const string OpenedBeyondTarget = "opened beyond the target";
        public const string OpenedBeyondInvalidation = "opened beyond the invalidation";
        public const string NotTraded = "the trigger price didn't trade";
        public const string NoBars = "no bars for 5 market days";

        /// <param name="day">The market day after <see cref="SignalOutcome.LastDay"/></param>
        /// <param name="bar">The stock's bar that day in the prices of the firing day, or null when it has none</param>
        public static void Advance(TrackedSignal signal, SignalOutcome p, DateOnly day, PriceBar? bar)
        {
            if (p.Complete || day <= p.LastDay) return;

            if (p.State == OutcomeStates.Unsettled)
            {
                // Waits on the day that couldn't be read, and the last day looked at stays that day: if it is settled
                // as "neither", the days after it are judged then. Not settled in 3 market days, it is invalidated.
                if (bar is PriceBar later) p.LastClose = later.Close;
                if (MarketCalendar.MarketDaysBetween(p.UnsettledOn!.Value, day) >= SettleWithinDays)
                {
                    p.LastDay = day;
                    Exit(signal, p, Outcomes.Invalidated, p.UnsettledOn.Value, signal.Invalidation, BothTouched);
                    Finish(signal, p, day, bar);
                }
                return;
            }
            p.LastDay = day;

            if (bar is not PriceBar b)
            {
                p.MissingDays++;
                if (p.State != OutcomeStates.Closed && p.MissingDays >= NoDataAfterDays)
                {
                    p.State = OutcomeStates.Closed;
                    p.Outcome = Outcomes.NoData;
                    p.Note = NoBars;
                    p.Complete = true;
                    return;
                }
                // The day still counts toward the horizon and the trigger's life; nothing is judged on it
                if (p.State == OutcomeStates.Waiting && signal.Trigger != null && DaysSinceFired(signal, day) >= signal.ValidBars) Never(p, NotTraded);
                else if (p.State == OutcomeStates.Open && Held(p, day) >= signal.HorizonBars && p.LastClose is decimal last) Exit(signal, p, Outcomes.Expired, day, last, null);
                Finish(signal, p, day, null);
                return;
            }
            p.MissingDays = 0;
            p.LastClose = b.Close;

            if (p.State == OutcomeStates.Closed)
            {
                Finish(signal, p, day, b);
                return;
            }

            var side = signal.Up ? 1 : -1;
            var enteredToday = false;
            if (p.State == OutcomeStates.Waiting)
            {
                decimal entry;
                if (signal.Trigger is not decimal trigger)
                {
                    entry = b.Open;
                    p.EnteredAtOpen = true;
                }
                else if (side * (b.Open - trigger) >= 0)
                {
                    entry = b.Open;
                    p.EnteredAtOpen = true;
                }
                else if (side * ((signal.Up ? b.High : b.Low) - trigger) >= 0)
                {
                    entry = trigger;
                    p.EnteredAtOpen = false;
                }
                else
                {
                    if (DaysSinceFired(signal, day) >= signal.ValidBars) Never(p, NotTraded);
                    return;
                }

                // An open already past a level: the setup between the two levels never existed
                if (p.EnteredAtOpen && side * (entry - signal.Target) >= 0)
                {
                    Never(p, OpenedBeyondTarget);
                    return;
                }
                if (p.EnteredAtOpen && side * (entry - signal.Invalidation) <= 0)
                {
                    Never(p, OpenedBeyondInvalidation);
                    return;
                }
                p.State = OutcomeStates.Open;
                p.EntryDate = day;
                p.EntryPrice = entry;
                enteredToday = true;
            }

            var (favourable, adverse) = signal.Up ? (b.High, b.Low) : (b.Low, b.High);
            var reachedTarget = side * (favourable - signal.Target) >= 0;
            var reachedInvalidation = side * (adverse - signal.Invalidation) <= 0;

            // From the entry on. On a bar entered part-way through, the adverse end may have come before the entry.
            var knownHigh = enteredToday && !p.EnteredAtOpen && !signal.Up ? Math.Max(p.EntryPrice!.Value, b.Close) : b.High;
            var knownLow = enteredToday && !p.EnteredAtOpen && signal.Up ? Math.Min(p.EntryPrice!.Value, b.Close) : b.Low;
            p.HighSince = p.HighSince is decimal high ? Math.Max(high, knownHigh) : knownHigh;
            p.LowSince = p.LowSince is decimal low ? Math.Min(low, knownLow) : knownLow;

            if (!enteredToday && side * (b.Open - signal.Invalidation) <= 0)
            {
                Exit(signal, p, Outcomes.Invalidated, day, b.Open, GappedThrough);
            }
            else if (!enteredToday && side * (b.Open - signal.Target) >= 0)
            {
                Exit(signal, p, Outcomes.HitTarget, day, b.Open, GappedThrough);
            }
            else if (reachedInvalidation && (reachedTarget || (enteredToday && !p.EnteredAtOpen)))
            {
                // Both levels in one bar, or the invalidation on a bar entered part-way through: a daily bar can't say
                // what came first
                p.State = OutcomeStates.Unsettled;
                p.UnsettledOn = day;
                return;
            }
            else if (reachedInvalidation)
            {
                Exit(signal, p, Outcomes.Invalidated, day, signal.Invalidation, null);
            }
            else if (reachedTarget)
            {
                Exit(signal, p, Outcomes.HitTarget, day, signal.Target, null);
            }
            else if (Held(p, day) >= signal.HorizonBars)
            {
                Exit(signal, p, Outcomes.Expired, day, b.Close, null);
            }
            Finish(signal, p, day, b);
        }

        private static int DaysSinceFired(TrackedSignal signal, DateOnly day) => MarketCalendar.MarketDaysBetween(signal.FiredOn, day);

        /// <summary>Market days held, the entry day counting as the first</summary>
        private static int Held(SignalOutcome p, DateOnly day) => MarketCalendar.MarketDaysBetween(p.EntryDate!.Value, day) + 1;

        private static void Never(SignalOutcome p, string note)
        {
            p.State = OutcomeStates.Closed;
            p.Outcome = Outcomes.NeverTriggered;
            p.Note = note;
            p.Complete = true;
        }

        private static void Exit(TrackedSignal signal, SignalOutcome p, string outcome, DateOnly day, decimal price, string? note)
        {
            var side = signal.Up ? 1 : -1;
            var entry = p.EntryPrice!.Value;
            var risk = side * (entry - signal.Invalidation);
            p.State = OutcomeStates.Closed;
            p.Outcome = outcome;
            p.ExitDate = day;
            p.ExitPrice = price;
            p.BarsHeld = Held(p, day);
            p.ResultPercent = Math.Round(side * (price - entry) / entry * 100, 2, MidpointRounding.AwayFromZero);
            p.ResultR = risk > 0 ? Math.Round(side * (price - entry) / risk, 2, MidpointRounding.AwayFromZero) : null;
            p.Note = note;
        }

        /// <summary>After an exit, the signal is still watched to the end of its horizon, for the close it would have had</summary>
        private static void Finish(TrackedSignal signal, SignalOutcome p, DateOnly day, PriceBar? bar)
        {
            if (p.State != OutcomeStates.Closed || p.Complete || p.EntryDate == null) return;
            if (bar is PriceBar b && day > p.ExitDate)
            {
                p.HighSince = Math.Max(p.HighSince ?? b.High, b.High);
                p.LowSince = Math.Min(p.LowSince ?? b.Low, b.Low);
            }
            if (Held(p, day) < signal.HorizonBars) return;
            p.HorizonClose = p.LastClose;
            p.Complete = true;
        }
    }

    public static class SignalMath
    {
        /// <summary>
        /// The Wilson 95% interval for a rate, in whole percent: 4 of 9 is 44%, and the honest statement is "somewhere
        /// from 19% to 73%". Null with nothing closed.
        /// </summary>
        public static (int Low, int High)? Range(int hits, int closed)
        {
            if (closed <= 0) return null;
            const double z = 1.959964;
            var rate = (double)hits / closed;
            var spread = z * Math.Sqrt(rate * (1 - rate) / closed + z * z / (4.0 * closed * closed));
            var centre = rate + z * z / (2.0 * closed);
            var bottom = 1 + z * z / closed;
            return ((int)Math.Round(Math.Max(0, (centre - spread) / bottom) * 100, MidpointRounding.AwayFromZero),
                (int)Math.Round(Math.Min(1, (centre + spread) / bottom) * 100, MidpointRounding.AwayFromZero));
        }

        public const int TooFewUnder = 10;
        public const int EarlyUnder = 30;

        /// <summary>What a rate on this many closed signals is worth, said beside it</summary>
        public static string? Caution(int closed) => closed < TooFewUnder ? "too few to say" : closed < EarlyUnder ? "early" : null;
    }
}
