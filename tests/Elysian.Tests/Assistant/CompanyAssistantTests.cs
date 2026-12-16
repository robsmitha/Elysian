using System.Text.Json;
using Elysian.Application.Features.Assistant;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Responses.Finnhub;
using Elysian.Infrastructure.Assistant;
using Elysian.Infrastructure.Context;
using Elysian.Tests.Investments;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Assistant
{
    /// <summary>get_company_figures (robsmitha.com docs/markets-assistant-review.md, Phase 3) against its query and a made-up company's filings</summary>
    public sealed class CompanyFiguresToolTests : IDisposable
    {
        private static readonly DateOnly Today = new(2026, 12, 14);
        private readonly TestHost host = new(TestHost.Principal(Me, "me@example.com"));
        private readonly FakeClock clock = new(AfterTheClose);
        private readonly PlatformContext platform = Platform();
        private readonly FakeFinnhub finnhub = new();
        private readonly FakeMassive massive = new();
        private readonly FakeEdgar edgar = new();
        private readonly MarketToolTests.MarketModules modules = new();
        private readonly QuerySender sender;
        private readonly AssistantTools tools;

        public CompanyFiguresToolTests()
        {
            Acme.Into(edgar);
            sender = QuerySender.ForMarkets(host, platform, finnhub, massive, new NoFilings(), clock, edgar);
            tools = new AssistantTools(host.Context, null!, null!, null!, null!, clock, null, null, sender, modules);
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        private Task<ToolOutcome> Run(string input) =>
            tools.RunAsync(Me, Today, new ModelToolCall("toolu_1", AssistantTools.CompanyFiguresTool, JsonDocument.Parse(input).RootElement), CancellationToken.None);

        private static List<MarketFact> FactsOf(ToolOutcome r)
        {
            using var doc = JsonDocument.Parse(r.Json);
            var facts = new List<MarketFact>();
            AnswerChecks.CollectFacts(doc.RootElement, "toolu_1", facts);
            return facts;
        }

        [Fact]
        public async Task Each_figure_is_a_fact_from_the_SEC_with_its_period_end_filing_and_link()
        {
            var r = await Run("""{ "symbol": "ACME", "figures": ["revenue"], "periods": "quarters" }""");

            Assert.False(r.IsError, r.Json);
            var facts = FactsOf(r);
            Assert.All(facts, f => Assert.Equal("sec", f.Provider));
            Assert.Contains(facts, f => f.Label == "Revenue" && f.Value == 130m && f.Unit == "usd" && f.Date == "2025-12-31");
            Assert.Contains(facts, f => f.Label == "Change from a year before" && f.Value == 11.1m && f.Unit == "percent" && f.Date == "2025-03-31");
            Assert.Contains("the 12 months to Dec 31, 2025 less the 9 months to Sep 30, 2025", r.Json);
            Assert.Contains("Quarter ended Dec 31, 2025", r.Json);
            Assert.Contains("https://www.sec.gov/Archives/edgar/data/1000001/000100000126000010/0001000001-26-000010-index.htm", r.Json);
            Assert.Contains(typeof(GetCompanyFiguresQuery), sender.Sent);
        }

        [Fact]
        public async Task A_changed_year_gives_the_first_value_reported_as_its_own_fact()
        {
            var r = await Run("""{ "company": "ACME", "figures": ["revenue"] }""");

            var facts = FactsOf(r);
            Assert.Contains(facts, f => f.Label == "Revenue, first reported" && f.Value == 395m && f.Date == "2024-12-31");
            Assert.Contains(facts, f => f.Label == "Revenue" && f.Value == 400m && f.Date == "2024-12-31");
            Assert.Contains("first reported in the 10-K filed 2025-02-14, then changed", r.Json);
            Assert.Contains("Year ended Dec 31, 2025", r.Json);
        }

        [Fact]
        public async Task Peers_are_Finnhubs_with_their_date_and_a_figure_not_reported_says_so()
        {
            finnhub.Peers["ACME"] = ["BETA"];
            finnhub.Metrics["BETA"] = new FinnhubMetric { PeTtm = 18m };
            finnhub.Metrics["ACME"] = new FinnhubMetric { PeTtm = 20m };

            var r = await Run("""{ "symbol": "ACME", "figures": ["dividends_paid"], "peers": true }""");

            var facts = FactsOf(r);
            Assert.Contains(facts, f => f.Label == "Price to earnings" && f.Value == 18m && f.Provider == "finnhub" && f.Date == "2026-12-14");
            Assert.Contains("\"not_reported\":true", r.Json);
            Assert.Contains("never a guess", r.Json);
            Assert.DoesNotContain(facts, f => f.Provider == "sec");
        }

        [Fact]
        public async Task A_fund_has_no_figures_and_a_busy_SEC_says_when_to_ask_again()
        {
            var fund = await Run("""{ "symbol": "VTI", "figures": ["revenue"] }""");
            Assert.Contains("The SEC has no reports for VTI", fund.Json);
            Assert.Empty(FactsOf(fund));

            edgar.Outcome = EdgarOutcome.RateLimited;
            var busy = await Run("""{ "symbol": "MSFT", "figures": ["revenue"] }""");
            Assert.Empty(FactsOf(busy));
            Assert.Contains("be read from the SEC just now: revenue; ask again in about 10 minutes", busy.Json);
        }

        [Fact]
        public async Task A_figure_that_isnt_one_is_refused_and_the_tool_needs_the_investments_module()
        {
            var bad = await Run("""{ "symbol": "ACME", "figures": ["ai_spending"] }""");
            Assert.True(bad.IsError);
            Assert.Contains(await tools.DefinitionsForAsync(default), d => d.Name == AssistantTools.CompanyFiguresTool);

            var off = new AssistantTools(host.Context, null!, null!, null!, null!, clock, null, null, sender, new MarketToolTests.MarketModules { On = false });
            Assert.DoesNotContain(await off.DefinitionsForAsync(default), d => d.Name == AssistantTools.CompanyFiguresTool);
        }
    }
}
