using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// Asking about scanner signals (robsmitha.com docs/market-daily-plan.md, Release 5). Each tool only reads, through
    /// the queries the scanner pages use: nothing here makes, marks or changes a signal or a scanner.
    /// </summary>
    public partial class AssistantTools
    {
        public const string SignalsTool = "get_signals";
        public const string SignalTool = "get_signal";
        public const string ScannerRecordTool = "get_scanner_record";
        public const int MostSignals = 20;

        /// <summary>Under this many closed signals a rate says nothing, so none is given</summary>
        public const int FewestForRate = 10;

        private static IReadOnlyList<ToolDefinition> SignalDefinitions() =>
        [
            Def(SignalsTool,
                "The signals the person's market scanners found, newest first, up to 20: the stock, scanner, direction, day it fired, levels, and how it stands or ended. A signal is a rule matching past prices, not advice. Also lists the person's scanners by key.",
                """
                "symbol": { "type": "string", "description": "Only this stock." },
                "scanner": { "type": "string", "description": "Only this scanner's key, from an earlier result." },
                "state": { "type": "string", "enum": ["open", "closed", "all"], "description": "Default: all." },
                "from": { "type": "string", "description": "YYYY-MM-DD, the first day it fired on." },
                "to": { "type": "string", "description": "YYYY-MM-DD" }
                """),
            Def(SignalTool,
                "One signal in full, by id from get_signals: what the rule asked for and found, its levels, what was on record for and against it the night it fired, what is due in its days, and how it is going.",
                """
                "signal_id": { "type": "integer" }
                """, "\"signal_id\""),
            Def(ScannerRecordTool,
                "How one scanner's signals have turned out: counts, the share that reached the target and the range the true rate plausibly lies in, live and backtest apart. too_few means there are too few closed to give a rate.",
                """
                "scanner": { "type": "string", "description": "The scanner's key, from get_signals." }
                """, "\"scanner\""),
        ];

        private static string SignalLink(int id) => $"/markets/scanners/signals/{id}";

        private static object SignalRow(SignalLineModel s) => new
        {
            signal_id = s.SignalId,
            symbol = s.Symbol,
            scanner = s.Scanner,
            direction = s.Direction,
            fired_on = Day(s.FiredOn),
            state = s.State,
            outcome = s.Outcome,
            stands = s.StateLine,
            found_late = s.FoundLate ? true : (bool?)null,
            facts_against_it = s.Disagrees,
            provider = From.Massive,
            as_of = Day(s.FiredOn),
            facts = Facts(F("Close the day it fired", s.Close, Units.Usd), F("Trigger", s.Trigger, Units.Usd), F("Invalidation level", s.Invalidation, Units.Usd),
                F("Target level", s.Target, Units.Usd), F("Entry price", s.EntryPrice, Units.Usd, s.EntryDate is DateOnly e ? Day(e) : null),
                F("Exit price", s.ExitPrice, Units.Usd, s.ExitDate is DateOnly x ? Day(x) : null),
                F("Result, exit against entry", s.ResultPercent, Units.Percent, s.ExitDate is DateOnly r ? Day(r) : null)),
            link = SignalLink(s.SignalId),
        };

        private async Task<(object, string, AssistantChart?)> SignalsAsync(ToolInput input, CancellationToken ct)
        {
            var state = input.Str("state") ?? "all";
            if (state is not ("open" or "closed" or "all")) throw new ToolInputException("state must be open, closed or all.");
            var (from, to) = (input.Date("from"), input.Date("to"));
            if (from > to) throw new ToolInputException("from must be before to.");
            var found = await AskAsync(new FindSignalsQuery(input.Str("symbol"), input.Str("scanner"), state == "all" ? null : state == "open", from, to, MostSignals), ct);
            return (new
            {
                matching = found.Total,
                signals = found.Signals.Select(SignalRow).ToList(),
                scanners = found.Scanners.Select(s => new { key = s.Key, name = s.Name, on = s.On }).ToList(),
                note = found.Total == 0 ? "No signal matches. A scanner finds signals only on nights it was turned on."
                    : found.Total > found.Signals.Count ? $"Only the newest {found.Signals.Count} are listed." : null,
                about = "A signal is a rule matching past prices. It isn't advice, and it doesn't say what the price does next.",
                link = "/markets/scanners",
            }, "Your scanners' signals", null);
        }

        private async Task<(object, string, AssistantChart?)> SignalAsync(ToolInput input, CancellationToken ct)
        {
            var id = input.Int("signal_id") ?? throw new ToolInputException("Give a signal_id from get_signals.");
            var page = await AskAsync(new GetSignalQuery(id), ct);
            static object Context(ContextModel c) => new { stance = c.Stance, line = c.Line, source = c.Source, date = c.Date is DateOnly d ? Day(d) : null };
            var o = page.Outcome;
            return (new
            {
                signal = SignalRow(page.Signal),
                fired = page.FiredLine,
                backtest = page.BacktestNote,
                conditions = page.Conditions.Select(c => new { name = c.Name, explain = c.Explain }).ToList(),
                levels = new
                {
                    provider = From.Massive,
                    as_of = Day(page.Signal.FiredOn),
                    methods = page.Levels.Select(l => new { label = l.Label, how = l.Method }).ToList(),
                    facts = Facts([.. page.Levels.Select(l => F(l.Label, l.Price, Units.Usd)), F("Reward for each 1 of risk", page.RewardToRisk, Units.Ratio)]),
                },
                on_record_when_it_fired = page.Context?.Select(Context).ToList(),
                due_in_its_days = page.InWindow?.Select(Context).ToList(),
                read_by_the_assistant = page.Read?.Select(Context).ToList(),
                going = new
                {
                    state = o.State,
                    outcome = o.Outcome,
                    provider = From.Massive,
                    as_of = Day(o.LastDay),
                    note = o.Note,
                    facts = Facts(F("Days held", o.BarsHeld, Units.Count), F("Highest price since entry", o.HighSince, Units.Usd), F("Lowest price since entry", o.LowSince, Units.Usd),
                        F("Result, exit against entry", o.ResultPercent, Units.Percent), F("SPY over the same days", o.SpyChangePercent, Units.Percent)),
                },
                note = page.Notice,
                link = SignalLink(id),
            }, $"{page.Signal.Symbol}'s signal", null);
        }

        private async Task<(object, string, AssistantChart?)> ScannerRecordAsync(ToolInput input, CancellationToken ct)
        {
            var key = input.Str("scanner")?.Trim();
            if (string.IsNullOrEmpty(key)) throw new ToolInputException("Give a scanner's key from get_signals.");
            var page = await AskAsync(new GetScannerQuery(key), ct);
            var (s, b) = (page.Scanner, page.Backtest);
            return (new
            {
                scanner = s.Name,
                on = s.On,
                direction = s.Direction,
                rule = s.Rules,
                live = Record(s.Record),
                backtest = b.CantRun != null ? new { cannot = b.CantRun }
                    : b.Record.Signals == 0 && b.FinishedAt == null ? (object)new { state = b.State, note = "It hasn't been run." }
                    : new { state = b.State, from = b.FromDay is DateOnly f ? Day(f) : null, through = b.ThroughDay is DateOnly t ? Day(t) : null, record = Record(b.Record), limits = b.Biases, b.ReadAs },
                note = "Never add live and backtest together. Past results don't say what the next signal does.",
                link = "/markets/scanners",
            }, $"{s.Name}'s record", null);
        }

        private static object Record(ScanRecordModel r)
        {
            var few = r.Closed < FewestForRate;
            return new
            {
                provider = From.Massive,
                too_few = few,
                caution = r.Caution,
                facts = Facts(F("Signals", r.Signals, Units.Count), F("Open", r.Open, Units.Count), F("Closed after an entry", r.Closed, Units.Count),
                    F("Reached the target", r.Hits, Units.Count), F("Invalidated", r.Invalidated, Units.Count), F("Ran out of time", r.Expired, Units.Count),
                    F("Never triggered", r.NeverTriggered, Units.Count),
                    few ? null : F("Reached the target", r.HitPercent, Units.Percent), few ? null : F("The true rate, low end", r.RangeLow, Units.Percent),
                    few ? null : F("The true rate, high end", r.RangeHigh, Units.Percent), few ? null : F("Average result, in units of the risk taken", r.AverageR, Units.Ratio)),
            };
        }

        /// <summary>The report ahead or just out, for get_stock; null when none is near, or when it can't be read now</summary>
        private async Task<object?> ReportAsync(string symbol, CancellationToken ct)
        {
            var p = await AskAsync(new GetEarningsPreviewQuery(symbol), ct);
            if (p.Stage == PreviewStages.None) return null;
            return new
            {
                stage = p.Stage,
                date = p.ReportOn is DateOnly on ? Day(on) : null,
                first_given_as = p.MovedFrom is DateOnly was ? Day(was) : null,
                provider = From.Finnhub,
                facts = Facts(F("EPS expected", p.Eps?.Estimate, Units.Usd), F("EPS first expected", p.Eps?.First, Units.Usd), F("EPS reported", p.Eps?.Actual, Units.Usd),
                    F("Revenue expected", p.Revenue?.Estimate, Units.Usd), F("Revenue first expected", p.Revenue?.First, Units.Usd), F("Revenue reported", p.Revenue?.Actual, Units.Usd)),
                price_on_past_results = p.Moves == null ? null : new
                {
                    provider = From.Massive,
                    note = "How far the price moved on the first day of trading after past results, up or down. What happened, not what comes next.",
                    facts = Facts(F("Middle move, either way", p.Moves.Median, Units.Percent), F("Smallest", p.Moves.Smallest, Units.Percent), F("Largest", p.Moves.Largest, Units.Percent),
                        F("Middle move on an ordinary day", p.Moves.OrdinaryDay, Units.Percent), F("Results counted", p.Moves.Results.Count, Units.Count)),
                },
                move_on_these_results = p.ReactionPercent == null ? null : new
                {
                    provider = From.Massive,
                    date = p.ReactionOn is DateOnly r ? Day(r) : null,
                    facts = Facts(F("Change on the first day of trading after the results", p.ReactionPercent, Units.Percent)),
                },
            };
        }
    }
}
