using Elysian.Application.Features.Investments;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services.Market;
using Microsoft.EntityFrameworkCore;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>The history job: two years of closes, real splits and dividends from Massive, within 4 calls a minute</summary>
    public sealed class MarketHistoryTests : IDisposable
    {
        private static readonly DateOnly Dec11 = new(2026, 12, 11);
        private static readonly DateOnly Dec14 = new(2026, 12, 14);
        private static readonly DateOnly Dec15 = new(2026, 12, 15);

        /// <summary>Tuesday, Dec 15, 2026, 9:00 PM ET: that day's bars are out</summary>
        private static readonly DateTimeOffset Dec15Evening = new(2026, 12, 16, 2, 0, 0, TimeSpan.Zero);

        /// <summary>Tuesday, Dec 15, 2026, 10:00 AM ET: the newest day out is Monday</summary>
        private static readonly DateTimeOffset Dec15Morning = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);

        private readonly FakeClock clock = new(Dec15Evening);
        private readonly PlatformContext platform = Platform();
        private readonly FakeMassive massive;
        private readonly MarketApiLimiter limiter;

        public MarketHistoryTests()
        {
            massive = new FakeMassive(() => clock.Now);
            limiter = new MarketApiLimiter(platform, clock);
        }

        public void Dispose() => platform.Dispose();

        private readonly MemoryMarketDayStore days = new();

        private MarketHistoryService Service() => new(platform, massive, limiter, new NoWaitPacing(wait => clock.Now += wait), clock, days);

        private Task<string> Run(params string[] symbols) => Service().RunAsync(symbols, default);

        private static readonly DateOnly TwoYearsBack = new(2024, 12, 15);

        private void TwoYears(string symbol, decimal start) => massive.Daily(symbol, TwoYearsBack, Dec15, start);

        private List<MarketClose> Closes(string symbol) =>
            [.. platform.MarketCloses.AsNoTracking().Where(c => c.Symbol == symbol).OrderBy(c => c.TradingDate)];

        private MarketHistorySymbol Tracked(string symbol) => platform.MarketHistorySymbols.AsNoTracking().Single(s => s.Symbol == symbol);

        private void Done(string symbol)
        {
            platform.MarketHistorySymbols.Add(new MarketHistorySymbol { Symbol = symbol, State = MarketHistorySymbol.Done, NeededAt = clock.Now, BarsFilledFrom = TwoYearsBack });
            platform.SaveChanges();
        }

        private void DaySaved(DateOnly day)
        {
            platform.MarketHistoryDays.Add(new MarketHistoryDay { TradingDate = day, Bars = 1, FetchedAt = clock.Now });
            platform.SaveChanges();
        }

        private void Finnhub(string symbol, DateOnly day, decimal close, string source = MarketClose.FromQuote)
        {
            platform.MarketCloses.Add(new MarketClose { Symbol = symbol, TradingDate = day, Close = close, Source = source, SavedAt = clock.Now.AddDays(-1) });
            platform.SaveChanges();
        }

        [Fact]
        public async Task A_backfill_saves_two_years_of_raw_closes_as_Massives_and_replaces_Finnhubs()
        {
            TwoYears("AAPL", 250m);
            TwoYears("SPY", 600m);
            Finnhub("AAPL", Dec14, 1m);
            Finnhub("AAPL", Dec11, 1m, MarketClose.FromPreviousClose);

            var line = await Run("AAPL", "SPY");

            var aapl = Closes("AAPL");
            Assert.Equal(massive.Bars["AAPL"].Count, aapl.Count);
            Assert.All(aapl, c => Assert.Equal(MarketClose.FromMassive, c.Source));
            Assert.Equal(massive.Bars["AAPL"].Single(b => b.Date == Dec14).Close, aapl.Single(c => c.TradingDate == Dec14).Close);
            Assert.Equal(new DateOnly(2024, 12, 16), aapl[0].TradingDate);   // Dec 15, 2024 was a Sunday
            // Asked from exactly 2 years back, where Massive's free plan stops
            Assert.All(massive.Ranges, r => Assert.Equal((TwoYearsBack, Dec15), (r.From, r.To)));
            Assert.Equal(MarketHistorySymbol.Done, Tracked("AAPL").State);
            Assert.Equal(TwoYearsBack, Tracked("AAPL").BackfilledFrom);
            Assert.Contains("backfilled 2", line);
            Assert.Contains("2 close(s) differed from Finnhub's by more than 2%", line);
        }

        [Fact]
        public async Task SPY_goes_first_and_the_batchs_splits_and_dividends_come_before_its_closes()
        {
            TwoYears("AAPL", 250m);
            TwoYears("SPY", 600m);

            await Run("AAPL", "SPY");

            Assert.Equal(["splits:SPY,AAPL", "dividends:SPY,AAPL", "range:SPY", "range:AAPL"], massive.Asked.Where(a => !a.StartsWith("short")));
        }

        [Fact]
        public async Task No_more_than_4_calls_go_to_Massive_in_any_minute_and_a_run_stops_after_4_minutes()
        {
            var symbols = Enumerable.Range(0, 20).Select(i => $"S{i:00}").ToArray();
            foreach (var s in symbols) TwoYears(s, 10m);

            var line = await Run(symbols);

            for (var i = 0; i < massive.AskedAt.Count; i++)
            {
                var at = massive.AskedAt[i];
                Assert.True(massive.AskedAt.Count(t => t > at.AddMinutes(-1) && t <= at) <= 4, $"call {i} was the 5th in a minute");
            }
            Assert.True(massive.AskedAt.Last() - Dec15Evening < MarketHistoryService.RunFor);
            Assert.Equal(MarketHistoryService.BackfillPerRun, platform.MarketHistorySymbols.Count(s => s.State == MarketHistorySymbol.Done));
            Assert.Contains("backfilled 12", line);
            Assert.Contains("8 waiting", line);
        }

        [Fact]
        public async Task A_stock_added_to_a_watch_list_is_tracked_and_filled_in_on_the_next_run()
        {
            TwoYears("SPY", 600m);
            TwoYears("NVDA", 150m);
            await Run("SPY");
            Assert.Empty(Closes("NVDA"));

            clock.Now += TimeSpan.FromMinutes(10);
            await Run("SPY", "NVDA");

            Assert.Equal(MarketHistorySymbol.Done, Tracked("NVDA").State);
            Assert.NotEmpty(Closes("NVDA"));
        }

        [Fact]
        public async Task The_newest_day_is_saved_once_its_out_and_only_for_symbols_whose_history_is_done()
        {
            TwoYears("AAPL", 250m);
            TwoYears("MSFT", 400m);
            TwoYears("ZZZZ", 5m);
            Done("AAPL");
            // MSFT is waiting for its two years, not due until later
            platform.MarketHistorySymbols.Add(new MarketHistorySymbol { Symbol = "MSFT", NeededAt = clock.Now, NextTryAt = clock.Now.AddHours(2) });
            platform.SaveChanges();

            var line = await Run("AAPL", "MSFT");

            Assert.Equal(massive.Bars["AAPL"].Last().Close, Assert.Single(Closes("AAPL")).Close);
            Assert.Empty(Closes("MSFT"));
            Assert.Empty(Closes("ZZZZ"));
            Assert.Equal(1, platform.MarketHistoryDays.Single(d => d.TradingDate == Dec15).Bars);
            Assert.Contains("grouped Dec 15 (1 bars)", line);

            // Saved: the next run doesn't ask for the day again
            var asked = massive.Asked.Count(a => a.StartsWith("grouped"));
            clock.Now += TimeSpan.FromMinutes(10);
            await Run("AAPL", "MSFT");
            Assert.Equal(asked, massive.Asked.Count(a => a.StartsWith("grouped")));
        }

        [Fact]
        public async Task Before_830_PM_the_newest_day_is_the_weekday_before()
        {
            Assert.Equal(Dec14, MarketHistoryService.NewestDayOut(Dec15Morning));
            Assert.Equal(Dec15, MarketHistoryService.NewestDayOut(Dec15Evening));
            // Saturday and Sunday: Friday
            Assert.Equal(Dec11, MarketHistoryService.NewestDayOut(new DateTimeOffset(2026, 12, 13, 18, 0, 0, TimeSpan.Zero)));

            clock.Now = Dec15Morning;
            TwoYears("AAPL", 250m);
            Done("AAPL");
            await Run("AAPL");
            Assert.Contains("grouped:2026-12-14", massive.Asked);
        }

        [Fact]
        public async Task A_day_not_out_yet_is_left_for_the_next_run_and_no_other_day_is_asked_for_that_run()
        {
            TwoYears("AAPL", 250m);
            Done("AAPL");
            massive.NotOutYet.Add(Dec15);

            var line = await Run("AAPL");

            Assert.Contains("Dec 15 not out yet", line);
            Assert.Single(massive.Asked, a => a.StartsWith("grouped"));
            Assert.Empty(platform.MarketHistoryDays);
            // Splits and dividends wait for the day too
            Assert.DoesNotContain(massive.Asked, a => a.StartsWith("splits"));
        }

        [Fact]
        public async Task A_holiday_is_recorded_with_no_bars_and_not_asked_for_again()
        {
            Done("AAPL");   // Massive has no bars at all for Dec 15 here

            await Run("AAPL");
            clock.Now += TimeSpan.FromMinutes(10);
            await Run("AAPL");

            Assert.Equal(0, platform.MarketHistoryDays.Single(d => d.TradingDate == Dec15).Bars);
            Assert.Single(massive.Asked, a => a == "grouped:2026-12-15");
        }

        [Fact]
        public async Task Missed_days_are_mended_oldest_first_three_a_run_and_none_from_before_the_job_started()
        {
            TwoYears("AAPL", 250m);
            Done("AAPL");
            DaySaved(new DateOnly(2026, 12, 1));

            await Run("AAPL");

            Assert.Equal(["grouped:2026-12-15", "grouped:2026-12-02", "grouped:2026-12-03", "grouped:2026-12-04"],
                massive.Asked.Where(a => a.StartsWith("grouped")));
            clock.Now += TimeSpan.FromMinutes(10);
            await Run("AAPL");
            Assert.Equal(["grouped:2026-12-07", "grouped:2026-12-08", "grouped:2026-12-09"], massive.Asked.Where(a => a.StartsWith("grouped")).Skip(4));
            Assert.DoesNotContain(massive.Asked, a => string.CompareOrdinal(a, "grouped:2026-12-01") <= 0 && a.StartsWith("grouped"));
            Assert.Equal(new DateOnly(2026, 12, 2), Closes("AAPL").First().TradingDate);
        }

        [Fact]
        public async Task A_split_from_Massive_replaces_the_close_jobs_guess_and_the_chart_is_flat_across_it()
        {
            var split = new DateOnly(2026, 11, 20);
            // Raw closes, as both sources save them: 800 before an 8-for-1 split, 100 after
            var bars = new List<DailyBar>();
            for (var day = new DateOnly(2026, 11, 16); day <= Dec15; day = day.AddDays(1))
            {
                if (MarketTime.IsWeekday(day)) bars.Add(new DailyBar(day, day < split ? 800m : 100m));
            }
            massive.Bars["SNDK"] = bars;
            massive.Splits.Add(new CorporateSplit("SNDK", split, 8m));
            // The close job's guess, a day off, and a split announced for next month
            platform.MarketSplits.Add(new MarketSplit { Symbol = "SNDK", EffectiveDate = split.AddDays(1), Factor = 8, DetectedAt = clock.Now });
            platform.SaveChanges();
            massive.Splits.Add(new CorporateSplit("SNDK", new DateOnly(2027, 1, 20), 2m));

            await Run("SNDK");

            var saved = Assert.Single(platform.MarketSplits.AsNoTracking());
            Assert.Equal((split, 8m, MarketSplit.FromMassive), (saved.EffectiveDate, saved.Factor, saved.Source));
            var (closes, _) = InvestmentStock.Closes(await new MarketDataService(platform, new FakeFinnhub(), limiter, clock,
                Microsoft.Extensions.Logging.Abstractions.NullLogger<MarketDataService>.Instance).GetClosesAsync("SNDK", new DateOnly(2026, 11, 1), default));
            Assert.All(closes, c => Assert.Equal(100m, c.Close));
        }

        [Fact]
        public async Task A_split_after_the_backfill_is_found_by_the_nightly_check_and_reverse_splits_are_kept()
        {
            TwoYears("AAPL", 250m);
            TwoYears("XYZ", 3m);
            Done("AAPL");
            Done("XYZ");
            DaySaved(Dec14);
            massive.Splits.Add(new CorporateSplit("AAPL", new DateOnly(2026, 12, 10), 4m));
            massive.Splits.Add(new CorporateSplit("XYZ", Dec15, 0.1m));
            massive.Dividends.Add(new CorporateDividend("d1", "AAPL", new DateOnly(2026, 12, 9), new DateOnly(2026, 12, 14), null, null, 0.27m, "USD", 4, "recurring"));

            var line = await Run("AAPL", "XYZ");

            Assert.Equal([new DateOnly(2026, 12, 8)], massive.ActionsFrom.Distinct());   // 7 days back on a Tuesday
            Assert.Equal([4m, 0.1m], platform.MarketSplits.OrderBy(s => s.Symbol).Select(s => s.Factor));
            Assert.Contains("checked splits and dividends (2 split(s), 1 dividend(s))", line);

            // Once a day: the next run doesn't ask again
            var asked = massive.Asked.Count;
            clock.Now += TimeSpan.FromMinutes(10);
            await Run("AAPL", "XYZ");
            Assert.Equal(asked, massive.Asked.Count);
        }

        [Fact]
        public async Task On_Saturdays_the_check_looks_back_90_days_for_a_split_Massive_recorded_late()
        {
            clock.Now = new DateTimeOffset(2026, 12, 19, 17, 0, 0, TimeSpan.Zero);   // Saturday noon ET
            TwoYears("AAPL", 250m);
            massive.Daily("AAPL", TwoYearsBack, new DateOnly(2026, 12, 18), 250m);
            Done("AAPL");

            await Run("AAPL");

            Assert.Equal([new DateOnly(2026, 9, 20)], massive.ActionsFrom.Distinct());
        }

        [Fact]
        public async Task A_fund_Massive_doesnt_have_is_marked_and_asked_again_after_30_days()
        {
            TwoYears("SPY", 600m);

            var line = await Run("SPY", "VFIAX");

            var fund = Tracked("VFIAX");
            Assert.Equal(MarketHistorySymbol.NotFound, fund.State);
            Assert.Equal(clock.Now.AddDays(30).Date, fund.NextTryAt!.Value.Date);
            Assert.Contains("1 not on Massive", line);

            clock.Now += TimeSpan.FromDays(29);
            await Run("SPY", "VFIAX");
            Assert.Single(massive.Asked, a => a == "range:VFIAX");
            clock.Now += TimeSpan.FromDays(2);
            await Run("SPY", "VFIAX");
            Assert.Equal(2, massive.Asked.Count(a => a == "range:VFIAX"));
        }

        [Fact]
        public async Task A_symbol_that_keeps_failing_waits_longer_each_time_then_30_days()
        {
            massive.Outcome = MassiveOutcome.Failed;
            massive.OutcomeFor = ["AAPL"];

            for (var i = 0; i < MarketHistoryService.MaxAttempts; i++)
            {
                await Run("AAPL");
                var row = Tracked("AAPL");
                Assert.Equal(i + 1, row.Attempts);
                if (i < MarketHistoryService.MaxAttempts - 1) clock.Now = row.NextTryAt!.Value.AddMinutes(1);
            }

            Assert.Equal(MarketHistorySymbol.Failed, Tracked("AAPL").State);
            Assert.True(Tracked("AAPL").NextTryAt > clock.Now.AddDays(29));
        }

        [Fact]
        public async Task A_429_blocks_Massive_for_a_minute_and_ends_the_run_without_touching_Finnhubs_count()
        {
            TwoYears("AAPL", 250m);
            massive.Outcome = MassiveOutcome.RateLimited;

            var line = await Run("AAPL");

            Assert.Contains("Massive said too many calls", line);
            Assert.Single(massive.Asked);
            Assert.Equal(0, await limiter.TakeAsync(MarketProvider.Massive, 1, MarketCaller.Job, default));
            Assert.Equal(1, await limiter.TakeAsync(MarketProvider.Finnhub, 1, MarketCaller.Job, default));
        }

        [Fact]
        public async Task A_refused_key_stops_the_run_and_marks_nothing_as_failed()
        {
            TwoYears("AAPL", 250m);
            massive.Outcome = MassiveOutcome.Refused;

            var line = await Run("AAPL");

            Assert.Contains("Massive refused the key", line);
            Assert.Equal((MarketHistorySymbol.Waiting, 0), (Tracked("AAPL").State, Tracked("AAPL").Attempts));
        }

        [Fact]
        public async Task A_symbol_no_one_has_held_or_watched_for_90_days_is_forgotten_but_its_closes_stay()
        {
            TwoYears("AAPL", 250m);
            TwoYears("SPY", 600m);
            await Run("AAPL", "SPY");

            clock.Now += TimeSpan.FromDays(91);
            await Run("SPY");

            Assert.Null(platform.MarketHistorySymbols.Find("AAPL"));
            Assert.NotEmpty(Closes("AAPL"));
        }

        [Fact]
        public async Task The_jobs_line_has_counts_and_never_a_symbol()
        {
            TwoYears("AAPL", 250m);
            TwoYears("SPY", 600m);
            massive.Splits.Add(new CorporateSplit("AAPL", new DateOnly(2026, 6, 1), 4m));

            var line = await Run("AAPL", "SPY", "VFIAX");

            Assert.DoesNotContain("AAPL", line);
            Assert.DoesNotContain("SPY", line);
            Assert.DoesNotContain("VFIAX", line);
        }

        [Fact]
        public async Task A_run_with_nothing_to_do_makes_no_calls()
        {
            TwoYears("AAPL", 250m);
            await Run("AAPL");
            clock.Now += TimeSpan.FromMinutes(10);
            await Run("AAPL");   // the grouped day and the daily check
            var asked = massive.Asked.Count;

            clock.Now += TimeSpan.FromMinutes(10);
            Assert.Equal("Nothing to do", await Run("AAPL"));
            Assert.Equal(asked, massive.Asked.Count);
        }

        [Fact]
        public async Task The_page_reads_where_a_symbols_history_stands_and_its_dividends()
        {
            TwoYears("AAPL", 250m);
            TwoYears("SPY", 600m);
            massive.Dividends.Add(new CorporateDividend("d1", "AAPL", new DateOnly(2026, 8, 11), new DateOnly(2026, 8, 14), null, null, 0.26m, "USD", 4, "recurring"));
            massive.Dividends.Add(new CorporateDividend("d2", "AAPL", new DateOnly(2026, 11, 12), new DateOnly(2026, 11, 16), null, null, 0.27m, "USD", 4, "recurring"));
            massive.Dividends.Add(new CorporateDividend("d3", "AAPL", new DateOnly(2027, 2, 9), new DateOnly(2027, 2, 12), null, null, 0.27m, "USD", 4, "recurring"));
            var history = Service();

            Assert.Equal(new SymbolHistory(HistoryStates.NotTracked, null, null, null), await history.GetAsync("NVDA", tracked: false, Dec15, default));
            var waiting = await history.GetAsync("NVDA", tracked: true, Dec15, default);
            Assert.Equal((HistoryStates.Loading, 10), (waiting.State, waiting.ReadyInMinutes));

            await Run("AAPL", "SPY", "VFIAX");
            var aapl = await Service().GetAsync("aapl", tracked: true, Dec15, default);
            Assert.Equal(HistoryStates.Ready, aapl.State);
            Assert.Equal(("d2", "d3"), (aapl.LastDividend!.Id, aapl.NextDividend!.Id));
            Assert.Equal(HistoryStates.NotOnMassive, (await Service().GetAsync("VFIAX", tracked: true, Dec15, default)).State);
            // Someone else's: tracked by another tenant, so it's ready here too
            Assert.Equal(HistoryStates.Ready, (await Service().GetAsync("SPY", tracked: false, Dec15, default)).State);
        }

        [Fact]
        public async Task A_symbol_further_back_in_the_queue_is_ready_later()
        {
            var symbols = Enumerable.Range(0, 30).Select(i => $"S{i:00}").ToArray();
            massive.Outcome = MassiveOutcome.Refused;   // tracked, but nothing filled in
            await Run(symbols);

            Assert.Equal(10, (await Service().GetAsync("S00", true, Dec15, default)).ReadyInMinutes);
            Assert.Equal(20, (await Service().GetAsync("S12", true, Dec15, default)).ReadyInMinutes);
            Assert.Equal(30, (await Service().GetAsync("S29", true, Dec15, default)).ReadyInMinutes);
        }
    }
}
