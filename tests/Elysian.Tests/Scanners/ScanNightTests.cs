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
    /// The night's scan and the pages it feeds (robsmitha.com docs/market-scanners-plan.md, Part 8). ACME, OTHR and NEWB
    /// are made-up stocks with made-up bars: ACME climbs for a year and falls 3% on Monday Dec 14, 2026, which is the
    /// day "Oversold in an uptrend" matches it.
    /// </summary>
    public sealed class ScanNightTests : IDisposable
    {
        private const string Me = "person-1";
        private const string Them = "person-2";
        private static readonly DateOnly Monday = ScanKit.Monday;
        private static readonly DateOnly Tuesday = Monday.AddDays(1);
        private static readonly DateOnly Wednesday = Monday.AddDays(2);
        private static readonly DateOnly Thursday = Monday.AddDays(3);

        private readonly BriefingClock clock = new(Evening(Monday));
        private readonly TestHost host;
        private readonly PlatformContext platform = MarketTestKit.Platform();
        private readonly Dictionary<string, List<PriceBar>> bars = new(StringComparer.Ordinal);
        private readonly FakeFacts facts = new();
        private readonly LineLogger log = new();
        private List<string> listed = ["test"];

        public ScanNightTests()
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

        /// <summary>8:45 PM in New York: the day's file is out and the next open is hours away</summary>
        private static DateTimeOffset Evening(DateOnly day) => new(day.ToDateTime(new TimeOnly(20, 45)), TimeSpan.FromHours(-5));

        private void Stock(string symbol, List<PriceBar> made)
        {
            bars[symbol] = made;
            foreach (var bar in made) Save(symbol, bar);
            platform.SaveChanges();
        }

        private void Save(string symbol, PriceBar bar) => platform.MarketBars.Add(new MarketBar
        {
            Symbol = symbol, TradingDate = bar.Date, Open = bar.Open, High = bar.High, Low = bar.Low, Close = bar.Close, Volume = (long)bar.Volume, SavedAt = clock.Now,
        });

        /// <summary>The stock's next market day: its close this far from the last</summary>
        private PriceBar Next(string symbol, double change, decimal? volume = null)
        {
            bars[symbol].Then(change, volume);
            Save(symbol, bars[symbol][^1]);
            platform.SaveChanges();
            return bars[symbol][^1];
        }

        /// <summary>The history job saved the day's file</summary>
        private void Saved(DateOnly day)
        {
            platform.MarketHistoryDays.Add(new MarketHistoryDay { TradingDate = day, Bars = 9_000, Kept = true, FetchedAt = clock.Now });
            platform.SaveChanges();
        }

        private ScannerPages Pages() => new(host.Context, host.ClaimsPrincipalAccessor, new MarketBarsReader(platform),
            Options.Create(new ScannersSettings { Tenants = listed }), host.TenantAccessor);

        private readonly MadeUpRecord onRecord = new();

        private ScanService Service() => new(host.Context, new MarketBarsReader(platform), facts, facts, onRecord, new ScanStocks(host.Context, facts), onRecord, clock);

        private BacktestService Backtests() => new(host.Context, new MarketBarsReader(platform), new ScanStocks(host.Context, facts), new PastFactsReader(new MadeUpCompany(), new MadeUpCompany()), clock);

        private Task<ScanCounts> ScanAsync(string who = Me) => Service().ScanAsync(who, default);

        /// <summary>One person's night as the job runs it. The assistant's reading is off here, as it is until the host turns it on.</summary>
        private ScanMyStocksCommandHandler MyScan(ScanService scans) => new(scans, Backtests(), Pages(),
            new ScanReader(host.Context, Pages(), new ScanStocks(host.Context, facts), facts, facts,
                new Elysian.Infrastructure.Services.FixedTenantSettings<BriefingsSettings>(new BriefingsSettings()), Options.Create(new ScannersSettings { Tenants = listed }), clock,
                new Logger<ScanReader>(new LoggerFactory([log])), new Elysian.Infrastructure.Assistant.FakeAssistantBatch()),
            new Logger<ScanMyStocksCommandHandler>(new LoggerFactory([log])));

        private Task<ScannerListModel> TurnAsync(string key, bool on = true) =>
            new SetScannerStateCommandHandler(host.Context, Pages(), clock).Handle(new SetScannerStateCommand(key, on), default);

        private List<SignalOutcome> Outcomes() => [.. host.Context.SignalOutcomes.AsNoTracking().Include(o => o.Signal).OrderBy(o => o.SignalId)];

        private ScanRun Run(DateOnly day) => host.Context.ScanRuns.AsNoTracking().Single(r => r.TradingDate == day);

        private static Dictionary<string, int> Why(ScanRun run) => run.SkippedJson == null ? [] : JsonSerializer.Deserialize<Dictionary<string, int>>(run.SkippedJson)!;

        // ---- A night

        [Fact]
        public async Task A_match_is_written_once_with_its_levels_and_an_outcome_still_to_come()
        {
            await TurnAsync(ScanKit.Oversold);

            var counts = await ScanAsync();

            Assert.Equal(new ScanCounts(1, 2, 0, 1, 0, 1, false), counts);
            var outcome = Assert.Single(Outcomes());
            var signal = outcome.Signal;
            Assert.Equal((Me, "ACME", Monday, "up", "day", Signal.Live, false), (signal.UserId, signal.Symbol, signal.FiredOn, signal.Direction, signal.Timeframe, signal.Source, signal.FoundLate));
            Assert.Equal(bars["ACME"][^1].Close, signal.CloseAtFire);
            Assert.Equal("next_open", signal.TriggerKind);
            Assert.Null(signal.TriggerLevel);
            Assert.True(signal.InvalidationLevel < signal.CloseAtFire && signal.CloseAtFire < signal.TargetLevel);
            Assert.True(signal.Atr > 0);
            Assert.Equal(5, signal.HorizonBars);
            Assert.Equal(Indicators.Version, signal.Engine);
            Assert.Equal(ScanService.RecordHash(signal), signal.RecordHash);

            var detail = ScannerPages.Detail(signal)!;
            Assert.Equal(2, detail.Conditions.Count);
            Assert.True(detail.Held);
            Assert.NotNull(detail.Regime?.SpyClose);
            Assert.NotNull(detail.Expected);

            // Nothing about how it turned out exists yet
            Assert.Equal((OutcomeStates.Waiting, Monday, Me), (outcome.State, outcome.LastDay, outcome.UserId));
            Assert.Null(outcome.Outcome);
            Assert.Null(outcome.EntryPrice);

            var run = Run(Monday);
            Assert.NotNull(run.FinishedAt);
            Assert.Equal((1, 2, 2, 0, 1, 0, 1, false), (run.Scanners, run.Stocks, run.Checked, run.Skipped, run.NewSignals, run.Closed, run.StillOpen, run.Late));
            Assert.NotNull(run.RegimeJson);
        }

        [Fact]
        public async Task Running_the_night_again_adds_nothing()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();

            Assert.Equal(ScanCounts.None, await ScanAsync());
            Assert.Equal(ScanCounts.None, await ScanAsync());

            Assert.Single(Outcomes());
            Assert.Equal(1, host.Context.ScanRuns.Count());
        }

        [Fact]
        public async Task The_next_night_enters_at_the_open_and_the_scanner_can_t_fire_there_again_while_that_is_open()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            // A small fall: the rule still holds on ACME, and neither level is reached
            var tuesday = Next("ACME", -0.005);
            Next("OTHR", 0.002);
            Next("SPY", 0.001);
            Saved(Tuesday);
            clock.Now = Evening(Tuesday);
            Assert.True(ScanEvaluator.Evaluate(ScanKit.Rule(ScanKit.Oversold), new ScanInput(BarSeries.From(bars["ACME"]))).Fired);

            var counts = await ScanAsync();

            Assert.Equal(0, counts.NewSignals);
            var outcome = Assert.Single(Outcomes());
            Assert.Equal(OutcomeStates.Open, outcome.State);
            Assert.Equal((Tuesday, tuesday.Open, true), (outcome.EntryDate, outcome.EntryPrice, outcome.EnteredAtOpen));
            Assert.Equal(1, Why(Run(Tuesday))[ScanService.StillOpen]);
            Assert.Equal(1, Run(Tuesday).Checked);
        }

        [Fact]
        public async Task A_signal_that_closed_tonight_frees_its_stock_for_a_new_one_tonight()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            // A second 3% fall: entered at the open, through the invalidation the same day, and the rule holds again at the close
            Next("ACME", -0.03);
            Next("OTHR", 0.002);
            Next("SPY", 0.001);
            Saved(Tuesday);
            clock.Now = Evening(Tuesday);

            var counts = await ScanAsync();

            Assert.Equal((1, 1), (counts.Closed, counts.NewSignals));
            var outcomes = Outcomes();
            Assert.Equal(2, outcomes.Count);
            Assert.Equal((OutcomeStates.Closed, Result.Invalidated, Tuesday), (outcomes[0].State, outcomes[0].Outcome, outcomes[0].ExitDate));
            Assert.Equal(-1m, outcomes[0].ResultR);
            Assert.NotNull(outcomes[0].ClosedAt);
            Assert.Equal((OutcomeStates.Waiting, Tuesday), (outcomes[1].State, outcomes[1].Signal.FiredOn));
        }

        [Fact]
        public async Task A_signal_never_changes_after_it_fires_whatever_happens_to_it()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            var fired = JsonSerializer.Serialize(Outcomes()[0].Signal);

            Next("ACME", 0.002);
            Next("SPY", 0.001);
            Saved(Tuesday);
            clock.Now = Evening(Tuesday);
            await ScanAsync();
            var target = Outcomes()[0].Signal.TargetLevel;
            Next("ACME", 0.03);
            Next("SPY", 0.004);
            Saved(Wednesday);
            clock.Now = Evening(Wednesday);
            await ScanAsync();

            var outcome = Outcomes()[0];
            Assert.Equal((OutcomeStates.Closed, Result.HitTarget, Wednesday, target),
                (outcome.State, outcome.Outcome, outcome.ExitDate, outcome.ExitPrice));
            Assert.Equal(2, outcome.BarsHeld);
            Assert.True(outcome.ResultPercent > 0 && outcome.ResultR > 0);
            // The market over the same days, for comparison with doing nothing
            Assert.NotNull(outcome.SpyChangePercent);
            Assert.Null(outcome.DividendPerShare);

            Assert.Equal(fired, JsonSerializer.Serialize(outcome.Signal));
            Assert.Equal(ScanService.RecordHash(outcome.Signal), outcome.Signal.RecordHash);
        }

        // ---- Nights that didn't go to plan

        [Fact]
        public async Task Missed_nights_are_scanned_later_in_date_order_and_their_signals_marked_found_late()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            // Two nights with no scan. OTHR falls 3% on Wednesday.
            Next("ACME", 0.002);
            Next("OTHR", 0.002);
            Next("SPY", 0.001);
            Saved(Tuesday);
            Next("ACME", 0.002);
            Next("OTHR", -0.03);
            Next("SPY", 0.001);
            Saved(Wednesday);
            // Thursday evening, before Thursday's own file is out
            clock.Now = Evening(Thursday);

            var counts = await ScanAsync();

            Assert.Equal((2, 1), (counts.Days, counts.NewSignals));
            var late = Outcomes().Single(o => o.Signal.Symbol == "OTHR");
            Assert.Equal(Wednesday, late.Signal.FiredOn);
            Assert.True(late.Signal.FoundLate);
            Assert.True(Run(Tuesday).Late && Run(Wednesday).Late);
            Assert.False(Run(Monday).Late);
            // ACME's own signal was moved through both days in order
            var first = Outcomes().Single(o => o.Signal.Symbol == "ACME");
            Assert.Equal((OutcomeStates.Open, Tuesday, Wednesday), (first.State, first.EntryDate, first.LastDay));

            // Found late is counted in its own column and kept out of the rate
            var record = (await Pages().ScannersAsync(default)).Single(s => s.Key == ScanKit.Oversold).Record;
            Assert.Equal((2, 1, 1), (record.Signals, record.FoundLate, record.Open));
        }

        [Fact]
        public async Task Someone_s_first_scan_starts_at_the_newest_day()
        {
            Saved(MarketCalendar.PreviousMarketDay(Monday));
            Saved(MarketCalendar.PreviousMarketDay(MarketCalendar.PreviousMarketDay(Monday)));
            await TurnAsync(ScanKit.Oversold);

            var counts = await ScanAsync();

            Assert.Equal(1, counts.Days);
            Assert.Equal(Monday, Assert.Single(host.Context.ScanRuns).TradingDate);
        }

        [Fact]
        public async Task A_day_whose_file_isn_t_saved_yet_holds_the_nights_after_it()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            Next("ACME", 0.002);
            Next("ACME", 0.002);
            // Wednesday's file is in; Tuesday's was missed and is still to be mended
            Saved(Wednesday);
            clock.Now = Evening(Wednesday);

            var held = await ScanAsync();
            Assert.Equal((0, true), (held.Days, held.Waiting));
            Assert.Equal(OutcomeStates.Waiting, Outcomes()[0].State);

            Saved(Tuesday);
            var counts = await ScanAsync();
            Assert.Equal((2, false), (counts.Days, counts.Waiting));
            Assert.Equal(Tuesday, Outcomes()[0].EntryDate);
        }

        [Fact]
        public async Task A_day_that_never_arrives_is_passed_after_five_market_days()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            // Tuesday never gets a file. The fifth market day after it does.
            var later = Tuesday;
            for (var i = 0; i < ScanService.GiveUpOnADayAfter; i++) later = MarketCalendar.NextMarketDay(later);
            Saved(later);
            clock.Now = Evening(later);

            var counts = await ScanAsync();

            // Tuesday is passed as a day with no bars; the days after it are still inside their wait
            Assert.Equal((1, true), (counts.Days, counts.Waiting));
            var run = Run(Tuesday);
            Assert.Equal((0, 0), (run.Stocks, run.NewSignals));
            Assert.Equal(1, Outcomes()[0].MissingDays);
        }

        [Fact]
        public async Task A_close_without_a_whole_bar_never_makes_a_signal()
        {
            // ACME's Monday is known only as the evening close another provider gives: no open, high, low or volume
            var monday = bars["ACME"][^1];
            platform.MarketBars.Remove(platform.MarketBars.Single(b => b.Symbol == "ACME" && b.TradingDate == Monday));
            platform.MarketCloses.Add(new MarketClose { Symbol = "ACME", TradingDate = Monday, Close = monday.Close, Source = "finnhub", SavedAt = clock.Now });
            platform.SaveChanges();
            await TurnAsync(ScanKit.Oversold);

            var counts = await ScanAsync();

            Assert.Equal(0, counts.NewSignals);
            Assert.Empty(Outcomes());
            Assert.Equal(1, Why(Run(Monday))[ScanService.NoBarThatDay]);
            Assert.Equal(1, Run(Monday).Checked);
        }

        [Fact]
        public async Task A_stock_with_too_little_history_is_skipped_and_counted_by_its_reason()
        {
            host.Context.WatchListItems.Add(new WatchListItem { UserId = Me, Symbol = "NEWB", Name = "Newly Listed", Kind = "stock", AddedAt = clock.Now });
            host.Context.WatchListItems.Add(new WatchListItem { UserId = Me, Symbol = "NONE", Name = "Not Tracked Yet", Kind = "stock", AddedAt = clock.Now });
            host.Context.SaveChanges();
            Stock("NEWB", ScanKit.Climb(140, Monday));
            await TurnAsync(ScanKit.Oversold);

            await ScanAsync();

            var why = Why(Run(Monday));
            Assert.Equal(1, why.Single(w => w.Key.StartsWith("140 bars, needs ")).Value);
            Assert.Equal(1, why[ScanService.NoBars]);
            Assert.Equal((4, 2), (Run(Monday).Stocks, Run(Monday).Skipped));
            // Counts by reason: no stock is named in what is saved about the run
            Assert.DoesNotContain("NEWB", Run(Monday).SkippedJson);
        }

        [Fact]
        public async Task A_scanner_turned_on_after_the_next_open_doesn_t_scan_the_day_before()
        {
            clock.Now = new DateTimeOffset(Tuesday.ToDateTime(new TimeOnly(10, 0)), TimeSpan.FromHours(-5));
            await TurnAsync(ScanKit.Oversold);

            var counts = await ScanAsync();

            Assert.Equal((1, 0), (counts.Days, counts.NewSignals));
            Assert.Equal(0, Run(Monday).Scanners);
            Assert.Empty(Outcomes());
        }

        [Fact]
        public async Task A_run_that_died_is_taken_again_after_15_minutes_and_not_before()
        {
            await TurnAsync(ScanKit.Oversold);
            host.Context.ScanRuns.Add(new ScanRun { UserId = Me, TradingDate = Monday, Timeframe = "day", StartedAt = clock.Now });
            host.Context.SaveChanges();

            clock.Now += TimeSpan.FromMinutes(14);
            Assert.Equal(0, (await ScanAsync()).Days);
            Assert.Empty(Outcomes());

            clock.Now += TimeSpan.FromMinutes(2);
            Assert.Equal((1, 1), ((await ScanAsync()).Days, Outcomes().Count));
            Assert.NotNull(Assert.Single(host.Context.ScanRuns.AsNoTracking()).FinishedAt);
        }

        [Fact]
        public async Task Unusual_volume_asks_about_filings_only_for_the_stock_that_got_that_far()
        {
            // OTHR trades four times its usual volume and barely moves; ACME's day is ordinary for this scanner
            platform.MarketBars.Single(b => b.Symbol == "OTHR" && b.TradingDate == Monday).Volume = 8_000_000;
            platform.SaveChanges();
            await TurnAsync(ScanKit.UnusualVolume);

            facts.Reports["OTHR"] = [MarketCalendar.PreviousMarketDay(Monday)];
            await ScanAsync();
            Assert.Empty(Outcomes());
            Assert.Equal(["OTHR"], facts.Asked);

            // The same night with no 8-K: it fires
            host.Context.ScanRuns.RemoveRange(host.Context.ScanRuns);
            host.Context.SaveChanges();
            facts.Reports.Clear();
            await ScanAsync();
            Assert.Equal("OTHR", Assert.Single(Outcomes()).Signal.Symbol);
        }

        [Fact]
        public async Task What_couldn_t_be_read_tonight_is_a_skip_with_its_reason_not_a_pass()
        {
            platform.MarketBars.Single(b => b.Symbol == "OTHR" && b.TradingDate == Monday).Volume = 8_000_000;
            platform.SaveChanges();
            await TurnAsync(ScanKit.UnusualVolume);
            facts.Unanswered.Add("OTHR");

            await ScanAsync();

            Assert.Empty(Outcomes());
            Assert.Equal(1, Why(Run(Monday))[ScanEvaluator.FilingsUnread]);
        }

        // ---- Splits and dividends inside the window

        [Fact]
        public async Task A_split_inside_the_window_is_read_in_the_prices_of_the_day_the_signal_fired()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            var signal = Outcomes()[0].Signal;
            var tuesday = Next("ACME", 0.002);
            Saved(Tuesday);
            // 2-for-1 on Wednesday: the stored bar is at half the price, on a day the stock rose 3%
            var wednesday = ScanKit.Bar(Wednesday, tuesday.Close / 2, tuesday.Close / 2 * 1.035m, tuesday.Close / 2 * 0.999m, tuesday.Close / 2 * 1.03m, 4_000_000m);
            bars["ACME"].Add(wednesday);
            Save("ACME", wednesday);
            platform.MarketSplits.Add(new MarketSplit { Symbol = "ACME", EffectiveDate = Wednesday, Factor = 2, DetectedAt = clock.Now, Source = MarketSplit.FromMassive });
            platform.SaveChanges();
            Saved(Wednesday);
            clock.Now = Evening(Wednesday);

            await ScanAsync();

            // Read as stored, a price of about $41 would be far under the invalidation. In the firing day's prices it reached the target.
            var outcome = Outcomes()[0];
            Assert.True(wednesday.Low < signal.InvalidationLevel);
            Assert.Equal((Result.HitTarget, signal.TargetLevel), (outcome.Outcome, outcome.ExitPrice));

            // The chart is in the same prices as the levels, and says so
            var page = await Pages().SignalAsync(signal.SignalId, default);
            Assert.NotNull(page.BarsNote);
            Assert.Equal(wednesday.Close * 2, page.Bars[^1].Close);
        }

        [Fact]
        public async Task An_ex_dividend_inside_the_window_is_recorded_and_the_result_given_both_ways()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            var signal = Outcomes()[0].Signal;
            var tuesday = Next("ACME", 0.002);
            Saved(Tuesday);
            Next("ACME", 0.03);
            platform.MarketDividends.Add(new MarketDividend
            {
                Id = "made-up-1", Symbol = "ACME", ExDividendDate = Wednesday, CashAmount = 0.5m, Currency = "USD", Frequency = 4, DistributionType = "recurring", SavedAt = clock.Now,
            });
            platform.SaveChanges();
            Saved(Wednesday);
            clock.Now = Evening(Wednesday);

            await ScanAsync();

            var outcome = Outcomes()[0];
            Assert.Equal(Result.HitTarget, outcome.Outcome);
            // The levels aren't moved for it
            Assert.Equal(signal.TargetLevel, outcome.ExitPrice);
            Assert.Equal(0.5m, outcome.DividendPerShare);
            Assert.Equal(Math.Round((signal.TargetLevel - tuesday.Open + 0.5m) / tuesday.Open * 100, 2, MidpointRounding.AwayFromZero), outcome.ResultWithDividendPercent);
            Assert.True(outcome.ResultWithDividendPercent > outcome.ResultPercent);
        }

        // ---- Whose they are

        [Fact]
        public async Task A_person_s_scanners_and_signals_are_theirs_alone()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            var signalId = Outcomes()[0].SignalId;
            Assert.Equal("ACME", (await Pages().SignalAsync(signalId, default)).Signal.Symbol);

            // Someone else in the same site
            host.ClaimsPrincipalAccessor.Principal = TestHost.Principal(Them, "them@example.com");
            await Assert.ThrowsAsync<NotFoundException>(() => Pages().SignalAsync(signalId, default));
            var theirs = await Pages().OverviewAsync(default);
            Assert.Null(theirs.Night);
            Assert.Empty(theirs.New);
            Assert.All(theirs.Scanners, s => Assert.False(s.On));
            Assert.All(theirs.Scanners, s => Assert.Equal(0, s.Record.Signals));
            await Assert.ThrowsAsync<NotFoundException>(() => new GetScannerQueryHandler(Pages(), Backtests()).Handle(new GetScannerQuery("no-such-scanner"), default));

            // Their own scan finds nothing of the first person's to move, and nothing to scan: they hold and watch nothing
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync(Them);
            Assert.Equal(Me, Assert.Single(Outcomes()).UserId);
            Assert.Equal(0, host.Context.ScanRuns.AsNoTracking().Single(r => r.UserId == Them).Stocks);

            // Another site sees none of it
            var (other, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Other" });
            Assert.Equal(0, other.Signals.Count() + other.SignalOutcomes.Count() + other.Scanners.Count() + other.ScannerVersions.Count() + other.ScanRuns.Count());
        }

        [Fact]
        public async Task A_site_that_isn_t_listed_has_no_scanners()
        {
            listed = ["somewhere-else"];

            var overview = await Pages().OverviewAsync(default);
            Assert.False(overview.Available);
            Assert.Empty(overview.Scanners);
            Assert.Equal(ScannerWords.Notice, overview.Notice);
            await Assert.ThrowsAsync<ConflictException>(() => TurnAsync(ScanKit.Oversold));
            await Assert.ThrowsAsync<ConflictException>(() => new GetSignalQueryHandler(Pages()).Handle(new GetSignalQuery(1), default));
            Assert.Equal(RunMarketScanCommandHandler.NotListed, await JobAsync());
        }

        // ---- The job

        private Task<string> JobAsync()
        {
            var sender = new QuerySender();
            sender.Handle(MyScan(Service()));
            return new RunMarketScanCommandHandler(host.Context, new AsEachPerson(sender, host.ClaimsPrincipalAccessor), Options.Create(new ScannersSettings { Tenants = listed }),
                host.TenantAccessor, new Logger<RunMarketScanCommandHandler>(new LoggerFactory([log]))).Handle(new RunMarketScanCommand(), default);
        }

        /// <summary>As the real one does: the work runs with that person signed in, and nobody after</summary>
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
        public async Task The_job_scans_each_person_as_themselves_and_its_log_names_no_stock()
        {
            await TurnAsync(ScanKit.Oversold);
            HoldingSeeds.Brokerage(host, Them, 2, "theirs", ("OTHR", 10, 300, "equity"), ("ACME", 5, 400, "equity"));
            host.ClaimsPrincipalAccessor.Principal = TestHost.Principal(Them, "them@example.com");
            await TurnAsync(ScanKit.Oversold);
            host.ClaimsPrincipalAccessor.Principal = null;

            var summary = await JobAsync();

            Assert.Equal("Scanned 2 days for 2 of 2 people: 4 checked, 0 skipped, 2 new signals, 0 closed, 2 still open", summary);
            Assert.Equal([Me, Them], Outcomes().Select(o => o.UserId).Order());
            Assert.All(Outcomes(), o => Assert.Equal(o.UserId, o.Signal.UserId));
            Assert.All(log.Lines.Append(summary), line => Assert.DoesNotMatch("ACME|OTHR|person-", line));

            Assert.Equal(RunMarketScanCommandHandler.NothingToDo, await JobAsync());
        }

        [Fact]
        public async Task The_job_does_nothing_when_nobody_has_a_scanner_on()
        {
            Assert.Equal(RunMarketScanCommandHandler.NothingToDo, await JobAsync());
            Assert.Empty(host.Context.ScanRuns);
        }

        [Fact]
        public async Task One_person_s_failure_doesn_t_stop_the_others()
        {
            await TurnAsync(ScanKit.Oversold);
            // Someone who has since lost the right to see investments
            host.Context.Scanners.Add(new Scanner { UserId = "left-the-site", Key = ScanKit.Oversold, Name = "Oversold in an uptrend", IsOn = true });
            host.Context.SaveChanges();
            var sender = new QuerySender();
            var real = MyScan(Service());
            sender.Answer<ScanMyStocksCommand, ScanCounts>(_ => host.ClaimsPrincipalAccessor.UserId == "left-the-site"
                ? throw new ForbiddenAccessException()
                : real.Handle(new ScanMyStocksCommand(), default).GetAwaiter().GetResult());

            var summary = await new RunMarketScanCommandHandler(host.Context, new AsEachPerson(sender, host.ClaimsPrincipalAccessor),
                Options.Create(new ScannersSettings { Tenants = listed }), host.TenantAccessor,
                new Logger<RunMarketScanCommandHandler>(new LoggerFactory([log]))).Handle(new RunMarketScanCommand(), default);

            Assert.EndsWith(", 1 failed", summary);
            Assert.Single(Outcomes());
            Assert.Contains(log.Lines, l => l.Contains("ForbiddenAccessException") && !l.Contains("left-the-site"));
        }

        // ---- Turning scanners on and off

        [Fact]
        public async Task Turning_a_scanner_on_makes_the_person_s_copy_with_its_rule_as_version_1()
        {
            var before = await Pages().ScannersAsync(default);
            Assert.Equal(ReadyMadeScanners.All.Select(s => s.Key), before.Select(s => s.Key));
            Assert.All(before, s => Assert.False(s.On));
            Assert.All(before, s => Assert.Null(s.Version));

            var list = await TurnAsync(ScanKit.Pullback);

            var mine = list.Scanners.Single(s => s.Key == ScanKit.Pullback);
            Assert.True(mine.On);
            Assert.Equal(1, mine.Version);
            Assert.Equal(5, mine.Rules.Count);
            Assert.Equal(ScannerWords.Notice, list.Notice);
            var version = Assert.Single(host.Context.ScannerVersions.AsNoTracking());
            Assert.Equal(ScanRuleFormat.Canonical(ReadyMadeScanners.Find(ScanKit.Pullback)!.RuleJson), version.RuleJson);
            Assert.Equal(ScanRuleFormat.Hash(version.RuleJson), version.RuleHash);
            Assert.Equal((Me, 1, Indicators.Version, "day", "up"), (version.UserId, version.Version, version.Engine, version.Timeframe, version.Direction));
            Assert.Equal(clock.Now, host.Context.Scanners.AsNoTracking().Single().TurnedOnAt);
        }

        [Fact]
        public async Task Turning_it_off_keeps_everything_it_found_and_on_again_makes_no_second_version()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();

            var off = await TurnAsync(ScanKit.Oversold, on: false);
            Assert.False(off.Scanners.Single(s => s.Key == ScanKit.Oversold).On);
            Assert.Single(Outcomes());
            Assert.Equal(1, off.Scanners.Single(s => s.Key == ScanKit.Oversold).Record.Signals);

            clock.Now += TimeSpan.FromHours(1);
            await TurnAsync(ScanKit.Oversold);
            Assert.Single(host.Context.ScannerVersions);
            Assert.Single(host.Context.Scanners);
            Assert.Equal(clock.Now, host.Context.Scanners.AsNoTracking().Single().TurnedOnAt);

            // Turning off one that was never on makes nothing
            await TurnAsync(ScanKit.NewHigh, on: false);
            Assert.Single(host.Context.Scanners);
            await Assert.ThrowsAsync<NotFoundException>(() => TurnAsync("no-such-scanner"));
        }

        [Fact]
        public async Task A_scanner_that_is_off_isn_t_scanned_but_its_open_signals_are_still_followed()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            await TurnAsync(ScanKit.Oversold, on: false);
            Next("ACME", 0.002);
            Next("OTHR", -0.03);
            Next("SPY", 0.001);
            Saved(Tuesday);
            clock.Now = Evening(Tuesday);

            Assert.NotEqual(RunMarketScanCommandHandler.NothingToDo, await JobAsync());

            var outcome = Assert.Single(Outcomes());
            Assert.Equal((OutcomeStates.Open, Tuesday), (outcome.State, outcome.EntryDate));
            Assert.Equal(0, Run(Tuesday).Scanners);
        }

        // ---- The pages

        [Fact]
        public async Task The_overview_says_what_the_night_found_in_lines_built_by_code()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();

            var overview = await Pages().OverviewAsync(default);

            Assert.True(overview.Available && overview.AnyOn);
            Assert.Equal(Monday, overview.Night!.Day);
            Assert.Equal(ScannerWords.WrittenByCode, overview.SummaryBy);
            Assert.Equal("1 new signal: 1 up, 0 down. 2 stocks checked against 1 scanner on the close of Dec 14.", overview.Summary[0]);
            Assert.Contains("1 signal is still open.", overview.Summary);
            var line = Assert.Single(overview.New);
            Assert.Equal("ACME \u00b7 Oversold in an uptrend \u00b7 up \u00b7 5 days \u00b7 counts from the next open", line.Line);
            // A new signal on a stock the person holds needs a look
            Assert.Equal([line.SignalId], overview.NeedsALook.Select(l => l.SignalId));
            Assert.Empty(overview.Open);
            Assert.Empty(overview.Closed);
            Assert.StartsWith("SPY closed at $", overview.Regime!.Lines[0]);
            Assert.Equal(ScannerWords.Notice, overview.Notice);
        }

        [Fact]
        public async Task A_quiet_night_says_so()
        {
            await TurnAsync(ScanKit.NewHigh);
            await ScanAsync();

            var overview = await Pages().OverviewAsync(default);

            Assert.Equal(["Nothing matched tonight. 2 stocks checked against 1 scanner on the close of Dec 14."], overview.Summary);
            Assert.Empty(overview.New);
        }

        [Fact]
        public async Task Before_the_first_night_the_overview_says_what_happens_next()
        {
            var nothing = await Pages().OverviewAsync(default);
            Assert.Equal(["No scanner is on yet. Turn one on to have your stocks checked each night."], nothing.Summary);
            Assert.False(nothing.AnyOn);

            await TurnAsync(ScanKit.Oversold);
            var waiting = await Pages().OverviewAsync(default);
            Assert.Equal(["Your scanners are on. It's checked after the next market close."], waiting.Summary);
        }

        [Fact]
        public async Task Hits_misses_and_expired_signals_come_back_in_the_same_list_and_the_same_shape()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            Next("ACME", -0.03);
            Next("OTHR", 0.002);
            Next("SPY", 0.001);
            Saved(Tuesday);
            clock.Now = Evening(Tuesday);
            await ScanAsync();

            var overview = await Pages().OverviewAsync(default);

            var miss = Assert.Single(overview.Closed);
            Assert.Equal(Result.Invalidated, miss.Outcome);
            Assert.Matches(@"^ACME · Oversold in an uptrend · up · 5 days · invalidated on Dec 15, \u2212\d+(\.\d+)?%$", miss.Line);
            // The one that closed tonight and the one that fired tonight both need a look
            Assert.Equal(2, overview.NeedsALook.Count);
            Assert.Contains("1 signal closed: 0 reached the target, 1 invalidated, 0 ran out of time or never triggered.", overview.Summary);

            // The scanner's own page lists every signal it fired, whatever became of it, and the record counts the miss
            var page = await new GetScannerQueryHandler(Pages(), Backtests()).Handle(new GetScannerQuery(ScanKit.Oversold), default);
            Assert.Equal(2, page.Signals.Count);
            Assert.Equal((2, 1, 1, 0, 1, 0), (page.Scanner.Record.Signals, page.Scanner.Record.Open, page.Scanner.Record.Closed, page.Scanner.Record.Hits,
                page.Scanner.Record.Invalidated, page.Scanner.Record.HitPercent));
            Assert.Equal("too few to say", page.Scanner.Record.Caution);
            Assert.Equal((0, 79), (page.Scanner.Record.RangeLow, page.Scanner.Record.RangeHigh));
            Assert.Equal(-1m, page.Scanner.Record.AverageR);
        }

        [Fact]
        public async Task The_signal_page_carries_what_matched_how_each_level_was_worked_out_and_the_bars()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            var signal = Outcomes()[0].Signal;

            var page = await new GetSignalQueryHandler(Pages()).Handle(new GetSignalQuery(signal.SignalId), default);

            Assert.Equal("Fired on the daily close of Dec 14, 2026", page.FiredLine);
            Assert.Equal(1, page.Version);
            Assert.Equal(ScanKit.Oversold, page.ScannerKey);
            Assert.Equal(["Above its 200-day average", "2-day RSI under 10"], page.Conditions.Select(c => c.Name));
            Assert.All(page.Conditions, c => Assert.NotEmpty(c.Values));
            Assert.Equal(["Trigger", "Invalidation", "Target"], page.Levels.Select(l => l.Label));
            Assert.Equal(new decimal?[] { null, signal.InvalidationLevel, signal.TargetLevel }, page.Levels.Select(l => l.Price));
            Assert.All(page.Levels, l => Assert.False(string.IsNullOrWhiteSpace(l.Method)));
            Assert.True(page.RewardToRisk > 0);
            Assert.NotNull(page.Expected);
            Assert.Equal(Monday, page.Bars[^1].Date);
            Assert.InRange(page.Bars.Count, 100, 160);
            Assert.Null(page.BarsNote);
            Assert.Equal(OutcomeStates.Waiting, page.Outcome.State);
            Assert.Equal((1, 1), (page.ThisStock.Signals, page.AllStocks.Signals));
            Assert.Equal(signal.RecordHash, page.RecordHash);
            Assert.Equal(ScannerWords.Notice, page.Notice);
        }

        // ---- "I traded this"

        private Task<SignalPageModel> MarkAsync(int signalId, bool traded = true, DateOnly? on = null, string? note = null) =>
            new MarkSignalCommandHandler(host.Context, Pages(), clock).Handle(new MarkSignalCommand(signalId, traded, on, note), default);

        [Fact]
        public async Task A_mark_is_the_person_s_own_note_on_a_signal_and_changes_nothing_else()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            var before = JsonSerializer.Serialize(Outcomes()[0], NoCycles);
            var id = Outcomes()[0].SignalId;
            var unmarked = await Pages().SignalAsync(id, default);
            Assert.Null(unmarked.Mark);
            Assert.True(unmarked.CanMark);
            Assert.False(unmarked.Signal.Traded);
            Assert.Equal(MarkWords.RecordOnly, unmarked.MarkNote);

            var page = await MarkAsync(id, on: Monday, note: "  Half size, at the open.  ");

            Assert.Equal(new TradeMarkModel(Monday, "Half size, at the open.", clock.Now), page.Mark);
            Assert.True(page.Signal.Traded);
            Assert.Equal(before, JsonSerializer.Serialize(Outcomes()[0], NoCycles));
            var mark = Assert.Single(host.Context.SignalMarks.AsNoTracking());
            Assert.Equal((Me, id), (mark.UserId, mark.SignalId));
            // The lists say so too
            Assert.True((await Pages().OverviewAsync(default)).New.Single().Traded);

            // Changed, not added to
            clock.Now += TimeSpan.FromMinutes(5);
            page = await MarkAsync(id, note: "Changed my mind about the note");
            Assert.Equal((null, "Changed my mind about the note"), (page.Mark!.TradedOn, page.Mark.Note));
            Assert.Equal(mark.MarkedAt, Assert.Single(host.Context.SignalMarks.AsNoTracking()).MarkedAt);

            // Taken off again
            page = await MarkAsync(id, traded: false);
            Assert.Null(page.Mark);
            Assert.False(page.Signal.Traded);
            Assert.Empty(host.Context.SignalMarks);
            Assert.Equal(before, JsonSerializer.Serialize(Outcomes()[0], NoCycles));
        }

        private static readonly JsonSerializerOptions NoCycles = new() { ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles };

        [Fact]
        public async Task A_mark_is_checked_before_it_is_kept()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            var id = Outcomes()[0].SignalId;

            var tooLong = await Assert.ThrowsAsync<CustomValidationException>(() => MarkAsync(id, note: new string('x', 501)));
            Assert.Equal(MarkWords.NoteTooLong, tooLong.Errors[nameof(MarkSignalCommand.Note)].Single());
            var early = await Assert.ThrowsAsync<CustomValidationException>(() => MarkAsync(id, on: Monday.AddDays(-1)));
            Assert.Equal(MarkWords.DayOutOfRange, early.Errors[nameof(MarkSignalCommand.TradedOn)].Single());
            await Assert.ThrowsAsync<CustomValidationException>(() => MarkAsync(id, on: Monday.AddDays(1)));
            await Assert.ThrowsAsync<NotFoundException>(() => MarkAsync(id + 100));
            Assert.Empty(host.Context.SignalMarks);

            await MarkAsync(id, note: new string('x', 500));
            Assert.Single(host.Context.SignalMarks);
        }

        [Fact]
        public async Task Nobody_else_can_mark_or_see_a_person_s_mark()
        {
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            var id = Outcomes()[0].SignalId;
            await MarkAsync(id, note: "mine");

            host.ClaimsPrincipalAccessor.Principal = TestHost.Principal(Them, "them@example.com");
            await Assert.ThrowsAsync<NotFoundException>(() => MarkAsync(id, note: "theirs"));
            await Assert.ThrowsAsync<NotFoundException>(() => MarkAsync(id, traded: false));
            Assert.Empty(await Pages().TradedAsync(Them, default));

            host.ClaimsPrincipalAccessor.Principal = TestHost.Principal(Me, "me@example.com");
            Assert.Equal("mine", (await Pages().SignalAsync(id, default)).Mark!.Note);
            var (other, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Other" });
            Assert.Empty(other.SignalMarks);
        }

        [Fact]
        public async Task The_scanner_s_page_sets_traded_signals_beside_the_ones_passed_on()
        {
            host.Context.WatchListItems.Add(new WatchListItem { UserId = Me, Symbol = "DIPS", Name = "Dips Inc", Kind = "stock", AddedAt = clock.Now });
            host.Context.SaveChanges();
            Stock("DIPS", ScanKit.Climb(261, MarketCalendar.PreviousMarketDay(Monday), start: 30).Then(-0.03));
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            var page = await new GetScannerQueryHandler(Pages(), Backtests()).Handle(new GetScannerQuery(ScanKit.Oversold), default);
            Assert.Null(page.ByTrade);
            Assert.Equal(2, page.Signals.Count);

            await MarkAsync(page.Signals.Single(s => s.Symbol == "ACME").SignalId);
            page = await new GetScannerQueryHandler(Pages(), Backtests()).Handle(new GetScannerQuery(ScanKit.Oversold), default);

            Assert.Equal((1, 1, MarkWords.Split), (page.ByTrade!.Traded.Signals, page.ByTrade.PassedOn.Signals, page.ByTrade.Explain));
            Assert.Equal(page.Scanner.Record.Signals, page.ByTrade.Traded.Signals + page.ByTrade.PassedOn.Signals);
            Assert.Equal(["ACME"], page.Signals.Where(s => s.Traded).Select(s => s.Symbol));
            // A mark on another scanner's signal doesn't split this one
            Assert.Null(await Pages().ByTradeAsync(page.Scanner.ScannerId!.Value + 50, default));
        }

        // ---- Words

        private static readonly Regex Promises = new(@"\b(will|won't|guarantee\w*|buy|buys|buying|sell|sells|selling|should|must|recommend\w*|advice to|sure thing|profit\w*)\b",
            RegexOptions.IgnoreCase);

        [Fact]
        public async Task Nothing_a_page_shows_promises_anything_or_tells_anyone_what_to_do()
        {
            var words = new List<string> { ScannerWords.NextNight, ScannerWords.WrittenByCode, ScannerWords.NotAvailable };
            foreach (var scanner in ReadyMadeScanners.All)
            {
                var rule = ScanKit.Rule(scanner.Key);
                words.AddRange([scanner.Name, scanner.Why, scanner.Caution ?? "", RuleWords.Trigger(rule), RuleWords.Invalidation(rule), RuleWords.Target(rule)]);
                words.AddRange(RuleWords.Sentences(rule));
                words.AddRange(ScanRuleFormat.Conditions(rule.When).OfType<RuleCondition>().Select(c => c.Explain ?? ""));
                words.AddRange(ScanRuleFormat.Conditions(rule.When).OfType<RuleFact>().SelectMany(c => new[] { c.Name ?? "", c.Explain ?? "", RuleWords.Sentence(c) }));
            }
            words.AddRange([SignalTracker.BothTouched, SignalTracker.GappedThrough, SignalTracker.NoBars, SignalTracker.NotTraded, SignalTracker.OpenedBeyondInvalidation,
                SignalTracker.OpenedBeyondTarget, ScanService.NoBars, ScanService.NoBarThatDay, ScanService.StillOpen, ScanService.ContextUnread, ScanEvaluator.FilingsUnread, ScanEvaluator.ResultsUnread, ScanEvaluator.InsidersUnread,
                ScanEvaluator.NoSector, ScanEvaluator.SectorUnread, ScanEvaluator.SectorBarsMissing, ScanEvaluator.FundsUnread, ScanEvaluator.MarketUnread,
                RuleWords.FirstDay, RuleWords.WeeklyAgrees(true), RuleWords.WeeklyAgrees(false), BacktestWords.TodaysSector,
                ListWords.HoldingsExplain, ListWords.WatchExplain, ListWords.SectorsExplain, ListWords.OwnExplain, ListWords.NeedsAList, ListWords.ListFull,
                ListWords.OverTheCap(200), ListWords.History(253), ListWords.AlreadyWeekly]);
            words.AddRange(BacktestWords.Biases);
            words.AddRange(ScannerForm.Model().Indicators.Select(i => i.Label));

            // And a night's worth of what is built from data: a hit, a miss, the summary, the levels' methods
            await TurnAsync(ScanKit.Oversold);
            await ScanAsync();
            Next("ACME", -0.03);
            Next("SPY", 0.001);
            Saved(Tuesday);
            clock.Now = Evening(Tuesday);
            await ScanAsync();
            var overview = await Pages().OverviewAsync(default);
            words.AddRange(overview.Summary);
            words.AddRange(overview.Regime!.Lines);
            words.AddRange(overview.New.Concat(overview.Closed).Select(l => l.Line));
            var page = await Pages().SignalAsync(overview.New[0].SignalId, default);
            words.AddRange(page.Levels.Select(l => l.Method));
            words.AddRange(page.Conditions.SelectMany(c => new[] { c.Name, c.Explain }));
            words.Add(page.Expected!.Method);
            words.Add(page.FiredLine);
            words.AddRange(page.Options!.Facts.SelectMany(f => new[] { f.Title, f.Line, f.Source }));
            words.AddRange(page.Options.Ways.SelectMany(w => new[] { w.Name, w.Line }));
            words.AddRange([page.Options.About, page.Options.WaysTitle, page.Options.RecordNote, OptionsWords.NoExpected, OptionsWords.NoneReached,
                OptionsWords.NoResultsDue, OptionsWords.NotImplied, OptionsWords.ExpirySource, OptionsWords.ResultsSource]);

            Assert.True(words.Count > 60);
            Assert.All(words, text => Assert.False(Promises.IsMatch(text), text));

            // The one fixed line says the opposite of a promise, and every page model carries it
            Assert.Equal("Past results don't predict future ones. Options can lose their whole value. Not advice.", ScannerWords.Notice);
            var models = typeof(ScannerWords).Assembly.GetTypes().Where(t => t.Namespace == typeof(ScannerWords).Namespace
                && (t.Name.EndsWith("PageModel") || t.Name.EndsWith("OverviewModel") || t.Name.EndsWith("ListModel") || t.Name.EndsWith("SettingsModel"))).ToList();
            Assert.Equal(5, models.Count);
            Assert.All(models, model => Assert.NotNull(model.GetProperty("Notice")));
        }

        /// <summary>Results dates and 8-Ks, scripted. Records which stocks were asked about.</summary>
        private sealed class FakeFacts : IMarketData, IFilingData
        {
            public Dictionary<string, List<DateOnly>> Results { get; } = [];
            public Dictionary<string, List<DateOnly>> Reports { get; } = [];
            public HashSet<string> Unanswered { get; } = [];
            public List<string> Asked { get; } = [];

            public Task<DataBatch<IReadOnlyList<EarningsDate>>> GetEarningsAsync(IReadOnlyCollection<string> symbols, DateOnly today, MarketCaller caller,
                CancellationToken cancellationToken, TimeSpan? freshFor = null) =>
                Task.FromResult(new DataBatch<IReadOnlyList<EarningsDate>>(symbols.Where(s => !Unanswered.Contains(s)).ToDictionary(s => s,
                    s => (IReadOnlyList<EarningsDate>)[.. Results.GetValueOrDefault(s, []).Select(d => new EarningsDate(d, null, null, null))]),
                    symbols.Where(Unanswered.Contains).ToHashSet(), null, false));

            public Task<DataBatch<IReadOnlyList<CompanyFiling>>> GetAsync(IReadOnlyCollection<string> stocks, MarketCaller caller, CancellationToken cancellationToken,
                TimeSpan? refreshWithin = null)
            {
                Assert.Equal(MarketCaller.Job, caller);
                Asked.AddRange(stocks);
                return Task.FromResult(new DataBatch<IReadOnlyList<CompanyFiling>>(stocks.Where(s => !Unanswered.Contains(s)).ToDictionary(s => s,
                    s => (IReadOnlyList<CompanyFiling>)[.. Reports.GetValueOrDefault(s, []).Select(d => new CompanyFiling("8-K", d, ["8.01"], "https://www.sec.gov/made-up"))]),
                    stocks.Where(Unanswered.Contains).ToHashSet(), null, false));
            }

            public Task<MarketState> GetMarketStateAsync(MarketCaller caller, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<DataBatch<MarketMetric>> GetMetricsAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken, TimeSpan? freshFor = null, bool withKeyNumbers = false) => throw new NotSupportedException();
            public Task<SymbolSearch> SearchAsync(string query, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<IReadOnlySet<string>> SplitOnAsync(IReadOnlyCollection<string> symbols, DateOnly day, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<QuoteBatch> GetQuotesAsync(IReadOnlyCollection<string> symbols, MarketState market, MarketCaller caller, CancellationToken cancellationToken) => throw new NotSupportedException();
            // No made-up stock's industry can be read here
            public Task<DataBatch<CompanyProfile>> GetProfilesAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken) =>
                Task.FromResult(new DataBatch<CompanyProfile>(new Dictionary<string, CompanyProfile>(), symbols.ToHashSet(StringComparer.Ordinal), null, false));
            public Task<DataBatch<IReadOnlyList<EpsQuarter>>> GetEpsAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<DataBatch<IReadOnlyList<AnalystRatings>>> GetRatingsAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<DataBatch<IReadOnlyList<InsiderTrade>>> GetInsiderTradesAsync(IReadOnlyCollection<string> symbols, DateOnly today, MarketCaller caller, CancellationToken cancellationToken, TimeSpan? freshFor = null) => throw new NotSupportedException();
            public Task<DataBatch<IReadOnlyList<NewsHeadline>>> GetNewsAsync(IReadOnlyCollection<string> symbols, DateOnly today, bool marketOpen, MarketCaller caller, CancellationToken cancellationToken, TimeSpan? freshFor = null) => throw new NotSupportedException();
            public Task<PriceHistory> GetClosesAsync(string symbol, DateOnly from, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<DataBatch<IReadOnlyList<string>>> GetPeersAsync(IReadOnlyCollection<string> symbols, MarketCaller caller, CancellationToken cancellationToken) => throw new NotSupportedException();
        }
    }
}
