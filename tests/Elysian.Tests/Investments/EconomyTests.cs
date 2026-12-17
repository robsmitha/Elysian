using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services.Economy;
using Elysian.Infrastructure.Services.Market;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>The economy panel, on the values FRED gave in the key check of Dec 15, 2026</summary>
    public sealed class EconomyTests : IDisposable
    {
        /// <summary>Tuesday, Dec 15, 2026, 10:00 AM ET</summary>
        private static readonly DateTimeOffset Dec15Morning = new(2026, 12, 15, 15, 0, 0, TimeSpan.Zero);

        private readonly FakeClock clock = new(Dec15Morning);
        private readonly PlatformContext platform = Platform();
        private readonly FakeFred fred = new();

        public EconomyTests()
        {
            // The Fed's range: 4.00 to 4.25 since Dec 10, 4.25 to 4.50 before
            fred.Daily("DFEDTARU", new DateOnly(2026, 12, 14), 400, day => day >= new DateOnly(2026, 12, 10) ? 4.25m : 4.50m);
            fred.Daily("DFEDTARL", new DateOnly(2026, 12, 14), 5, _ => 4.00m);
            // The 10-year: business days to Dec 11, and 4.40 a year before
            fred.Series["DGS10"] = [.. Enumerable.Range(0, 430).Select(i => new DateOnly(2026, 12, 11).AddDays(-i))
                .Where(d => d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                .Select(d => new FredObservation(d, d == new DateOnly(2026, 12, 11) ? 4.88m : d <= new DateOnly(2025, 12, 11) ? 4.40m : 4.6m))];
            fred.Series["CPIAUCSL:pc1"] = [new(new DateOnly(2026, 11, 1), 3.73m), new(new DateOnly(2026, 10, 1), null), new(new DateOnly(2026, 9, 1), 3.5m)];
            fred.Series["CPILFESL:pc1"] = [new(new DateOnly(2026, 11, 1), 2.93m), new(new DateOnly(2026, 10, 1), null)];
            fred.Series["UNRATE"] = [new(new DateOnly(2026, 11, 1), 4.0m), new(new DateOnly(2026, 10, 1), 4.1m)];
            fred.Dates.AddRange([
                new(50, new DateOnly(2026, 11, 6)), new(10, new DateOnly(2026, 11, 10)), new(53, new DateOnly(2026, 11, 25)),
                new(54, new DateOnly(2026, 11, 25)), new(50, new DateOnly(2026, 12, 4)), new(10, new DateOnly(2026, 12, 10)),
                new(53, new DateOnly(2026, 12, 23)), new(54, new DateOnly(2026, 12, 23)), new(101, new DateOnly(2026, 12, 16)),
            ]);
        }

        public void Dispose() => platform.Dispose();

        private EconomyDataService Service() => new(platform, fred, new MarketApiLimiter(platform, clock), clock);

        private Task<EconomyModel> Panel() => new GetEconomyQueryHandler(Service(), clock).Handle(new GetEconomyQuery(), default);

        [Fact]
        public async Task The_four_figures_are_FREDs_with_their_dates()
        {
            var panel = await Panel();

            // FRED's newest day for the range says how far its answer goes: a decision after it isn't known yet
            Assert.Equal(new FedRateModel(4.00m, 4.25m, new DateOnly(2026, 12, 10), null, new DateOnly(2026, 12, 14)), panel.FedRate);
            Assert.Equal(new TreasuryModel(4.88m, new DateOnly(2026, 12, 11), 4.40m), panel.Treasury10);
            // October's CPI is FRED's blank: November's is the newest real one
            Assert.Equal(new InflationModel(3.73m, new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 10), 2.93m), panel.Inflation);
            Assert.Equal(new UnemploymentModel(4.0m, new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 4)), panel.Unemployment);
            Assert.Equal((false, false), (panel.Stale, panel.ProviderDown));
            Assert.Equal(Dec15Morning, panel.SavedAt);
        }

        [Fact]
        public async Task With_no_change_in_the_days_read_back_the_range_was_set_before_the_oldest()
        {
            fred.Daily("DFEDTARU", new DateOnly(2026, 12, 14), 400, _ => 4.25m);

            var panel = await Panel();

            Assert.Equal(new FedRateModel(4.00m, 4.25m, null, new DateOnly(2026, 12, 14).AddDays(-399), new DateOnly(2026, 12, 14)), panel.FedRate);
        }

        [Fact]
        public async Task Coming_up_is_soonest_first_with_the_Feds_meeting_from_the_list_and_undated_reports_last()
        {
            var panel = await Panel();

            Assert.Equal(
            [
                new EconomyReportModel(EconomyReports.Pce, "Spending and PCE inflation", new DateOnly(2026, 12, 23)),
                new EconomyReportModel(EconomyReports.Gdp, "GDP", new DateOnly(2026, 12, 23)),
                new EconomyReportModel(EconomyReports.Fed, "Fed decision", new DateOnly(2027, 1, 27)),
                // FRED's future dates stop at the end of the year: January's aren't posted yet
                new EconomyReportModel(EconomyReports.Cpi, "Inflation (CPI)", null),
                new EconomyReportModel(EconomyReports.Jobs, "Jobs report", null),
            ], panel.Coming);
        }

        [Fact]
        public void A_report_due_today_is_coming_until_830_and_out_after()
        {
            var calendar = new ReleaseCalendar(new Dictionary<int, IReadOnlyList<DateOnly>> { [10] = [new(2026, 11, 10), new(2026, 12, 10)] }, Dec15Morning);
            var dec10At8 = new DateTimeOffset(2026, 12, 10, 13, 0, 0, TimeSpan.Zero);
            var dec10At9 = new DateTimeOffset(2026, 12, 10, 14, 0, 0, TimeSpan.Zero);

            Assert.Equal((new DateOnly(2026, 11, 10), new DateOnly(2026, 12, 10)), (EconomyFigures.LastOut(calendar, 10, dec10At8), EconomyFigures.NextOut(calendar, 10, dec10At8)));
            Assert.Equal((new DateOnly(2026, 12, 10), (DateOnly?)null), (EconomyFigures.LastOut(calendar, 10, dec10At9), EconomyFigures.NextOut(calendar, 10, dec10At9)));
        }

        [Fact]
        public void When_the_Feds_list_runs_out_its_meeting_isnt_listed_yet()
        {
            Assert.Equal(new DateOnly(2027, 1, 27), FomcCalendar.Next(Dec15Morning));
            // Decision day: until 2 PM ET it's today's
            Assert.Equal(new DateOnly(2027, 1, 27), FomcCalendar.Next(new DateTimeOffset(2027, 1, 27, 18, 0, 0, TimeSpan.Zero)));
            Assert.Equal(new DateOnly(2027, 3, 17), FomcCalendar.Next(new DateTimeOffset(2027, 1, 27, 20, 0, 0, TimeSpan.Zero)));

            var after = new DateTimeOffset(2028, 2, 1, 15, 0, 0, TimeSpan.Zero);
            Assert.Null(FomcCalendar.Next(after));
            Assert.Equal(new EconomyReportModel(EconomyReports.Fed, "Fed decision", null), EconomyFigures.Coming(null, after).Last());
        }

        [Fact]
        public async Task A_second_look_within_6_hours_asks_FRED_for_nothing()
        {
            await Panel();
            var asked = fred.Asked.Count;

            clock.Now += TimeSpan.FromHours(5);
            await Panel();

            Assert.Equal(8, asked);   // six series and two windows of report dates
            Assert.Equal(asked, fred.Asked.Count);
        }

        [Fact]
        public async Task A_series_is_asked_for_again_as_soon_as_its_report_is_out()
        {
            clock.Now = new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);   // 7 AM ET on CPI day
            await Panel();
            fred.Asked.Clear();

            clock.Now = new DateTimeOffset(2026, 12, 10, 13, 40, 0, TimeSpan.Zero);   // 8:40 AM ET
            await Panel();

            Assert.Contains("CPIAUCSL:pc1", fred.Asked);
            Assert.Contains("CPILFESL:pc1", fred.Asked);
            Assert.DoesNotContain("UNRATE", fred.Asked);
        }

        [Fact]
        public async Task When_FRED_is_down_the_saved_figures_come_back_with_their_date()
        {
            await Panel();
            clock.Now += TimeSpan.FromHours(7);
            fred.Outcome = FredOutcome.Failed;

            var panel = await Panel();

            Assert.True(panel.Stale);
            Assert.Equal(Dec15Morning, panel.SavedAt);
            Assert.Equal(4.88m, panel.Treasury10!.Value);
            Assert.False(panel.ProviderDown);
        }

        [Fact]
        public async Task When_FRED_is_down_and_nothing_is_saved_the_panel_says_so()
        {
            fred.Outcome = FredOutcome.Failed;

            var panel = await Panel();

            Assert.True(panel.ProviderDown);
            Assert.Null(panel.FedRate);
            Assert.Equal(5, panel.Coming.Count);
            Assert.NotNull(panel.RetryAfterSeconds);
        }

        [Fact]
        public async Task FREDs_count_is_its_own_so_a_busy_Finnhub_doesnt_hold_up_the_panel()
        {
            var limiter = new MarketApiLimiter(platform, clock);
            for (var i = 0; i < 3; i++)
            {
                await limiter.TakeAsync(20, MarketCaller.Page, default);
                clock.Now += TimeSpan.FromSeconds(2);
            }

            var panel = await Panel();

            Assert.False(panel.ProviderDown);
            Assert.Equal(8, fred.Asked.Count);
        }

        /// <summary>The market briefings' own series (Phase 6): made-up values, asked for only by the briefings</summary>
        [Fact]
        public async Task The_briefings_series_are_asked_for_only_by_them_and_built_with_their_dates()
        {
            fred.Series["PAYEMS:chg"] = [new(new DateOnly(2026, 11, 1), 150m), new(new DateOnly(2026, 10, 1), -20m)];
            fred.Series["PCEPI:pc1"] = [new(new DateOnly(2026, 10, 1), 2.5m)];
            fred.Series["PCEPILFE:pc1"] = [new(new DateOnly(2026, 10, 1), 2.7m)];
            fred.Series["A191RL1Q225SBEA"] = [new(new DateOnly(2026, 7, 1), 3.1m), new(new DateOnly(2026, 4, 1), 1.0m)];
            fred.Series["GDPNOW"] = [new(new DateOnly(2026, 10, 1), 2.0m)];
            fred.Series["ICSA"] = [new(new DateOnly(2026, 12, 5), 220000m), new(new DateOnly(2026, 11, 28), 230000m)];
            fred.Series["DGS2"] = [new(new DateOnly(2026, 12, 11), 3.40m)];
            fred.Series["MORTGAGE30US"] = [new(new DateOnly(2026, 12, 10), 6.50m), new(new DateOnly(2026, 12, 3), 6.60m)];
            fred.Series["DCOILWTICO"] = [new(new DateOnly(2026, 12, 8), 70.00m)];
            fred.Series["GASREGW"] = [new(new DateOnly(2026, 12, 7), 3.10m)];

            var panel = await Panel();
            Assert.Equal(8, fred.Asked.Count);
            Assert.Null(panel.Payrolls);

            // FRED's ten a second: the panel took eight, so the briefings' ten wait for the next second
            clock.Now += TimeSpan.FromSeconds(2);
            var handler = new GetEconomyQueryHandler(Service(), clock);
            var economy = await handler.Handle(new GetEconomyQuery(Extras: true), default);

            Assert.Equal(18, fred.Asked.Count);
            Assert.Equal(new PayrollsModel(150m, new DateOnly(2026, 11, 1), new DateOnly(2026, 12, 4)), economy.Payrolls);
            Assert.Equal(new InflationModel(2.5m, new DateOnly(2026, 10, 1), new DateOnly(2026, 11, 25), 2.7m), economy.Pce);
            Assert.Equal(new GdpModel(3.1m, new DateOnly(2026, 7, 1), new DateOnly(2026, 11, 25)), economy.Gdp);
            Assert.Equal((2.0m, new DateOnly(2026, 10, 1)), (economy.GdpNow!.Rate, economy.GdpNow.Quarter));
            Assert.Equal(new TreasuryModel(3.40m, new DateOnly(2026, 12, 11), null), economy.Treasury2);
            Assert.Equal(new EconomyFigureModel(220000m, new DateOnly(2026, 12, 5), 230000m, new DateOnly(2026, 11, 28), null), economy.JoblessClaims);
            Assert.Equal(6.50m, economy.Mortgage30?.Value);
            Assert.Equal(70.00m, economy.Oil?.Value);
            Assert.Equal(3.10m, economy.Gasoline?.Value);
            // Jobless claims' weekly report only decides when that series is asked for again: "Coming up" is unchanged
            Assert.Equal(5, economy.Coming.Count);

            // Within 6 hours, neither asks again; the panel still shows only its own
            clock.Now += TimeSpan.FromHours(1);
            await handler.Handle(new GetEconomyQuery(Extras: true), default);
            await Panel();
            Assert.Equal(18, fred.Asked.Count);
        }

        /// <summary>FRED, scripted</summary>
        private sealed class FakeFred : IFredClient
        {
            public Dictionary<string, List<FredObservation>> Series { get; } = [];
            public List<FredReleaseDate> Dates { get; } = [];
            public FredOutcome? Outcome { get; set; }
            public List<string> Asked { get; } = [];

            public void Daily(string id, DateOnly newest, int days, Func<DateOnly, decimal> value) =>
                Series[id] = [.. Enumerable.Range(0, days).Select(i => newest.AddDays(-i)).Select(d => new FredObservation(d, value(d)))];

            public Task<FredResult<IReadOnlyList<FredObservation>>> GetObservationsAsync(string seriesId, string? units, int limit, CancellationToken cancellationToken)
            {
                var key = EconomyDataService.Key(seriesId, units);
                lock (Asked) Asked.Add(key);
                if (Outcome is FredOutcome outcome) return Task.FromResult(new FredResult<IReadOnlyList<FredObservation>>(outcome));
                return Task.FromResult(FredResult<IReadOnlyList<FredObservation>>.Ok([.. (Series.GetValueOrDefault(key) ?? []).Take(limit)]));
            }

            public Task<FredResult<Page<FredReleaseDate>>> GetReleaseDatesAsync(DateOnly from, DateOnly to, bool withNoData, int offset, CancellationToken cancellationToken)
            {
                lock (Asked) Asked.Add($"dates:{from:yyyy-MM-dd}");
                if (Outcome is FredOutcome outcome) return Task.FromResult(new FredResult<Page<FredReleaseDate>>(outcome));
                // Future dates stop at the end of the year, as FRED's did on Dec 15, 2026
                return Task.FromResult(FredResult<Page<FredReleaseDate>>.Ok(new Page<FredReleaseDate>(
                    [.. Dates.Where(d => d.Date >= from && d.Date <= to && d.Date.Year <= 2026)], null)));
            }
        }
    }
}
