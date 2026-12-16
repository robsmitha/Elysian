using Elysian.Application.Features.CongressTrades;
using Elysian.Application.Features.CongressTrades.Commands;
using Elysian.Application.Features.Platform;
using Elysian.Application.Interfaces;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Investments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using static Elysian.Tests.CongressTrades.CongressTradesTestKit;

namespace Elysian.Tests.CongressTrades
{
    /// <summary>
    /// The daily trade save (docs/congress-trades-plan.md, Phase 1): who it runs for, how it walks the provider's 3
    /// months within the day's allowance, and how a trade seen twice is told from two identical trades.
    /// </summary>
    public sealed class SaveCongressTradesTests : IDisposable
    {
        // Wednesday Dec 16, 2026, 3:20 AM UTC: the first of the day's two runs
        private static readonly DateTimeOffset Morning = new(2026, 12, 16, 3, 20, 0, TimeSpan.Zero);
        private static readonly DateOnly Today = new(2026, 12, 16);

        private readonly TestHost host = new();
        private readonly FakeTradeSource source = new();
        private readonly Clock clock = new(Morning);
        private readonly LineLogger logs = new();

        public void Dispose() => host.Dispose();

        private Task<string> Run(params string[] licensed) =>
            new SaveCongressTradesCommandHandler(host.Context, source,
                Options.Create(new CongressTradesSettings { Tenants = licensed.Length == 0 ? [TestHost.Tenant.Identifier!] : [.. licensed] }),
                host.TenantAccessor, clock, new NoWaitPacing(),
                new Logger<SaveCongressTradesCommandHandler>(new LoggerFactory([logs])))
            .Handle(new SaveCongressTradesCommand(), default);

        private ElysianContext Fresh() => host.OtherContext();

        [Fact]
        public async Task A_site_the_licence_doesnt_cover_asks_for_nothing_even_with_the_module()
        {
            var line = await Run("robsmitha");

            Assert.Equal(SaveCongressTradesCommandHandler.NotLicensed, line);
            Assert.Empty(source.Calls);
            Assert.Empty(await Fresh().CongressTradeSyncs.ToListAsync());
        }

        [Fact]
        public void The_job_is_queued_only_for_sites_with_investments()
        {
            var job = TenantJobCatalog.Find(TenantJobCatalog.CongressTrades)!;
            Assert.Equal(ModuleNames.Investments, job.Module);
            Assert.False(job.OnRequest);
            Assert.IsType<SaveCongressTradesCommand>(job.CreateRequest());
        }

        [Fact]
        public async Task A_sweep_asks_for_each_week_of_the_last_3_months_newest_first_then_rests_until_tomorrow()
        {
            var line = await Run();

            var oldest = TradeSweep.Oldest(Today);
            Assert.Equal(new DateOnly(2026, 9, 16), oldest);
            Assert.Equal(14, source.Calls.Count);
            Assert.Equal((new DateOnly(2026, 12, 10), Today, 0), source.Calls[0]);
            Assert.Equal((new DateOnly(2026, 12, 3), new DateOnly(2026, 12, 9), 0), source.Calls[1]);
            // The last week is cut at the oldest day served
            Assert.Equal((oldest, oldest, 0), source.Calls[^1]);
            Assert.Contains("; sweep done", line);

            var sync = await Fresh().CongressTradeSyncs.SingleAsync();
            Assert.Equal(Morning, sync.LastFullSweepAt);
            Assert.Null(sync.NextWindowEnd);
            Assert.Equal("done", sync.LastOutcome);

            // The afternoon run finds it done
            clock.Now = Morning.AddHours(12);
            Assert.Equal(SaveCongressTradesCommandHandler.UpToDate, await Run());
            Assert.Equal(14, source.Calls.Count);

            // The next morning starts again from today
            clock.Now = Morning.AddDays(1);
            await Run();
            Assert.Equal((new DateOnly(2026, 12, 11), new DateOnly(2026, 12, 17), 0), source.Calls[14]);
        }

