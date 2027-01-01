using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Commands;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services.Market;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>
    /// Full daily bars (robsmitha.com docs/market-scanners-plan.md, Phase 1): the history job saves each day's open,
    /// high, low, close and volume beside its close, keeps each night's whole market and works out breadth. Every
    /// symbol and price here is made up.
    /// </summary>
    public sealed class MarketBarsTests : IDisposable
    {
        private static readonly DateOnly Dec10 = new(2026, 12, 10);
        private static readonly DateOnly Dec11 = new(2026, 12, 11);
        private static readonly DateOnly Dec14 = new(2026, 12, 14);
        private static readonly DateOnly Dec15 = new(2026, 12, 15);
        private static readonly DateOnly TwoYearsBack = new(2024, 12, 15);

        /// <summary>Tuesday, Dec 15, 2026, 9:00 PM ET: that day's bars are out</summary>
        private static readonly DateTimeOffset Dec15Evening = new(2026, 12, 16, 2, 0, 0, TimeSpan.Zero);

        private readonly FakeClock clock = new(Dec15Evening);
        private readonly PlatformContext platform = Platform();
        private readonly MemoryMarketDayStore days = new();
        private readonly FakeMassive massive;
        private readonly MarketApiLimiter limiter;

        public MarketBarsTests()
        {
            massive = new FakeMassive(() => clock.Now);
            limiter = new MarketApiLimiter(platform, clock);
        }

        public void Dispose() => platform.Dispose();

        private MarketHistoryService Service(IMarketDayStore? store = null) =>
            new(platform, massive, limiter, new NoWaitPacing(wait => clock.Now += wait), clock, store ?? days);

        private Task<string> Run(params string[] symbols) => Service().RunAsync(symbols, default);

        private void TwoYears(string symbol, decimal start) => massive.Daily(symbol, TwoYearsBack, Dec15, start);

        private List<MarketBar> Bars(string symbol) =>
            [.. platform.MarketBars.AsNoTracking().Where(b => b.Symbol == symbol).OrderBy(b => b.TradingDate)];

        private MarketHistorySymbol Tracked(string symbol) => platform.MarketHistorySymbols.AsNoTracking().Single(s => s.Symbol == symbol);

        /// <summary>A symbol whose two years are saved, with or without its bars</summary>
        private void Done(string symbol, bool withBars = true)
        {
            platform.MarketHistorySymbols.Add(new MarketHistorySymbol
            {
                Symbol = symbol, State = MarketHistorySymbol.Done, NeededAt = clock.Now, BackfilledFrom = TwoYearsBack,
                BarsFilledFrom = withBars ? TwoYearsBack : null,
            });
            platform.SaveChanges();
        }

        private void DaySaved(DateOnly day, int bars = 1, bool kept = false)
        {
            platform.MarketHistoryDays.Add(new MarketHistoryDay { TradingDate = day, Bars = bars, Kept = kept, FetchedAt = clock.Now });
            platform.SaveChanges();
        }

        /// <summary>A whole-market night already kept: each symbol's close that day</summary>
        private void Kept(DateOnly day, params (string Symbol, decimal Close, long Volume)[] closes)
        {
            days.SaveAsync(day, [.. closes.Select(c => new MarketDayBar(c.Symbol, new DailyBar(day, c.Close, c.Close, c.Close, c.Close, c.Volume)))], default)
                .GetAwaiter().GetResult();
            DaySaved(day, kept: true);
        }

        private void Day(DateOnly day, params (string Symbol, decimal Close, long Volume)[] closes)
        {
            foreach (var (symbol, close, volume) in closes)
            {
                if (!massive.Bars.TryGetValue(symbol, out var bars)) massive.Bars[symbol] = bars = [];
                bars.Add(new DailyBar(day, close, close, close, close, volume));
            }
        }

        [Fact]
        public async Task A_backfill_saves_each_days_whole_bar_beside_its_close()
        {
            TwoYears("ACME", 50m);

            await Run("ACME");

            var bars = Bars("ACME");
            var sent = massive.Bars["ACME"];
            Assert.Equal(sent.Count, bars.Count);
            Assert.Equal(platform.MarketCloses.Count(c => c.Symbol == "ACME"), bars.Count);
            var last = sent[^1];
            Assert.Equal((last.Date, last.Open, last.High, last.Low, last.Close, last.Volume, last.Vwap, last.Trades),
                (bars[^1].TradingDate, bars[^1].Open, bars[^1].High, bars[^1].Low, bars[^1].Close, bars[^1].Volume, bars[^1].Vwap, bars[^1].Trades));
            // Raw, like the close beside it
            Assert.All(bars, b => Assert.Equal(platform.MarketCloses.Single(c => c.Symbol == "ACME" && c.TradingDate == b.TradingDate).Close, b.Close));
            Assert.Equal(TwoYearsBack, Tracked("ACME").BarsFilledFrom);
        }

        [Fact]
        public async Task The_newest_days_bar_is_saved_for_symbols_whose_history_is_done()
        {
            TwoYears("ACME", 50m);
            TwoYears("OTHR", 20m);
            Done("ACME");

            await Run("ACME");

            var bar = Assert.Single(Bars("ACME"));
            Assert.Equal(Dec15, bar.TradingDate);
            Assert.Equal(massive.Bars["ACME"][^1].High, bar.High);
            Assert.Empty(Bars("OTHR"));   // in the day's file, tracked by no one
        }

        [Fact]
        public async Task A_bar_that_isnt_whole_gives_its_close_to_the_chart_and_no_bar_to_a_scanner()
        {
            Done("ACME");
            Done("HALF");
            massive.Bars["ACME"] = [new DailyBar(Dec15, 50m, 49m, 51m, 48.5m, 1_000)];
            massive.Bars["HALF"] = [new DailyBar(Dec15, 20m, Volume: 500)];   // no open, high or low

            await Run("ACME", "HALF");

            Assert.Equal(20m, platform.MarketCloses.Single(c => c.Symbol == "HALF").Close);
            Assert.Empty(Bars("HALF"));
            Assert.Single(Bars("ACME"));
        }

        [Fact]
        public async Task Finnhubs_evening_close_never_makes_a_bar()
        {
            platform.MarketCloses.Add(new MarketClose { Symbol = "ACME", TradingDate = Dec15, Close = 50m, Source = MarketClose.FromQuote, SavedAt = clock.Now });
            platform.SaveChanges();
            Done("ACME");
            massive.NotOutYet.Add(Dec15);

            await Run("ACME");

            Assert.Empty(platform.MarketBars);
        }

        [Fact]
        public async Task A_symbol_saved_as_closes_only_gets_its_bars_filled_in_and_no_close_changes()
        {
            TwoYears("ACME", 50m);
            Done("ACME", withBars: false);
            DaySaved(Dec15);
            foreach (var bar in massive.Bars["ACME"])
            {
                platform.MarketCloses.Add(new MarketClose { Symbol = "ACME", TradingDate = bar.Date, Close = bar.Close, Source = MarketClose.FromMassive, SavedAt = clock.Now.AddDays(-3) });
            }
            platform.SaveChanges();
            var savedAt = platform.MarketCloses.AsNoTracking().Select(c => c.SavedAt).Distinct().Single();

            var line = await Run("ACME");

            Assert.Equal(massive.Bars["ACME"].Count, Bars("ACME").Count);
            Assert.Equal(TwoYearsBack, Tracked("ACME").BarsFilledFrom);
            Assert.Equal(MarketHistorySymbol.Done, Tracked("ACME").State);
            // The closes are the same ones: none was written again
            Assert.Equal(savedAt, platform.MarketCloses.AsNoTracking().Select(c => c.SavedAt).Distinct().Single());
            // One call for the range; its splits and dividends were saved with its closes (the first two calls are the day's check)
            Assert.Single(massive.Asked, a => a.StartsWith("range"));
            Assert.Contains("filled bars for 1", line);

            // Filled: not asked for again
            clock.Now += TimeSpan.FromMinutes(10);
            await Run("ACME");
            Assert.Single(massive.Asked, a => a.StartsWith("range"));
        }

        [Fact]
        public async Task Bars_are_filled_with_what_is_left_of_the_runs_12_ranges_after_new_symbols()
        {
            var old = Enumerable.Range(0, 15).Select(i => $"OLD{i:00}").ToArray();
            foreach (var s in old)
            {
                TwoYears(s, 10m);
                Done(s, withBars: false);
            }
            DaySaved(Dec15);
            var fresh = Enumerable.Range(0, 5).Select(i => $"NEW{i:00}").ToArray();
            foreach (var s in fresh) TwoYears(s, 10m);

            var line = await Run([.. old, .. fresh]);

            Assert.Equal(MarketHistoryService.BackfillPerRun, massive.Asked.Count(a => a.StartsWith("range")));
            Assert.Equal(5, massive.Asked.Count(a => a.StartsWith("range:NEW")));
            Assert.Contains("filled bars for 7", line);
            Assert.Contains("8 waiting for bars", line);
            for (var i = 0; i < massive.AskedAt.Count; i++)
            {
                var at = massive.AskedAt[i];
                Assert.True(massive.AskedAt.Count(t => t > at.AddMinutes(-1) && t <= at) <= 4, $"call {i} was the 5th in a minute");
            }
        }

        [Fact]
        public async Task A_symbol_whose_bars_cant_be_read_stays_done_and_waits_longer_each_time()
        {
            TwoYears("ACME", 50m);
            Done("ACME", withBars: false);
            DaySaved(Dec15);
            massive.Outcome = MassiveOutcome.Failed;
            massive.OutcomeFor = ["ACME"];

            await Run("ACME");

            var row = Tracked("ACME");
            Assert.Equal(MarketHistorySymbol.Done, row.State);
            Assert.Null(row.BarsFilledFrom);
            Assert.Equal(1, row.Attempts);
            Assert.True(row.NextTryAt > clock.Now);

            // Not asked again until then
            var asked = massive.Asked.Count(a => a.StartsWith("range"));
            clock.Now += TimeSpan.FromMinutes(10);
            await Run("ACME");
            Assert.Equal(asked, massive.Asked.Count(a => a.StartsWith("range")));
        }

        [Fact]
        public async Task Each_nights_whole_market_is_kept_and_the_day_is_marked()
        {
            TwoYears("ACME", 50m);
            TwoYears("OTHR", 20m);
            Done("ACME");

            var line = await Run("ACME");

            var kept = await days.GetAsync(Dec15, default);
            Assert.Equal(["ACME", "OTHR"], kept!.Select(b => b.Symbol).Order());
            Assert.Equal(massive.Bars["OTHR"][^1], kept.Single(b => b.Symbol == "OTHR").Bar);
            Assert.True(platform.MarketHistoryDays.Single(d => d.TradingDate == Dec15).Kept);
            Assert.Contains("kept the whole day", line);
        }

        [Fact]
        public async Task A_night_that_cant_be_kept_still_saves_its_bars()
        {
            TwoYears("ACME", 50m);
            Done("ACME");

            await Service(new NoMarketDayStore()).RunAsync(["ACME"], default);

            Assert.Single(Bars("ACME"));
            Assert.False(platform.MarketHistoryDays.Single(d => d.TradingDate == Dec15).Kept);
            Assert.Empty(platform.MarketBreadthDays);
        }

        [Fact]
        public async Task Breadth_counts_what_rose_and_fell_against_the_trading_day_before()
        {
            Done("ACME");
            Kept(Dec14, ("ACME", 50m, 100), ("UPPP", 10m, 100), ("DOWN", 10m, 100), ("FLAT", 10m, 100), ("GONE", 10m, 100));
            Day(Dec15, ("ACME", 51m, 1_000), ("UPPP", 11m, 2_000), ("DOWN", 9m, 4_000), ("FLAT", 10m, 8_000), ("NEWW", 10m, 16_000));

            await Run("ACME");

            var breadth = platform.MarketBreadthDays.Single();
            Assert.Equal((Dec15, Dec14), (breadth.TradingDate, breadth.ComparedWith));
            // NEWW had no close the day before and GONE none today: neither is counted
            Assert.Equal((2, 1, 1), (breadth.Advancers, breadth.Decliners, breadth.Unchanged));
            Assert.Equal((3_000L, 4_000L, 8_000L), (breadth.AdvancingVolume, breadth.DecliningVolume, breadth.UnchangedVolume));
        }

        [Fact]
        public async Task The_first_night_kept_has_nothing_to_be_compared_with()
        {
            Done("ACME");
            Day(Dec15, ("ACME", 51m, 1_000));

            await Run("ACME");

            Assert.Empty(platform.MarketBreadthDays);
        }

        [Fact]
        public async Task Breadth_reaches_across_a_holiday_but_never_across_a_day_that_was_missed()
        {
            Done("ACME");
            // Thursday kept; Friday was a holiday (asked for, no bars); Monday missed; Tuesday is tonight
            Kept(Dec10, ("ACME", 50m, 100));
            DaySaved(Dec11, bars: 0);
            Day(Dec14, ("ACME", 51m, 1_000));
            Day(Dec15, ("ACME", 49m, 2_000));

            await Run("ACME");

            // Tonight's run saved Tuesday first, with Monday unknown, then mended Monday: each got its own neighbour
            var breadth = platform.MarketBreadthDays.OrderBy(b => b.TradingDate).ToList();
            Assert.Equal([(Dec14, Dec10), (Dec15, Dec14)], breadth.Select(b => (b.TradingDate, b.ComparedWith)));
            Assert.Equal((1, 0), (breadth[0].Advancers, breadth[0].Decliners));
            Assert.Equal((0, 1), (breadth[1].Advancers, breadth[1].Decliners));
        }

        [Fact]
        public async Task A_gap_that_is_never_mended_leaves_no_breadth_rather_than_a_wrong_one()
        {
            Done("ACME");
            Kept(Dec11, ("ACME", 50m, 100));
            Day(Dec15, ("ACME", 49m, 2_000));

            // Tuesday is saved in a run that ends before Monday, missed, is asked for
            await StoppingAfter(1).RunAsync(["ACME"], default);

            Assert.Equal(["grouped:2026-12-15"], massive.Asked);
            Assert.True(platform.MarketHistoryDays.Single(d => d.TradingDate == Dec15).Kept);
            Assert.Empty(platform.MarketBreadthDays);
        }

        /// <summary>A run whose time is up the first time it has to wait after this many calls to Massive</summary>
        private MarketHistoryService StoppingAfter(int calls) => new(platform, massive, limiter,
            new NoWaitPacing(wait => clock.Now += massive.Asked.Count >= calls ? MarketHistoryService.RunFor : wait), clock, days);

        [Fact]
        public async Task The_daily_check_of_splits_and_dividends_goes_on_from_where_the_last_run_stopped()
        {
            var symbols = Enumerable.Range(0, 120).Select(i => $"S{i:000}").ToArray();
            foreach (var s in symbols) Done(s);
            DaySaved(Dec15);

            // This run ends after the first batch's two calls and one more
            var line = await StoppingAfter(3).RunAsync(symbols, default);

            Assert.DoesNotContain("checked splits and dividends", line);
            Assert.Equal(["splits:S000", "dividends:S000", "splits:S050"], massive.Asked.Where(a => !a.StartsWith("short")).Select(a => a.Split(',')[0]));

            // The next run starts at the second batch, not the first, and finishes
            massive.Asked.Clear();
            clock.Now += TimeSpan.FromMinutes(10);
            line = await Run(symbols);

            Assert.Equal(["splits:S050", "dividends:S050", "splits:S100", "dividends:S100"], massive.Asked.Where(a => !a.StartsWith("short")).Select(a => a.Split(',')[0]));
            Assert.Contains("checked splits and dividends", line);

            // Through for today: not looked at again
            massive.Asked.Clear();
            clock.Now += TimeSpan.FromMinutes(10);
            await Run(symbols);
            Assert.Empty(massive.Asked);
        }

        [Fact]
        public async Task A_place_left_on_another_day_starts_the_check_again()
        {
            var symbols = Enumerable.Range(0, 60).Select(i => $"S{i:000}").ToArray();
            foreach (var s in symbols) Done(s);
            DaySaved(Dec15);
            platform.MarketData.Add(new MarketDataEntry
            {
                Endpoint = MarketHistoryService.ActionsEndpoint, Key = "US", Json = """{"after":"S049","day":"2026-12-14","splits":0,"dividends":0}""",
                FetchedAt = clock.Now.AddDays(-1), FreshUntil = clock.Now.AddDays(-1),
            });
            platform.SaveChanges();

            await Run(symbols);

            Assert.Equal(["splits:S000", "dividends:S000", "splits:S050", "dividends:S050"], massive.Asked.Where(a => !a.StartsWith("short")).Select(a => a.Split(',')[0]));
        }

        [Fact]
        public async Task The_sector_funds_are_tracked_for_every_site_as_SPY_is()
        {
            using var host = new Elysian.Tests.TestHost();
            var history = new Asked();
            var handler = new SaveMarketHistoryCommandHandler(host.Context, history, new NoFilings(), Facts(platform, clock), NullLogger<SaveMarketHistoryCommandHandler>.Instance);

            await handler.Handle(new SaveMarketHistoryCommand(), default);

            Assert.Equal(11, SectorFunds.Names.Count);
            Assert.All(SectorFunds.Names.Keys, fund => Assert.Contains(fund, history.Symbols));
            Assert.Contains("SPY", history.Symbols);
            Assert.Equal(history.Symbols.Count, history.Symbols.Distinct().Count());
        }

        private sealed class Asked : IMarketHistory
        {
            public IReadOnlyCollection<string> Symbols { get; private set; } = [];

            public Task<string> RunAsync(IReadOnlyCollection<string> symbols, CancellationToken cancellationToken)
            {
                Symbols = symbols;
                return Task.FromResult(SaveMarketHistoryCommandHandler.NothingToDo);
            }

            public Task<SymbolHistory> GetAsync(string symbol, bool tracked, DateOnly today, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<SymbolHistory> FillNowAsync(string symbol, DateOnly today, CancellationToken cancellationToken) => throw new NotSupportedException();
            public Task<IReadOnlyList<CorporateDividend>> GetDividendsForAsync(IReadOnlyCollection<string> symbols, DateOnly exFrom, CancellationToken cancellationToken) =>
                throw new NotSupportedException();
            public Task<IReadOnlyList<(DateOnly ExDate, decimal Amount)>> GetDividendsAsync(string symbol, DateOnly after, DateOnly through, CancellationToken cancellationToken) =>
                throw new NotSupportedException();
        }

        [Fact]
        public async Task A_kept_night_reads_back_as_it_was_saved_and_only_for_its_own_day()
        {
            var bars = new List<MarketDayBar>
            {
                new("ACME", new DailyBar(Dec15, 50.25m, 49.5m, 51m, 49m, 1_234_567, 50.1m, 4_321)),
                new("HALF", new DailyBar(Dec15, 20m)),
            };
            using var stream = new MemoryStream();
            await MarketDayFile.WriteAsync(stream, Dec15, bars, default);

            stream.Position = 0;
            Assert.Equal(bars, await MarketDayFile.ReadAsync(stream, Dec15, default));
            stream.Position = 0;
            Assert.Null(await MarketDayFile.ReadAsync(stream, Dec14, default));
            Assert.Equal("2026/2026-12-15.json.gz", BlobMarketDayStore.BlobName(Dec15));
        }

        [Fact]
        public void The_whole_market_is_kept_in_the_hosts_storage_when_it_has_one()
        {
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddSingleton(platform);
            collection.AddSingleton(TimeProvider.System);
            collection.AddInvestmentFeatures(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["EdgarSettings:UserAgent"] = "Example example@example.com" }).Build());
            using var provider = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            using var scope = provider.CreateScope();

            Assert.IsType<NoMarketDayStore>(scope.ServiceProvider.GetRequiredService<IMarketDayStore>());
            Assert.IsType<MarketHistoryService>(scope.ServiceProvider.GetRequiredService<IMarketHistory>());

            collection.AddSingleton(new Azure.Storage.Blobs.BlobServiceClient("UseDevelopmentStorage=true"));
            using var withStorage = collection.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
            Assert.IsType<BlobMarketDayStore>(withStorage.GetRequiredService<IMarketDayStore>());
        }

        // Split adjustment, for anything that compares one day's bar with another's

        private static PriceBar Raw(int day, decimal price, decimal volume) =>
            new(new DateOnly(2026, 11, day), price, price + 1, price - 1, price + 0.5m, volume);

        [Fact]
        public void Bars_before_a_split_are_divided_by_it_and_their_volume_multiplied()
        {
            var bars = new[] { Raw(2, 400m, 1_000), Raw(3, 404m, 1_100), Raw(4, 101m, 4_000) };
            var splits = new[] { new SplitFound(new DateOnly(2026, 11, 4), 4m) };

            var adjusted = MarketBars.Adjusted(bars, splits, new DateOnly(2026, 11, 30));

            Assert.Equal(new PriceBar(new DateOnly(2026, 11, 2), 100m, 100.25m, 99.75m, 100.125m, 4_000), adjusted[0]);
            Assert.Equal(new PriceBar(new DateOnly(2026, 11, 3), 101m, 101.25m, 100.75m, 101.125m, 4_400), adjusted[1]);
            Assert.Equal(bars[2], adjusted[2]);   // the split's own day is already on the new share count
        }

        [Fact]
        public void A_reverse_split_and_two_splits_in_a_row_are_applied_the_same_way()
        {
            var bars = new[] { Raw(2, 1m, 10_000), Raw(10, 10m, 1_000), Raw(20, 5m, 2_000) };
            var splits = new[] { new SplitFound(new DateOnly(2026, 11, 10), 0.1m), new SplitFound(new DateOnly(2026, 11, 20), 2m) };

            var adjusted = MarketBars.Adjusted(bars, splits, new DateOnly(2026, 11, 30));

            Assert.Equal((5m, 2_000m), (adjusted[0].Open, adjusted[0].Volume));   // ÷ 0.1 then ÷ 2
            Assert.Equal((5m, 2_000m), (adjusted[1].Open, adjusted[1].Volume));
            Assert.Equal((5m, 2_000m), (adjusted[2].Open, adjusted[2].Volume));
        }

        [Fact]
        public void Read_as_of_a_past_day_no_later_split_or_bar_reaches_back()
        {
            var bars = new[] { Raw(2, 400m, 1_000), Raw(3, 404m, 1_100), Raw(4, 101m, 4_000) };
            var splits = new[] { new SplitFound(new DateOnly(2026, 11, 4), 4m) };

            var adjusted = MarketBars.Adjusted(bars, splits, new DateOnly(2026, 11, 3));

            Assert.Equal([bars[0], bars[1]], adjusted);
        }
    }
}
