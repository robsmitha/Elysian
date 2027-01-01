using Elysian.Application.Exceptions;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services.Market;
using Elysian.Tests.Assistant;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>Why a person owns a stock, and the checks code runs for them (docs/market-daily-plan.md, Release 2)</summary>
    public sealed class StockNoteTests : IDisposable
    {
        private static readonly DateOnly Dec14 = new(2026, 12, 14);
        private readonly FakeClock clock = new(AfterTheClose);
        private readonly PlatformContext platform = Platform();
        private readonly TestHost host;
        private readonly Filed filings = new();

        public StockNoteTests()
        {
            host = new TestHost(TestHost.Principal(Me, "me@example.com"), clock: clock);
            HoldingSeeds.Brokerage(host, Me, 1, "item-1", ("AAPL", 40, 13_000, "equity"));
        }

        public void Dispose()
        {
            host.Dispose();
            platform.Dispose();
        }

        private sealed class Filed : IFilingData
        {
            public Dictionary<string, IReadOnlyList<CompanyFiling>> By { get; } = [];
            public Task<DataBatch<IReadOnlyList<CompanyFiling>>> GetAsync(IReadOnlyCollection<string> stocks, MarketCaller caller, CancellationToken cancellationToken, TimeSpan? refreshWithin = null) =>
                Task.FromResult(new DataBatch<IReadOnlyList<CompanyFiling>>(stocks.Where(By.ContainsKey).ToDictionary(s => s, s => By[s]), new HashSet<string>(), null, false));
        }

        private (StockNotes Notes, MarketDataService Market, ElysianContext Context) As(string who)
        {
            var market = new MarketDataService(platform, new FakeFinnhub(), new MarketApiLimiter(platform, clock), clock, NullLogger<MarketDataService>.Instance);
            var principal = new Infrastructure.Identity.ClaimsPrincipalAccessor { Principal = TestHost.Principal(who, $"{who}@example.com") };
            return (new StockNotes(host.Context, market, filings, new QuerySender(), principal, clock), market, host.Context);
        }

        private Task<StockNoteModel> Save(string? why, int version, string? mind = null, DateOnly? look = null, string symbol = "AAPL", string who = Me, params StockCheckInput[] checks)
        {
            var (notes, market, context) = As(who);
            return new SaveStockNoteCommandHandler(context, notes, market, clock).Handle(new SaveStockNoteCommand(symbol, why, mind, look, [.. checks], version), default);
        }

        private Task<StockNoteModel> Read(string who = Me, string symbol = "AAPL") => As(who).Notes.ModelAsync(symbol, default);
        private Task<List<StockReasonFact>> Facts() => As(Me).Notes.FactsAsync(MarketTime.NewYorkDate(clock.Now), default);

        private void Close(DateOnly day, decimal close, string symbol = "AAPL")
        {
            platform.MarketCloses.Add(new MarketClose { Symbol = symbol, TradingDate = day, Close = close, Source = "massive" });
            platform.SaveChanges();
        }

        private static StockCheckInput Below(decimal price) => new(StockCheckKinds.PriceBelow, price);

        // ---- What is written

        [Fact]
        public async Task An_edit_adds_a_version_and_the_old_one_never_changes()
        {
            await Save("Services keep growing", 0, "Two quarters of falling services revenue");
            clock.Now += TimeSpan.FromDays(3);
            var edited = await Save("It looks cheap", 1);

            Assert.Equal((2, "It looks cheap", ""), (edited.Version, edited.Why, edited.ChangeMind));
            var before = Assert.Single(edited.Earlier);
            Assert.Equal((1, "Services keep growing", "Two quarters of falling services revenue", AfterTheClose), (before.Version, before.Why, before.ChangeMind, before.SavedAt));

            // The same again makes no version
            Assert.Equal(2, (await Save(" It looks cheap ", 2)).Version);
            Assert.Equal(2, await host.Context.StockNoteVersions.CountAsync());
        }

        [Fact]
        public async Task A_save_from_a_tab_left_open_doesn_t_overwrite_a_newer_one()
        {
            await Save("First", 0);
            await Save("Second", 1);

            await Assert.ThrowsAsync<ConflictException>(() => Save("From the old tab", 1));
            await Assert.ThrowsAsync<ConflictException>(() => Save("From a tab opened before any", 0));
            Assert.Equal("Second", (await Read()).Why);
        }

        [Fact]
        public async Task Another_person_and_another_site_can_t_read_change_or_delete_a_note()
        {
            await Save("Mine", 0);

            Assert.Equal((0, ""), ((await Read("someone-else")).Version, (await Read("someone-else")).Why));
            var other = As("someone-else");
            await new DeleteStockNoteCommandHandler(other.Context, other.Notes).Handle(new DeleteStockNoteCommand("AAPL"), default);
            Assert.Equal("Mine", (await Read()).Why);

            var (elsewhere, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Other" });
            Assert.Empty(await elsewhere.StockNotes.ToListAsync());
            Assert.Empty(await elsewhere.StockNoteVersions.ToListAsync());
        }

        [Fact]
        public async Task A_note_stays_after_selling_and_goes_only_when_deleted()
        {
            await Save("Mine", 0, look: Dec14, checks: Below(500));
            Close(Dec14, 300);
            Assert.Equal(2, (await Facts()).Count);
            host.Context.InvestmentHoldings.RemoveRange(host.Context.InvestmentHoldings);
            await host.Context.SaveChangesAsync();

            var note = await Read();
            Assert.Equal((false, false, "Mine"), (note.Owned, note.Watching, note.Why));
            Assert.Empty(await Facts());
            Assert.Equal(2, (await Save("Sold: it got expensive", 1)).Version);

            var (notes, _, context) = As(Me);
            await new DeleteStockNoteCommandHandler(context, notes).Handle(new DeleteStockNoteCommand("aapl"), default);
            Assert.Empty(context.StockNoteVersions);
            Assert.Equal(0, (await Read()).Version);
        }

        [Fact]
        public async Task Only_a_stock_held_or_watched_can_be_written_about()
        {
            await Assert.ThrowsAsync<ConflictException>(() => Save("Someday", 0, symbol: "MSFT"));
            host.Context.WatchListItems.Add(new WatchListItem { UserId = Me, Symbol = "MSFT", Name = "Microsoft", AddedAt = clock.Now });
            await host.Context.SaveChangesAsync();
            Assert.True((await Save("Someday", 0, symbol: "MSFT")).Watching);

            // A check alone isn't a reason
            await Save(null, 0, checks: Below(100));
            Assert.Equal(["MSFT"], await StockNotes.WrittenAsync(host.Context, Me, default));
        }

        [Theory]
        [InlineData("price_below", null, false)]
        [InlineData("price_below", 0.0, false)]
        [InlineData("price_above", 12.5, true)]
        [InlineData("gross_margin_below", -5.0, true)]
        [InlineData("revenue_growth_below", 5000.0, false)]
        [InlineData("warning_filing", null, true)]
        [InlineData("anything", 1.0, false)]
        public void Only_the_listed_checks_with_a_sensible_level_pass(string kind, double? value, bool valid) =>
            Assert.Equal(valid, new SaveStockNoteCommandValidator().Validate(new SaveStockNoteCommand("AAPL", "x", null, null, [new(kind, (decimal?)value)], 0)).IsValid);

        [Fact]
        public void An_empty_note_too_many_words_or_checks_and_the_same_check_twice_are_refused()
        {
            var validator = new SaveStockNoteCommandValidator();
            bool Valid(string? why, params StockCheckInput[] checks) => validator.Validate(new SaveStockNoteCommand("AAPL", why, null, null, [.. checks], 0)).IsValid;

            Assert.True(Valid(new string('a', 1000)));
            Assert.False(Valid(new string('a', 1001)));
            Assert.False(Valid("  "));
            Assert.False(Valid("x", Below(10), Below(10)));
            Assert.False(Valid("x", [.. Enumerable.Range(1, 6).Select(i => Below(i))]));
        }

        [Fact]
        public async Task A_day_to_look_again_can_t_have_passed_unless_it_was_already_there()
        {
            await Assert.ThrowsAsync<ConflictException>(() => Save("x", 0, look: Dec14.AddDays(-1)));
            await Save("x", 0, look: Dec14.AddDays(1));
            clock.Now += TimeSpan.FromDays(5);
            var note = await Save("y", 1, look: Dec14.AddDays(1));
            Assert.True(note.ReviewDue);
        }

        // ---- Checks

        [Fact]
        public async Task A_four_for_one_split_moves_the_level_with_it_and_an_edit_keeps_the_check()
        {
            Close(Dec14, 210);
            await Save("x", 0, checks: Below(200));
            platform.MarketSplits.Add(new MarketSplit { Symbol = "AAPL", EffectiveDate = Dec14.AddDays(1), Factor = 4, DetectedAt = clock.Now });
            Close(Dec14.AddDays(1), 52);
            clock.Now += TimeSpan.FromDays(1);

            var check = Assert.Single((await Read()).Checks);
            Assert.Equal((50m, StockCheckStates.NotMet, "The price closes below $50.00"), (check.Value, check.State, check.Words));

            // The page sends back the level it showed: the same check, not a new one at a new level
            var saved = StockChecks.Parse((await host.Context.StockNoteVersions.SingleAsync()).ChecksJson).Single();
            await Save("y", 1, checks: Below(50));
            Assert.Equal(saved, StockChecks.Parse((await host.Context.StockNoteVersions.OrderBy(v => v.Version).LastAsync()).ChecksJson).Single());
        }

        [Fact]
        public async Task A_price_check_is_met_from_the_day_it_crossed_and_isn_t_known_without_a_recent_close()
        {
            await Save("x", 0, checks: Below(100));
            Assert.Equal(StockCheckStates.NotKnown, (await Read()).Checks[0].State);

            Close(Dec14, 101);
            Close(Dec14.AddDays(1), 99);
            Close(Dec14.AddDays(2), 98);
            clock.Now += TimeSpan.FromDays(2);
            var met = (await Read()).Checks[0];
            Assert.Equal((StockCheckStates.Met, Dec14.AddDays(1), "Closed at $98.00 on Dec 16."), (met.State, met.Since, met.Detail));

            clock.Now += TimeSpan.FromDays(14);
            Assert.Equal(StockCheckStates.NotKnown, (await Read()).Checks[0].State);
        }

        private static CompanyFiguresModel Figures(string key, params (DateOnly End, decimal Value, decimal? Growth)[] quarters) =>
            new("AAPL", true, "Apple", 320193, "quarters", [new FigureModel(key, key, "usd", null, false, false,
                [.. quarters.Select(q => new FigurePeriodModel(q.End.AddDays(-90), q.End, q.Value, "10-Q", q.End.AddDays(35), null, null, null, null, null, q.Growth))])], [], null, false, null);

        [Fact]
        public void Growth_and_margins_come_from_the_newest_quarter_and_missing_ones_aren_t_known()
        {
            var sep = new DateOnly(2026, 9, 26);
            var growth = new StockCheck("a", StockCheckKinds.RevenueGrowthBelow, 5, new DateOnly(2026, 10, 1));

            var met = StockChecks.ByFigures(growth, Figures("revenue", (sep.AddDays(-91), 100, 6), (sep, 100, 4.5m)), Dec14);
            Assert.Equal((StockCheckStates.Met, sep.AddDays(35), "2026-09-26", "Revenue growth was 4.5% in the quarter that ended Sep 26, 2026."), (met.State, met.Since, met.Event, met.Detail));
            Assert.Equal(StockCheckStates.NotMet, StockChecks.ByFigures(growth, Figures("revenue", (sep, 100, 5)), Dec14).State);
            // The second quarter in a row: known since the first
            Assert.Equal(sep.AddDays(-91 + 35), StockChecks.ByFigures(growth, Figures("revenue", (sep.AddDays(-91), 100, 2), (sep, 100, 4)), Dec14).Since);

            Assert.All(new[]
            {
                StockChecks.ByFigures(growth, null, Dec14),
                StockChecks.ByFigures(growth, Figures("revenue", (sep, 100, null)), Dec14),
                StockChecks.ByFigures(growth, Figures("revenue", (sep.AddDays(-365), 100, 1)), Dec14),
                StockChecks.ByFigures(growth, Figures("revenue") with { Listed = false }, Dec14),
                StockChecks.ByFigures(growth, Figures("revenue", (sep, 100, 1)) with { Waiting = ["revenue"] }, Dec14),
                StockChecks.ByFigures(growth with { Kind = StockCheckKinds.GrossMarginBelow }, Figures("revenue", (sep, 100, 1)), Dec14),
            }, r => Assert.Equal(StockCheckStates.NotKnown, r.State));
        }

        [Fact]
        public async Task A_warning_filing_since_the_check_was_set_meets_it_and_an_unread_list_isn_t_a_clean_one()
        {
            await Save("x", 0, checks: new StockCheckInput(StockCheckKinds.WarningFiling, null));
            Assert.Equal(StockCheckStates.NotKnown, (await Read()).Checks[0].State);

            filings.By["AAPL"] = [new("8-K", Dec14.AddDays(-1), ["4.02"], "https://www.sec.gov/a"), new("8-K", Dec14, ["2.02"], "https://www.sec.gov/b")];
            Assert.Equal(StockCheckStates.NotMet, (await Read()).Checks[0].State);

            filings.By["AAPL"] = [new("8-K", Dec14, ["4.02", "9.01"], "https://www.sec.gov/c")];
            Assert.Equal("An 8-K on Dec 14 says the company said its earlier results can't be relied on.", (await Read()).Checks[0].Detail);
            Assert.EndsWith(":2026-12-14", Assert.Single(await Facts()).Key);
        }

        // ---- For the digest

        [Fact]
        public async Task The_digest_is_given_what_code_found_and_none_of_the_persons_words()
        {
            Close(Dec14, 120);
            await Save("SECRETWHY", 0, "SECRETMIND", Dec14.AddDays(1), checks: [Below(100), Below(130)]);
            Close(Dec14.AddDays(1), 99);
            clock.Now += TimeSpan.FromDays(1);

            var facts = await Facts();

            // Below $130 was met before it was set... on the same day, so it counts from that day
            Assert.Contains(facts, f => f.Text == "AAPL: a check you set was met. The price closes below $100.00. Closed at $99.00 on Dec 15." && f.Quiet);
            Assert.Contains(facts, f => f.Text == "AAPL: you asked to look at your reasons again on Dec 15.");
            Assert.DoesNotContain(facts, f => f.Text.Contains("SECRET") || f.Key.Contains("SECRET"));
        }

        [Fact]
        public async Task A_check_already_met_for_days_when_it_was_set_isn_t_news()
        {
            Close(Dec14.AddDays(-3), 90);
            Close(Dec14, 90);
            await Save("x", 0, checks: Below(100));
            Assert.Empty(await Facts());
            Assert.Equal(StockCheckStates.Met, (await Read()).Checks[0].State);
        }
    }
}
