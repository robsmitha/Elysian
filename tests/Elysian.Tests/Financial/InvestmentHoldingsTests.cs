using System.Net;
using System.Text;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Financial.Models;
using Elysian.Application.Features.Financial.Sync;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Responses.Plaid;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using static Elysian.Tests.Financial.PlaidTestKit;

namespace Elysian.Tests.Financial
{
    /// <summary>A brokerage linked for what it holds: linking, syncing holdings, and showing them on the accounts page.</summary>
    public sealed class InvestmentHoldingsTests : IDisposable
    {
        private readonly TestHost host = new();
        private readonly Mock<IFinancialService> plaid = new();
        private readonly FakeQueue queue = new();
        private readonly FakeClock clock = new(new DateTimeOffset(2026, 12, 14, 22, 0, 0, TimeSpan.Zero));
        private readonly PlaidSettings settings = Settings();
        private readonly AccessTokenProtector protector;
        private readonly TransactionSyncService sync;
        private readonly ConnectionService connections;

        public InvestmentHoldingsTests()
        {
            protector = Protector(settings);
            plaid.SetupGet(p => p.WebhookUrl).Returns(settings.WebhookUrl);
            plaid.Setup(p => p.GetInstitutionAsync(It.IsAny<string>())).ReturnsAsync(new InstitutionModel { institution_id = "ins_brokerage", name = "Brokerage of Testing" });
            var classifier = new TransactionClassifier(host.Context, new CategoryService(host.Context, PlaidServiceTests.Mapper), clock);
            sync = new TransactionSyncService(host.Context, plaid.Object, TokenService(host, protector), classifier, clock, NullLogger<TransactionSyncService>.Instance);
            connections = new ConnectionService(host.Context, plaid.Object, protector, TokenService(host, protector), queue,
                Options.Create(settings), clock, NullLogger<ConnectionService>.Instance);
        }

        public void Dispose() => host.Dispose();

        /// <summary>A brokerage connection, as linking one with the Investments product leaves it</summary>
        private InstitutionAccessItem SeedBrokerage()
        {
            var item = SeedBank(host, protector, itemId: "item-brokerage", institutionId: "ins_brokerage").Item;
            item.SyncsTransactions = false;
            item.SyncsHoldings = true;
            host.Context.SaveChanges();
            return item;
        }

        private static Account Brokerage(double balance = 15_230.50) => new()
        {
            account_id = "inv-1",
            name = "Individual Brokerage",
            mask = "4321",
            type = "investment",
            subtype = "brokerage",
            balances = new Balances { current = balance, iso_currency_code = "USD" }
        };

        private static InvestmentHoldingsResponse.Holding Holding(string security, double quantity, double price, double value, double? costBasis = null, string account = "inv-1") => new()
        {
            account_id = account,
            security_id = security,
            quantity = quantity,
            institution_price = price,
            institution_price_as_of = "2026-12-14",
            institution_value = value,
            cost_basis = costBasis,
            iso_currency_code = "USD"
        };

        private static InvestmentHoldingsResponse.Security Security(string id, string? ticker, string name, string type, bool cash = false) => new()
        {
            security_id = id,
            ticker_symbol = ticker,
            name = name,
            type = type,
            is_cash_equivalent = cash
        };

        private static InvestmentHoldingsResponse Holdings(params InvestmentHoldingsResponse.Holding[] holdings) => new()
        {
            accounts = [Brokerage()],
            holdings = [.. holdings],
            securities =
            [
                Security("sec-vti", "vti", "Vanguard Total Stock Market ETF", "etf"),
                Security("sec-aapl", "AAPL", "Apple Inc.", "equity"),
                Security("sec-cash", null, "U.S. Dollar", "cash", cash: true)
            ]
        };

        private List<InvestmentHolding> Stored() =>
            host.Context.InvestmentHoldings.AsNoTracking().OrderBy(h => h.PlaidSecurityId).ToList();

