using System.Globalization;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;
using static Elysian.Application.Features.Briefings.BriefingText;

namespace Elysian.Application.Features.Briefings
{
    /// <summary>
    /// The scanner briefing (robsmitha.com docs/scanner-email-plan.md): when a night's results are emailed, and what the
    /// email says. Code writes every word from what the scan saved; nothing here tells anyone to trade. Pure.
    /// </summary>
    public static class BriefingScans
    {
        // ---- When

        /// <summary>A night's results are emailed at 9 PM New York time, when the scan has finished by then</summary>
        public static readonly TimeOnly SendAt = new(21, 0);

        /// <summary>A scan that finishes after 9 PM is emailed at once until this time; later than that, in the morning</summary>
        public static readonly TimeOnly LatestEvening = new(23, 0);
        public static readonly TimeOnly Morning = new(7, 0);

        /// <summary>The first scanner briefing in a while tells this many days' signals at most</summary>
        public const int MostDaysBack = 7;

        public static DateTimeOffset DueAt(DateOnly day, DateTimeOffset finishedAt)
        {
            var nine = BriefingSchedule.At(day, SendAt);
            if (finishedAt <= nine) return nine;
            var finished = MarketTime.ToNewYork(finishedAt);
            var (on, at) = (DateOnly.FromDateTime(finished), TimeOnly.FromDateTime(finished));
            if (at < Morning) return BriefingSchedule.At(on, Morning);
            return at < LatestEvening ? finishedAt : BriefingSchedule.At(on.AddDays(1), Morning);
        }

        /// <summary>Not emailed after the next market day opens: what it says to look at before the open is no use then</summary>
        public static DateTimeOffset SendBy(DateOnly day) => BriefingSchedule.At(MarketCalendar.NextMarketDay(day), BriefingSchedule.OpenSendBy);

        public static string Period(DateOnly day) => day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        // ---- What

        /// <summary>The most of each in an email; the rest are counted, and on the scanners' page</summary>
        public const int MostNew = 6;
        public const int MostRows = 8;
        public const int MostLooks = 3;

        /// <summary>An open signal is worth a look once this little of the way from its start to its wrong price is left</summary>
        private const decimal NearWrong = 0.25m;

        public const string Order = "Stocks you hold come first. The order isn't a ranking.";
        public const string OpenOrder = "Closest to ending first";
        public const string Notice = "Past results don't predict future ones. Facts, not advice. Prices: Massive.";

        /// <param name="Did">After the symbol: "ACMT broke its long uptrend"</param>
        /// <param name="Found">What was found, in a sentence; {volume} is filled from the night's figures</param>
        /// <param name="Times">How many times usual volume the rule asks for, to work out how many times it was</param>
        private sealed record Words(string Did, string Found, double Times = 0);

        /// <summary>Each ready-made scanner's own words. One the person made is described by its conditions.</summary>
        private static readonly IReadOnlyDictionary<string, Words> ReadyMade = new Dictionary<string, Words>(StringComparer.Ordinal)
        {
            ["uptrend-pullback"] = new("dipped to its 20-day average in an uptrend", "A rising stock that dipped to its 20-day average, then closed in the upper half of its day."),
            ["oversold-in-uptrend"] = new("dropped sharply but is still in an uptrend", "A sharp two-day drop in a stock that's still above its 200-day average."),
            ["new-high-volume"] = new("closed at its highest in a year", "Its highest close in a year, on {volume}.", 1.5),
            ["unusual-volume"] = new("traded far more than usual, with no filing or results to explain it", "It traded {volume} with little change in price, and no 8-K or results in the last 2 days.", 3),
            ["trend-break"] = new("broke its long uptrend", "It closed under its 200-day average{average} after 20 closes above it, on {volume}.", 1.5),
            ["squeeze-breakout-up"] = new("broke upward out of a quiet stretch", "After an unusually quiet stretch, it closed above every price of the 20 days before, on {volume}.", 1.5),
            ["squeeze-breakout-down"] = new("broke downward out of a quiet stretch", "After an unusually quiet stretch, it closed below every price of the 20 days before, on {volume}.", 1.5),
            ["trend-turning-up"] = new("had its 50-day average cross above its 200-day average", "Its 50-day average crossed above its 200-day average."),
            ["trend-turning-down"] = new("had its 50-day average cross below its 200-day average", "Its 50-day average crossed below its 200-day average."),
            ["earnings-gap-up"] = new("jumped after its results and held it", "It opened at least 3% higher after its results and closed above that open, on {volume}.", 2),
            ["earnings-gap-down"] = new("dropped after its results and stayed down", "It opened at least 3% lower after its results and closed below that open, on {volume}.", 2),
            ["insider-purchases"] = new("has several insiders who bought shares", "At least 3 officers or directors bought shares on the open market in the last 30 days."),
            ["stronger-than-market"] = new("is well ahead of the market over six months", "Over about six months it did at least 10 points better than the market, and better than its sector's fund."),
            ["sector-leaders"] = new("is one of the 3 strongest sector funds", "One of the 3 strongest of the 11 sector funds over about six months."),
            ["reversal-candle"] = new("turned up at a price that held before", "After a fall, it turned up at a price that held before, on {volume}.", 1.2),
        };

