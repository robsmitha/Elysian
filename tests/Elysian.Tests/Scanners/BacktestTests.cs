using System.Text.Json;
using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Elysian.Infrastructure.Services.Market;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Assistant;
using Elysian.Tests.Briefings;
using Elysian.Tests.Investments;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Result = Elysian.Application.Features.Scanners.Engine.Outcomes;

namespace Elysian.Tests.Scanners
{
    /// <summary>
    /// What the scanner tests that need a person, their stocks and saved bars share. ACME and OTHR are made-up stocks with
    /// made-up bars: ACME climbs for a year, falls 3% on Monday Dec 14, 2026 and then, if the week goes on, rises to the target.
    /// </summary>
    public abstract class ScanTestBase : IDisposable
    {
        protected const string Me = "person-1";
        protected const string Them = "person-2";
        protected static readonly DateOnly Monday = ScanKit.Monday;
        protected static readonly DateOnly Tuesday = Monday.AddDays(1);
        protected static readonly DateOnly Wednesday = Monday.AddDays(2);

        protected readonly BriefingClock clock = new(Evening(Monday));
        protected readonly TestHost host;
        protected readonly PlatformContext platform = MarketTestKit.Platform();
        protected readonly Dictionary<string, List<PriceBar>> bars = new(StringComparer.Ordinal);
        protected readonly LineLogger log = new();
        private protected readonly BacktestTests.NoFacts facts = new();
        private protected readonly MadeUpRecord onRecord = new();
        private protected readonly MadeUpCompany company = new();

        protected ScanTestBase()
        {
            host = new TestHost(TestHost.Principal(Me, "me@example.com"), clock: clock);
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("ACME", 40, 3_200, "equity"));
            host.Context.WatchListItems.Add(new WatchListItem { UserId = Me, Symbol = "OTHR", Name = "Other Co", Kind = "stock", AddedAt = clock.Now });
            host.Context.SaveChanges();

            Stock("ACME", ScanKit.Climb(261, MarketCalendar.PreviousMarketDay(Monday)).Then(-0.03));
            Stock("OTHR", ScanKit.Climb(262, Monday, start: 30));
            Stock("SPY", ScanKit.Climb(262, Monday, start: 400, step: 0.0003));
            Saved(Monday);
        }

        public void Dispose()
        {
            host.Dispose();
            platform.Dispose();
        }

        protected static DateTimeOffset Evening(DateOnly day) => new(day.ToDateTime(new TimeOnly(20, 45)), TimeSpan.FromHours(-5));

        protected void Stock(string symbol, List<PriceBar> made)
        {
            bars[symbol] = made;
            foreach (var bar in made) Save(symbol, bar);
            platform.SaveChanges();
        }

        protected void Save(string symbol, PriceBar bar) => platform.MarketBars.Add(new MarketBar
        {
            Symbol = symbol, TradingDate = bar.Date, Open = bar.Open, High = bar.High, Low = bar.Low, Close = bar.Close, Volume = (long)bar.Volume, SavedAt = clock.Now,
        });

        protected void Next(string symbol, double change)
        {
            bars[symbol].Then(change);
            Save(symbol, bars[symbol][^1]);
            platform.SaveChanges();
        }

        protected void Saved(DateOnly day)
        {
            platform.MarketHistoryDays.Add(new MarketHistoryDay { TradingDate = day, Bars = 9_000, Kept = true, FetchedAt = clock.Now });
            platform.SaveChanges();
        }

        /// <summary>Tuesday is quiet and Wednesday reaches the target</summary>
        protected void TheWeekGoesOn()
        {
            Next("ACME", 0.002);
            Next("OTHR", 0.002);
            Next("SPY", 0.001);
            Saved(Tuesday);
            Next("ACME", 0.03);
            Next("OTHR", 0.002);
            Next("SPY", 0.004);
            Saved(Wednesday);
        }

        protected ScannerPages Pages() => new(host.Context, host.ClaimsPrincipalAccessor, new MarketBarsReader(platform),
            Options.Create(new ScannersSettings { Tenants = ["test"] }), host.TenantAccessor);