        [Fact]
        public async Task A_brokerage_sync_stores_what_each_account_holds_and_never_reads_transactions()
        {
            var item = SeedBrokerage();
            plaid.Setup(p => p.GetInvestmentHoldingsAsync("access-sandbox-1")).ReturnsAsync(Holdings(
                Holding("sec-vti", 40.12345678, 290.11, 11_639.81, costBasis: 9_800.00),
                Holding("sec-aapl", 12, 250.05, 3_000.60),
                Holding("sec-cash", 590.09, 1, 590.09)));

            var outcome = await sync.SyncAsync(item.InstitutionAccessItemId, SyncTrigger.Initial);

            Assert.True(outcome.Succeeded);
            // Calling /transactions/sync on a brokerage would try to add (and bill) a product it wasn't linked with
            plaid.Verify(p => p.SyncTransactionsAsync(It.IsAny<string>(), It.IsAny<string?>()), Times.Never);

            var account = await host.Context.FinancialAccounts.AsNoTracking().SingleAsync();
            Assert.Equal(("investment", 15_230.50m), (account.Type, account.CurrentBalance));
            // A brokerage is never part of a budget unless the person says so
            Assert.Equal(AccountBudgetRole.Ignore, account.BudgetRole);

            var vti = Stored().Single(h => h.PlaidSecurityId == "sec-vti");
            Assert.Equal(("VTI", "etf", 40.12345678m, 290.11m, 11_639.81m, 9_800.00m), (vti.TickerSymbol, vti.SecurityType, vti.Quantity, vti.InstitutionPrice, vti.InstitutionValue, vti.CostBasis));
            Assert.Equal(new DateOnly(2026, 12, 14), vti.InstitutionPriceAsOf);
            var cash = Stored().Single(h => h.PlaidSecurityId == "sec-cash");
            Assert.Equal((null, true), (cash.TickerSymbol, cash.IsCashEquivalent));
            Assert.Equal(3, Stored().Count);

            var saved = await host.Context.InstitutionAccessItems.AsNoTracking().SingleAsync();
            Assert.Equal((clock.Now, (string?)null), (saved.LastSyncedAt!.Value, saved.TransactionsCursor));
        }

        [Fact]
        public async Task Each_sync_replaces_the_holdings_so_a_sold_position_disappears_and_nothing_doubles()
        {
            var item = SeedBrokerage();
            plaid.Setup(p => p.GetInvestmentHoldingsAsync("access-sandbox-1")).ReturnsAsync(Holdings(
                Holding("sec-vti", 40, 290, 11_600), Holding("sec-aapl", 12, 250, 3_000)));
            await sync.SyncAsync(item.InstitutionAccessItemId, SyncTrigger.Initial);

            // Apple was sold and more VTI bought; the same answer arriving twice (webhook, then nightly) changes nothing more
            plaid.Setup(p => p.GetInvestmentHoldingsAsync("access-sandbox-1")).ReturnsAsync(Holdings(
                Holding("sec-vti", 50, 291, 14_550), Holding("sec-cash", 0, 1, 0)));
            await sync.SyncAsync(item.InstitutionAccessItemId, SyncTrigger.Webhook);
            await sync.SyncAsync(item.InstitutionAccessItemId, SyncTrigger.Nightly);

            var only = Assert.Single(Stored());
            Assert.Equal(("sec-vti", 50m, 14_550m), (only.PlaidSecurityId, only.Quantity, only.InstitutionValue));
            Assert.Single(host.Context.FinancialAccounts);
        }

        [Fact]
        public async Task A_failed_holdings_call_keeps_the_last_holdings()
        {
            var item = SeedBrokerage();
            plaid.Setup(p => p.GetInvestmentHoldingsAsync("access-sandbox-1")).ReturnsAsync(Holdings(Holding("sec-vti", 40, 290, 11_600)));
            await sync.SyncAsync(item.InstitutionAccessItemId, SyncTrigger.Initial);

            plaid.Setup(p => p.GetInvestmentHoldingsAsync("access-sandbox-1"))
                .ThrowsAsync(new FinancialServiceException(new Error { error_type = "API_ERROR", error_code = "INTERNAL_SERVER_ERROR" }, "Plaid failed"));
            var outcome = await sync.SyncAsync(item.InstitutionAccessItemId, SyncTrigger.Webhook);

            Assert.Equal((false, true), (outcome.Succeeded, outcome.Retry));
            Assert.Equal(11_600m, Assert.Single(Stored()).InstitutionValue);
        }