        /// <summary>Every ready-made scanner has words of its own</summary>
        public static bool Describes(string key) => ReadyMade.ContainsKey(key);

        /// <summary>The briefing; null when no scanner ran and no signal is being followed</summary>
        /// <param name="told">What the person has been told already, by a digest or by the briefing before</param>
        /// <param name="lastDay">The trading day of the last scanner briefing that reached them; null for the first</param>
        /// <param name="muted">"signals:ACMT" for a stock they left out</param>
        public static BriefingContent? Compose(ScanBriefingFacts facts, IReadOnlyDictionary<string, ToldEvent> told, DateOnly? lastDay,
            IReadOnlySet<string> muted, DateTimeOffset dueAt, DateTimeOffset now)
        {
            var day = facts.Day;
            var evening = MarketTime.NewYorkDate(dueAt) == day;
            // From the night after the last one told, so a night whose email failed is told in the next. The first: this night only.
            var since = lastDay is DateOnly last && last < day ? MarketCalendar.NextMarketDay(last) : day;
            if (since < day.AddDays(-MostDaysBack)) since = day.AddDays(-MostDaysBack);

            var signals = facts.Signals.Where(s => !muted.Contains($"{BriefingSections.Signals}:{s.Symbol}")).ToList();
            var closed = signals.Where(s => s.State == OutcomeStates.Closed && s.ClosedOn >= since
                && !told.ContainsKey(BriefingSignals.ClosedKey(s.SignalId, s.Outcome))).ToList();
            var fresh = signals.Where(s => s.State != OutcomeStates.Closed && s.FiredOn >= since && !told.ContainsKey(BriefingSignals.NewKey(s.SignalId))).ToList();
            var isFresh = fresh.Select(s => s.SignalId).ToHashSet();
            var open = signals.Where(s => s.State != OutcomeStates.Closed && !isFresh.Contains(s.SignalId)).ToList();
            if (facts.Scanners == 0 && signals.Count(s => s.State != OutcomeStates.Closed) + closed.Count == 0) return null;

            static IEnumerable<ScanSignalFact> Ordered(IEnumerable<ScanSignalFact> all) =>
                all.OrderByDescending(s => s.Held).ThenBy(s => s.Symbol, StringComparer.Ordinal).ThenBy(s => s.SignalId);
            fresh = [.. Ordered(fresh)];
            closed = [.. Ordered(closed)];
            open = [.. open.OrderBy(s => EndsOn(s, day)).ThenBy(s => s.Symbol, StringComparer.Ordinal).ThenBy(s => s.SignalId)];

            var next = MarketCalendar.NextMarketDay(day);
            var today = evening ? "today" : $"on {Weekday(day)}";
            var looks = Looks(fresh, open, day);
            var quiet = fresh.Count + closed.Count > 0 ? null
                : (evening ? "No new signals tonight, and none closed." : $"No new signals from {Weekday(day)}, and none closed.")
                    + (looks.Count == 0 ? " You don't need to check the site." : "");

            var (subject, preview) = Headline(fresh, open.Count, closed.Count, evening ? null : Weekday(day));
            return new BriefingContent
            {
                Kind = Elysian.Domain.Data.BriefingKinds.Scan,
                Date = day,
                CoversFrom = BriefingSchedule.At(since, MarketTime.RegularOpen),
                CoversTo = dueAt,
                BuiltAt = now,
                PricesFrom = day,
                Sources = ["Massive"],
                Subject = subject,
                Preview = preview,
                Scan = new ScanBriefingModel
                {
                    Day = day,
                    When = $"{Long(day)}, from {(evening ? "today's" : "that day's")} closing prices",
                    Quiet = quiet,
                    LookTitle = $"Worth a look before {Weekday(next)}'s 9:30 AM open",
                    Look = looks,
                    OpenLabel = evening ? "Open tonight's scan" : $"Open {Weekday(day)}'s scan",
                    NewTitle = Plural(fresh.Count, "new signal", "new signals"),
                    New = [.. fresh.Take(MostNew).Select(s => New(s, day))],
                    MoreNew = Math.Max(0, fresh.Count - MostNew),
                    OpenTitle = $"{open.Count} still open",
                    Open = [.. open.Take(MostRows).Select(s => Open(s, day))],
                    MoreOpen = Math.Max(0, open.Count - MostRows),
                    ClosedTitle = $"{closed.Count} closed {(since == day ? today : "since your last one")}",
                    Closed = [.. closed.Take(MostRows).Select(Closed)],
                    MoreClosed = Math.Max(0, closed.Count - MostRows),
                    Market = Market(facts.Regime),
                    Checked = Checked(facts, evening ? "today's" : $"{Weekday(day)}'s"),
                    Keys = [.. fresh.Select(s => BriefingSignals.NewKey(s.SignalId)),
                        .. closed.SelectMany(s => new[] { BriefingSignals.NewKey(s.SignalId), BriefingSignals.ClosedKey(s.SignalId, s.Outcome) })],
                },
            };
        }

