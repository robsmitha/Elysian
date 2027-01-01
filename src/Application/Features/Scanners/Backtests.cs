using System.Diagnostics;
using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Scanners
{
    public static class BacktestWords
    {
        public const string UsesFacts = "Its rule asks about filings or insiders' forms, and those aren't kept for past days, so it can't be replayed.";
        public const string NotOnYet = "Turn it on first: a backtest replays the rule as you have it.";
        public const string Wait = "Queued. It runs within about ten minutes.";

        public const string AnyDay = "The same trigger, invalidation, target and time, started on every day of the same history whether or not the rule matched. "
            + "The levels alone set most of a rate, so this is what the rule has to be compared with.";

        /// <summary>Printed with every backtest: why it says less than it looks</summary>
        public static readonly IReadOnlyList<string> Biases =
        [
            "Today's list. These are the stocks you hold and watch now, chosen knowing how they've done. Stocks you dropped, or that stopped trading, aren't here.",
            "Many tries on the same data. Every scanner and every version is tried on the same two years. With enough tries, something always looks good.",
            "One stretch of market. Whatever the last two years were, they were one kind of market.",
            "No costs. No spread, commission or slippage, and the open is taken as tradable at its printed price.",
            "Little context. Short interest and company reports are looked up as they stood that day. The news and other filings of the time aren't.",
            "Signals cluster. A market-wide drop fails every pullback at once. The ranges treat each signal as separate, so they are narrower than they ought to be.",
        ];

        /// <summary>Added for a rule that compares a stock with its sector</summary>
        public const string TodaysSector = "Today's sector. Each stock is compared with the sector fund it belongs to now, on every past day.";

        /// <summary>Added for a rule about results dates</summary>
        public const string ResultsAsReported = "Results dates. The day each company did report is used, as if it had been known ahead. Dates are usually set weeks before, and some move. "
            + "Days the saved dates don't reach are skipped.";

        public static IReadOnlyList<string> BiasesFor(ScanRule? rule) => rule == null ? Biases
            : [.. Biases, .. ScanRuleFormat.UsesSector(rule) ? [TodaysSector] : Array.Empty<string>(), .. ScanRuleFormat.UsesFacts(rule) ? [ResultsAsReported] : Array.Empty<string>()];

        public const string ByFact = "The backtest's matches by what could be known about the company that day: a mark against it, or none. Labelled apart from the live record, and never part of it.";

        public const string ReadAs = "Best read as a test of the code and a first look at how often the rule matches, not as evidence that it works.";
    }

    /// <param name="Rate">Hits over those that were entered and have an exit, in percent</param>
    public record AnyDayModel(int Days, int Closed, int Hits, int Invalidated, int Expired, int NeverTriggered, int? HitPercent, string Explain);

    /// <param name="State">none, queued, running, done or failed</param>
    /// <param name="CantRun">Why this scanner can't be backtested, when it can't</param>
    /// <param name="Record">The backtest's signals, counted as the live ones are and never with them</param>
    public record BacktestModel(string State, string? CantRun, string? Says, DateTimeOffset? QueuedAt, DateTimeOffset? FinishedAt, DateOnly? FromDay, DateOnly? ThroughDay,
        int Stocks, int StockDays, ScanRecordModel Record, AnyDayModel? AnyDay, IReadOnlyDictionary<string, int> SkippedWhy, IReadOnlyList<string> Biases, string ReadAs,
        IReadOnlyList<BacktestFactSplit>? ByFact = null);

    /// <summary>
    /// Replays a scanner's rule over the saved bars of the person's stocks, a day at a time, with the same evaluator and
    /// the same outcome rules as the night's scan: on each day the rule is handed the bars up to that day and nothing
    /// later, in that day's prices. What it finds is written as signals with the source "backtest", which no live count
    /// or rate ever includes. Running it again adds only what isn't there and moves on outcomes that weren't finished;
    /// like a live signal, a backtest signal is never changed or deleted.
    /// </summary>
    public class BacktestService(ElysianContext context, IMarketBars market, ScanStocks stocks, PastFactsReader past, TimeProvider clock)
    {
        public const int MostRunsAJob = 2;
        public const string TooFewBars = "too few bars to judge any day";

        /// <summary>The person's queued runs, oldest first, a couple a job. A run that died is taken again after 15 minutes.</summary>
        /// <returns>How many ran</returns>
        public async Task<int> RunQueuedAsync(string userId, CancellationToken cancellationToken)
        {
            var stale = clock.GetUtcNow() - ScanService.RetakeAfter;
            var waiting = await context.BacktestRuns
                .Where(r => r.UserId == userId && (r.State == BacktestRun.Queued || (r.State == BacktestRun.Running && r.StartedAt < stale)))
                .OrderBy(r => r.QueuedAt).ThenBy(r => r.BacktestRunId).Take(MostRunsAJob).ToListAsync(cancellationToken);
            var ran = 0;
            foreach (var run in waiting)
            {
                if (!await ClaimAsync(run, stale, cancellationToken)) continue;
                try
                {
                    await RunAsync(run, cancellationToken);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // Nothing half-written is kept: what the run had added goes, and the run says only what kind of error it was
                    context.ChangeTracker.Clear();
                    var failed = await context.BacktestRuns.FirstAsync(r => r.BacktestRunId == run.BacktestRunId, cancellationToken);
                    failed.State = BacktestRun.Failed;
                    failed.Error = e.GetType().Name;
                    failed.FinishedAt = clock.GetUtcNow();
                    await context.SaveChangesAsync(cancellationToken);
                }
                ran++;
            }
            return ran;
        }

        private async Task<bool> ClaimAsync(BacktestRun run, DateTimeOffset stale, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            if (context.Database.IsRelational())
            {
                var taken = await context.BacktestRuns
                    .Where(r => r.BacktestRunId == run.BacktestRunId && (r.State == BacktestRun.Queued || (r.State == BacktestRun.Running && r.StartedAt < stale)))
                    .ExecuteUpdateAsync(s => s.SetProperty(r => r.State, BacktestRun.Running).SetProperty(r => r.StartedAt, now), cancellationToken);
                if (taken == 0) return false;
                await context.Entry(run).ReloadAsync(cancellationToken);
                return true;
            }
            run.State = BacktestRun.Running;
            run.StartedAt = now;
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }

        private async Task RunAsync(BacktestRun run, CancellationToken cancellationToken)
        {
            var watch = Stopwatch.StartNew();
            var userId = run.UserId;
            var version = await context.ScannerVersions.AsNoTracking()
                .FirstAsync(v => v.ScannerVersionId == run.ScannerVersionId && v.UserId == userId, cancellationToken);
            var scanner = await context.Scanners.AsNoTracking().FirstAsync(s => s.ScannerId == run.ScannerId && s.UserId == userId, cancellationToken);
            var rule = ScanRuleFormat.Parse(version.RuleJson, out _) ?? throw new InvalidOperationException("The rule can't be read");
            if (ScanRuleFormat.CantReplay(rule)) throw new InvalidOperationException("The rule asks for facts that aren't kept for past days");

            // What an earlier run of this version already wrote: found again, never written twice
            var stored = (await context.SignalOutcomes.Include(o => o.Signal)
                .Where(o => o.UserId == userId && o.Signal.ScannerVersionId == version.ScannerVersionId && o.Signal.Source == Signal.Backtest)
                .ToListAsync(cancellationToken)).ToDictionary(o => (o.Signal.Symbol, o.Signal.FiredOn));

            var replay = await ReplayAsync(userId, rule, scanner, version, stored, ScanService.HistoryDays, null, null, cancellationToken);
            var (tally, skipped) = (replay.Tally, replay.Skipped);

            var byFact = rule.Up ? await ByFactAsync(replay.Matches, cancellationToken) : [];

            run.State = BacktestRun.Done;
            run.FactsJson = byFact.Count == 0 ? null : JsonSerializer.Serialize(byFact, ScanService.Json);
            run.FinishedAt = clock.GetUtcNow();
            run.FromDay = replay.First;
            run.ThroughDay = replay.Through;
            run.Stocks = tally.Stocks;
            run.StockDays = tally.StockDays;
            run.Signals = tally.Signals;
            run.Added = tally.Added;
            run.BaseDays = tally.BaseDays;
            run.BaseHits = tally.BaseHits;
            run.BaseInvalidated = tally.BaseInvalidated;
            run.BaseExpired = tally.BaseExpired;
            run.BaseNeverTriggered = tally.BaseNeverTriggered;
            run.Engine = Indicators.Version;
            run.SkippedJson = skipped.Count == 0 ? null : JsonSerializer.Serialize(skipped, ScanService.Json);
            run.Milliseconds = (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds);
            run.Error = null;
            await context.SaveChangesAsync(cancellationToken);
        }

        public const int TryDays = 60;

        /// <param name="Found">What matched, each followed as far as the bars go. Nothing here was written anywhere.</param>
        public sealed record TryResult(int Stocks, int StockDays, DateOnly? FromDay, DateOnly? ThroughDay, IReadOnlyList<SignalOutcome> Found,
            IReadOnlyDictionary<string, int> Skipped);

        /// <summary>
        /// "Try it on the last 60 days": a rule that isn't saved yet, replayed over the newest 60 market days of the
        /// person's stocks by the same code as a backtest. Nothing is written.
        /// </summary>
        public async Task<TryResult> TryAsync(string userId, ScanRule rule, CancellationToken cancellationToken)
        {
            var found = new List<SignalOutcome>();
            var scanner = new Scanner { UserId = userId, Name = rule.Name, Lists = Scanner.AllLists };
            // Enough bars for the rule's longest look-back before the first of the 60 days, with room for holidays
            var history = (int)((ScanRuleFormat.BarsNeeded(rule) + TryDays) * 1.5) + 30;
            // A rule that isn't saved has no lists of its own: it is tried on everything the person holds, watches and lists
            var replay = await ReplayAsync(userId, rule, scanner, new ScannerVersion { UserId = userId }, [], history, TryDays, found, cancellationToken);
            return new TryResult(replay.Tally.Stocks, replay.Tally.StockDays, replay.First, replay.Through, found, replay.Skipped);
        }

        private sealed record Replay(Tally Tally, DateOnly? First, DateOnly? Through, SortedDictionary<string, int> Skipped, IReadOnlyList<Match> Matches);

        /// <summary>A match and how it came out, whether this run wrote it or an earlier one did</summary>
        /// <param name="Company">A company rather than a fund, which files no such reports</param>
        private sealed record Match(SignalOutcome Outcome, IReadOnlyList<SplitFound> Splits, bool Company);

        /// <summary>
        /// The matches split by each fact that can be looked up for a past day. Worked out from facts public before the day
        /// each matched, and kept with the run: no signal is changed by it.
        /// </summary>
        private async Task<List<BacktestFactSplit>> ByFactAsync(IReadOnlyList<Match> matches, CancellationToken cancellationToken)
        {
            if (matches.Count == 0) return [];
            var companies = matches.Where(m => m.Company).Select(m => m.Outcome.Signal.Symbol).Distinct().Order(StringComparer.Ordinal).ToList();
            var known = await past.ReadAsync(companies, matches.Min(m => m.Outcome.Signal.FiredOn).AddDays(-90), cancellationToken);
            var judged = matches.Select(m =>
            {
                var facts = known.GetValueOrDefault(m.Outcome.Signal.Symbol);
                var day = m.Outcome.Signal.FiredOn;
                return (m.Outcome, Short: facts == null ? null : CompanyFactRules.ShortInterest(true, day, facts.ShortInterest),
                    Quality: facts?.Concepts == null ? null : CompanyFactRules.QualityRow(true, day, facts.Concepts, m.Splits));
            }).ToList();
            BacktestFactSplit Split(string kind, Func<(SignalOutcome Outcome, ContextRow? Short, ContextRow? Quality), ContextRow?> row)
            {
                ScanRecordModel Of(Func<ContextRow, bool> which) => ScannerPages.Record(judged.Where(j => row(j) is ContextRow r && which(r))
                    .Select(j => (false, j.Outcome.State, j.Outcome.Outcome, j.Outcome.ResultR)));
                return new BacktestFactSplit(kind, Of(r => r.Stance == Stances.Contradicts), Of(r => r.Stance != Stances.Contradicts), judged.Count(j => row(j) == null));
            }
            return [Split(ContextKinds.ShortInterest, j => j.Short), Split(ContextKinds.Quality, j => j.Quality)];
        }

        /// <param name="lastDays">Only the newest so many market days are judged; null for every day there are enough bars for</param>
        /// <param name="found">Given: what matches is put here and nothing is written. Null: it is written as backtest signals.</param>
        private async Task<Replay> ReplayAsync(string userId, ScanRule rule, Scanner scanner, ScannerVersion version,
            Dictionary<(string, DateOnly), SignalOutcome> stored, int historyDays, int? lastDays, List<SignalOutcome>? found, CancellationToken cancellationToken)
        {
            var lists = await stocks.ListsAsync(userId, cancellationToken);
            var over = found != null ? lists.Mine() : lists.For(scanner.Lists);
            var (usesSector, usesFunds) = (ScanRuleFormat.UsesSector(rule), ScanRuleFormat.UsesFunds(rule));

            var today = MarketTime.NewYorkDate(clock.GetUtcNow());
            var from = today.AddDays(-historyDays);
            var history = await market.GetAsync([.. over.Append(ScanService.Market).Concat(usesSector || usesFunds ? StockLists.SectorFundSymbols : [])], from, today,
                cancellationToken);
            var dividends = await market.GetDividendsAsync([.. over], from, cancellationToken);
            var night = new ScanService.Night(history, dividends);

            // Every stock is walked to the same last day: the newest bar saved for any of them
            var through = history.Values.Where(h => h.Bars.Count > 0).Select(h => h.Bars.Max(b => b.Date)).DefaultIfEmpty(default).Max();
            BarSeries? Whole(string symbol) => history.TryGetValue(symbol, out var saved) && saved.Bars.Count > 0 && through != default
                ? BarSeries.From(MarketBars.Adjusted(saved.Bars, saved.Splits, through))
                : null;
            var spy = Whole(ScanService.Market);

            // A stock's sector is the one it is in today: its industry isn't kept for past days
            var sectors = new SectorBook();
            if (usesSector) await stocks.ReadSectorsAsync(over, lists, sectors, cancellationToken);
            var sectorSeries = new Dictionary<string, BarSeries?>(StringComparer.Ordinal);
            BarSeries? SectorOf(string symbol)
            {
                if (sectors.Fund.GetValueOrDefault(symbol) is not string fund) return null;
                return sectorSeries.TryGetValue(fund, out var made) ? made : sectorSeries[fund] = Whole(fund);
            }

            // The sector funds as they stood on a day, made once a day for every stock
            Dictionary<string, BarSeries>? allFunds = null;
            if (usesFunds)
            {
                allFunds = new(StringComparer.Ordinal);
                foreach (var fund in StockLists.SectorFundSymbols)
                {
                    if (Whole(fund) is BarSeries series) allFunds[fund] = series;
                }
            }
            var fundsOnDay = new Dictionary<DateOnly, IReadOnlyDictionary<string, BarSeries>>();
            IReadOnlyDictionary<string, BarSeries>? FundsOn(DateOnly day)
            {
                if (allFunds == null) return null;
                if (fundsOnDay.TryGetValue(day, out var known)) return known;
                var asOf = new Dictionary<string, BarSeries>(StringComparer.Ordinal);
                foreach (var (fund, series) in allFunds)
                {
                    if (series.AsOf(day) is BarSeries upTo) asOf[fund] = upTo;
                }
                return fundsOnDay[day] = asOf;
            }

            // Results dates as they came out; a fund reports none
            var results = ScanRuleFormat.UsesFacts(rule)
                ? await past.ResultsAsync([.. over.Where(lists.Companies.Contains)], from, today, cancellationToken) : new Dictionary<string, PastResults>();

            DateOnly? notBefore = null;
            if (lastDays is int days && through != default)
            {
                var day = through;
                for (var i = 1; i < days; i++) day = MarketCalendar.PreviousMarketDay(day);
                notBefore = day;
            }

            var skipped = new SortedDictionary<string, int>(StringComparer.Ordinal);
            void Skip(string reason) => skipped[reason] = skipped.GetValueOrDefault(reason) + 1;

            var needed = ScanRuleFormat.BarsNeeded(rule);
            var now = clock.GetUtcNow();
            var tally = new Tally();
            DateOnly? first = null;
            var matches = new List<Match>();
            foreach (var symbol in over)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (usesSector && sectors.Unread.Contains(symbol))
                {
                    Skip(ScanEvaluator.SectorUnread);
                    continue;
                }
                if (!history.TryGetValue(symbol, out var saved) || saved.Bars.Count == 0)
                {
                    Skip(ScanService.NoBars);
                    continue;
                }
                var raw = saved.Bars.OrderBy(b => b.Date).ToList();
                if (raw.Count < needed)
                {
                    Skip(TooFewBars);
                    continue;
                }
                tally.Stocks++;
                var reports = results.GetValueOrDefault(symbol);
                Func<DateOnly, SymbolFacts?> factsOn = !ScanRuleFormat.UsesFacts(rule) ? _ => null
                    : reports != null ? reports.At : _ => new SymbolFacts([], [], [], []);
                Walk(symbol, raw, saved.Splits, through, spy, usesSector ? SectorOf(symbol) : null, FundsOn, rule, needed, scanner, version, userId, stored, night, now,
                    tally, Skip, notBefore, found, factsOn, o => matches.Add(new Match(o, saved.Splits, lists.Companies.Contains(symbol))), ref first);
            }
            return new Replay(tally, first, through == default ? null : through, skipped, matches);
        }

        private sealed class Tally
        {
            public int Stocks, StockDays, Signals, Added, BaseDays, BaseHits, BaseInvalidated, BaseExpired, BaseNeverTriggered;
        }

        /// <summary>One stock, from its first day with enough bars to the last day saved, as the nights would have gone: outcomes first, then the rule</summary>
        private void Walk(string symbol, List<PriceBar> raw, IReadOnlyList<SplitFound> splits, DateOnly through, BarSeries? spy, BarSeries? sector,
            Func<DateOnly, IReadOnlyDictionary<string, BarSeries>?> fundsOn, ScanRule rule, int needed,
            Scanner scanner, ScannerVersion version, string userId, Dictionary<(string, DateOnly), SignalOutcome> stored, ScanService.Night night,
            DateTimeOffset now, Tally tally, Action<string> skip, DateOnly? notBefore, List<SignalOutcome>? found,
            Func<DateOnly, SymbolFacts?> factsOn, Action<SignalOutcome> matched, ref DateOnly? first)
        {
            var at = new Dictionary<DateOnly, int>(raw.Count);
            for (var i = 0; i < raw.Count; i++) at[raw[i].Date] = i;
            // With no split in these bars, every day's prices are the bars as saved, and one series serves each day's prefix
            var split = splits.Any(s => s.Date > raw[0].Date && s.Date <= through);
            var whole = split ? null : BarSeries.From(raw);

            PriceBar? BarIn(DateOnly day, DateOnly pricesOf)
            {
                if (!at.TryGetValue(day, out var i)) return null;
                return split ? MarketBars.InPricesOf([raw[i]], splits, pricesOf)[0] : raw[i];
            }

            // Signals being followed: at most one still open, and any that have an exit but whose time isn't up
            var following = new List<(SignalOutcome Replayed, SignalOutcome? Kept)>();

            var start = raw[needed - 1].Date;
            if (notBefore is DateOnly earliest && earliest > start) start = MarketCalendar.IsMarketDay(earliest) ? earliest : MarketCalendar.NextMarketDay(earliest);
            for (var day = start; day <= through; day = MarketCalendar.NextMarketDay(day))
            {
                for (var f = following.Count - 1; f >= 0; f--)
                {
                    var (replayed, kept) = following[f];
                    var firedOn = replayed.Signal.FiredOn;
                    ScanService.Advance(replayed, day, d => BarIn(d, firedOn), night, now);
                    if (!replayed.Complete) continue;
                    Keep(replayed, kept);
                    following.RemoveAt(f);
                }

                if (!at.TryGetValue(day, out var index)) continue;
                var bars = whole != null ? whole.Upto(index + 1) : BarSeries.From(MarketBars.Adjusted(raw.GetRange(0, index + 1), splits, day));
                var result = ScanEvaluator.Evaluate(rule, new ScanInput(bars, spy?.AsOf(day), sector?.AsOf(day), factsOn(day), fundsOn(day)));
                if (result.Skipped != null)
                {
                    skip(result.Skipped);
                    continue;
                }
                tally.StockDays++;
                first = first is DateOnly sooner && sooner <= day ? sooner : day;
                AnyDay(rule, bars, day, through, BarIn, tally);

                if (!result.Fired || result.Levels is not SignalLevels levels) continue;
                // As live: a scanner can't fire on a stock while its last signal there is open
                if (following.Any(f => f.Replayed.State != OutcomeStates.Closed)) continue;

                tally.Signals++;
                if (stored.TryGetValue((symbol, day), out var before))
                {
                    // Written by an earlier run: replayed beside it to know when the stock is free again, and to move it on if it wasn't finished
                    var again = new SignalOutcome { Signal = before.Signal, UserId = userId, State = OutcomeStates.Waiting, LastDay = day, UpdatedAt = now };
                    following.Add((again, before));
                    matched(again);
                    continue;
                }
                var detail = new SignalDetail(result.Conditions, levels.TriggerMethod, levels.InvalidationMethod, levels.TargetMethod, levels.RewardToRisk,
                    levels.Expected, null, false, 0, 0);
                var signal = new Signal
                {
                    UserId = userId, ScannerId = scanner.ScannerId, ScannerVersionId = version.ScannerVersionId, Source = Signal.Backtest, FoundLate = false,
                    Symbol = symbol, Timeframe = rule.Timeframe, FiredOn = day, Direction = rule.Direction, CloseAtFire = levels.Close, Atr = levels.Atr,
                    TriggerKind = levels.TriggerKind, TriggerLevel = levels.Trigger, ValidBars = levels.ValidBars, InvalidationLevel = levels.Invalidation,
                    TargetLevel = levels.Target, HorizonBars = levels.HorizonBars, Engine = Indicators.Version,
                    DetailJson = JsonSerializer.Serialize(detail, ScanService.Json), CreatedAt = now,
                };
                signal.RecordHash = ScanService.RecordHash(signal);
                var outcome = new SignalOutcome { Signal = signal, UserId = userId, State = OutcomeStates.Waiting, LastDay = day, UpdatedAt = now };
                if (found != null) found.Add(outcome);
                else context.SignalOutcomes.Add(outcome);
                following.Add((outcome, null));
                matched(outcome);
                tally.Added++;
            }

            // Still inside their time when the bars ran out: kept as they stand, and moved on by the next run
            foreach (var (replayed, kept) in following) Keep(replayed, kept);
        }

        /// <summary>An outcome an earlier run left unfinished takes what the replay found. A finished one is never touched.</summary>
        private void Keep(SignalOutcome replayed, SignalOutcome? kept)
        {
            if (kept == null || kept.Complete) return;
            replayed.SignalOutcomeId = kept.SignalOutcomeId;
            replayed.SignalId = kept.SignalId;
            replayed.ClosedAt = kept.ClosedAt ?? replayed.ClosedAt;
            context.Entry(kept).CurrentValues.SetValues(replayed);
        }

        /// <summary>The rule's own levels, started on this day whatever the rule said of it, and followed to an outcome</summary>
        private static void AnyDay(ScanRule rule, BarSeries bars, DateOnly day, DateOnly through, Func<DateOnly, DateOnly, PriceBar?> barIn, Tally tally)
        {
            var levels = ScanEvaluator.Levels(rule, bars, Indicators.Atr(bars.High, bars.Low, bars.Close, ScanRuleFormat.LevelAtr));
            if (levels == null) return;
            var tracked = new TrackedSignal(rule.Up, day, levels.TriggerKind, levels.Trigger, levels.ValidBars, levels.Invalidation, levels.Target, levels.HorizonBars);
            var outcome = new SignalOutcome { State = OutcomeStates.Waiting, LastDay = day };
            for (var next = MarketCalendar.NextMarketDay(day); next <= through && outcome.State != OutcomeStates.Closed; next = MarketCalendar.NextMarketDay(next))
            {
                SignalTracker.Advance(tracked, outcome, next, barIn(next, day));
            }
            // One the bars ran out on isn't counted: it has no outcome yet
            if (outcome.State != OutcomeStates.Closed) return;
            switch (outcome.Outcome)
            {
                case Outcomes.HitTarget: tally.BaseHits++; break;
                case Outcomes.Invalidated: tally.BaseInvalidated++; break;
                case Outcomes.Expired: tally.BaseExpired++; break;
                case Outcomes.NeverTriggered: tally.BaseNeverTriggered++; break;
                default: return;
            }
            tally.BaseDays++;
        }

        // ---- For the pages

        /// <summary>The newest run of a scanner's current version and what its signals came to; "none" when it was never run</summary>
        public async Task<BacktestModel> ModelAsync(string userId, int? scannerId, string? ruleJson, CancellationToken cancellationToken)
        {
            int? versionId = scannerId == null ? null : await context.ScannerVersions.AsNoTracking().Where(v => v.UserId == userId && v.ScannerId == scannerId)
                .OrderByDescending(v => v.Version).Select(v => (int?)v.ScannerVersionId).FirstOrDefaultAsync(cancellationToken);
            var rule = ScanRuleFormat.Parse(ruleJson, out _);
            var cant = rule != null && ScanRuleFormat.CantReplay(rule) ? BacktestWords.UsesFacts : scannerId == null || versionId == null ? BacktestWords.NotOnYet : null;
            var biases = BacktestWords.BiasesFor(rule);
            var none = new BacktestModel("none", cant, null, null, null, null, null, 0, 0, ScannerPages.Record([]), null, new Dictionary<string, int>(),
                biases, BacktestWords.ReadAs);
            if (scannerId == null || versionId == null) return none;

            var runs = await context.BacktestRuns.AsNoTracking().Where(r => r.UserId == userId && r.ScannerVersionId == versionId)
                .OrderByDescending(r => r.QueuedAt).ThenByDescending(r => r.BacktestRunId).Take(5).ToListAsync(cancellationToken);
            if (runs.Count == 0) return none;
            var newest = runs[0];
            // The figures are the last finished run's; a newer one that is waiting or failed only changes what the page says
            var done = runs.FirstOrDefault(r => r.State == BacktestRun.Done);

            var rows = await context.SignalOutcomes.AsNoTracking()
                .Where(o => o.UserId == userId && o.Signal.ScannerVersionId == versionId && o.Signal.Source == Signal.Backtest)
                .Select(o => new { o.State, o.Outcome, o.ResultR }).ToListAsync(cancellationToken);
            var record = ScannerPages.Record(rows.Select(r => (false, r.State, r.Outcome, r.ResultR)));

            AnyDayModel? anyDay = null;
            if (done is { BaseDays: > 0 })
            {
                var closed = done.BaseHits + done.BaseInvalidated + done.BaseExpired;
                anyDay = new AnyDayModel(done.BaseDays, closed, done.BaseHits, done.BaseInvalidated, done.BaseExpired, done.BaseNeverTriggered,
                    closed == 0 ? null : (int)Math.Round(100m * done.BaseHits / closed, MidpointRounding.AwayFromZero), BacktestWords.AnyDay);
            }
            var says = newest.State switch
            {
                BacktestRun.Queued or BacktestRun.Running => BacktestWords.Wait,
                BacktestRun.Failed => "The last run didn't finish. Nothing from it was kept.",
                _ => null,
            };
            var why = done?.SkippedJson == null ? [] : JsonSerializer.Deserialize<Dictionary<string, int>>(done.SkippedJson, ScanService.Json) ?? [];
            return new BacktestModel(newest.State, cant, says, newest.QueuedAt, done?.FinishedAt, done?.FromDay, done?.ThroughDay, done?.Stocks ?? 0,
                done?.StockDays ?? 0, record, anyDay, why, biases, BacktestWords.ReadAs,
                done?.FactsJson == null ? null : JsonSerializer.Deserialize<List<BacktestFactSplit>>(done.FactsJson, ScanService.Json));
        }
    }

    /// <summary>
    /// Queues a backtest of a scanner's rule as the person has it. It runs with the night's job, within about ten
    /// minutes, and the scanner's page then shows it beside the live record. Asking again while one waits changes nothing.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record RunBacktestCommand(string Key) : IRequest<ScannerPageModel>;

    public class RunBacktestCommandHandler(ElysianContext context, ScannerPages pages, ISender sender, TimeProvider clock)
        : IRequestHandler<RunBacktestCommand, ScannerPageModel>
    {
        public async Task<ScannerPageModel> Handle(RunBacktestCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var userId = pages.UserId;
            Scanner scanner;
            if (ScannerKeys.OwnId(request.Key) is int ownId)
            {
                scanner = await context.Scanners.AsNoTracking().FirstOrDefaultAsync(s => s.ScannerId == ownId && s.UserId == userId && s.Key == null, cancellationToken)
                    ?? throw new NotFoundException();
            }
            else
            {
                if (ReadyMadeScanners.Find(request.Key ?? "") is not ReadyMadeScanner made) throw new NotFoundException();
                scanner = await context.Scanners.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId && s.Key == made.Key, cancellationToken)
                    ?? throw new ConflictException(ScanRuleFormat.Parse(made.RuleJson, out _) is ScanRule asMade && ScanRuleFormat.CantReplay(asMade)
                        ? BacktestWords.UsesFacts : BacktestWords.NotOnYet);
            }
            var version = await context.ScannerVersions.AsNoTracking().Where(v => v.UserId == userId && v.ScannerId == scanner.ScannerId)
                .OrderByDescending(v => v.Version).FirstOrDefaultAsync(cancellationToken) ?? throw new ConflictException(BacktestWords.NotOnYet);
            // The rule as the person has it is the one replayed
            if (ScanRuleFormat.Parse(version.RuleJson, out _) is ScanRule rule && ScanRuleFormat.CantReplay(rule)) throw new ConflictException(BacktestWords.UsesFacts);

            var waiting = await context.BacktestRuns.AnyAsync(r => r.UserId == userId && r.ScannerVersionId == version.ScannerVersionId
                && (r.State == BacktestRun.Queued || r.State == BacktestRun.Running), cancellationToken);
            if (!waiting)
            {
                context.BacktestRuns.Add(new BacktestRun
                {
                    UserId = userId, ScannerId = scanner.ScannerId, ScannerVersionId = version.ScannerVersionId, State = BacktestRun.Queued, QueuedAt = clock.GetUtcNow(),
                });
                await context.SaveChangesAsync(cancellationToken);
            }
            return await sender.Send(new GetScannerQuery(ScannerKeys.For(scanner)), cancellationToken);
        }
    }
}
