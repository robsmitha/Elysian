using Elysian.Application.Features.Briefings.Commands;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.Briefings
{
    public sealed class MarketWatchTests : IDisposable
    {
        private readonly BriefingClock clock = new(DateTimeOffset.UnixEpoch);
        private readonly TestHost host;

        public MarketWatchTests() => host = new TestHost(clock: clock);

        public void Dispose() => host.Dispose();

        private Task<string> RunAsync(DateTimeOffset utc, string tenant = "test")
        {
            clock.Now = utc;
            // Nothing here reaches the market data: each run stops before it would ask
            return new WatchMarketCommandHandler(host.Context, null!, null!, Options.Create(new BriefingsSettings { Tenants = [tenant] }), host.TenantAccessor,
                clock, NullLogger<WatchMarketCommandHandler>.Instance, null!, null!).Handle(new WatchMarketCommand(), default);
        }

        /// <summary>
        /// The timers fire at two UTC times a day so one of them is in New York's window in winter and in summer
        /// (TenantJobs.MarketWatchMorningCron "0 15 10,11 * * 1-5", MarketWatchEveningCron "0 45 0,1 * * *")
        /// </summary>
        [Theory]
        [InlineData("2027-01-12T10:15:00Z", false)] // 5:15 AM EST
        [InlineData("2027-01-12T11:15:00Z", true)]  // 6:15 AM EST
        [InlineData("2027-07-13T10:15:00Z", true)]  // 6:15 AM EDT
        [InlineData("2027-07-13T11:15:00Z", false)] // 7:15 AM EDT
        [InlineData("2027-01-13T00:45:00Z", false)] // 7:45 PM EST, Tuesday
        [InlineData("2027-01-13T01:45:00Z", true)]  // 8:45 PM EST, Tuesday
        [InlineData("2027-07-14T00:45:00Z", true)]  // 8:45 PM EDT, Tuesday
        [InlineData("2027-07-14T01:45:00Z", false)] // 9:45 PM EDT, Tuesday
        [InlineData("2027-01-17T01:45:00Z", false)] // 8:45 PM EST, Saturday
        [InlineData("2027-01-18T01:45:00Z", true)]  // 8:45 PM EST, Sunday: Monday's filings and insiders
        [InlineData("2027-01-16T11:15:00Z", false)] // 6:15 AM EST, Saturday
        public async Task Runs_once_a_morning_and_once_an_evening_whatever_the_clocks_say(string utc, bool runs)
        {
            var result = await RunAsync(DateTimeOffset.Parse(utc, System.Globalization.CultureInfo.InvariantCulture));

            Assert.Equal(runs, result != WatchMarketCommandHandler.NotTheTime);
        }

        [Fact]
        public async Task Only_for_the_sites_listed_and_only_when_someone_has_briefings_on()
        {
            var morning = new DateTimeOffset(2027, 1, 12, 11, 15, 0, TimeSpan.Zero);

            Assert.Equal(SendDueBriefingsCommandHandler.NotListed, await RunAsync(morning, tenant: "another-site"));
            Assert.Equal("Nobody has briefings on", await RunAsync(morning));

            host.Context.BriefingSettings.Add(new BriefingSettings { UserId = "person-1", On = true, Sections = BriefingSections.Join(BriefingSections.Default) });
            await host.Context.SaveChangesAsync();
            Assert.Equal("No stocks", await RunAsync(morning));
        }
    }
}