        private static (string Subject, string Preview) Headline(List<ScanSignalFact> fresh, int open, int closed, string? from)
        {
            var closedLine = closed == 0 ? "None closed." : $"{Plural(closed, "signal", "signals")} closed.";
            if (fresh.Count == 0)
            {
                var none = from == null ? "No new signals tonight" : $"No new signals from {from}";
                return (closed == 0 ? none : $"{none}, {closed} closed", $"{open} still open. {closedLine}");
            }
            var held = fresh.Where(s => s.Held).Select(s => s.SignalId).Count();
            var stocks = fresh.Where(s => s.Held).Select(s => s.Symbol).Distinct().Count();
            var subject = Plural(fresh.Count, "new signal", "new signals") + (from == null ? "" : $" from {from}")
                + (held == 0 ? "" : $", {held} on {(stocks == 1 ? "a stock" : "stocks")} you hold");
            return (subject, $"{fresh[0].Symbol} {Did(fresh[0])}. {closedLine}");
        }

        // ---- Worth a look

        private static List<ScanLookModel> Looks(List<ScanSignalFact> fresh, List<ScanSignalFact> open, DateOnly day)
        {
            var held = fresh.Where(s => s.Held).DistinctBy(s => s.Symbol)
                .Select(s => (s.SignalId, Look: new ScanLookModel($"{s.Symbol}, which you hold, {Did(s)}.", $"It closed at {Price(s.Close)}.", s.HasNote ? s.Symbol : null)));
            var near = open.Select(s => (Signal: s, Left: LeftToWrong(s))).Where(x => x.Left is > 0 and <= NearWrong)
                .OrderBy(x => x.Left).ThenBy(x => x.Signal.Symbol, StringComparer.Ordinal)
                .Select(x => (x.Signal.SignalId, Look: new ScanLookModel(
                    $"{x.Signal.Symbol}{(x.Signal.Held ? ", which you hold," : "")} is {Price(Math.Abs(x.Signal.LastClose!.Value - x.Signal.Wrong))} from the price where its signal counts as wrong.",
                    $"It closed at {Price(x.Signal.LastClose.Value)}.", x.Signal is { Held: true, HasNote: true } ? x.Signal.Symbol : null)));
            var waiting = fresh.Concat(open).Where(s => s.State == OutcomeStates.Waiting && s.Trigger != null)
                .Select(s => (s.SignalId, Look: new ScanLookModel($"{s.Symbol}'s signal only starts {Side(s)} {Price(s.Trigger!.Value)}.",
                    $"It closed at {Price(s.LastClose ?? s.Close)} and has until {DayOf(StartsBy(s))}.")));
            return [.. held.Concat(near).Concat(waiting).DistinctBy(x => x.SignalId).Take(MostLooks).Select(x => x.Look)];
        }