        [Fact]
        public async Task Holdings_not_ready_yet_after_linking_are_tried_again()
        {
            var item = SeedBrokerage();
            plaid.Setup(p => p.GetInvestmentHoldingsAsync("access-sandbox-1"))
                .ThrowsAsync(new FinancialServiceException(new Error { error_type = "ITEM_ERROR", error_code = "PRODUCT_NOT_READY" }, "Not ready"));

            var outcome = await sync.SyncAsync(item.InstitutionAccessItemId, SyncTrigger.Initial);

            Assert.Equal((false, true, "PRODUCT_NOT_READY"), (outcome.Succeeded, outcome.Retry, outcome.ErrorCode));
            // Not ready is no fault of the connection: it isn't marked as needing attention
            Assert.Equal(ItemStatus.Healthy, (await host.Context.InstitutionAccessItems.AsNoTracking().SingleAsync()).Status);
        }

        [Fact]
        public async Task A_bank_linked_for_transactions_never_asks_for_holdings()
        {
            var item = SeedBank(host, protector).Item;
            plaid.Setup(p => p.SyncTransactionsAsync("access-sandbox-1", null)).ReturnsAsync(Page("c1", added: [Txn("t1", 12.50)]));

            Assert.True((await sync.SyncAsync(item.InstitutionAccessItemId, SyncTrigger.Initial)).Succeeded);

            plaid.Verify(p => p.GetInvestmentHoldingsAsync(It.IsAny<string>()), Times.Never);
            Assert.Single(host.Context.BankTransactions);
        }

        [Fact]
        public async Task The_accounts_page_shows_holdings_largest_first_with_the_gain_from_cost_basis()
        {
            var item = SeedBrokerage();
            item.LastSyncedAt = clock.Now;
            plaid.Setup(p => p.GetInvestmentHoldingsAsync("access-sandbox-1")).ReturnsAsync(Holdings(
                Holding("sec-cash", 590.09, 1, 590.09),
                Holding("sec-aapl", 12, 250.05, 3_000.60),
                Holding("sec-vti", 40, 290.11, 11_604.40, costBasis: 9_800.00)));
            await sync.SyncAsync(item.InstitutionAccessItemId, SyncTrigger.Initial);

            var page = await connections.GetConnectionsAsync(Me);

            var account = Assert.Single(Assert.Single(page.Connections).Accounts);
            Assert.Equal(["VTI", "AAPL", null], account.Holdings!.Select(h => h.Ticker));
            var vti = account.Holdings![0];
            Assert.Equal((11_604.40m, 1_804.40m), (vti.Value, vti.Gain!.Value));
            Assert.Null(account.Holdings[1].Gain);
            Assert.Equal(("U.S. Dollar", true), (account.Holdings[2].Name, account.Holdings[2].IsCash));
        }

        [Fact]
        public async Task A_bank_linked_for_transactions_shows_no_holdings_section()
        {
            var item = SeedBank(host, protector).Item;
            item.Accounts = [new FinancialAccount { PlaidAccountId = "a1", Name = "Checking", Type = "depository", Subtype = "checking", BudgetRole = AccountBudgetRole.Spending }];
            item.LastSyncedAt = clock.Now;
            await host.Context.SaveChangesAsync();

            var page = await connections.GetConnectionsAsync(Me);

            Assert.Null(Assert.Single(Assert.Single(page.Connections).Accounts).Holdings);
        }