        [Fact]
        public async Task A_full_page_asks_for_the_next_and_a_trade_is_saved_with_only_its_reported_facts()
        {
            source.PageSize = 2;
            source.Answer = (from, to, page) => (from, page) switch
            {
                ({ Day: 10, Month: 12 }, 0) => FakeTradeSource.Ok(Trade(ticker: "AAAA"), Trade(ticker: "BBBB")),
                ({ Day: 10, Month: 12 }, 1) => FakeTradeSource.Ok(Trade(ticker: "CCCC", slug: "bo-sample", chamber: "senate")),
                _ => FakeTradeSource.Ok(),
            };

            await Run();

            Assert.Contains((new DateOnly(2026, 12, 10), Today, 1), source.Calls);
            Assert.DoesNotContain((new DateOnly(2026, 12, 10), Today, 2), source.Calls);
            var trades = await Fresh().CongressTrades.OrderBy(t => t.Ticker).ToListAsync();
            Assert.Equal(["AAAA", "BBBB", "CCCC"], trades.Select(t => t.Ticker));
            var senator = trades[2];
            Assert.Equal(("bo-sample", "Bo Sample", "senate", "ZZ", (int?)null), (senator.MemberSlug, senator.MemberName, senator.Chamber, senator.State, senator.District));
            Assert.Equal((1001L, 15000L, "$1,001 - $15,000"), (senator.AmountLow!.Value, senator.AmountHigh!.Value, senator.AmountRange));
            Assert.Equal((new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 20)), (senator.TransactionDate, senator.DisclosureDate));
            Assert.All(await Fresh().CongressTrades.Select(t => EF.Property<string>(t, "TenantId")).ToListAsync(), id => Assert.Equal(TestHost.Tenant.Id, id));
        }

        [Fact]
        public async Task Two_identical_trades_in_one_answer_count_twice_but_a_trade_seen_again_counts_once()
        {
            var twin = Trade(ticker: "TWIN");
            var single = Trade(ticker: "ONCE");
            source.Answer = (from, to, page) => from.Day == 10 && from.Month == 12 ? FakeTradeSource.Ok(twin, twin, single) : FakeTradeSource.Ok();

            await Run();
            clock.Now = Morning.AddDays(1);
            await Run();

            // A later answer with one copy (say, half on another page) doesn't take the second trade away
            source.Answer = (from, to, page) => FakeTradeSource.Ok(twin, single);
            clock.Now = Morning.AddDays(2);
            await Run();

            var trades = await Fresh().CongressTrades.ToDictionaryAsync(t => t.Ticker);
            Assert.Equal(2, trades.Count);
            Assert.Equal(2, trades["TWIN"].Count);
            Assert.Equal(1, trades["ONCE"].Count);
            Assert.Equal(Morning, trades["TWIN"].FirstSeenAt);
            Assert.Equal(Morning.AddDays(2), trades["TWIN"].LastSeenAt);
        }

        [Fact]
        public async Task Twins_split_across_two_pages_of_one_week_still_count_twice()
        {
            source.PageSize = 2;
            var twin = Trade(ticker: "TWIN");
            source.Answer = (from, to, page) => (from.Day == 10 && from.Month == 12, page) switch
            {
                (true, 0) => FakeTradeSource.Ok(Trade(ticker: "LEAD"), twin),
                (true, 1) => FakeTradeSource.Ok(twin),
                _ => FakeTradeSource.Ok(),
            };

            await Run();

            Assert.Equal(2, (await Fresh().CongressTrades.SingleAsync(t => t.Ticker == "TWIN")).Count);
        }

        [Fact]
        public async Task Any_difference_makes_a_different_trade()
        {
            source.Answer = (from, to, page) => from.Day == 10 && from.Month == 12
                ? FakeTradeSource.Ok(Trade(), Trade(type: "sale"), Trade(low: 15001, high: 50000), Trade(disclosed: "2026-11-21"),
                    Trade(traded: "2026-11-03"), Trade(slug: "bo-sample"), Trade(asset: "Example Corp Class B"))
                : FakeTradeSource.Ok();

            await Run();

            Assert.Equal(7, await Fresh().CongressTrades.CountAsync());
            Assert.All(await Fresh().CongressTrades.ToListAsync(), t => Assert.Equal(1, t.Count));
        }