        protected ScanStocks Stocks() => new(host.Context, facts);

        protected ScanService Scans() => new(host.Context, new MarketBarsReader(platform), facts, facts, onRecord, Stocks(), onRecord, clock);

        protected BacktestService Backtests() => new(host.Context, new MarketBarsReader(platform), Stocks(), new PastFactsReader(company, company), clock);

        /// <summary>The offline stand-in for Claude's batches: nothing in these tests calls anyone</summary>
        protected readonly Elysian.Infrastructure.Assistant.FakeAssistantBatch batches = new();

        /// <summary>The site's money for AI in a month, and other briefing settings the reader shares</summary>
        protected readonly BriefingsSettings briefingHost = new();

        /// <summary>The host's switch for the scanners' AI</summary>
        protected bool readingOn = true;

        protected ScannersSettings ReadingHost() => new() { Tenants = ["test"], Reading = readingOn };

        protected ScanReader Reader(ScannerPages? pages = null, Elysian.Application.Interfaces.IFilingData? filed = null,
            Elysian.Application.Interfaces.IFilingText? text = null) =>
            new(host.Context, pages ?? Pages(), Stocks(), facts, filed ?? facts, new Elysian.Infrastructure.Services.FixedTenantSettings<BriefingsSettings>(briefingHost),
                Options.Create(ReadingHost()), clock, new Logger<ScanReader>(new LoggerFactory([log])), batches, text);

        protected ScanMyStocksCommandHandler MyScan(ScanService? scans = null) =>
            new(scans ?? Scans(), Backtests(), Pages(), Reader(), new Logger<ScanMyStocksCommandHandler>(new LoggerFactory([log])));

        protected Task<ScannerListModel> TurnAsync(string key, bool on = true) =>
            new SetScannerStateCommandHandler(host.Context, Pages(), clock).Handle(new SetScannerStateCommand(key, on), default);

        protected Task<ScannerPageModel> PageAsync(string key) => new GetScannerQueryHandler(Pages(), Backtests()).Handle(new GetScannerQuery(key), default);

        protected Task<ScannerPageModel> QueueAsync(string key)
        {
            var sender = new QuerySender();
            sender.Handle(new GetScannerQueryHandler(Pages(), Backtests()));
            return new RunBacktestCommandHandler(host.Context, Pages(), sender, clock).Handle(new RunBacktestCommand(key), default);
        }

        protected async Task<BacktestRun> RunAsync(string key = ScanKit.Oversold)
        {
            await QueueAsync(key);
            Assert.Equal(1, await Backtests().RunQueuedAsync(Me, default));
            return host.Context.BacktestRuns.AsNoTracking().OrderBy(r => r.BacktestRunId).Last();
        }

        protected List<SignalOutcome> Replayed() => [.. host.Context.SignalOutcomes.AsNoTracking().Include(o => o.Signal)
            .Where(o => o.Signal.Source == Signal.Backtest).OrderBy(o => o.Signal.FiredOn).ThenBy(o => o.Signal.Symbol)];

