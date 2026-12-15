using System.Reflection;
using Elysian.Application.Behaviors;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Commands;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Elysian.Infrastructure.Services.Market;
using Microsoft.Extensions.Logging.Abstractions;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>Headlines for what someone holds and watches, and the phrases that hide the ones selling a stock</summary>
    public sealed class NewsTests : IDisposable
    {
        // The mockup's headlines
        private const string Disney = "Should You Buy Disney Stock With $1,000 in December?";
        private const string Amd = "AMD Rises 103% in a Year: Should You Buy, Sell or Hold the Stock?";
        private const string Chips = "Stocks End Lower as Chip Stocks Crumble";

        private readonly TestHost host = new(TestHost.Principal(Me, "me@example.com"));
        private readonly FakeClock clock = new(AfterTheClose);
        private readonly PlatformContext platform = Platform();
        private readonly FakeFinnhub finnhub = new();
        private readonly MarketDataService market;

        public NewsTests()
        {
            finnhub.Quotes["SPY"] = Spy;
            market = new MarketDataService(platform, finnhub, new MarketApiLimiter(platform, clock), clock, NullLogger<MarketDataService>.Instance);
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        private Task<NewsModel> News(string? filter = null, string? symbol = null) =>
            new GetInvestmentNewsQueryHandler(host.Context, market, host.ClaimsPrincipalAccessor).Handle(new GetInvestmentNewsQuery(filter, symbol), default);

        private Task<NewsFilterModel> SaveFilter(List<string?>? phrases, bool showHidden = false) =>
            new SaveInvestmentNewsFilterCommandHandler(host.Context, host.ClaimsPrincipalAccessor, clock)
                .Handle(new SaveInvestmentNewsFilterCommand(phrases, showHidden), default);

        private void Watch(params string[] symbols)
        {
            foreach (var symbol in symbols)
            {
                host.Context.WatchListItems.Add(new Domain.Data.WatchListItem { UserId = Me, Symbol = symbol, Name = symbol, Kind = HoldingKinds.Stock, AddedAt = clock.Now });
            }
            host.Context.SaveChanges();
        }

        [Fact]
        public async Task The_default_phrases_hide_the_mockups_buy_or_sell_headlines_and_keep_the_news()
        {
            Watch("DIS", "AMD");
            finnhub.News["DIS"] = [Headline(1, Disney, "DIS", Dec14Close - 60)];
            finnhub.News["AMD"] = [Headline(2, Amd, "AMD", Dec14Close - 120), Headline(3, Chips, "AMD,NVDA", Dec14Close)];

            var news = await News();

            Assert.Equal([(3L, false), (1L, true), (2L, true)], news.Items.Select(i => (i.Id, i.Hidden)));
            Assert.Equal(2, news.HiddenCount);
            Assert.True(news.Filter.UsingDefaults);
            Assert.False(news.Filter.ShowHidden);
        }

        [Fact]
        public void Phrases_match_ignoring_case_and_a_curly_apostrophe()
        {
            Assert.True(NewsFilter.Hides("SHOULD YOU BUY this?", NewsFilter.Defaults));
            Assert.True(NewsFilter.Hides("Buy before it’s too late", NewsFilter.Defaults));
            Assert.False(NewsFilter.Hides(Chips, NewsFilter.Defaults));
        }

        [Fact]
        public async Task My_phrases_replace_the_defaults_and_null_brings_them_back()
        {
            Watch("AMD");
            finnhub.News["AMD"] = [Headline(2, Amd, "AMD"), Headline(3, Chips, "AMD")];

            var saved = await SaveFilter([" chip stocks ", "CHIP STOCKS", "", null], showHidden: true);
            Assert.Equal(["chip stocks"], saved.Phrases);
            Assert.Equal((false, true), (saved.UsingDefaults, saved.ShowHidden));
            var mine = await News();
            Assert.Equal([(2L, false), (3L, true)], mine.Items.OrderBy(i => i.Id).Select(i => (i.Id, i.Hidden)));

            await SaveFilter([]);
            Assert.All((await News()).Items, i => Assert.False(i.Hidden));

            var back = await SaveFilter(null);
            Assert.True(back.UsingDefaults);
            Assert.Equal(NewsFilter.Defaults, back.Phrases);
            Assert.Equal([(2L, true), (3L, false)], (await News()).Items.OrderBy(i => i.Id).Select(i => (i.Id, i.Hidden)));
            Assert.Single(host.Context.InvestmentSettings);
        }

        [Fact]
        public async Task The_same_story_about_two_of_mine_comes_once_with_both()
        {
            Watch("AMD", "NVDA");
            finnhub.News["AMD"] = [Headline(3, Chips, "AMD,NVDA")];
            finnhub.News["NVDA"] = [Headline(3, Chips, "AMD,NVDA")];

            var item = Assert.Single((await News()).Items);

            Assert.Equal(["AMD", "NVDA"], item.Symbols);
        }

        [Fact]
        public async Task A_link_that_isnt_http_is_dropped_and_html_comes_back_as_the_same_text()
        {
            Watch("AMD");
            finnhub.News["AMD"] =
            [
                Headline(4, "Click me", "AMD", url: "javascript:alert(1)"),
                Headline(5, "Data link", "AMD", url: "data:text/html,hi"),
                Headline(6, "<b>AMD</b> <script>x()</script> beats", "AMD"),
            ];

            var item = Assert.Single((await News()).Items);

            Assert.Equal((6L, "<b>AMD</b> <script>x()</script> beats", "https://example.com/story"), (item.Id, item.Headline, item.Url));
            // Only what the page shows is saved
            var saved = Assert.Single(platform.MarketData, e => e.Endpoint == MarketDataService.NewsEndpoint);
            Assert.DoesNotContain("javascript", saved.Json);
            Assert.DoesNotContain("summary", saved.Json, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task The_filter_chooses_whose_news_is_asked_for()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"));
            Watch("AMD");

            await News(NewsFilters.Holdings);
            Assert.Equal(["news:AAPL"], finnhub.Asked);

            finnhub.Asked.Clear();
            await News(NewsFilters.Watch);
            Assert.Equal(["news:AMD"], finnhub.Asked);

            finnhub.Asked.Clear();
            await News();   // both saved now: nothing to ask
            Assert.Empty(finnhub.Asked);

            finnhub.Asked.Clear();
            await News(symbol: "tsla");
            Assert.Equal(["news:TSLA"], finnhub.Asked);
        }

        [Fact]
        public async Task Headlines_are_asked_for_again_after_two_hours_while_the_market_is_closed()
        {
            Watch("AMD");
            await News();
            clock.Now = clock.Now.AddMinutes(119);
            await News();
            clock.Now = clock.Now.AddMinutes(2);
            await News();

            Assert.Equal(["news:AMD", "news:AMD"], finnhub.Asked);
        }

        [Fact]
        public async Task Nothing_held_or_watched_asks_for_nothing()
        {
            var news = await News();

            Assert.Empty(news.Items);
            Assert.Empty(finnhub.Asked);
        }

        [Fact]
        public async Task Another_persons_phrases_are_their_own()
        {
            await SaveFilter(["chip"]);
            Watch("AMD");
            finnhub.News["AMD"] = [Headline(3, Chips, "AMD")];
            var someone = new ClaimsPrincipalAccessor { Principal = TestHost.Principal("someone-else", "someone@example.com") };

            var theirs = await new GetInvestmentNewsQueryHandler(host.Context, market, someone).Handle(new GetInvestmentNewsQuery(Symbol: "AMD"), default);

            Assert.True(theirs.Filter.UsingDefaults);
            Assert.False(Assert.Single(theirs.Items).Hidden);
        }

        [Theory]
        [InlineData(null, null, true)]
        [InlineData("holdings", null, true)]
        [InlineData("everything", null, false)]
        [InlineData(null, "brk.b", true)]
        [InlineData(null, "<script>", false)]
        public void The_filter_and_symbol_are_checked(string? filter, string? symbol, bool valid)
        {
            Assert.Equal(valid, new GetInvestmentNewsQueryValidator().Validate(new GetInvestmentNewsQuery(filter, symbol)).IsValid);
        }

        [Fact]
        public void Phrases_are_limited_in_number_and_length()
        {
            var validator = new SaveInvestmentNewsFilterCommandValidator();
            Assert.True(validator.Validate(new SaveInvestmentNewsFilterCommand(null, false)).IsValid);
            Assert.False(validator.Validate(new SaveInvestmentNewsFilterCommand([new string('a', 61)], false)).IsValid);
            Assert.False(validator.Validate(new SaveInvestmentNewsFilterCommand([.. Enumerable.Range(0, 51).Select(i => (string?)$"p{i}")], false)).IsValid);
        }

        [Theory]
        [InlineData(typeof(GetInvestmentNewsQuery), PolicyNames.BudgetRead)]
        [InlineData(typeof(SaveInvestmentNewsFilterCommand), PolicyNames.BudgetWrite)]
        [InlineData(typeof(GetInvestmentStockQuery), PolicyNames.BudgetRead)]
        [InlineData(typeof(GetEconomyQuery), PolicyNames.BudgetRead)]
        public void Each_request_needs_its_permission_and_the_investments_module(Type request, string policy)
        {
            Assert.Equal(policy, request.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
            Assert.Equal(ModuleNames.Investments, RequestModules.For(request));
        }
    }
}