        /// <summary>How much of the way from its start to its wrong price an open signal has left, from 1 (none of it gone) down to 0</summary>
        private static decimal? LeftToWrong(ScanSignalFact s)
        {
            if (s is not { State: OutcomeStates.Open, LastClose: decimal last, EntryPrice: decimal entry }) return null;
            var whole = Math.Abs(entry - s.Wrong);
            return whole == 0 ? null : (s.Up ? 1 : -1) * (last - s.Wrong) / whole;
        }

        // ---- One new signal

        private static ScanNewModel New(ScanSignalFact s, DateOnly day)
        {
            var started = s.EntryPrice is not null && s.EntryDate is not null;
            var middle = s.EntryPrice ?? s.Trigger ?? s.Close;
            var closedAt = $"closed at {Price(s.Close)}";
            var now = started ? new ScanLevelModel("Started at", Price(middle), $"on {MonthDay(s.EntryDate!.Value)}", ScanTones.Now)
                : s.Trigger != null ? new ScanLevelModel("Starts at", Price(middle), closedAt, ScanTones.Now)
                : new ScanLevelModel("Closed at", Price(middle), MonthDay(s.FiredOn), ScanTones.Now);
            var wrong = new ScanLevelModel("Wrong at", Price(s.Wrong), Away(s.Wrong, middle), ScanTones.Wrong);
            var target = new ScanLevelModel("Target", Price(s.Target), Away(s.Target, middle), ScanTones.Target);
            var (low, high) = s.Up ? (s.Wrong, s.Target) : (s.Target, s.Wrong);
            var at = high <= low ? 50 : (int)Math.Clamp(Math.Round((middle - low) / (high - low) * 100, MidpointRounding.AwayFromZero), 5, 95);

            List<ScanRowModel> rows = [];
            if (s.FiredOn != day || s.FoundLate) rows.Add(new("Fired", $"On the close of {DayOf(s.FiredOn)}{(s.FoundLate ? ", and found late, so it isn't in the track record" : "")}."));
            rows.Add(new("Starts", Starts(s)));
            rows.Add(new("Against it", s.Against.Count == 0 ? "Nothing found on record." : Some(s.Against)));
            rows.Add(new("Coming up", s.Coming.Count == 0 ? "Nothing scheduled that we know of." : Some(s.Coming)));
            rows.Add(new("Track record", Track(s.Record)));
            return new ScanNewModel(s.SignalId, s.Symbol, s.Name, s.Held,
                $"{s.Scanner}, pointing {(s.Up ? "up" : "down")}{(!s.Held && s.Watching ? ". On your watch list." : "")}", Found(s),
                s.Up ? [wrong, now, target] : [target, now, wrong], at, rows);
        }

        private static string Some(IReadOnlyList<string> lines) =>
            string.Join(" ", lines.Take(2)) + (lines.Count > 2 ? $" And {lines.Count - 2} more on its page." : "");

        private static string Did(ScanSignalFact s) => s.ScannerKey != null && ReadyMade.TryGetValue(s.ScannerKey, out var words) ? words.Did : $"matched \"{s.Scanner}\"";

        private static string Found(ScanSignalFact s)
        {
            if (s.ScannerKey == null || !ReadyMade.TryGetValue(s.ScannerKey, out var words))
            {
                return s.Matched.Count == 0 ? "It matched every condition of the scanner." : $"It matched: {string.Join("; ", s.Matched.Select(m => m.Name))}.";
            }
            return words.Found.Replace("{volume}", Volume(s, words.Times), StringComparison.Ordinal)
                .Replace("{average}", Figure(s, "sma_200") is double average ? $" of {Price((decimal)average)}" : "", StringComparison.Ordinal);
        }

        private static double? Figure(ScanSignalFact s, string label)
        {
            foreach (var (_, values) in s.Matched)
            {
                if (values.TryGetValue(label, out var value) && double.IsFinite(value) && value is > 0 and < 1e12) return value;
            }
            return null;
        }

        /// <summary>"1.8 times its usual volume": the day's volume against the average the rule compared it with</summary>
        private static string Volume(ScanSignalFact s, double times)
        {
            foreach (var (_, values) in s.Matched)
            {
                if (!values.TryGetValue("volume", out var volume)) continue;
                var bar = values.FirstOrDefault(v => v.Key.StartsWith("volume_sma", StringComparison.Ordinal)).Value;
                if (bar > 0 && times > 0 && double.IsFinite(volume / bar)) return $"{(volume / bar * times).ToString("0.0", CultureInfo.InvariantCulture)} times its usual volume";
            }
            return "strong volume";
        }

        private static string Starts(ScanSignalFact s)
        {
            if (s.EntryPrice is decimal entry && s.EntryDate is DateOnly on)
            {
                return $"It started at {Price(entry)} on {MonthDay(on)}. Runs to {MonthDay(Later(on, s.HorizonBars - 1))} at the latest.";
            }
            if (s.Trigger is decimal trigger)
            {
                return $"Only if it trades {Side(s)} {Price(trigger)} by {DayOf(StartsBy(s))}. Otherwise the signal is dropped.";
            }
            var first = MarketCalendar.NextMarketDay(s.FiredOn);
            return $"At {Weekday(first)}'s open. Runs to {MonthDay(Later(first, s.HorizonBars - 1))} at the latest.";
        }

        /// <summary>The scanner's live record, with how little a small count says</summary>
        public static string Track(ScanRecordModel? record)
        {
            if (record is not { Closed: > 0 }) return "None of this scanner's signals have closed yet.";
            if (record.Closed < SignalMath.TooFewUnder) return $"{record.Closed} closed so far, too few to say.";
            var line = $"{record.Hits} of {record.Closed} reached the target";
            return record.Closed < SignalMath.EarlyUnder ? $"{line}. Still early."
                : $"{line} ({record.HitPercent}%). The true rate could be {record.RangeLow}% to {record.RangeHigh}%.";
        }

        // ---- Still open, and closed

        private static ScanOpenModel Open(ScanSignalFact s, DateOnly day)
        {
            var scanner = s.Scanner + (s.Held ? ". You hold it." : "");
            if (s.State == OutcomeStates.Waiting)
            {
                var closed = $"Closed at {Price(s.LastClose ?? s.Close)}.";
                return s.Trigger is decimal trigger
                    ? new(s.SignalId, s.Symbol, scanner, "Not started", null, $"Starts {Side(s)} {Price(trigger)}", ScanTones.Now, $"{closed} Until {DayOf(StartsBy(s))}.")
                    : new(s.SignalId, s.Symbol, scanner, "Not started", null, "Starts at its next open", ScanTones.Now, closed);
            }
            var entry = s.EntryPrice ?? s.Close;
            var (change, prices) = s.LastClose is decimal at ? (Away(at, entry), (string?)$"{Price(entry)} to {Price(at)}") : ("No price yet", null);
            if (s.State == OutcomeStates.Unsettled || s.LastClose is not decimal last)
            {
                return new(s.SignalId, s.Symbol, scanner, change, prices, s.State == OutcomeStates.Unsettled ? "Touched both prices" : "No price yet", ScanTones.Now,
                    $"Wrong at {Price(s.Wrong)}, target {Price(s.Target)}." + (s.State == OutcomeStates.Unsettled ? " Which came first isn't settled yet." : ""));
            }
            var left = Math.Max(0, s.HorizonBars - MarketCalendar.MarketDaysBetween(s.EntryDate ?? day, day) - 1);
            var days = $"{Plural(left, "day", "days")} left.";
            var (toWrong, toTarget) = (Math.Abs(last - s.Wrong), Math.Abs(last - s.Target));
            return toWrong < toTarget
                ? new(s.SignalId, s.Symbol, scanner, change, prices, $"{Price(toWrong)} from wrong", ScanTones.Wrong, $"Wrong at {Price(s.Wrong)}. {days}")
                : new(s.SignalId, s.Symbol, scanner, change, prices, $"{Price(toTarget)} from target", ScanTones.Target, $"Target {Price(s.Target)}. {days}");
        }

        private static ScanClosedModel Closed(ScanSignalFact s)
        {
            var what = s.Outcome switch
            {
                Outcomes.HitTarget => "Reached its target",
                Outcomes.Invalidated => s.Note == SignalTracker.BothTouched ? "Counted as wrong: it touched both prices" : "Turned out wrong",
                Outcomes.Expired => "Ran out of time",
                Outcomes.NeverTriggered => $"Never started: {s.Note ?? SignalTracker.NotTraded}",
                Outcomes.NoData => $"Dropped: {s.Note ?? SignalTracker.NoBars}",
                _ => "Closed",
            };
            var scanner = $"{s.Scanner}, {(s.Up ? "up" : "down")}{(s.Held ? ". You hold it." : "")}";
            return s is { EntryPrice: decimal entry, ExitPrice: decimal exit }
                ? new(s.SignalId, s.Symbol, scanner, Away(exit, entry), s.MarketChangePercent is decimal spy ? $"S&P 500: {UpDown(spy)}" : null, what)
                : new(s.SignalId, s.Symbol, scanner, "No result", null, what);
        }

        // ---- The foot

        private static string? Market(ScanRegime? regime)
        {
            List<string> lines = [];
            if (regime is { SpyClose: decimal close, SpySma200: decimal average })
            {
                lines.Add($"The S&P 500 fund (SPY) closed {(close > average ? "above" : close < average ? "under" : "at")} its 200-day average.");
            }
            if (regime is { Advancers: int rose, Decliners: int fell }) lines.Add($"{Count(rose)} stocks and funds rose and {Count(fell)} fell.");
            return lines.Count == 0 ? null : string.Join(" ", lines);
        }

        private static string Checked(ScanBriefingFacts facts, string whose)
        {
            if (facts.Scanners == 0) return $"No scanner was on for {whose} close. Signals already open are still followed.";
            var line = $"{Plural(facts.Scanners, "scanner", "scanners")} checked {Plural(facts.Stocks, "stock", "stocks")} after {whose} close.";
            if (facts.Skipped == 0) return line;
            var why = string.Join("; ", facts.SkippedWhy.OrderByDescending(w => w.Value).ThenBy(w => w.Key, StringComparer.Ordinal).Take(3).Select(w => $"{w.Key} ({w.Value})"));
            return $"{line} {Plural(facts.Skipped, "check wasn't", "checks weren't")} made{(why.Length == 0 ? "" : $": {why}")}.";
        }

        // ---- Days and prices

        private static string Side(ScanSignalFact s) => s.Up ? "above" : "below";

        private static string Away(decimal price, decimal from) => from == 0 ? "" : UpDown((price - from) / from * 100);

        /// <summary>"Thursday, Jan 7"</summary>
        private static string DayOf(DateOnly day) => $"{Weekday(day)}, {MonthDay(day)}";

        private static DateOnly Later(DateOnly day, int marketDays)
        {
            for (var i = 0; i < marketDays; i++) day = MarketCalendar.NextMarketDay(day);
            return day;
        }

        private static DateOnly StartsBy(ScanSignalFact s) => Later(s.FiredOn, Math.Max(1, s.ValidBars));

        /// <summary>The last day a signal still open can run to, or wait to</summary>
        private static DateOnly EndsOn(ScanSignalFact s, DateOnly day) =>
            s.EntryDate is DateOnly on ? Later(on, s.HorizonBars - 1) : s.Trigger != null ? StartsBy(s) : Later(day, s.HorizonBars);
    }
}