        protected List<SignalOutcome> Live() => [.. host.Context.SignalOutcomes.AsNoTracking().Include(o => o.Signal)
            .Where(o => o.Signal.Source == Signal.Live).OrderBy(o => o.SignalId)];
    }

    /// <summary>
    /// Backtests (robsmitha.com docs/market-scanners-plan.md, Part 5): the same rule replayed over saved bars, kept apart
    /// from what the night's scan found. ACME and OTHR are made-up stocks with made-up bars: ACME climbs for a year,
    /// falls 3% on Monday Dec 14, 2026 and then rises to the target.
    /// </summary>
    public sealed class BacktestTests : ScanTestBase
    {
        // ---- Asking for one

        [Fact]
        public async Task A_backtest_is_queued_once_and_only_for_a_scanner_that_is_the_person_s()
        {
            Assert.Equal(BacktestWords.NotOnYet, (await Assert.ThrowsAsync<ConflictException>(() => QueueAsync(ScanKit.Oversold))).Message);
            await Assert.ThrowsAsync<NotFoundException>(() => QueueAsync("no-such-scanner"));
            Assert.Equal(("none", BacktestWords.NotOnYet), ((await PageAsync(ScanKit.Oversold)).Backtest.State, (await PageAsync(ScanKit.Oversold)).Backtest.CantRun));

            await TurnAsync(ScanKit.Oversold);
            var page = await QueueAsync(ScanKit.Oversold);

            Assert.Equal((BacktestRun.Queued, BacktestWords.Wait), (page.Backtest.State, page.Backtest.Says));
            Assert.Null(page.Backtest.CantRun);
            Assert.Equal(0, page.Backtest.Record.Signals);
            // Asking again while it waits changes nothing
            await QueueAsync(ScanKit.Oversold);
            var run = Assert.Single(host.Context.BacktestRuns.AsNoTracking());
            Assert.Equal((Me, BacktestRun.Queued, clock.Now), (run.UserId, run.State, run.QueuedAt));
        }

        [Fact]
        public async Task A_rule_that_asks_about_filings_can_t_be_replayed_and_says_why()
        {
            await TurnAsync(ScanKit.UnusualVolume);

            Assert.Equal(BacktestWords.UsesFacts, (await Assert.ThrowsAsync<ConflictException>(() => QueueAsync(ScanKit.UnusualVolume))).Message);
            Assert.Equal(BacktestWords.UsesFacts, (await PageAsync(ScanKit.UnusualVolume)).Backtest.CantRun);
            Assert.Empty(host.Context.BacktestRuns);
        }

        // ---- What it finds

        [Fact]
        public async Task It_finds_what_the_rule_matched_and_follows_each_to_its_outcome()
        {
            TheWeekGoesOn();
            clock.Now = Evening(Wednesday);
            await TurnAsync(ScanKit.Oversold);

            var run = await RunAsync();

            Assert.Equal((BacktestRun.Done, 2, 1, 1, Wednesday, Indicators.Version), (run.State, run.Stocks, run.Signals, run.Added, run.ThroughDay, run.Engine));
            Assert.Null(run.Error);
            Assert.True(run.StockDays > 100);
            Assert.True(run.FromDay < Monday);
            var outcome = Assert.Single(Replayed());
            var signal = outcome.Signal;
            Assert.Equal((Me, "ACME", Monday, Signal.Backtest, false, "up"), (signal.UserId, signal.Symbol, signal.FiredOn, signal.Source, signal.FoundLate, signal.Direction));
            Assert.Equal(ScanService.RecordHash(signal), signal.RecordHash);
            Assert.Equal((OutcomeStates.Closed, Result.HitTarget, Tuesday, Wednesday, signal.TargetLevel),
                (outcome.State, outcome.Outcome, outcome.EntryDate, outcome.ExitDate, outcome.ExitPrice));
            Assert.Equal(bars["ACME"][^2].Open, outcome.EntryPrice);
            Assert.NotNull(outcome.SpyChangePercent);

            var page = await PageAsync(ScanKit.Oversold);
            Assert.Equal((BacktestRun.Done, 2, run.StockDays, Wednesday), (page.Backtest.State, page.Backtest.Stocks, page.Backtest.StockDays, page.Backtest.ThroughDay));
            Assert.Null(page.Backtest.Says);
            Assert.Equal((1, 1, 1, 100, "too few to say"), (page.Backtest.Record.Signals, page.Backtest.Record.Closed, page.Backtest.Record.Hits,
                page.Backtest.Record.HitPercent, page.Backtest.Record.Caution));
            var line = Assert.Single(page.BacktestSignals);
            Assert.Equal(("ACME", true), (line.Symbol, line.Backtest));
            Assert.EndsWith("\u00b7 backtest", line.Line);
            // Its own page says what it is, and counts it with the backtest's, not the live ones
            var own = await Pages().SignalAsync(line.SignalId, default);
            Assert.Equal(ScannerWords.FromBacktest, own.BacktestNote);
            Assert.StartsWith("Matched on the daily close of", own.FiredLine);
            Assert.Equal((1, 1), (own.AllStocks.Signals, own.ThisStock.Hits));
            // It was never there to trade
            Assert.False(own.CanMark);
            var refused = await Assert.ThrowsAsync<ConflictException>(() =>
                new MarkSignalCommandHandler(host.Context, Pages(), clock).Handle(new MarkSignalCommand(line.SignalId, true, null, null), default));
            Assert.Equal(MarkWords.LiveOnly, refused.Message);
            Assert.Equal(BacktestWords.Biases, page.Backtest.Biases);
            Assert.Equal(BacktestWords.ReadAs, page.Backtest.ReadAs);
        }

        [Fact]
        public async Task Nothing_it_finds_is_ever_counted_or_shown_as_live()
        {
            TheWeekGoesOn();
            clock.Now = Evening(Wednesday);
            await TurnAsync(ScanKit.Oversold);
            await RunAsync();

            var page = await PageAsync(ScanKit.Oversold);
            Assert.Equal(0, page.Scanner.Record.Signals);
            Assert.Empty(page.Signals);
            var overview = await Pages().OverviewAsync(default);
            Assert.Empty(overview.New.Concat(overview.Open).Concat(overview.Closed).Concat(overview.NeedsALook));
            Assert.All(overview.Scanners, s => Assert.Equal(0, s.Record.Signals));

            // And the night's scan neither follows a replayed signal nor is held back by one
            host.Context.SignalOutcomes.Single().Complete = false;
            host.Context.SignalOutcomes.Single().State = OutcomeStates.Open;
            host.Context.SaveChanges();
            var before = JsonSerializer.Serialize(Replayed()[0], NoCycles);
            Next("ACME", -0.05);
            Next("ACME", -0.05);
            Next("SPY", 0.001);
            Next("SPY", 0.001);
            Saved(Wednesday.AddDays(1));
            Saved(Wednesday.AddDays(2));
            clock.Now = Evening(Wednesday.AddDays(2));

            var counts = await Scans().ScanAsync(Me, default);

            Assert.Equal((1, 0), (counts.NewSignals, counts.Closed));
            Assert.Equal("ACME", Assert.Single(Live()).Signal.Symbol);
            Assert.Equal(before, JsonSerializer.Serialize(Replayed()[0], NoCycles));
        }

        private static readonly JsonSerializerOptions NoCycles = new() { ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles };

        [Fact]
        public async Task It_agrees_with_the_night_s_scan_about_the_same_days()
        {
            // Live, a night at a time
            await TurnAsync(ScanKit.Oversold);
            await Scans().ScanAsync(Me, default);
            Next("ACME", 0.002);
            Next("OTHR", 0.002);
            Next("SPY", 0.001);
            Saved(Tuesday);
            clock.Now = Evening(Tuesday);
            await Scans().ScanAsync(Me, default);
            Next("ACME", 0.03);
            Next("OTHR", 0.002);
            Next("SPY", 0.004);
            Saved(Wednesday);
            clock.Now = Evening(Wednesday);
            await Scans().ScanAsync(Me, default);

            // The same days, replayed afterwards
            await RunAsync();

            var live = Assert.Single(Live());
            var replayed = Assert.Single(Replayed());
            static object Fired(Signal s) => (s.Symbol, s.FiredOn, s.Direction, s.CloseAtFire, s.Atr, s.TriggerKind, s.TriggerLevel, s.ValidBars, s.InvalidationLevel,
                s.TargetLevel, s.HorizonBars, s.Engine);
            static object Became(SignalOutcome o) => (o.State, o.Outcome, o.EntryDate, o.EntryPrice, o.EnteredAtOpen, o.ExitDate, o.ExitPrice, o.BarsHeld, o.ResultPercent,
                o.ResultR, o.HighSince, o.LowSince, o.LastDay, o.SpyChangePercent, o.Note);
            Assert.Equal(Fired(live.Signal), Fired(replayed.Signal));
            Assert.Equal(Became(live), Became(replayed));
            Assert.Equal(Result.HitTarget, replayed.Outcome);
            // Two records of one event, each its own, and the live one untouched by the replay
            Assert.NotEqual(live.Signal.RecordHash, replayed.Signal.RecordHash);
            Assert.Equal((1, 1), ((await PageAsync(ScanKit.Oversold)).Scanner.Record.Signals, (await PageAsync(ScanKit.Oversold)).Backtest.Record.Signals));
        }

        [Fact]
        public async Task Running_it_again_adds_only_what_is_new_and_never_changes_a_signal()
        {
            Next("ACME", 0.002);
            Next("SPY", 0.001);
            Saved(Tuesday);
            clock.Now = Evening(Tuesday);
            await TurnAsync(ScanKit.Oversold);
            var first = await RunAsync();
            // Entered on Tuesday and still inside its time when the bars ran out
            var open = Assert.Single(Replayed());
            Assert.Equal((OutcomeStates.Open, Tuesday, false), (open.State, open.EntryDate, open.Complete));
            var fired = JsonSerializer.Serialize(open.Signal);

            // The same bars again: nothing new
            var again = await RunAsync();
            Assert.Equal((first.Signals, 0, first.StockDays), (again.Signals, again.Added, again.StockDays));
            Assert.Single(Replayed());

            // A day more: the one that was open is moved on, and its signal is as it was written
            Next("ACME", 0.03);
            Next("SPY", 0.004);
            Saved(Wednesday);
            clock.Now = Evening(Wednesday);
            var later = await RunAsync();

            Assert.Equal(0, later.Added);
            var closed = Assert.Single(Replayed());
            Assert.Equal((open.SignalOutcomeId, open.SignalId), (closed.SignalOutcomeId, closed.SignalId));
            Assert.Equal((OutcomeStates.Closed, Result.HitTarget, Wednesday), (closed.State, closed.Outcome, closed.ExitDate));
            Assert.NotNull(closed.ClosedAt);
            Assert.Equal(fired, JsonSerializer.Serialize(closed.Signal));
            Assert.Equal(3, host.Context.BacktestRuns.Count());
        }

        [Fact]
        public async Task A_day_s_answer_doesn_t_depend_on_anything_after_it()
        {
            await TurnAsync(ScanKit.Oversold);
            // First: history that ends on the firing day
            await RunAsync();
            var alone = JsonSerializer.Serialize(Assert.Single(Replayed()).Signal);

            // Then the same history with a week of wild days after it, and a split
            host.Context.SignalOutcomes.RemoveRange(host.Context.SignalOutcomes);
            host.Context.Signals.RemoveRange(host.Context.Signals);
            host.Context.SaveChanges();
            foreach (var change in new[] { 0.21, -0.3, 0.4, -0.25, 0.1 })
            {
                Next("ACME", change);
                Next("SPY", -change / 4);
            }
            platform.MarketSplits.Add(new MarketSplit { Symbol = "ACME", EffectiveDate = Monday.AddDays(3), Factor = 2, DetectedAt = clock.Now, Source = MarketSplit.FromMassive });
            platform.SaveChanges();
            clock.Now = Evening(Monday.AddDays(7));
            await RunAsync();

            var withMore = Replayed().Single(o => o.Signal.FiredOn == Monday).Signal;
            Assert.Equal(Levels(alone), Levels(JsonSerializer.Serialize(withMore)));
        }

        /// <summary>A signal as it was written, without the row's own id and time</summary>
        private static string Levels(string signalJson)
        {
            var read = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(signalJson)!;
            foreach (var key in new[] { nameof(Signal.SignalId), nameof(Signal.CreatedAt) }) read.Remove(key);
            return JsonSerializer.Serialize(read);
        }

        [Fact]
        public async Task The_same_levels_started_on_any_day_are_counted_beside_it()
        {
            TheWeekGoesOn();
            clock.Now = Evening(Wednesday);
            await TurnAsync(ScanKit.Oversold);

            var run = await RunAsync();

            // Every day counted has one outcome; a day whose time hadn't run out when the bars ended isn't counted
            Assert.True(run.BaseDays > 50);
            Assert.Equal(run.BaseDays, run.BaseHits + run.BaseInvalidated + run.BaseExpired + run.BaseNeverTriggered);
            Assert.True(run.BaseDays < run.StockDays);
            var anyDay = (await PageAsync(ScanKit.Oversold)).Backtest.AnyDay!;
            Assert.Equal((run.BaseDays, run.BaseHits, run.BaseHits + run.BaseInvalidated + run.BaseExpired), (anyDay.Days, anyDay.Hits, anyDay.Closed));
            Assert.InRange(anyDay.HitPercent!.Value, 0, 100);
            Assert.Equal(BacktestWords.AnyDay, anyDay.Explain);

            // The same bars give the same count
            var again = await RunAsync();
            Assert.Equal((run.BaseDays, run.BaseHits, run.BaseInvalidated, run.BaseExpired), (again.BaseDays, again.BaseHits, again.BaseInvalidated, again.BaseExpired));
        }

        [Fact]
        public async Task A_stock_with_too_little_history_is_left_out_and_counted_by_its_reason()
        {
            host.Context.WatchListItems.Add(new WatchListItem { UserId = Me, Symbol = "NEWB", Name = "Newly Listed", Kind = "stock", AddedAt = clock.Now });
            host.Context.WatchListItems.Add(new WatchListItem { UserId = Me, Symbol = "NONE", Name = "Not Tracked Yet", Kind = "stock", AddedAt = clock.Now });
            host.Context.SaveChanges();
            Stock("NEWB", ScanKit.Climb(140, Monday));
            await TurnAsync(ScanKit.Oversold);

            var run = await RunAsync();

            Assert.Equal(2, run.Stocks);
            var why = (await PageAsync(ScanKit.Oversold)).Backtest.SkippedWhy;
            Assert.Equal((1, 1), (why[BacktestService.TooFewBars], why[ScanService.NoBars]));
            Assert.DoesNotContain("NEWB", run.SkippedJson);
        }

        // ---- When it runs, and whose it is

        [Fact]
        public async Task The_night_s_job_runs_what_is_queued_as_the_person_and_logs_counts_only()
        {
            await TurnAsync(ScanKit.Oversold);
            await Scans().ScanAsync(Me, default);
            await QueueAsync(ScanKit.Oversold);
            host.ClaimsPrincipalAccessor.Principal = null;

            var sender = new QuerySender();
            sender.Handle(MyScan());
            var job = new RunMarketScanCommandHandler(host.Context, new AsEachPerson(sender, host.ClaimsPrincipalAccessor),
                Options.Create(new ScannersSettings { Tenants = ["test"] }), host.TenantAccessor, new Logger<RunMarketScanCommandHandler>(new LoggerFactory([log])));
            var summary = await job.Handle(new RunMarketScanCommand(), default);

            Assert.EndsWith(", 1 backtest run", summary);
            Assert.Equal(BacktestRun.Done, host.Context.BacktestRuns.AsNoTracking().Single().State);
            Assert.Single(Replayed());
            Assert.All(log.Lines.Append(summary), line => Assert.DoesNotMatch("ACME|OTHR|person-", line));
            Assert.Equal(RunMarketScanCommandHandler.NothingToDo, await job.Handle(new RunMarketScanCommand(), default));
        }

        private sealed class AsEachPerson(ISender sender, ClaimsPrincipalAccessor accessor) : IPersonScope
        {
            public async Task<T> RunAsync<T>(string subject, Func<ISender, CancellationToken, Task<T>> work, CancellationToken cancellationToken)
            {
                accessor.Principal = PersonScope.Principal(subject);
                try
                {
                    return await work(sender, cancellationToken);
                }
                finally
                {
                    accessor.Principal = null;
                }
            }
        }

        [Fact]
        public async Task A_run_that_fails_keeps_nothing_and_says_only_what_kind_of_error_it_was()
        {
            await TurnAsync(ScanKit.Oversold);
            await QueueAsync(ScanKit.Oversold);
            // The version it was queued for is gone
            host.Context.ScannerVersions.RemoveRange(host.Context.ScannerVersions);
            host.Context.SaveChanges();

            Assert.Equal(1, await Backtests().RunQueuedAsync(Me, default));

            var run = host.Context.BacktestRuns.AsNoTracking().Single();
            Assert.Equal((BacktestRun.Failed, nameof(InvalidOperationException)), (run.State, run.Error));
            Assert.NotNull(run.FinishedAt);
            Assert.Empty(Replayed());
            // It isn't tried again by itself
            Assert.Equal(0, await Backtests().RunQueuedAsync(Me, default));
        }

        [Fact]
        public async Task A_run_that_died_is_taken_again_after_15_minutes_and_not_before()
        {
            await TurnAsync(ScanKit.Oversold);
            await QueueAsync(ScanKit.Oversold);
            var run = host.Context.BacktestRuns.Single();
            run.State = BacktestRun.Running;
            run.StartedAt = clock.Now;
            host.Context.SaveChanges();

            clock.Now += TimeSpan.FromMinutes(14);
            Assert.Equal(0, await Backtests().RunQueuedAsync(Me, default));
            clock.Now += TimeSpan.FromMinutes(2);
            Assert.Equal(1, await Backtests().RunQueuedAsync(Me, default));
            Assert.Equal(BacktestRun.Done, host.Context.BacktestRuns.AsNoTracking().Single().State);
        }

        [Fact]
        public async Task A_person_s_backtests_are_theirs_alone()
        {
            await TurnAsync(ScanKit.Oversold);
            await RunAsync();

            host.ClaimsPrincipalAccessor.Principal = TestHost.Principal(Them, "them@example.com");
            var theirs = await PageAsync(ScanKit.Oversold);
            Assert.Equal("none", theirs.Backtest.State);
            Assert.Empty(theirs.BacktestSignals);
            Assert.Equal(0, await Backtests().RunQueuedAsync(Them, default));
            var id = Replayed()[0].SignalId;
            await Assert.ThrowsAsync<NotFoundException>(() => Pages().SignalAsync(id, default));

            var (other, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Other" });
            Assert.Equal(0, other.BacktestRuns.Count() + other.Signals.Count());
        }

        // ---- Words

        [Fact]
        public void What_a_backtest_says_about_itself_promises_nothing()
        {
            var promises = new Regex(@"\b(will|won't|guarantee\w*|buy|buys|buying|sell|sells|selling|should|must|recommend\w*|profit\w*)\b", RegexOptions.IgnoreCase);
            var words = BacktestWords.Biases.Concat([BacktestWords.ReadAs, BacktestWords.AnyDay, BacktestWords.UsesFacts, BacktestWords.NotOnYet, BacktestWords.Wait, ScannerWords.FromBacktest,
                MarkWords.LiveOnly, MarkWords.NoteTooLong, MarkWords.DayOutOfRange, MarkWords.Split, MarkWords.RecordOnly, ReadyMadeScanners.PopularNotSupported]).ToList();

            Assert.Equal(6, BacktestWords.Biases.Count);
            Assert.All(words, text => Assert.False(promises.IsMatch(text), text));
            Assert.Contains("not as evidence that it works", BacktestWords.ReadAs);
        }

        /// <summary>
        /// Results dates, a stock's industry and the symbol search answer only from what a test puts in them, and no
        /// made-up stock has filed an 8-K: nothing is ever asked of a provider.
        /// </summary>
        internal sealed class NoFacts : IMarketData, IFilingData
        {
            /// <summary>Each made-up stock's results calendar; a stock that isn't here has an empty one</summary>
            public Dictionary<string, List<EarningsDate>> Earnings { get; } = new(StringComparer.Ordinal);

            /// <summary>Every stock whose results dates were asked for, in order</summary>
            public List<string> AskedEarnings { get; } = [];

            /// <summary>Analysts' counts and headlines; a stock that isn't here couldn't be read</summary>
            public Dictionary<string, List<AnalystRatings>> Ratings { get; } = new(StringComparer.Ordinal);
            public Dictionary<string, List<NewsHeadline>> News { get; } = new(StringComparer.Ordinal);

            private static Task<DataBatch<IReadOnlyList<T>>> From<T>(IReadOnlyCollection<string> symbols, Dictionary<string, List<T>> known) =>
                Task.FromResult(new DataBatch<IReadOnlyList<T>>(symbols.Where(known.ContainsKey).ToDictionary(s => s, s => (IReadOnlyList<T>)[.. known[s]], StringComparer.Ordinal),
                    symbols.Where(s => !known.ContainsKey(s)).ToHashSet(StringComparer.Ordinal), null, false));

            /// <summary>Each made-up stock's industry; null for one with none. A stock that isn't here can't be read.</summary>
            public Dictionary<string, string?> Industries { get; } = new(StringComparer.Ordinal);

            /// <summary>Every stock whose industry was asked for, in order</summary>
            public List<string> AskedIndustries { get; } = [];

            /// <summary>What the symbol search knows</summary>
            public List<SymbolMatch> Known { get; } = [];

            public Task<DataBatch<IReadOnlyList<EarningsDate>>> GetEarningsAsync(IReadOnlyCollection<string> symbols, DateOnly today, MarketCaller caller, CancellationToken cancellationToken, TimeSpan? freshFor = null)
            {
                Assert.Equal(MarketCaller.Job, caller);
                AskedEarnings.AddRange(symbols);
                return Task.FromResult(new DataBatch<IReadOnlyList<EarningsDate>>(
                    symbols.ToDictionary(s => s, s => (IReadOnlyList<EarningsDate>)[.. Earnings.GetValueOrDefault(s, [])], StringComparer.Ordinal), new HashSet<string>(), null, false));
            }
            public Task<DataBatch<IReadOnlyList<CompanyFiling>>> GetAsync(IReadOnlyCollection<string> stocks, MarketCaller caller, CancellationToken cancellationToken, TimeSpan? refreshWithin = null) =>
                Task.FromResult(new DataBatch<IReadOnlyList<CompanyFiling>>(stocks.ToDictionary(s => s, _ => (IReadOnlyList<CompanyFiling>)[], StringComparer.Ordinal), new HashSet<string>(), null, false));
            public Task<MarketState> GetMarketStateAsync(MarketCaller caller, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<DataBatch<MarketMetric>> GetMetricsAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken, TimeSpan? freshFor = null, bool withKeyNumbers = false) => throw new NotSupportedException();
            public Task<SymbolSearch> SearchAsync(string query, CancellationToken cancellationToken) =>
                Task.FromResult(new SymbolSearch([.. Known.Where(m => m.Symbol.StartsWith(query, StringComparison.OrdinalIgnoreCase))], null, false));
            public Task<IReadOnlySet<string>> SplitOnAsync(IReadOnlyCollection<string> symbols, DateOnly day, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<QuoteBatch> GetQuotesAsync(IReadOnlyCollection<string> symbols, MarketState market, MarketCaller caller, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<DataBatch<CompanyProfile>> GetProfilesAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken)
            {
                AskedIndustries.AddRange(symbols);
                return Task.FromResult(new DataBatch<CompanyProfile>(
                    symbols.Where(Industries.ContainsKey).ToDictionary(s => s, s => new CompanyProfile(s, "MADE UP", Industries[s]), StringComparer.Ordinal),
                    symbols.Where(s => !Industries.ContainsKey(s)).ToHashSet(StringComparer.Ordinal), null, false));
            }
            public Task<DataBatch<IReadOnlyList<EpsQuarter>>> GetEpsAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<DataBatch<IReadOnlyList<AnalystRatings>>> GetRatingsAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken) => From(symbols, Ratings);
            public Task<DataBatch<IReadOnlyList<InsiderTrade>>> GetInsiderTradesAsync(IReadOnlyCollection<string> symbols, DateOnly today, MarketCaller caller, CancellationToken cancellationToken, TimeSpan? freshFor = null) => throw new NotSupportedException();
            public Task<DataBatch<IReadOnlyList<NewsHeadline>>> GetNewsAsync(IReadOnlyCollection<string> symbols, DateOnly today, bool marketOpen, MarketCaller caller, CancellationToken cancellationToken, TimeSpan? freshFor = null) => From(symbols, News);
            public Task<PriceHistory> GetClosesAsync(string symbol, DateOnly from, CancellationToken cancellationToken) => Task.FromResult(new PriceHistory([], []));
            public Task<DataBatch<IReadOnlyList<string>>> GetPeersAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken) => throw new NotSupportedException();
        }
    }
}
