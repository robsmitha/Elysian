using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Services.Market;
using static Elysian.Tests.Financial.PlaidTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>
    /// The market data plan's shared rate limit: 60 calls a minute and 30 a second for the whole key, kept here at
    /// 55 and 25. On SQL Server the count is also held under an app lock; that part is proven on LocalDB by hand.
    /// </summary>
    public sealed class MarketApiLimiterTests : IDisposable
    {
        private readonly FakeClock clock = new(MarketTestKit.MidSession);
        private readonly Infrastructure.Context.PlatformContext platform = MarketTestKit.Platform();
        private readonly MarketApiLimiter limiter;

        public MarketApiLimiterTests() => limiter = new MarketApiLimiter(platform, clock);

        public void Dispose() => platform.Dispose();

        private async Task<int> TakeOverSeconds(int calls, MarketCaller caller = MarketCaller.Page)
        {
            // Spread out, so the per-second cap doesn't get in the way of testing the minute
            var granted = 0;
            while (calls > 0)
            {
                var batch = Math.Min(calls, 20);
                granted += await limiter.TakeAsync(batch, caller, default);
                calls -= batch;
                clock.Now = clock.Now.AddSeconds(2);
            }
            return granted;
        }

        [Fact]
        public async Task No_more_than_55_calls_go_out_in_any_minute()
        {
            Assert.Equal(55, await TakeOverSeconds(60));
            Assert.Equal(0, await limiter.TakeAsync(1, MarketCaller.Page, default));

            // A minute after the first calls, they stop counting
            clock.Now = MarketTestKit.MidSession.AddSeconds(61);
            Assert.True(await limiter.TakeAsync(20, MarketCaller.Page, default) > 0);
        }

        [Fact]
        public async Task No_more_than_25_go_out_in_one_second()
        {
            Assert.Equal(25, await limiter.TakeAsync(30, MarketCaller.Page, default));
            Assert.Equal(0, await limiter.TakeAsync(5, MarketCaller.Page, default));

            clock.Now = clock.Now.AddSeconds(1.5);
            Assert.Equal(25, await limiter.TakeAsync(30, MarketCaller.Page, default));

            // A second later the second's cap allows more, but the minute only has 5 left
            clock.Now = clock.Now.AddSeconds(1.5);
            Assert.Equal(5, await limiter.TakeAsync(30, MarketCaller.Page, default));
        }

        [Fact]
        public async Task A_job_always_leaves_twenty_calls_a_minute_for_someone_looking_at_the_page()
        {
            Assert.Equal(35, await TakeOverSeconds(35));
            Assert.Equal(0, await limiter.TakeAsync(10, MarketCaller.Job, default));
            Assert.Equal(10, await limiter.TakeAsync(10, MarketCaller.Page, default));
        }

        [Fact]
        public async Task A_job_stops_at_35_in_the_minute_even_when_no_one_else_is_calling()
        {
            Assert.Equal(25, await limiter.TakeAsync(50, MarketCaller.Job, default));   // the second's cap
            clock.Now = clock.Now.AddSeconds(5);
            Assert.Equal(10, await limiter.TakeAsync(50, MarketCaller.Job, default));
            clock.Now = clock.Now.AddSeconds(2);
            Assert.Equal(20, await TakeOverSeconds(20));                                 // still there for a page
        }

        [Fact]
        public async Task After_a_429_nobody_calls_until_the_wait_is_over()
        {
            await limiter.BlockAsync(TimeSpan.FromSeconds(60), default);

            clock.Now = clock.Now.AddSeconds(59);
            Assert.Equal(0, await limiter.TakeAsync(1, MarketCaller.Page, default));
            clock.Now = clock.Now.AddSeconds(2);
            Assert.Equal(1, await limiter.TakeAsync(1, MarketCaller.Page, default));
        }

        [Fact]
        public async Task A_longer_wait_from_the_provider_is_honoured()
        {
            await limiter.BlockAsync(TimeSpan.FromSeconds(150), default);

            clock.Now = clock.Now.AddSeconds(140);
            Assert.Equal(0, await limiter.TakeAsync(1, MarketCaller.Page, default));
            clock.Now = clock.Now.AddSeconds(11);
            Assert.Equal(1, await limiter.TakeAsync(1, MarketCaller.Page, default));
        }

        [Fact]
        public async Task The_wait_it_reports_is_until_enough_calls_have_left_the_minute()
        {
            Assert.Equal(25, await limiter.TakeAsync(25, MarketCaller.Page, default));
            clock.Now = clock.Now.AddSeconds(10);
            Assert.Equal(25, await limiter.TakeAsync(25, MarketCaller.Page, default));
            clock.Now = clock.Now.AddSeconds(10);
            Assert.Equal(5, await limiter.TakeAsync(25, MarketCaller.Page, default));

            // Full: the first 25 leave the window 40 seconds from now
            Assert.Equal(TimeSpan.FromSeconds(40), await limiter.TimeUntilRoomAsync(MarketCaller.Page, default));
        }

        [Fact]
        public async Task Old_counts_are_cleared_away()
        {
            await limiter.TakeAsync(10, MarketCaller.Page, default);
            clock.Now = clock.Now.AddMinutes(3);
            await limiter.TakeAsync(1, MarketCaller.Page, default);

            Assert.Equal(1, platform.MarketApiCalls.Count());
        }
    }
}