        [Fact]
        public async Task A_run_stops_before_the_days_rows_run_out_and_the_next_picks_up_where_it_stopped()
        {
            source.PageSize = 2;
            source.Rows = 5;
            source.Answer = (from, to, page) => page == 0 ? FakeTradeSource.Ok(Trade(ticker: $"W{from.DayNumber % 1000}")) : FakeTradeSource.Ok();

            var line = await Run();

            // 5 rows: 1 per week, and a call needs room for a full page (2), so 4 weeks, then it stops with 1 left
            Assert.Equal(4, source.Calls.Count);
            Assert.Contains("stopped (partial) with 2026-11-18 next", line);
            var sync = await Fresh().CongressTradeSyncs.SingleAsync();
            Assert.Equal(new DateOnly(2026, 11, 18), sync.NextWindowEnd);
            Assert.Equal("partial", sync.LastOutcome);
            Assert.Null(sync.LastFullSweepAt);

            // The afternoon: the provider has a new allowance, and the sweep carries on from that week
            source.Rows = 100;
            clock.Now = Morning.AddHours(12);
            line = await Run();

            Assert.Equal((new DateOnly(2026, 11, 12), new DateOnly(2026, 11, 18), 0), source.Calls[4]);
            Assert.Contains("; sweep done", line);
            Assert.Equal(14, await Fresh().CongressTrades.CountAsync());
        }

        [Fact]
        public async Task A_429_holds_every_run_off_until_the_next_day()
        {
            source.Answer = (from, to, page) => from.Day == 3 && from.Month == 12
                ? TradeSourceResult.Failed(TradeSourceOutcome.RateLimited)
                : FakeTradeSource.Ok(Trade(ticker: "KEEP"));

            await Run();

            var sync = await Fresh().CongressTradeSyncs.SingleAsync();
            Assert.Equal(new DateTimeOffset(2026, 12, 17, 0, 10, 0, TimeSpan.Zero), sync.BlockedUntil);
            Assert.Equal("waiting", sync.LastOutcome);
            Assert.Equal(new DateOnly(2026, 12, 9), sync.NextWindowEnd);
            Assert.Equal(1, await Fresh().CongressTrades.CountAsync());

            clock.Now = Morning.AddHours(12);
            Assert.StartsWith("Waiting", await Run());
            Assert.Equal(2, source.Calls.Count);
        }

        [Fact]
        public async Task A_refused_key_stops_the_run_and_keeps_what_was_saved()
        {
            source.Answer = (from, to, page) => from.Day == 3 && from.Month == 12
                ? TradeSourceResult.Failed(TradeSourceOutcome.Refused)
                : FakeTradeSource.Ok(Trade(ticker: "KEEP"));

            var line = await Run();

            Assert.Contains("stopped (refused)", line);
            Assert.Equal(2, source.Calls.Count);
            Assert.Equal(1, await Fresh().CongressTrades.CountAsync());
        }

        [Fact]
        public async Task A_week_over_the_providers_cap_keeps_what_it_got_and_moves_on()
        {
            source.PageSize = 1;
            source.Answer = (from, to, page) => from.Day == 10 && from.Month == 12
                ? FakeTradeSource.Ok(Trade(ticker: $"P{page}"))
                : FakeTradeSource.Ok();

            var line = await Run();

            Assert.Equal(4, await Fresh().CongressTrades.CountAsync());
            Assert.Contains("1 weeks over the provider's cap", line);
            Assert.Contains("; sweep done", line);
        }

        [Fact]
        public async Task The_log_holds_counts_never_a_member_or_a_ticker()
        {
            source.Answer = (from, to, page) => FakeTradeSource.Ok(Trade(slug: "ada-example", ticker: "SECRT"));

            await Run();

            Assert.NotEmpty(logs.Lines);
            Assert.All(logs.Lines, line =>
            {
                Assert.DoesNotContain("ada", line, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain("Example", line);
                Assert.DoesNotContain("SECRT", line);
            });
        }

        [Fact]
        public async Task Trades_are_one_sites_and_another_site_sees_none_of_them()
        {
            source.Answer = (from, to, page) => FakeTradeSource.Ok(Trade());
            await Run();

            var (other, _) = host.AsTenant(TestHost.Tenant with { Id = "tenant-2", Identifier = "other" });
            Assert.Empty(await other.CongressTrades.ToListAsync());
            Assert.Empty(await other.CongressTradeSyncs.ToListAsync());
        }

        [Fact]
        public void The_trade_tables_are_under_strict_row_level_security()
        {
            Assert.Contains("CongressTrade", RowLevelSecurity.ProtectedTables);
            Assert.Contains("CongressTradeSync", RowLevelSecurity.ProtectedTables);
        }
    }
}