        [Fact]
        public async Task Another_tenant_cant_see_these_holdings()
        {
            var item = SeedBrokerage();
            plaid.Setup(p => p.GetInvestmentHoldingsAsync("access-sandbox-1")).ReturnsAsync(Holdings(Holding("sec-vti", 40, 290, 11_600)));
            await sync.SyncAsync(item.InstitutionAccessItemId, SyncTrigger.Initial);

            var (other, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Other" });

            Assert.Empty(await other.InvestmentHoldings.ToListAsync());
            Assert.Single(Stored());
        }

        [Fact]
        public async Task Removing_a_brokerage_but_keeping_history_clears_its_holdings()
        {
            var item = SeedBrokerage();
            plaid.Setup(p => p.GetInvestmentHoldingsAsync("access-sandbox-1")).ReturnsAsync(Holdings(Holding("sec-vti", 40, 290, 11_600)));
            await sync.SyncAsync(item.InstitutionAccessItemId, SyncTrigger.Initial);

            await connections.RemoveAsync(Me, item.InstitutionAccessItemId, keepHistory: true);

            Assert.Empty(Stored());
            Assert.Single(host.Context.FinancialAccounts);
        }

        [Fact]
        public async Task Linking_records_what_the_connection_syncs_from_the_products_Plaid_reports()
        {
            host.Context.Users.Add(TestHost.User(1, Me, "me@example.com"));
            await host.Context.SaveChangesAsync();
            plaid.Setup(p => p.ItemPublicTokenExchangeAsync("public-1")).ReturnsAsync(new ItemPublicTokenExchangeModel { access_token = "access-new", item_id = "item-new" });
            plaid.Setup(p => p.GetItemAsync("access-new")).ReturnsAsync(new ItemModel { ItemId = "item-new", InstitutionId = "ins_brokerage", Products = ["investments"] });
            plaid.Setup(p => p.GetAccountsAsync("access-new")).ReturnsAsync([
                new AccountModel { account_id = "inv-1", name = "Individual Brokerage", mask = "4321", type = "investment", subtype = "brokerage", balances = new BalancesModel { current = 15_230.50m } }
            ]);

            await connections.ExchangePublicTokenAsync(Me, new ExchangePublicTokenRequest("public-1", "ins_brokerage", [new LinkedAccountInput("Individual Brokerage", "4321", "brokerage")]));

            var item = await host.Context.InstitutionAccessItems.Include(i => i.Accounts).AsNoTracking().SingleAsync();
            Assert.Equal((false, true), (item.SyncsTransactions, item.SyncsHoldings));
            Assert.Equal(AccountBudgetRole.Ignore, Assert.Single(item.Accounts).BudgetRole);
        }

        [Theory]
        [InlineData(new[] { "transactions" }, true, false)]
        [InlineData(new[] { "investments" }, false, true)]
        [InlineData(new[] { "transactions", "investments" }, true, true)]
        [InlineData(new[] { "TRANSACTIONS" }, true, false)]
        [InlineData(new string[0], true, false)]
        public void What_a_connection_syncs_follows_its_Plaid_products(string[] products, bool transactions, bool holdings)
        {
            // No products listed (an Item Plaid couldn't describe) keeps working as every bank did before holdings
            Assert.Equal((transactions, holdings), (PlaidProducts.SyncsTransactions(products), PlaidProducts.SyncsHoldings(products)));
        }

        [Fact]
        public void A_Plaid_Item_without_a_products_list_syncs_transactions()
        {
            Assert.Equal((true, false), (PlaidProducts.SyncsTransactions(null), PlaidProducts.SyncsHoldings(null)));
        }
    }

    /// <summary>Link tokens as Plaid receives them</summary>
    public sealed class InvestmentLinkTokenTests
    {
        private sealed class FakePlaid : HttpMessageHandler
        {
            public JObject? Body { get; private set; }

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                Body = JObject.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonConvert.SerializeObject(new { link_token = "link-sandbox-1", expiration = "2026-12-15T02:00:00Z" }), Encoding.UTF8, "application/json")
                };
            }
        }

        private static (PlaidService Service, FakePlaid Fake) Service()
        {
            var fake = new FakePlaid();
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient("PlaidClient")).Returns(() => new HttpClient(fake) { BaseAddress = new Uri("https://sandbox.plaid.com/") });
            var tenant = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            tenant.SetupGet(t => t.MultiTenantContext).Returns(new MultiTenantContext<ElysianTenantInfo>(TestHost.Tenant));
            var service = new PlaidService(factory.Object,
                Options.Create(new PlaidSettings { BaseUrl = "https://sandbox.plaid.com/", ClientId = "client", Secret = "secret", DaysRequested = 730 }),
                PlaidServiceTests.Mapper, Mock.Of<IAccessTokenService>(), Mock.Of<ICategoryService>(), NullLogger<IFinancialService>.Instance, tenant.Object);
            return (service, fake);
        }

        [Fact]
        public async Task A_brokerage_link_asks_only_for_investments_so_a_login_with_only_brokerage_accounts_can_link()
        {
            var (service, fake) = Service();

            await service.CreateLinkTokenAsync(Me, investments: true);

            Assert.Equal(["investments"], fake.Body!["products"]!.Values<string>());
            Assert.Equal(["investment"], fake.Body["account_filters"]!.Children<JProperty>().Select(p => p.Name));
            Assert.Null(fake.Body["transactions"]);
        }

        [Fact]
        public async Task A_bank_link_is_unchanged_transactions_for_cards_checking_and_savings()
        {
            var (service, fake) = Service();

            await service.CreateLinkTokenAsync(Me);

            Assert.Equal(["transactions"], fake.Body!["products"]!.Values<string>());
            Assert.Equal(["depository", "credit"], fake.Body["account_filters"]!.Children<JProperty>().Select(p => p.Name));
        }
    }
}
