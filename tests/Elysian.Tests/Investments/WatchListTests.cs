using System.Reflection;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Investments.Commands;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Elysian.Infrastructure.Services.Market;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>The watch list, earnings dates and symbol search: each person's own, and what Finnhub is asked</summary>
    public sealed class WatchListTests : IDisposable
    {
        private static readonly DateOnly Dec14 = new(2026, 12, 14);

        private readonly TestHost host = new(TestHost.Principal(Me, "me@example.com"));
        private readonly FakeClock clock = new(AfterTheClose);
        private readonly PlatformContext platform = Platform();
        private readonly FakeFinnhub finnhub = new();
        private readonly MarketApiLimiter limiter;
        private readonly MarketDataService market;

        public WatchListTests()
        {
            finnhub.Quotes["AAPL"] = Aapl;
            finnhub.Quotes["MSFT"] = Msft;
            finnhub.Quotes["VTI"] = Vti;
            finnhub.Quotes["SPY"] = Spy;
            finnhub.Metrics["AAPL"] = AaplMetric;
            finnhub.Metrics["MSFT"] = MsftMetric;
            finnhub.Metrics["VTI"] = VtiMetric;
            finnhub.Calendars["AAPL"] = AaplCalendar;
            finnhub.Calendars["MSFT"] = MsftCalendar;
            finnhub.Searches["MSFT"] = [Match("MSFT", "MICROSOFT CORP")];
            finnhub.Searches["VTI"] = [Match("VTI", "VANGUARD TOTAL STOCK MKT ETF", "ETP")];
            finnhub.Searches["AAPL"] = [Match("AAPL", "APPLE INC")];
            limiter = new MarketApiLimiter(platform, clock);
            market = new MarketDataService(platform, finnhub, limiter, clock, NullLogger<MarketDataService>.Instance);
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        private ClaimsPrincipalAccessor Someone(string userId) => new() { Principal = TestHost.Principal(userId, $"{userId}@example.com") };

        private Task<WatchRowModel> Add(string symbol, ClaimsPrincipalAccessor? who = null) =>
            new AddWatchListItemCommandHandler(host.Context, market, who ?? host.ClaimsPrincipalAccessor, clock).Handle(new AddWatchListItemCommand(symbol), default);

        private Task Remove(string symbol, ClaimsPrincipalAccessor? who = null) =>
            new RemoveWatchListItemCommandHandler(host.Context, who ?? host.ClaimsPrincipalAccessor).Handle(new RemoveWatchListItemCommand(symbol), default);

        private Task<InvestmentsModel> Page(ClaimsPrincipalAccessor? who = null) =>
            new GetInvestmentsQueryHandler(host.Context, market, new NoFilings(), who ?? host.ClaimsPrincipalAccessor).Handle(new GetInvestmentsQuery(), default);

        private Task<EarningsModel> Earnings() =>
            new GetInvestmentEarningsQueryHandler(host.Context, market, host.ClaimsPrincipalAccessor).Handle(new GetInvestmentEarningsQuery(), default);

        [Fact]
        public async Task Adding_a_stock_saves_Finnhubs_name_and_answers_with_its_price_and_range()
        {
            var row = await Add(" msft ");

            Assert.Equal(("MSFT", "MICROSOFT CORP", HoldingKinds.Stock, 428.19m, -2.66m, -9.01m, false),
                (row.Symbol, row.Name, row.Kind, row.Price, row.DayChangePercent, row.YearChangePercent, row.Owned));
            Assert.NotNull(row.Range52);
            var saved = Assert.Single(host.Context.WatchListItems);
            Assert.Equal((Me, "MSFT", HoldingKinds.Stock), (saved.UserId, saved.Symbol, saved.Kind));
        }

        [Fact]
        public async Task A_stock_already_held_can_be_watched_and_says_so()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"));
            Assert.True((await Add("AAPL")).Owned);
        }

        [Fact]
        public async Task A_symbol_is_on_the_list_once()
        {
            await Add("MSFT");
            var refused = await Assert.ThrowsAsync<ConflictException>(() => Add("msft"));
            Assert.Equal("MSFT is already on your watch list.", refused.Message);
        }

        [Fact]
        public async Task The_list_holds_twenty()
        {
            for (var i = 0; i < WatchListItem.MaxPerPerson; i++)
            {
                host.Context.WatchListItems.Add(new WatchListItem { UserId = Me, Symbol = $"S{i}", Name = $"S{i}", AddedAt = clock.Now });
            }
            host.Context.SaveChanges();

            await Assert.ThrowsAsync<ConflictException>(() => Add("MSFT"));
            Assert.Empty(finnhub.AskedSearches);   // refused before asking Finnhub
        }

        [Fact]
        public async Task A_symbol_Finnhub_doesnt_have_is_refused_and_nothing_is_saved()
        {
            var refused = await Assert.ThrowsAsync<ConflictException>(() => Add("ZZZZ"));
            Assert.Equal("Finnhub doesn't have ZZZZ as a US stock or fund.", refused.Message);
            Assert.Empty(host.Context.WatchListItems);
        }

        [Fact]
        public async Task With_no_room_under_the_limit_adding_says_to_try_again_shortly()
        {
            await limiter.BlockAsync(TimeSpan.FromSeconds(60), default);
            await Assert.ThrowsAsync<TooManyRequestsException>(() => Add("MSFT"));
            Assert.Empty(host.Context.WatchListItems);
        }

        [Theory]
        [InlineData("AAPL", true)]
        [InlineData("brk.b", true)]
        [InlineData("BF-B", true)]
        [InlineData("AAPL!", false)]
        [InlineData("", false)]
        [InlineData("ABCDEFGHIJKLM", false)]
        public void The_symbol_is_checked_before_anything_is_asked(string symbol, bool valid)
        {
            Assert.Equal(valid, new AddWatchListItemCommandValidator().Validate(new AddWatchListItemCommand(symbol)).IsValid);
        }

        [Fact]
        public async Task Removing_takes_only_mine_off()
        {
            await Add("MSFT");
            await Add("MSFT", Someone("someone-else"));

            await Remove("msft");
            await Remove("MSFT");   // already gone: fine

            Assert.Equal(["someone-else"], host.Context.WatchListItems.Select(w => w.UserId));
        }

        [Fact]
        public async Task The_page_shows_my_watch_list_and_nobody_elses()
        {
            await Add("VTI");
            await Add("MSFT", Someone("someone-else"));
            finnhub.AskedQuotes.Clear();

            var model = await Page();

            var watch = Assert.Single(model.Watch);
            Assert.Equal(("VTI", HoldingKinds.Fund, 344.55m), (watch.Symbol, watch.Kind, watch.Price));
            Assert.DoesNotContain("MSFT", finnhub.AskedQuotes);
        }

        [Fact]
        public async Task Another_tenants_watch_list_never_reaches_the_page()
        {
            var (other, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Other" });
            other.WatchListItems.Add(new WatchListItem { UserId = Me, Symbol = "TSLA", Name = "TESLA INC", AddedAt = clock.Now });
            other.SaveChanges();

            Assert.Empty((await Page()).Watch);
        }

        [Fact]
        public async Task The_page_gives_holdings_their_range_and_shows_whats_worth_a_look()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"), ("MSFT", 18, 7_800, "equity"));

            var model = await Page();

            Assert.Equal(76.0m, model.Holdings.Single(h => h.Symbol == "AAPL").Range52!.At);
            var alert = Assert.Single(model.Alerts);
            Assert.Equal(("MSFT", AlertKinds.BigMove, -2.66m), (alert.Symbol, alert.Kind, alert.Percent));
            Assert.Empty(model.Pending);
            // Ranges for the holdings, calendars for the stocks; none for the S&P 500
            Assert.Equal(["AAPL", "MSFT"], finnhub.AskedMetrics.Order());
            Assert.Equal(["AAPL", "MSFT"], finnhub.AskedCalendars.Order());
        }

        [Fact]
        public async Task A_fund_has_no_earnings_calendar_to_ask_for()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("VTI", 10, 3_400, "etf"));
            await Add("MSFT");
            finnhub.AskedCalendars.Clear();

            await Page();

            Assert.Equal(["MSFT"], finnhub.AskedCalendars);
        }

        [Fact]
        public async Task Ranges_and_calendars_the_limit_couldnt_fit_come_back_as_pending()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"));
            // 52 of the minute's 55 already used elsewhere: room for market status and the 2 quotes only
            await platform.MarketApiCalls.AddAsync(new MarketApiCall { At = clock.Now.AddSeconds(-30), Calls = 52 });
            await platform.SaveChangesAsync();

            var model = await Page();

            Assert.Equal([PendingParts.Ranges, PendingParts.Earnings], model.Pending);
            Assert.True(model.RetryAfterSeconds > 0);
        }

        [Fact]
        public async Task Earnings_coming_up_for_what_I_hold_and_watch_soonest_first()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"), ("VTI", 10, 3_400, "etf"));
            await Add("MSFT");
            finnhub.Searches["NOREPORT"] = [Match("NOREPORT", "QUIET CO")];
            finnhub.Quotes["NOREPORT"] = Quote(10m, 10m);
            await Add("NOREPORT");

            var earnings = await Earnings();

            Assert.Equal([("MSFT", false, new DateOnly(2027, 1, 26), EarningsHours.AfterClose), ("AAPL", true, new DateOnly(2027, 1, 27), (string?)null)],
                earnings.Upcoming.Select(u => (u.Symbol, u.Owned, u.Date, u.Hour)));
            Assert.Equal("MICROSOFT CORP", earnings.Upcoming[0].Name);
            Assert.Equal(["NOREPORT"], earnings.NoDate);
            Assert.False(earnings.Pending);
        }

        [Fact]
        public async Task A_search_says_what_I_already_hold_or_watch()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"));
            await Add("MSFT");
            finnhub.Searches["tech"] = [Match("AAPL", "APPLE INC"), Match("MSFT", "MICROSOFT CORP"), Match("NVDA", "NVIDIA CORP")];

            var result = await new SearchInvestmentSymbolsQueryHandler(host.Context, market, host.ClaimsPrincipalAccessor)
                .Handle(new SearchInvestmentSymbolsQuery("tech"), default);

            Assert.Equal([("AAPL", true, false), ("MSFT", false, true), ("NVDA", false, false)], result.Results.Select(r => (r.Symbol, r.Owned, r.Watching)));
        }

        [Theory]
        [InlineData("a", true)]
        [InlineData("  ", false)]
        [InlineData("a very long company name that goes on past forty", false)]
        public void A_search_is_one_to_forty_characters(string q, bool valid)
        {
            Assert.Equal(valid, new SearchInvestmentSymbolsQueryValidator().Validate(new SearchInvestmentSymbolsQuery(q)).IsValid);
        }

        [Theory]
        [InlineData(typeof(GetInvestmentEarningsQuery), PolicyNames.BudgetRead)]
        [InlineData(typeof(SearchInvestmentSymbolsQuery), PolicyNames.BudgetRead)]
        [InlineData(typeof(AddWatchListItemCommand), PolicyNames.BudgetWrite)]
        [InlineData(typeof(RemoveWatchListItemCommand), PolicyNames.BudgetWrite)]
        public void Each_request_needs_its_permission_and_the_investments_module(Type request, string policy)
        {
            Assert.Equal(policy, request.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
            Assert.Equal(ModuleNames.Investments, RequestModules.For(request));
        }
    }
}
