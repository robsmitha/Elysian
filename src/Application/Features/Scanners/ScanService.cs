using System.Diagnostics;
using System.Text.Json;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Scanners
{
    /// <summary>What a scan did, as counts: nothing here names a stock</summary>
    /// <param name="Waiting">It stopped at a day whose bars aren't saved yet</param>
    /// <param name="Backtests">Queued backtests that ran with the scan</param>
    /// <param name="Read">Batches for the assistant's reading that were sent or collected with the scan</param>
    public sealed record ScanCounts(int Days, int Checked, int Skipped, int NewSignals, int Closed, int StillOpen, bool Waiting, int Backtests = 0, int Read = 0)
    {
        public static readonly ScanCounts None = new(0, 0, 0, 0, 0, 0, false);
    }

    /// <summary>The market's state on a day, worked out by code from saved bars</summary>
    public sealed record ScanRegime(decimal? SpyClose, decimal? SpySma200, decimal? SpySma50, int? Advancers, int? Decliners);

    /// <summary>What a signal keeps beyond its levels: why it fired and what was known that night</summary>
    /// <param name="Held">The person held the stock when it fired</param>
    /// <param name="RecordClosed">How many of this scanner's live signals had closed by then, and how many of those reached their target</param>
    public sealed record SignalDetail(IReadOnlyList<ConditionResult> Conditions, string TriggerMethod, string InvalidationMethod, string TargetMethod,
        decimal RewardToRisk, ExpectedMove? Expected, ScanRegime? Regime, bool Held, int RecordClosed, int RecordHits);

    /// <summary>
    /// One person's scan (robsmitha.com docs/market-scanners-plan.md, Part 8): for each trading day whose bars are
    /// saved and that hasn't been scanned for them, in date order, moves their open signals forward by that day and
    /// then looks for new ones. Bars come from what the history job saved; nothing here asks Massive for anything.
    /// A day is claimed before it is worked on and written in one save, so a second copy of the job, or a run that
    /// died half-way, leaves nothing doubled and nothing half-done.
    /// </summary>
    public class ScanService(ElysianContext context, IMarketBars market, IMarketData data, IFilingData filings, IInsiderForms insiderForms, ScanStocks stocks,
        ISignalContextSource contexts, TimeProvider clock)
    {
        /// <summary>New signals are looked for this many market days back at most. Outcomes are moved through every day, however far back.</summary>
        public const int CatchUpDays = 10;

        /// <summary>A run does this many days for a person; the next run, 10 minutes on, carries on</summary>
        public const int MostDaysARun = 15;

        /// <summary>A market day whose file still isn't saved after this many market days is passed as a day with no bars</summary>
        public const int GiveUpOnADayAfter = 5;

        /// <summary>Calendar days of bars read: about 520 market days, enough for a 252-bar look-back and its average to settle</summary>
        public const int HistoryDays = 760;

        public const string Market = "SPY";

        /// <summary>A run that never finished is taken again after this long</summary>
        public static readonly TimeSpan RetakeAfter = TimeSpan.FromMinutes(15);

        public const string NoBars = "no bars saved";
        public const string NoBarThatDay = "no bar that day";
        public const string ContextUnread = "what was on record for a new signal couldn't be read";
        public const string StillOpen = "its last signal there is still open";
        public const string RuleUnread = "the scanner's rule couldn't be read";

        public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        /// <summary>Nobody could have acted on a day's signal once the next market day has opened</summary>
        public static bool IsLate(DateOnly day, DateTimeOffset found) =>
            MarketTime.ToNewYork(found) >= MarketCalendar.NextMarketDay(day).ToDateTime(MarketTime.RegularOpen);

        public static TrackedSignal Tracked(Signal signal) => new(signal.Direction == ScanRuleFormat.Up, signal.FiredOn, signal.TriggerKind,
            signal.TriggerLevel, signal.ValidBars, signal.InvalidationLevel, signal.TargetLevel, signal.HorizonBars);

        /// <summary>A fingerprint of everything a signal recorded when it fired, so a later change to any of it would show</summary>
        /// <remarks>Whose it is isn't part of it: a person's sign-in id can change, and their rows follow them.</remarks>
        public static string RecordHash(Signal s) => ScanRuleFormat.Hash(string.Join('|', s.ScannerId, s.ScannerVersionId, s.Source, s.FoundLate,
            s.Symbol, s.Timeframe, s.FiredOn.ToString("yyyy-MM-dd"), s.Direction, Number(s.CloseAtFire), Number(s.Atr), s.TriggerKind,
            s.TriggerLevel is decimal trigger ? Number(trigger) : "", s.ValidBars, Number(s.InvalidationLevel), Number(s.TargetLevel), s.HorizonBars, s.Engine,
            s.DetailJson));

        private static string Number(decimal value) => value.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);

        public async Task<ScanCounts> ScanAsync(string userId, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var today = MarketTime.NewYorkDate(now);
            var lastDone = await context.ScanRuns.Where(r => r.UserId == userId && r.Timeframe == ScanRuleFormat.Day && r.FinishedAt != null)
                .MaxAsync(r => (DateOnly?)r.TradingDate, cancellationToken);
            var saved = await market.GetSavedDaysAsync(lastDone ?? today.AddDays(-14), cancellationToken);
            if (saved.Count == 0) return ScanCounts.None;
            var newest = saved[^1];
            var savedDays = saved.ToHashSet();

            // The days to do, oldest first. Someone's first scan starts at the newest day: nothing earlier was ever live for them.
            var days = new List<DateOnly>();
            var waiting = false;
            if (lastDone is not DateOnly last)
            {
                if (MarketCalendar.IsMarketDay(newest)) days.Add(newest);
            }
            else
            {
                for (var day = MarketCalendar.NextMarketDay(last); day <= newest && days.Count < MostDaysARun; day = MarketCalendar.NextMarketDay(day))
                {
                    if (!savedDays.Contains(day) && MarketCalendar.MarketDaysBetween(day, newest) < GiveUpOnADayAfter)
                    {
                        // Its file is still to come (the history job mends a missed day): nothing later is judged before it
                        waiting = true;
                        break;
                    }
                    days.Add(day);
                }
            }
            if (days.Count == 0) return ScanCounts.None with { Waiting = waiting };

            var scanners = await context.Scanners.AsNoTracking().Where(s => s.UserId == userId && s.IsOn && s.ArchivedAt == null).ToListAsync(cancellationToken);
            var scannerIds = scanners.Select(s => s.ScannerId).ToList();
            var versions = (await context.ScannerVersions.AsNoTracking().Where(v => v.UserId == userId && scannerIds.Contains(v.ScannerId)).ToListAsync(cancellationToken))
                .GroupBy(v => v.ScannerId).ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.Version).First());
            var rules = new List<(Scanner Scanner, ScannerVersion Version, ScanRule? Rule)>();
            foreach (var scanner in scanners)
            {
                if (versions.TryGetValue(scanner.ScannerId, out var version)) rules.Add((scanner, version, ScanRuleFormat.Parse(version.RuleJson, out _)));
            }

            var lists = await stocks.ListsAsync(userId, cancellationToken);
            var sectors = new SectorBook();

            // Live signals only: a backtest's are followed by the backtest, and never hold a stock back from a live one
            var open = await context.SignalOutcomes.Include(o => o.Signal).Where(o => o.UserId == userId && !o.Complete && o.Signal.Source == Signal.Live)
                .ToListAsync(cancellationToken);

            // The sector funds are always read: a stock is compared with its own, and one scanner ranks them
            var symbols = rules.SelectMany(r => lists.For(r.Scanner.Lists)).Concat(open.Select(o => o.Signal.Symbol)).Concat(StockLists.SectorFundSymbols)
                .Append(Market).Distinct().ToList();
            var from = days[0].AddDays(-HistoryDays);
            if (open.Count > 0)
            {
                var earliest = open.Min(o => o.Signal.FiredOn).AddDays(-10);
                if (earliest < from) from = earliest;
            }
            var history = await market.GetAsync(symbols, from, days[^1], cancellationToken);
            var night = new Night(history, open.Count == 0 ? [] : await market.GetDividendsAsync([.. open.Select(o => o.Signal.Symbol).Distinct()],
                open.Min(o => o.Signal.FiredOn), cancellationToken));

            var total = ScanCounts.None with { Waiting = waiting };
            foreach (var day in days)
            {
                var run = await ClaimAsync(userId, day, cancellationToken);
                if (run == null) break;
                var timer = Stopwatch.StartNew();
                var found = clock.GetUtcNow();
                var late = IsLate(day, found);

                // Outcomes first, so a signal that closed today frees its stock for a new one tonight
                var closed = 0;
                foreach (var outcome in open.Where(o => !o.Complete && o.LastDay < day))
                {
                    var was = outcome.State;
                    Advance(outcome, day, night, found);
                    if (was != OutcomeStates.Closed && outcome.State == OutcomeStates.Closed) closed++;
                }

                var skipped = new SortedDictionary<string, int>(StringComparer.Ordinal);
                var (checkedPairs, made, scanned) = (0, 0, 0);
                // A scanner turned on after a day's signals could no longer have been acted on never scans that day
                var eligible = rules.Where(r => r.Scanner.TurnedOnAt is not DateTimeOffset on || !IsLate(day, on)).ToList();
                ScanRegime? regime = null;
                if (savedDays.Contains(day))
                {
                    var spy = night.Series(Market, day);
                    regime = await RegimeAsync(spy, day, cancellationToken);
                    if (MarketCalendar.MarketDaysBetween(day, newest) < CatchUpDays && eligible.Count > 0)
                    {
                        (checkedPairs, made, scanned) = await FindAsync(userId, day, late, found, eligible, lists, sectors, open, night, spy, regime,
                            today, skipped, cancellationToken);
                    }
                }

                run.Late = late;
                run.Scanners = eligible.Count;
                run.Stocks = scanned;
                run.Checked = checkedPairs;
                run.Skipped = skipped.Values.Sum();
                run.NewSignals = made;
                run.Closed = closed;
                run.StillOpen = open.Count(o => o.State != OutcomeStates.Closed);
                run.SkippedJson = skipped.Count == 0 ? null : JsonSerializer.Serialize(skipped, Json);
                run.RegimeJson = regime == null ? null : JsonSerializer.Serialize(regime, Json);
                run.Milliseconds = (int)Math.Min(int.MaxValue, timer.ElapsedMilliseconds);
                run.FinishedAt = clock.GetUtcNow();
                // The day's signals, the outcomes it moved and the run's own row go in together, or not at all
                await context.SaveChangesAsync(cancellationToken);

                total = total with
                {
                    Days = total.Days + 1, Checked = total.Checked + checkedPairs, Skipped = total.Skipped + run.Skipped, NewSignals = total.NewSignals + made,
                    Closed = total.Closed + closed, StillOpen = run.StillOpen,
                };
            }
            return total;
        }

        /// <summary>Takes the day for this person, or says someone else has it. The table's unique key is what makes two copies of the job safe.</summary>
        private async Task<ScanRun?> ClaimAsync(string userId, DateOnly day, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var row = await context.ScanRuns.FirstOrDefaultAsync(r => r.UserId == userId && r.TradingDate == day && r.Timeframe == ScanRuleFormat.Day, cancellationToken);
            if (row != null)
            {
                if (row.FinishedAt != null || now - row.StartedAt < RetakeAfter) return null;
                var started = row.StartedAt;
                if (context.Database.IsRelational())
                {
                    var took = await context.ScanRuns.Where(r => r.ScanRunId == row.ScanRunId && r.FinishedAt == null && r.StartedAt == started)
                        .ExecuteUpdateAsync(set => set.SetProperty(r => r.StartedAt, now), cancellationToken);
                    if (took == 0) return null;
                    await context.Entry(row).ReloadAsync(cancellationToken);
                    return row;
                }
                row.StartedAt = now;
                await context.SaveChangesAsync(cancellationToken);
                return row;
            }

            row = new ScanRun { UserId = userId, TradingDate = day, Timeframe = ScanRuleFormat.Day, StartedAt = now };
            context.ScanRuns.Add(row);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another copy of the job inserted it first
                context.Entry(row).State = EntityState.Detached;
                return null;
            }
            return row;
        }

        private static void Advance(SignalOutcome outcome, DateOnly day, Night night, DateTimeOffset now) =>
            Advance(outcome, day, d => night.BarFor(outcome.Signal, d), night, now);

        /// <summary>Moves an outcome on to <paramref name="day"/>, and writes what is only known as it closes. The night's scan and a backtest both come through here.</summary>
        /// <param name="barOn">The stock's bar on a day, in the prices of the day the signal fired; null when it has none</param>
        internal static void Advance(SignalOutcome outcome, DateOnly day, Func<DateOnly, PriceBar?> barOn, Night night, DateTimeOffset now)
        {
            var signal = outcome.Signal;
            var tracked = Tracked(signal);
            var was = outcome.State;
            if (outcome.State == OutcomeStates.Unsettled)
            {
                SignalTracker.Advance(tracked, outcome, day, barOn(day));
            }
            else
            {
                for (var next = MarketCalendar.NextMarketDay(outcome.LastDay); next <= day; next = MarketCalendar.NextMarketDay(next))
                {
                    SignalTracker.Advance(tracked, outcome, next, barOn(next));
                }
            }
            outcome.UpdatedAt = now;
            if (was == OutcomeStates.Closed || outcome.State != OutcomeStates.Closed) return;

            // Written once, as it closes
            outcome.ClosedAt = now;
            if (outcome.EntryDate is not DateOnly entered || outcome.ExitDate is not DateOnly left || outcome.EntryPrice is not decimal entry
                || outcome.ExitPrice is not decimal exit) return;
            outcome.SpyChangePercent = night.MarketChange(entered, left);
            var dividends = night.Dividends(signal, entered, left);
            if (dividends > 0)
            {
                // Someone who owned the shares was paid it; a signal that points down is the other side of that
                var side = tracked.Up ? 1 : -1;
                outcome.DividendPerShare = dividends;
                outcome.ResultWithDividendPercent = Math.Round((side * (exit - entry) + side * dividends) / entry * 100, 2, MidpointRounding.AwayFromZero);
            }
        }

        private async Task<(int Checked, int Made, int Stocks)> FindAsync(string userId, DateOnly day, bool late, DateTimeOffset found,
            List<(Scanner Scanner, ScannerVersion Version, ScanRule? Rule)> rules, StockLists lists, SectorBook sectors,
            List<SignalOutcome> open, Night night, BarSeries? spy, ScanRegime? regime, DateOnly today, SortedDictionary<string, int> skipped,
            CancellationToken cancellationToken)
        {
            void Skip(string reason) => skipped[reason] = skipped.GetValueOrDefault(reason) + 1;

            // A scanner can't fire on a stock while its last signal there is open: five nights of one pullback aren't five results
            var busy = open.Where(o => o.State != OutcomeStates.Closed).Select(o => (o.Signal.ScannerId, o.Signal.Symbol)).ToHashSet();
            var already = (await context.Signals.AsNoTracking().Where(s => s.UserId == userId && s.FiredOn == day && s.Source == Signal.Live)
                .Select(s => new { s.ScannerVersionId, s.Symbol }).ToListAsync(cancellationToken)).Select(s => (s.ScannerVersionId, s.Symbol)).ToHashSet();

            var pairs = new List<(Scanner Scanner, ScannerVersion Version, ScanRule Rule, string Symbol, BarSeries Bars)>();
            var everyStock = new HashSet<string>(StringComparer.Ordinal);
            foreach (var (scanner, version, rule) in rules)
            {
                var over = lists.For(scanner.Lists);
                everyStock.UnionWith(over);
                foreach (var symbol in over)
                {
                    if (rule == null) Skip(RuleUnread);
                    else if (!night.Has(symbol)) Skip(NoBars);
                    else if (night.Series(symbol, day) is not BarSeries bars) Skip(NoBarThatDay);
                    else if (busy.Contains((scanner.ScannerId, symbol)) || already.Contains((version.ScannerVersionId, symbol))) Skip(StillOpen);
                    else pairs.Add((scanner, version, rule, symbol, bars));
                }
            }

            // The 11 sector funds' bars to this day, for a rule that ranks among them
            Dictionary<string, BarSeries>? funds = null;
            if (pairs.Any(p => ScanRuleFormat.UsesFunds(p.Rule)))
            {
                funds = new(StringComparer.Ordinal);
                foreach (var fund in StockLists.SectorFundSymbols)
                {
                    if (night.Series(fund, day) is BarSeries series) funds[fund] = series;
                }
            }

            // A stock's sector, its results dates and its 8-Ks are read only for the stocks a rule got as far as asking
            // about: first the sector (a comparison), then the facts, which a rule asks last
            var facts = new Dictionary<string, SymbolFacts>(StringComparer.Ordinal);
            ScanResult Judge((Scanner Scanner, ScannerVersion Version, ScanRule Rule, string Symbol, BarSeries Bars) pair)
            {
                if (ScanRuleFormat.UsesSector(pair.Rule) && sectors.Unread.Contains(pair.Symbol)) return new ScanResult(false, ScanEvaluator.SectorUnread, [], null);
                BarSeries? sector = null;
                if (sectors.Fund.GetValueOrDefault(pair.Symbol) is string fund)
                {
                    sector = night.Series(fund, day);
                    if (sector == null && ScanRuleFormat.UsesSector(pair.Rule)) return new ScanResult(false, ScanEvaluator.SectorBarsMissing, [], null);
                }
                return ScanEvaluator.Evaluate(pair.Rule, new ScanInput(pair.Bars, spy, sector, facts.GetValueOrDefault(pair.Symbol), funds));
            }

            var results = new ScanResult[pairs.Count];
            for (var i = 0; i < pairs.Count; i++) results[i] = Judge(pairs[i]);

            var noSector = Enumerable.Range(0, pairs.Count)
                .Where(i => results[i].Skipped == ScanEvaluator.NoSector && ScanRuleFormat.UsesSector(pairs[i].Rule) && !sectors.Knows(pairs[i].Symbol)).ToList();
            if (noSector.Count > 0)
            {
                await stocks.ReadSectorsAsync(noSector.Select(i => pairs[i].Symbol), lists, sectors, cancellationToken);
                foreach (var i in noSector) results[i] = Judge(pairs[i]);
            }

            var asking = Enumerable.Range(0, pairs.Count)
                .Where(i => ScanEvaluator.IsUnreadFact(results[i].Skipped) && ScanRuleFormat.UsesFacts(pairs[i].Rule)).ToList();
            if (asking.Count > 0)
            {
                // Only what each rule asks about is read: a rule about insiders makes no call for results dates
                List<string> Asking(params string[] about) =>
                    [.. asking.Where(i => ScanRuleFormat.UsesFact(pairs[i].Rule, about)).Select(i => pairs[i].Symbol).Distinct()];
                await ReadFactsAsync(Asking("earnings_within", "no_earnings_within", ScanRuleFormat.FirstDayAfterResults), Asking("no_8k_within"),
                    Asking(ScanRuleFormat.InsiderBuyers), lists.Companies, day, today, facts, cancellationToken);
                foreach (var i in asking) results[i] = Judge(pairs[i]);
            }

            var made = 0;
            var fresh = new List<(Signal Signal, BarSeries Bars)>();
            var records = new Dictionary<int, (int Closed, int Hits)>();
            for (var i = 0; i < pairs.Count; i++)
            {
                var result = results[i];
                var (scanner, version, rule, symbol, _) = pairs[i];
                if (result.Skipped != null)
                {
                    Skip(result.Skipped);
                    continue;
                }
                if (!result.Fired || result.Levels is not SignalLevels levels) continue;

                if (!records.TryGetValue(scanner.ScannerId, out var record))
                {
                    var past = await context.SignalOutcomes.AsNoTracking()
                        .Where(o => o.UserId == userId && o.Signal.ScannerId == scanner.ScannerId && o.Signal.Source == Signal.Live && !o.Signal.FoundLate
                            && o.State == OutcomeStates.Closed)
                        .Select(o => o.Outcome).ToListAsync(cancellationToken);
                    records[scanner.ScannerId] = record = (past.Count(Outcomes.Counts), past.Count(o => o == Outcomes.HitTarget));
                }
                var detail = new SignalDetail(result.Conditions, levels.TriggerMethod, levels.InvalidationMethod, levels.TargetMethod, levels.RewardToRisk,
                    levels.Expected, regime, lists.Held.Contains(symbol), record.Closed, record.Hits);
                var signal = new Signal
                {
                    UserId = userId, ScannerId = scanner.ScannerId, ScannerVersionId = version.ScannerVersionId, Source = Signal.Live, FoundLate = late,
                    Symbol = symbol, Timeframe = rule.Timeframe, FiredOn = day, Direction = rule.Direction, CloseAtFire = levels.Close, Atr = levels.Atr,
                    TriggerKind = levels.TriggerKind, TriggerLevel = levels.Trigger, ValidBars = levels.ValidBars, InvalidationLevel = levels.Invalidation,
                    TargetLevel = levels.Target, HorizonBars = levels.HorizonBars, Engine = Indicators.Version,
                    DetailJson = JsonSerializer.Serialize(detail, Json), CreatedAt = found,
                };
                signal.RecordHash = RecordHash(signal);
                var outcome = new SignalOutcome { Signal = signal, UserId = userId, State = OutcomeStates.Waiting, LastDay = day, UpdatedAt = found };
                context.SignalOutcomes.Add(outcome);
                open.Add(outcome);
                fresh.Add((signal, pairs[i].Bars));
                made++;
            }

            // What was on record about each stock that fired, written beside its signal and never changed after.
            // A signal never waits on it: if it can't be read tonight, the signal is saved without it and the night says so.
            if (fresh.Count > 0)
            {
                var fired = fresh.Select(s => s.Signal.Symbol).Distinct().ToList();
                IReadOnlyDictionary<string, ContextFacts> known;
                try
                {
                    known = await contexts.ReadAsync(fired, lists.Companies, day, today, cancellationToken);
                    await stocks.ReadSectorsAsync(fired.Where(s => !sectors.Knows(s)), lists, sectors, cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    known = new Dictionary<string, ContextFacts>();
                    skipped[ContextUnread] = skipped.GetValueOrDefault(ContextUnread) + fresh.Count;
                }
                foreach (var (signal, bars) in fresh)
                {
                    if (!known.TryGetValue(signal.Symbol, out var onRecord)) continue;
                    SectorFact? sector = null;
                    if (sectors.Fund.GetValueOrDefault(signal.Symbol) is string fund && fund != signal.Symbol && night.Series(fund, day) is { Count: >= 50 } series)
                    {
                        var average = Indicators.Sma(series.Close, 50)[series.Last];
                        if (!double.IsNaN(average)) sector = new SectorFact(fund, series.Close[series.Last], average);
                    }
                    var end = SignalContextRules.WindowEnd(day, signal.ValidBars, signal.HorizonBars);
                    foreach (var row in SignalContextRules.Build(signal.Direction, day, end, bars, onRecord, sector))
                    {
                        context.SignalContexts.Add(new SignalContext
                        {
                            Signal = signal, UserId = userId, Kind = row.Kind, Stance = row.Stance, By = SignalContext.ByRule, Line = row.Line, Source = row.Source,
                            SourceDate = row.Date, InWindow = row.InWindow, Url = row.Url, FoundOn = today, CreatedAt = found,
                        });
                    }
                }
            }
            return (pairs.Count, made, everyStock.Count);
        }

        /// <summary>
        /// Results dates (saved a day, from a week back to 90 days on), 8-Ks (the last 100 days, which the history job
        /// keeps fresh) and insiders' purchases (from the Form 4s the market-watch job saved; nothing is asked of the
        /// SEC here). Each is read only for the stocks whose rule asks about it. A fund has none of them. What can't be
        /// read is left out, and the rule then skips the stock and says why.
        /// </summary>
        private async Task ReadFactsAsync(List<string> results, List<string> reports, List<string> insiders, HashSet<string> companies, DateOnly day,
            DateOnly today, Dictionary<string, SymbolFacts> facts, CancellationToken cancellationToken)
        {
            var all = results.Concat(reports).Concat(insiders).Distinct().ToList();
            foreach (var fund in all.Where(s => !companies.Contains(s))) facts[fund] = new SymbolFacts([], [], [], []);
            List<string> Stocks(List<string> of) => [.. of.Where(companies.Contains)];

            var earnings = Stocks(results) is { Count: > 0 } reporting ? await data.GetEarningsAsync(reporting, today, MarketCaller.Job, cancellationToken) : null;
            var filed = Stocks(reports) is { Count: > 0 } filing ? await filings.GetAsync(filing, MarketCaller.Job, cancellationToken) : null;
            var forms = Stocks(insiders) is { Count: > 0 } buying
                ? await insiderForms.GetAsync(buying, day.AddDays(-ScanRuleFormat.MostFactDays - 1), cancellationToken) : null;
            // Saved results dates start a week before today: a day scanned later than that can't be judged on them
            var datesReach = day >= today.AddDays(-7);
            foreach (var stock in Stocks(all))
            {
                var calendar = earnings != null && datesReach && !earnings.Waiting.Contains(stock) && earnings.Values.TryGetValue(stock, out var saved) ? saved : null;
                IReadOnlyList<DateOnly>? filedOn = filed != null && !filed.Waiting.Contains(stock) && filed.Values.TryGetValue(stock, out var list)
                    ? [.. list.Select(f => f.FiledOn)] : null;
                // A stock whose list of forms was never saved has no entry: it is skipped, never taken to have no buyers
                IReadOnlyList<InsiderBuy>? buys = forms != null && forms.TryGetValue(stock, out var theirs) ? SignalContextRules.Buys(theirs) : null;
                facts[stock] = new SymbolFacts(calendar == null ? null : [.. calendar.Select(e => e.Date)], filedOn,
                    calendar == null ? null : FirstDays(calendar), buys);
            }
        }

        /// <summary>
        /// The first market day each set of results could be traded on: the next market day when they came out after
        /// the close, the day itself when before the open, and both when the calendar gives no time of day
        /// </summary>
        public static List<DateOnly> FirstDays(IReadOnlyList<EarningsDate> calendar)
        {
            var days = new List<DateOnly>();
            foreach (var report in calendar)
            {
                var same = MarketCalendar.IsMarketDay(report.Date) ? report.Date : MarketCalendar.NextMarketDay(report.Date);
                var next = MarketCalendar.NextMarketDay(report.Date);
                if (report.Hour == EarningsHours.BeforeOpen) days.Add(same);
                else if (report.Hour == EarningsHours.AfterClose) days.Add(next);
                else days.AddRange([same, next]);
            }
            return [.. days.Distinct().Order()];
        }

        private async Task<ScanRegime?> RegimeAsync(BarSeries? spy, DateOnly day, CancellationToken cancellationToken)
        {
            var breadth = await market.GetBreadthAsync(day, cancellationToken);
            if (spy == null && breadth == null) return null;
            static decimal? At(double[] series) => double.IsNaN(series[^1]) ? null : Math.Round((decimal)series[^1], 2, MidpointRounding.AwayFromZero);
            return new ScanRegime(spy == null ? null : At(spy.Close), spy is { Count: >= 200 } ? At(Indicators.Sma(spy.Close, 200)) : null,
                spy is { Count: >= 50 } ? At(Indicators.Sma(spy.Close, 50)) : null, breadth?.Advancers, breadth?.Decliners);
        }

        /// <summary>The bars one run reads, and what is worked out from them once</summary>
        public sealed class Night(IReadOnlyDictionary<string, BarHistory> history, IReadOnlyList<DividendPaid> dividends)
        {
            private readonly Dictionary<(string, DateOnly), BarSeries?> series = [];
            private readonly Dictionary<int, Dictionary<DateOnly, PriceBar>> after = [];

            public bool Has(string symbol) => history.ContainsKey(symbol);

            /// <summary>A stock's bars up to and including <paramref name="day"/>, adjusted for the splits known by then. Null when it has no bar that day.</summary>
            public BarSeries? Series(string symbol, DateOnly day)
            {
                if (series.TryGetValue((symbol, day), out var made)) return made;
                BarSeries? result = null;
                if (history.TryGetValue(symbol, out var saved))
                {
                    var bars = MarketBars.Adjusted(saved.Bars, saved.Splits, day);
                    if (bars.Count > 0 && bars[^1].Date == day) result = BarSeries.From(bars);
                }
                return series[(symbol, day)] = result;
            }

            /// <summary>A stock's bar on a day after a signal fired, in the prices of the firing day</summary>
            public PriceBar? BarFor(Signal signal, DateOnly day)
            {
                if (!after.TryGetValue(signal.SignalId, out var bars))
                {
                    bars = history.TryGetValue(signal.Symbol, out var saved)
                        ? MarketBars.InPricesOf(saved.Bars.Where(b => b.Date > signal.FiredOn), saved.Splits, signal.FiredOn).ToDictionary(b => b.Date)
                        : [];
                    // A signal made this run has no id yet; it is asked about once at most before it has one
                    if (signal.SignalId != 0) after[signal.SignalId] = bars;
                }
                return bars.TryGetValue(day, out var bar) ? bar : null;
            }

            /// <summary>The market's change from the close before <paramref name="entered"/> to the close of <paramref name="left"/>, in percent</summary>
            public decimal? MarketChange(DateOnly entered, DateOnly left)
            {
                if (!history.TryGetValue(Market, out var spy)) return null;
                var bars = MarketBars.Adjusted(spy.Bars, spy.Splits, left);
                var before = bars.LastOrDefault(b => b.Date < entered);
                var end = bars.LastOrDefault(b => b.Date <= left);
                if (before.Close <= 0 || end.Close <= 0 || end.Date < entered) return null;
                return Math.Round((end.Close - before.Close) / before.Close * 100, 2, MidpointRounding.AwayFromZero);
            }

            /// <summary>Cash dividends that went ex after the entry day, up to the exit: a share, in the prices of the firing day</summary>
            public decimal Dividends(Signal signal, DateOnly entered, DateOnly left)
            {
                IReadOnlyList<SplitFound> splits = history.TryGetValue(signal.Symbol, out var saved) ? saved.Splits : [];
                return dividends.Where(d => d.Symbol == signal.Symbol && d.ExDate > entered && d.ExDate <= left)
                    .Sum(d => Math.Round(d.Cash / MarketBars.FactorBetween(d.ExDate, signal.FiredOn, splits), 6, MidpointRounding.AwayFromZero));
            }
        }
    }
}
