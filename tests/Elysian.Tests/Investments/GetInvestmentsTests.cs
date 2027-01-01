using System.Reflection;
using Elysian.Application.Behaviors;
using Elysian.Application.Features.Investments.Commands;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Features.Platform;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services.Market;
using Finbuckle.MultiTenant.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Investments
{
    /// <summary>The Investments page's request: whose holdings it reads, and what it may tell about anyone else</summary>
    public sealed class GetInvestmentsTests : IDisposable
    {
        private readonly TestHost host = new(TestHost.Principal(Me, "me@example.com"));
        private readonly FakeClock clock = new(AfterTheClose);
        private readonly PlatformContext platform = Platform();
        private readonly FakeFinnhub finnhub = new();
        private readonly GetInvestmentsQueryHandler handler;

        public GetInvestmentsTests()
        {
            finnhub.Quotes["AAPL"] = Aapl;
            finnhub.Quotes["MSFT"] = Msft;
            finnhub.Quotes["SPY"] = Spy;
            var market = new MarketDataService(platform, finnhub, new MarketApiLimiter(platform, clock), clock, NullLogger<MarketDataService>.Instance);
            handler = new GetInvestmentsQueryHandler(host.Context, market, new NoFilings(), host.ClaimsPrincipalAccessor);
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        [Fact]
        public async Task The_page_shows_my_holdings_priced_live_and_nobody_elses()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"));
            HoldingSeeds.Brokerage(host, "someone-else", 2, "theirs", ("MSFT", 18, 7_800, "equity"), ("TSLA", 3, 1_200, "equity"));

            var model = await handler.Handle(new GetInvestmentsQuery(), default);

            Assert.Equal(["AAPL"], model.Holdings.Select(h => h.Symbol));
            Assert.Empty(model.Other);
            Assert.Equal(13_306.80m, model.Totals.Worth);
            Assert.Equal(-1.11m, model.Totals.SpyChangePercent);
            Assert.Equal(["E*TRADE"], model.SharesAsOf.Select(s => s.Institution));
            // Finnhub is only asked about my symbols and the S&P 500's stand-in
            Assert.Equal(["AAPL", "SPY"], finnhub.AskedQuotes.Order());
        }

        [Fact]
        public async Task Another_tenants_holdings_never_reach_the_page()
        {
            var other = new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Other" };
            var (otherContext, _) = host.AsTenant(other);
            var theirUser = TestHost.User(7, Me, "me@example.com");    // even the same sign-in, in another tenant
            otherContext.Users.Add(theirUser);
            otherContext.FinancialAccounts.Add(new FinancialAccount
            {
                PlaidAccountId = "other-acct", Name = "Theirs", Type = "investment",
                InstitutionAccessItem = new InstitutionAccessItem
                {
                    ItemId = "other-item", InstitutionId = "ins", SyncsHoldings = true,
                    AccessUsers = [new InstitutionAccessItemUser { UserId = theirUser.UserId }],
                },
                Holdings = [new InvestmentHolding { PlaidSecurityId = "x", TickerSymbol = "TSLA", SecurityType = "equity", Quantity = 1, InstitutionValue = 1, SyncedAt = clock.Now }],
            });
            otherContext.SaveChanges();

            var model = await handler.Handle(new GetInvestmentsQuery(), default);

            Assert.Empty(model.Holdings);
            Assert.Empty(model.Other);
            Assert.DoesNotContain("TSLA", finnhub.AskedQuotes);
        }

        [Fact]
        public async Task A_bank_that_isnt_linked_for_holdings_adds_nothing()
        {
            HoldingSeeds.Brokerage(host, Me, 1, "mine", ("AAPL", 40, 13_000, "equity"));
            var item = host.Context.InstitutionAccessItems.Single();
            item.RemovedAt = clock.Now;
            host.Context.SaveChanges();

            var model = await handler.Handle(new GetInvestmentsQuery(), default);

            Assert.Empty(model.Holdings);
        }

        [Fact]
        public void The_page_needs_budget_read_and_the_investments_module()
        {
            var authorize = typeof(GetInvestmentsQuery).GetCustomAttribute<AuthorizeAttribute>();
            Assert.Equal(PolicyNames.BudgetRead, authorize?.Policy);
            Assert.Equal(ModuleNames.Investments, RequestModules.For(typeof(GetInvestmentsQuery)));
            Assert.Equal(ModuleNames.Investments, RequestModules.For(typeof(SaveMarketClosesCommand)));
            Assert.Equal(ModuleNames.Investments, RequestModules.For(typeof(SaveMarketHistoryCommand)));
        }

        [Fact]
        public void The_close_job_is_queued_only_for_sites_with_investments_on_a_weekday_evening()
        {
            var job = TenantJobCatalog.Find(TenantJobCatalog.MarketCloses)!;
            Assert.Equal(ModuleNames.Investments, job.Module);
            Assert.False(job.OnRequest);
            Assert.IsType<SaveMarketClosesCommand>(job.CreateRequest());
            Assert.Equal("0 30 20-23 * * 1-5", TenantJobCatalog.MarketClosesCron);
        }

        [Fact]
        public void Only_the_personal_platform_can_switch_investments_on()
        {
            Assert.True(PlatformCatalog.Personal.Offers(ModuleNames.Investments));
            Assert.False(PlatformCatalog.Photography.Offers(ModuleNames.Investments));
        }
    }

    /// <summary>The shared market tables hold public facts about symbols and nothing about anyone</summary>
    public class MarketDataCatalogTests
    {
        private static readonly string[] PersonalColumns = ["TenantId", "UserId", "Quantity", "Shares", "CostBasis", "FinancialAccountId", "AccountId", "Name", "Mask"];

        [Theory]
        [InlineData(typeof(MarketDataEntry))]
        [InlineData(typeof(MarketClose))]
        [InlineData(typeof(MarketSplit))]
        [InlineData(typeof(MarketApiCall))]
        [InlineData(typeof(MarketDividend))]
        [InlineData(typeof(MarketHistorySymbol))]
        [InlineData(typeof(MarketHistoryDay))]
        [InlineData(typeof(MarketBar))]
        [InlineData(typeof(MarketBreadthDay))]
        [InlineData(typeof(MarketEarningsEstimate))]
        [InlineData(typeof(MarketEarningsResult))]
        [InlineData(typeof(MarketShortInterest))]
        public void A_shared_market_table_has_no_tenant_and_no_column_about_a_person(Type entity)
        {
            using var host = new TestHost();
            var type = host.Context.Model.FindEntityType(entity)!;

            Assert.False(type.IsMultiTenant());
            Assert.Empty(type.GetProperties().Select(p => p.Name).Intersect(PersonalColumns));
            Assert.Contains(type.GetTableName(), RowLevelSecurity.UnprotectedTables);
        }

        [Fact]
        public void PlatformContext_reads_and_writes_the_same_tables_the_migrations_make()
        {
            using var platform = Platform();
            using var host = new TestHost();
            foreach (var entity in new[] { typeof(MarketDataEntry), typeof(MarketClose), typeof(MarketSplit), typeof(MarketApiCall), typeof(MarketDividend),
                typeof(MarketHistorySymbol), typeof(MarketHistoryDay), typeof(MarketBar), typeof(MarketBreadthDay),
                typeof(MarketEarningsEstimate), typeof(MarketEarningsResult), typeof(MarketShortInterest) })
            {
                Assert.Equal(host.Context.Model.FindEntityType(entity)!.GetTableName(), platform.Model.FindEntityType(entity)!.GetTableName());
            }
        }
    }
}
