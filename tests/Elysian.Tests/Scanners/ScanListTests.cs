using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Services.Market;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Assistant;
using Elysian.Tests.Investments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.Scanners
{
    /// <summary>
    /// The lists scanners run over, the settings page, and the scanners that need a stock's sector or the sector funds
    /// (robsmitha.com docs/market-scanners-plan.md, "Settings" and Part 1). LEAD, SLOW, DIPS and NEWX are made-up
    /// stocks; the sector funds here carry made-up bars under their real symbols.
    /// </summary>
    public sealed class ScanListTests : ScanTestBase
    {
        private static readonly DateOnly Friday = MarketCalendar.PreviousMarketDay(Monday);
        private const string Stronger = "stronger-than-market";
        private const string Leaders = "sector-leaders";
        private int maxSymbols = 200;

        public ScanListTests()
        {
            facts.Known.AddRange([new("DIPS", "Dips Inc", "stock"), new("NEWX", "Newly Listed Co", "stock"), new("FUND", "A Made-up Fund", "fund"),
                new("ACME", "Acme Corp", "stock")]);
        }

        private ScannerPages SettingsPages() => new(host.Context, host.ClaimsPrincipalAccessor, new MarketBarsReader(platform),
            Options.Create(new ScannersSettings { Tenants = ["test"], MaxSymbols = maxSymbols }), host.TenantAccessor);

        private ScanSettingsPages Settings() => new(host.Context, SettingsPages(), Stocks(), new MarketBarsReader(platform), clock, Reader(SettingsPages()));

        private Task<ScanSettingsModel> PageOfSettings() => new GetScanSettingsQueryHandler(Settings()).Handle(new GetScanSettingsQuery(), default);

        private Task<ScanSettingsModel> NameAsync(string name, int? listId = null) =>
            new SaveScanListCommandHandler(host.Context, SettingsPages(), Settings(), clock).Handle(new SaveScanListCommand(listId, name), default);

        private Task<ScanSettingsModel> AddAsync(int listId, string symbol) =>
            new AddScanListSymbolCommandHandler(host.Context, SettingsPages(), Stocks(), Settings(), facts, clock).Handle(new AddScanListSymbolCommand(listId, symbol), default);

        private Task<ScanSettingsModel> RemoveAsync(int listId, string symbol) =>
            new RemoveScanListSymbolCommandHandler(host.Context, SettingsPages(), Settings(), clock).Handle(new RemoveScanListSymbolCommand(listId, symbol), default);

        private Task<ScanSettingsModel> DeleteAsync(int listId) =>
            new DeleteScanListCommandHandler(host.Context, SettingsPages(), Settings(), clock).Handle(new DeleteScanListCommand(listId), default);

        private Task<ScanSettingsModel> RunOverAsync(string key, params string[] lists) =>
            new SaveScannerListsCommandHandler(host.Context, SettingsPages(), Stocks(), Settings(), clock).Handle(new SaveScannerListsCommand(key, [.. lists]), default);

        private async Task<int> ListAsync(string name, params string[] symbols)
        {
            var id = (await NameAsync(name)).Lists.Single(l => l.Name == name).ListId!.Value;
            foreach (var symbol in symbols) await AddAsync(id, symbol);
            return id;
        }

        private static string Field(CustomValidationException e, string field) => Assert.Single(e.Errors[field]);

        private ScanRun Night(DateOnly day) => host.Context.ScanRuns.AsNoTracking().Single(r => r.TradingDate == day);

        private static Dictionary<string, int> Why(ScanRun run) => run.SkippedJson == null ? [] : JsonSerializer.Deserialize<Dictionary<string, int>>(run.SkippedJson)!;

        private void Watch(string symbol) =>
            host.Context.WatchListItems.Add(new WatchListItem { UserId = Me, Symbol = symbol, Name = symbol + " Co", Kind = "stock", AddedAt = clock.Now });

        // ---- The settings page

        [Fact]
        public async Task The_page_lists_every_scanner_with_its_lists_and_the_three_lists_everyone_has()
        {
            var page = await PageOfSettings();
            Assert.True(page.Available);
            Assert.Equal(ReadyMadeScanners.All.Select(s => s.Key), page.Scanners.Select(s => s.Key));
            // What a scanner runs over before anyone chose: what the person holds and watches, except the one made for the sector funds
            Assert.All(page.Scanners, s => Assert.Equal(s.Key == Leaders ? [Scanner.Sectors] : [Scanner.Holdings, Scanner.Watch], s.Lists));
            Assert.Equal([(Scanner.Holdings, 1), (Scanner.Watch, 1), (Scanner.Sectors, 11)], page.Lists.Select(l => (l.Key, l.Count)));
            Assert.All(page.Lists, l => Assert.Null(l.ListId));
            Assert.Equal((2, 200, ScannerWords.Notice), (page.Symbols, page.MaxSymbols, page.Notice));
            // Both stocks have a year and more of bars
            Assert.Empty(page.ShortHistory);
        }

        [Fact]
        public async Task A_site_without_scanners_gets_an_empty_page_and_can_change_nothing()
        {
            var off = new ScannerPages(host.Context, host.ClaimsPrincipalAccessor, new MarketBarsReader(platform), Options.Create(new ScannersSettings()), host.TenantAccessor);
            var settings = new ScanSettingsPages(host.Context, off, Stocks(), new MarketBarsReader(platform), clock, Reader(off));
            var page = await settings.ModelAsync(default);
            Assert.False(page.Available);
            Assert.Empty(page.Scanners);
            await Assert.ThrowsAsync<ConflictException>(() =>
                new SaveScanListCommandHandler(host.Context, off, settings, clock).Handle(new SaveScanListCommand(null, "Ideas"), default));
            Assert.Empty(host.Context.ScanLists);
        }

        // ---- A person's own lists

        [Fact]
        public async Task A_list_is_made_renamed_and_named_once()
        {
            var page = await NameAsync("  Ideas ");
            var list = page.Lists.Single(l => l.ListId != null);
            Assert.Equal(("Ideas", 0, Scanner.ListKey(list.ListId!.Value)), (list.Name, list.Count, list.Key));

            Assert.Equal(ListWords.NameTaken, Field(await Assert.ThrowsAsync<CustomValidationException>(() => NameAsync("ideas")), "Name"));
            Assert.Equal(ListWords.NameNeeded, Field(await Assert.ThrowsAsync<CustomValidationException>(() => NameAsync("  ")), "Name"));
            Assert.Equal(ListWords.NameNeeded, Field(await Assert.ThrowsAsync<CustomValidationException>(() => NameAsync(new string('x', 61))), "Name"));

            page = await NameAsync("Better ideas", list.ListId);
            Assert.Equal("Better ideas", page.Lists.Single(l => l.ListId != null).Name);
            // Renaming it to its own name is fine
            await NameAsync("Better ideas", list.ListId);
            Assert.Single(host.Context.ScanLists);
        }

        [Fact]
        public async Task A_person_has_ten_lists_at_most()
        {
            for (var i = 1; i <= ScanList.MaxPerPerson; i++) await NameAsync($"List {i}");
            Assert.Equal(ListWords.TooManyLists, (await Assert.ThrowsAsync<ConflictException>(() => NameAsync("One more"))).Message);
        }

        [Fact]
        public async Task A_symbol_goes_on_a_list_only_if_the_provider_knows_it_and_only_once()
        {
            var id = await ListAsync("Ideas");
            var page = await AddAsync(id, " dips ");
            var row = Assert.Single(page.Lists.Single(l => l.ListId == id).Symbols);
            Assert.Equal(("DIPS", "Dips Inc", "stock", 0), (row.Symbol, row.Name, row.Kind, row.Bars));
            Assert.Equal(3, page.Symbols);

            Assert.Equal("DIPS is already on this list.", Field(await Assert.ThrowsAsync<CustomValidationException>(() => AddAsync(id, "DIPS")), "Symbol"));
            Assert.Equal("Finnhub doesn't have ZZZZ as a US stock or fund.", Field(await Assert.ThrowsAsync<CustomValidationException>(() => AddAsync(id, "ZZZZ")), "Symbol"));
            Assert.Equal(ListWords.BadSymbol, Field(await Assert.ThrowsAsync<CustomValidationException>(() => AddAsync(id, "not a symbol!")), "Symbol"));

            // Taking it off, and taking off one that isn't there
            page = await RemoveAsync(id, "dips");
            Assert.Empty(page.Lists.Single(l => l.ListId == id).Symbols);
            await RemoveAsync(id, "DIPS");
            Assert.Empty(host.Context.ScanListSymbols);
        }

        [Fact]
        public async Task The_limit_counts_each_stock_once_across_what_is_held_watched_and_listed()
        {
            maxSymbols = 3;
            var id = await ListAsync("Ideas", "DIPS");
            // ACME is held already: listing it adds no stock, so the limit doesn't stop it
            var page = await AddAsync(id, "ACME");
            Assert.Equal((3, 3), (page.Symbols, page.MaxSymbols));
            Assert.Equal(ListWords.OverTheCap(3), (await Assert.ThrowsAsync<ConflictException>(() => AddAsync(id, "NEWX"))).Message);
            Assert.Equal(["ACME", "DIPS"], host.Context.ScanListSymbols.AsNoTracking().Select(s => s.Symbol).Order());
        }

        [Fact]
        public async Task A_stock_with_too_few_bars_is_named_on_the_page_with_how_many_it_has()
        {
            Stock("NEWX", ScanKit.Climb(140, Monday));
            var id = await ListAsync("Ideas", "NEWX", "DIPS");
            var page = await PageOfSettings();
            Assert.Equal([("DIPS", 0), ("NEWX", 140)], page.ShortHistory.Select(s => (s.Symbol, s.Bars)));
            Assert.Equal(140, page.Lists.Single(l => l.ListId == id).Symbols.Single(s => s.Symbol == "NEWX").Bars);
            Assert.Contains("253 market days", page.HistoryNote);
        }

        [Fact]
        public async Task The_history_job_keeps_bars_for_listed_stocks_and_reads_filings_only_for_what_is_held_and_watched()
        {
            await ListAsync("Ideas", "DIPS", "FUND");
            var (all, stocks) = await HoldingLots.TenantSymbolsAsync(host.Context, default);
            // SPY is the benchmark, tracked for everyone
            Assert.Equal(["ACME", "DIPS", "FUND", "OTHR", "SPY"], all.Order());
            Assert.Equal(["ACME", "OTHR"], stocks.Order());
        }

        [Fact]
        public async Task Someone_elses_list_is_not_found()
        {
            var id = await ListAsync("Ideas", "DIPS");
            host.ClaimsPrincipalAccessor.Principal = TestHost.Principal(Them, "them@example.com");
            await Assert.ThrowsAsync<NotFoundException>(() => AddAsync(id, "NEWX"));
            await Assert.ThrowsAsync<NotFoundException>(() => RemoveAsync(id, "DIPS"));
            await Assert.ThrowsAsync<NotFoundException>(() => DeleteAsync(id));
            await Assert.ThrowsAsync<NotFoundException>(() => NameAsync("Theirs now", id));
            Assert.Equal(ListWords.NoSuchList, Field(await Assert.ThrowsAsync<CustomValidationException>(() => RunOverAsync(ScanKit.Oversold, Scanner.ListKey(id))), "Lists"));
            // Their page shows none of it, and they can use the name themselves
            Assert.DoesNotContain((await PageOfSettings()).Lists, l => l.ListId != null);
            await NameAsync("Ideas");

            host.ClaimsPrincipalAccessor.Principal = TestHost.Principal(Me, "me@example.com");
            Assert.Equal("DIPS", Assert.Single(host.Context.ScanListSymbols.AsNoTracking().Where(s => s.UserId == Me)).Symbol);
        }

        // ---- Which lists a scanner runs over

        [Fact]
        public async Task A_scanner_runs_only_over_the_lists_chosen_for_it()
        {
            // DIPS is oversold on Monday, as ACME is, and is only on the person's own list
            Stock("DIPS", ScanKit.OversoldOn(Monday));
            var id = await ListAsync("Ideas", "DIPS");
            var page = await RunOverAsync(ScanKit.Oversold, Scanner.ListKey(id));
            Assert.Equal([Scanner.ListKey(id)], page.Scanners.Single(s => s.Key == ScanKit.Oversold).Lists);
            // Choosing lists doesn't turn it on
            Assert.False(page.Scanners.Single(s => s.Key == ScanKit.Oversold).On);

            await TurnAsync(ScanKit.Oversold);
            await Scans().ScanAsync(Me, default);
            Assert.Equal("DIPS", Assert.Single(Live()).Signal.Symbol);
            Assert.Equal(1, Night(Monday).Stocks);
        }

        [Fact]
        public async Task With_every_list_chosen_a_stock_on_two_of_them_is_judged_once()
        {
            Stock("DIPS", ScanKit.OversoldOn(Monday));
            var id = await ListAsync("Ideas", "DIPS", "ACME");
            await RunOverAsync(ScanKit.Oversold, Scanner.ListKey(id), Scanner.Watch, Scanner.Holdings);
            // Kept in the page's order whatever order they were sent in
            Assert.Equal($"holdings,watch,{Scanner.ListKey(id)}", host.Context.Scanners.AsNoTracking().Single().Lists);
            await TurnAsync(ScanKit.Oversold);
            await Scans().ScanAsync(Me, default);
            Assert.Equal(["ACME", "DIPS"], Live().Select(o => o.Signal.Symbol).Order());
            Assert.Equal((3, 3), (Night(Monday).Stocks, Night(Monday).Checked));
        }

        [Fact]
        public async Task A_scanner_needs_a_list_and_only_takes_ones_that_exist()
        {
            Assert.Equal(ListWords.NeedsAList, Field(await Assert.ThrowsAsync<CustomValidationException>(() => RunOverAsync(ScanKit.Oversold)), "Lists"));
            Assert.Equal(ListWords.NoSuchList, Field(await Assert.ThrowsAsync<CustomValidationException>(() => RunOverAsync(ScanKit.Oversold, "list-999")), "Lists"));
            await Assert.ThrowsAsync<NotFoundException>(() => RunOverAsync("no-such-scanner", Scanner.Watch));
            Assert.Empty(host.Context.Scanners);
        }

        [Fact]
        public async Task Deleting_a_list_takes_it_off_its_scanners_and_leaves_none_with_nothing_to_run_over()
        {
            Stock("DIPS", ScanKit.OversoldOn(Monday));
            var id = await ListAsync("Ideas", "DIPS");
            await RunOverAsync(ScanKit.Oversold, Scanner.ListKey(id));
            await RunOverAsync(ScanKit.Pullback, Scanner.ListKey(id), Scanner.Watch);
            await RunOverAsync(Leaders, Scanner.ListKey(id));
            await TurnAsync(ScanKit.Oversold);
            await Scans().ScanAsync(Me, default);
            var signal = Assert.Single(Live());

            var page = await DeleteAsync(id);
            Assert.DoesNotContain(page.Lists, l => l.ListId != null);
            Assert.Empty(host.Context.ScanListSymbols);
            Assert.Equal([Scanner.Holdings, Scanner.Watch], page.Scanners.Single(s => s.Key == ScanKit.Oversold).Lists);
            Assert.Equal([Scanner.Watch], page.Scanners.Single(s => s.Key == ScanKit.Pullback).Lists);
            // The one made for the sector funds goes back to them
            Assert.Equal([Scanner.Sectors], page.Scanners.Single(s => s.Key == Leaders).Lists);
            // The signal it found there stays, and is still followed
            Assert.Equal(signal.SignalId, Assert.Single(Live()).SignalId);
        }

        // ---- Scanners that need a stock's sector, or the sector funds

        /// <summary>
        /// LEAD moves 10 points ahead of the market on Monday and is a technology stock, whose fund it also leads. SLOW
        /// keeps pace with the market. Both are watched.
        /// </summary>
        private void Leader()
        {
            Watch("LEAD");
            Watch("SLOW");
            host.Context.SaveChanges();
            Stock("LEAD", ScanKit.Climb(261, Friday, step: 0.001).Then(0.02));
            Stock("SLOW", ScanKit.Climb(262, Monday, step: 0.0003));
            Stock("XLK", ScanKit.Climb(262, Monday, start: 100, step: 0.0005));
            facts.Industries["LEAD"] = "Technology";
            // ACME and OTHR have led the market for months. One is in a sector whose fund has no bars here; the other is in no sector fund's industry.
            facts.Industries["ACME"] = "Energy";
            facts.Industries["OTHR"] = "Something no fund covers";
        }

        [Fact]
        public async Task Stronger_than_the_market_reads_a_stocks_sector_only_when_the_rest_holds()
        {
            Leader();
            await TurnAsync(Stronger);
            var counts = await Scans().ScanAsync(Me, default);
            Assert.Equal(1, counts.NewSignals);
            var signal = Assert.Single(Live()).Signal;
            Assert.Equal(("LEAD", "up", 60), (signal.Symbol, signal.Direction, signal.HorizonBars));

            // SLOW was never ahead of the market, so nobody asked what sector it is in
            Assert.Equal(["ACME", "LEAD", "OTHR"], facts.AskedIndustries.Order());
            Assert.Equal(new Dictionary<string, int> { [ScanEvaluator.SectorBarsMissing] = 1, [ScanEvaluator.NoSector] = 1 }, Why(Night(Monday)));

            // The page says what it compared with
            var page = await Pages().SignalAsync(signal.SignalId, default);
            Assert.Contains(page.Conditions, c => c.Name == "Ahead of its sector fund over 126 days" && c.Values.ContainsKey("return_126_vs_sector"));
        }

        [Fact]
        public async Task A_stock_whose_industry_cant_be_read_is_skipped_and_the_night_says_so()
        {
            Leader();
            facts.Industries.Remove("LEAD");
            await TurnAsync(Stronger);
            await Scans().ScanAsync(Me, default);
            Assert.Empty(Live());
            Assert.Equal(1, Why(Night(Monday))[ScanEvaluator.SectorUnread]);
        }

        [Fact]
        public async Task A_backtest_of_a_sector_rule_says_it_used_todays_sector()
        {
            Leader();
            await TurnAsync(Stronger);
            Assert.Contains(BacktestWords.TodaysSector, (await PageAsync(Stronger)).Backtest.Biases);
            Assert.DoesNotContain(BacktestWords.TodaysSector, (await PageAsync(ScanKit.Oversold)).Backtest.Biases);

            var run = await RunAsync(Stronger);
            Assert.Equal(BacktestRun.Done, run.State);
            var found = Replayed();
            Assert.Contains(found, o => o.Signal.Symbol == "LEAD" && o.Signal.FiredOn == Monday);
            // Only stocks with a sector fund and its bars could match
            Assert.All(found, o => Assert.Equal("LEAD", o.Signal.Symbol));
        }

        /// <summary>The 11 sector funds, each climbing a little faster than the one before; on Monday the fourth-strongest jumps into the top three</summary>
        private string SectorFundsWithOneEntering()
        {
            var funds = StockLists.SectorFundSymbols;
            Assert.Equal(11, funds.Count);
            for (var k = 0; k < funds.Count; k++) Stock(funds[k], ScanKit.Climb(261, Friday, start: 100, step: 0.0001 * (k + 1)).Then(k == 7 ? 0.03 : 0.0005));
            return funds[7];
        }

        [Fact]
        public async Task Sector_leaders_runs_over_the_sector_funds_and_fires_on_the_one_that_entered_the_top_three()
        {
            var entered = SectorFundsWithOneEntering();
            await TurnAsync(Leaders);
            Assert.Equal(Scanner.Sectors, host.Context.Scanners.AsNoTracking().Single().Lists);
            await Scans().ScanAsync(Me, default);

            var signal = Assert.Single(Live()).Signal;
            Assert.Equal((entered, 20), (signal.Symbol, signal.HorizonBars));
            Assert.Equal((11, 11, 0), (Night(Monday).Stocks, Night(Monday).Checked, Night(Monday).Skipped));
            // Nobody here holds a sector fund
            Assert.False((await Pages().SignalAsync(signal.SignalId, default)).Signal.Held);
        }

        [Fact]
        public async Task Sector_leaders_without_the_funds_bars_skips_and_says_why()
        {
            // Only one fund has bars
            Stock("XLK", ScanKit.Climb(262, Monday, start: 100, step: 0.0005));
            await TurnAsync(Leaders);
            await Scans().ScanAsync(Me, default);
            Assert.Empty(Live());
            Assert.Equal(new Dictionary<string, int> { [ScanService.NoBars] = 10, [ScanEvaluator.FundsUnread] = 1 }, Why(Night(Monday)));
        }

        // ---- A copy that asks the weekly trend to agree

        private Task<ScannerPageModel> WeeklyAsync(string key)
        {
            var sender = new QuerySender();
            sender.Handle(new GetScannerQueryHandler(Pages(), Backtests()));
            sender.Handle(new SaveScannerCommandHandler(host.Context, Pages(), sender, clock));
            return new CopyWithWeeklyCommandHandler(host.Context, Pages(), sender).Handle(new CopyWithWeeklyCommand(key), default);
        }

        [Fact]
        public async Task A_weekly_copy_is_a_scanner_of_the_persons_own_with_the_same_rule_and_one_more_test()
        {
            var page = await WeeklyAsync(ScanKit.Oversold);
            Assert.Equal(("Oversold in an uptrend, weekly agrees", true, false, 1), (page.Scanner.Name, page.Scanner.Custom, page.Scanner.On, page.Scanner.Version));
            Assert.True(page.Scanner.WeeklyAgrees);
            Assert.False((await PageAsync(ScanKit.Oversold)).Scanner.WeeklyAgrees);
            Assert.Equal([.. RuleWords.Sentences(ScanKit.Rule(ScanKit.Oversold)), RuleWords.WeeklyAgrees(true)], page.Scanner.Rules);
            // The ready-made one is untouched: the two are compared by their own records
            Assert.DoesNotContain(RuleWords.WeeklyAgrees(true), (await PageAsync(ScanKit.Oversold)).Scanner.Rules);

            // A copy of the copy would ask the same thing twice
            Assert.Equal(ListWords.AlreadyWeekly, (await Assert.ThrowsAsync<ConflictException>(() => WeeklyAsync(page.Scanner.Key))).Message);
        }

        [Fact]
        public async Task A_weekly_copy_runs_over_the_lists_of_the_one_it_was_copied_from()
        {
            var id = await ListAsync("Ideas", "DIPS");
            await RunOverAsync(ScanKit.Oversold, Scanner.ListKey(id));
            await WeeklyAsync(ScanKit.Oversold);
            await WeeklyAsync(Leaders);
            Assert.Equal([Scanner.ListKey(id), Scanner.ListKey(id), Scanner.Sectors],
                host.Context.Scanners.AsNoTracking().OrderBy(s => s.ScannerId).Select(s => s.Lists));
        }

        [Fact]
        public async Task Both_run_the_same_night_and_the_copy_fires_only_where_the_week_agrees()
        {
            // ACME has climbed for a year: its last full week closed above a rising 30-week average, so both fire on its dip
            var copy = await WeeklyAsync(ScanKit.Oversold);
            await TurnAsync(ScanKit.Oversold);
            await TurnAsync(copy.Scanner.Key);
            await Scans().ScanAsync(Me, default);
            var signals = Live().Select(o => o.Signal).ToList();
            Assert.Equal(2, signals.Count);
            Assert.All(signals, s => Assert.Equal("ACME", s.Symbol));
            Assert.Equal(2, signals.Select(s => s.ScannerId).Distinct().Count());
            var weekly = signals.Single(s => s.ScannerId == copy.Scanner.ScannerId);
            Assert.Contains("The weekly trend agrees", (await Pages().SignalAsync(weekly.SignalId, default)).Conditions.Select(c => c.Name));
        }
    }
}
