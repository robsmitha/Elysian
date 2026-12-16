using System.Reflection;
using System.Reflection.Emit;
using System.Text.Json;
using Elysian.Application.Features.Assistant;
using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Features.CongressTrades;
using Elysian.Application.Features.CongressTrades.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Assistant;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Services.CongressTrades;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Investments;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Elysian.Tests.Financial.PlaidTestKit;
using static Elysian.Tests.Investments.MarketTestKit;

namespace Elysian.Tests.Assistant
{
    /// <summary>
    /// get_congress and the Congress answer checks (robsmitha.com docs/markets-assistant-review.md, Phase 2), over the
    /// real queries with made-up members and trades only: Rep. Ada Example and Sen. Ben Sample, and a filer no member
    /// matches yet.
    /// </summary>
    public sealed class CongressToolTests : IDisposable
    {
        private readonly TestHost host = new(TestHost.Principal(Me, "me@example.com"));
        private readonly FakeClock clock = new(AfterTheClose);
        private readonly PlatformContext platform = Platform();
        private readonly QuerySender sender;
        private readonly MarketToolTests.MarketModules modules = new();
        private readonly CongressTradesSettings licence = new();
        private readonly AssistantTools tools;
        private static readonly DateOnly Today = new(2026, 12, 14);

        public const string Ada = "A000001", Ben = "S000002", AdaOther = "O000004";

        public CongressToolTests()
        {
            licence.Tenants.Add(TestHost.Tenant.Identifier!);
            sender = QuerySender.ForMarkets(host, platform, new FakeFinnhub(), new FakeMassive(), new MadeUpFilings(), clock);
            AddCongressQueries(sender, host, licence, clock);
            tools = new AssistantTools(host.Context, null!, null!, null!, null!, clock, null, null, sender, modules,
                new CongressTradesLicence(Options.Create(licence), host.TenantAccessor));
            Seed(host.Context, clock.Now);
            host.Context.WatchListItems.Add(new WatchListItem { UserId = Me, Symbol = "ACME", Name = "Acme Example Corp", AddedAt = clock.Now });
            host.Context.WatchListItems.Add(new WatchListItem { UserId = Me, Symbol = "EXRB", Name = "Example Robotics", AddedAt = clock.Now });
            host.Context.SaveChanges();
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        /// <summary>The Congress pages' queries, as the assistant sends them</summary>
        public static void AddCongressQueries(QuerySender sender, TestHost host, CongressTradesSettings licence, TimeProvider clock)
        {
            var settings = Options.Create(licence);
            sender.Handle(new GetCongressTradesQueryHandler(host.Context, host.ClaimsPrincipalAccessor, settings, host.TenantAccessor));
            sender.Handle(new GetCongressMemberQueryHandler(host.Context, host.ClaimsPrincipalAccessor, settings, host.TenantAccessor, clock));
            sender.Handle(new FindCongressMembersQueryHandler(host.Context, settings, host.TenantAccessor));
            sender.Handle(new GetCongressTradeCountsQueryHandler(host.Context, settings, host.TenantAccessor));
        }

        /// <summary>
        /// Two members and a filer no member matches. Ada: an ACME purchase linked to a vote through a lobbying report,
        /// and an EXRB sale disclosed late that couldn't be checked. Ben: an ACME purchase with nothing found, and one
        /// linked through his Armed Services seat. Saved trades start on Oct 1.
        /// </summary>
        public static void Seed(Infrastructure.Context.ElysianContext context, DateTimeOffset now)
        {
            context.CongressMembers.AddRange(
                new CongressMember { Bioguide = Ada, FirstName = "Ada", LastName = "Example", OfficialName = "Ada Example", Current = true, SeenAt = now },
                new CongressMember { Bioguide = Ben, FirstName = "Ben", LastName = "Sample", OfficialName = "Ben Sample", Current = true, SeenAt = now },
                new CongressMember { Bioguide = AdaOther, FirstName = "Ada", LastName = "Other", OfficialName = "Ada Other", Current = true, SeenAt = now });
            context.CongressMemberTerms.AddRange(
                new CongressMemberTerm { Bioguide = Ada, Chamber = "house", State = "ZZ", District = 1, Party = "Democrat", Start = new(2025, 1, 3), End = new(2027, 1, 3) },
                new CongressMemberTerm { Bioguide = Ben, Chamber = "senate", State = "ZZ", Party = "Republican", Start = new(2021, 1, 3), End = new(2027, 1, 3) },
                new CongressMemberTerm { Bioguide = AdaOther, Chamber = "house", State = "YY", District = 2, Party = "Independent", Start = new(2025, 1, 3), End = new(2027, 1, 3) });
            context.CongressCommittees.Add(new CongressCommittee { ThomasId = "SSAS", Name = "Committee on Armed Services", Chamber = "senate" });
            context.CongressCommitteeSeats.Add(new CongressCommitteeSeat { ThomasId = "SSAS", Bioguide = Ben, Congress = 119, FirstSeen = new(2026, 9, 1) });
            context.CongressBills.Add(new CongressBill { Congress = 119, Type = "hr", Number = 1234, Title = "Example Widgets Act", FetchedAt = now });
            context.CongressVotes.Add(new CongressVote
            {
                CongressVoteId = 101, Chamber = "house", Congress = 119, Session = 2, Number = 101, Date = new(2026, 11, 5), Question = "On Passage",
                Result = "Passed", BillType = "hr", BillNumber = 1234, Yes = 230, No = 190, Url = "https://clerk.house.gov/Votes/2026101",
            });
            context.CongressVoteCasts.Add(new CongressVoteCast { CongressVoteId = 101, Bioguide = Ada, Cast = "Yes" });
            context.LobbyingReports.Add(new LobbyingReport
            {
                FilingUuid = "f-1", ClientName = "ACME EXAMPLE CORP", ClientKey = "ACMEEXAMPLE", Year = 2026, Period = "third_quarter", FilingType = "Q3",
                DocumentUrl = "https://lda.gov/filings/public/filing/f-1/print/", BillsNamed = 3, FetchedAt = now,
            });
            context.CongressTradeSyncs.Add(new CongressTradeSync { LastFullSweepAt = new DateTimeOffset(2026, 12, 14, 3, 30, 0, TimeSpan.Zero) });
            context.CongressSourceRuns.Add(new CongressSourceRun { Source = CongressSources.Lobbying, LastGoodAt = new DateTimeOffset(2026, 12, 13, 12, 0, 0, TimeSpan.Zero) });

            var adaAcme = Trade("ada-example", "Ada Example", Ada, "house", "ACME", "purchase", 1001, 15000, new(2026, 11, 2), new(2026, 11, 20), RelatedModelState.Links);
            var adaExrb = Trade("ada-example", "Ada Example", Ada, "house", "EXRB", "sale", 15001, 50000, new(2026, 10, 1), new(2026, 11, 30), RelatedModelState.NotChecked,
                "Example Robotics isn't matched to a lobbying client yet");
            var benNov = Trade("ben-sample", "Ben Sample", Ben, "senate", "ACME", "purchase", 1001, 15000, new(2026, 11, 10), new(2026, 12, 1), RelatedModelState.None);
            var benDec = Trade("ben-sample", "Ben Sample", Ben, "senate", "ACME", "purchase", 15001, 50000, new(2026, 12, 1), new(2026, 12, 10), RelatedModelState.Links);
            var cal = Trade("cal-unmatched", "Cal Unmatched", null, "house", "ZZZZ", "sale", 1001, 15000, new(2026, 11, 15), new(2026, 11, 25), RelatedModelState.None);
            context.CongressTrades.AddRange(adaAcme, adaExrb, benNov, benDec, cal);
            context.SaveChanges();

            context.CongressTradeLinks.AddRange(
                new CongressTradeLink
                {
                    CongressTradeId = adaAcme.CongressTradeId, Kind = CongressTradeLink.Lobbying, Rank = 1,
                    Basis = "Acme Example Corp's Q3 2026 lobbying report names H.R. 1234 among 3 bills", BillCongress = 119, BillType = "hr", BillNumber = 1234,
                    FilingUuid = "f-1", BillsInReport = 3, CongressVoteId = 101, Cast = "Yes", DaysFromVote = -3,
                },
                new CongressTradeLink
                {
                    CongressTradeId = benDec.CongressTradeId, Kind = CongressTradeLink.Committee, Rank = 10, CommitteeId = "SSAS",
                    Basis = "Ben Sample sat on the Committee on Armed Services, which covers Aerospace & Defense, on Dec 1, 2026",
                });
            context.SaveChanges();
        }

        private enum RelatedModelState { Links, None, NotChecked }

        private static CongressTrade Trade(string slug, string name, string? bioguide, string chamber, string ticker, string type, long low, long high,
            DateOnly traded, DateOnly disclosed, RelatedModelState related, string? reason = null) => new()
        {
            Fingerprint = $"{slug}-{ticker}-{traded:yyyyMMdd}",
            MemberSlug = slug,
            MemberName = name,
            Bioguide = bioguide,
            Chamber = chamber,
            State = "ZZ",
            District = chamber == "house" ? 1 : null,
            Ticker = ticker,
            Asset = ticker + " common stock",
            Type = type,
            AmountLow = low,
            AmountHigh = high,
            AmountRange = $"${low:N0} - ${high:N0}",
            TransactionDate = traded,
            DisclosureDate = disclosed,
            RelatedState = related switch { RelatedModelState.Links => "links", RelatedModelState.None => "none", _ => "notChecked" },
            RelatedReason = reason,
            FirstSeenAt = new DateTimeOffset(disclosed.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
            LastSeenAt = new DateTimeOffset(disclosed.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
        };

        private Task<ToolOutcome> Run(string input) =>
            tools.RunAsync(Me, Today, new ModelToolCall("toolu_1", AssistantTools.CongressTool, JsonDocument.Parse(input).RootElement), CancellationToken.None);

        private static List<MarketFact> FactsOf(ToolOutcome r)
        {
            using var doc = JsonDocument.Parse(r.Json);
            var facts = new List<MarketFact>();
            AnswerChecks.CollectFacts(doc.RootElement, "toolu_1", facts);
            return facts;
        }

        // ---- who gets the tool ----

        [Fact]
        public async Task A_licensed_site_with_investments_gets_the_tool_and_its_prompt()
        {
            Assert.Contains(await tools.DefinitionsForAsync(CancellationToken.None), d => d.Name == AssistantTools.CongressTool);
            Assert.True(await tools.CongressOnAsync(CancellationToken.None));
            Assert.Contains("CONGRESS", AssistantPrompt.SystemFor(true, true));
            Assert.DoesNotContain("CONGRESS", AssistantPrompt.SystemFor(true, false));
        }

        [Fact]
        public async Task A_site_the_licence_doesnt_list_gets_nothing()
        {
            licence.Tenants.Clear();
            var fresh = new AssistantTools(host.Context, null!, null!, null!, null!, clock, null, null, sender, modules,
                new CongressTradesLicence(Options.Create(licence), host.TenantAccessor));

            Assert.DoesNotContain(await fresh.DefinitionsForAsync(CancellationToken.None), d => d.Name == AssistantTools.CongressTool);
            var r = await fresh.RunAsync(Me, Today, new ModelToolCall("toolu_1", AssistantTools.CongressTool, JsonDocument.Parse("""{ "mode": "trades" }""").RootElement), CancellationToken.None);
            Assert.True(r.IsError);
            Assert.DoesNotContain("ACME", r.Json);
            Assert.Empty((await sender.Send(new GetCongressTradesQuery(null, null))).Groups);
        }

        [Fact]
        public async Task A_site_without_investments_gets_nothing()
        {
            modules.On = false;
            var fresh = new AssistantTools(host.Context, null!, null!, null!, null!, clock, null, null, sender, modules,
                new CongressTradesLicence(Options.Create(licence), host.TenantAccessor));

            Assert.DoesNotContain(await fresh.DefinitionsForAsync(CancellationToken.None), d => d.Name == AssistantTools.CongressTool);
            var r = await fresh.RunAsync(Me, Today, new ModelToolCall("toolu_1", AssistantTools.CongressTool, JsonDocument.Parse("""{ "mode": "trades" }""").RootElement), CancellationToken.None);
            Assert.True(r.IsError);
            Assert.DoesNotContain("ACME", r.Json);
        }

        [Fact]
        public async Task An_editor_without_budget_read_gets_nothing()
        {
            sender.Policies = [];
            var r = await Run("""{ "mode": "trades", "ticker": "ACME" }""");

            Assert.True(r.IsError);
            Assert.DoesNotContain("ACME", r.Json);
            Assert.DoesNotContain(sender.Sent, t => t.Namespace!.Contains("CongressTrades"));
        }

        // ---- what a trade says ----

        [Fact]
        public async Task A_range_comes_back_as_its_two_ends_never_one_number()
        {
            var r = await Run("""{ "mode": "trades", "member": "Sen. Ben Sample" }""");
            var facts = FactsOf(r);

            Assert.False(r.IsError, r.Json);
            Assert.Contains("$1,001 - $15,000", r.Json);
            var low = Assert.Single(facts, f => f.Label == "Reported range, low end" && f.Value == 1001);
            Assert.Equal(15000, low.Other);
            Assert.Equal("bargo", low.Provider);
            Assert.Equal(1001, Assert.Single(facts, f => f.Label == "Reported range, high end" && f.Value == 15000).Other);
            // Ben's two purchases added up, low ends and high ends apart: still a range
            Assert.Equal(65000, Assert.Single(facts, f => f.Label == "Purchases listed, reported ranges added up, high end").Value);
            var totalLow = Assert.Single(facts, f => f.Label == "Purchases listed, reported ranges added up, low end");
            Assert.Equal((16002m, 65000m), (totalLow.Value, totalLow.Other!.Value));
            Assert.DoesNotContain(facts, f => f.Value is 8000.5m or 8000m or 32500.5m);
            Assert.Equal("bargo", Assert.Single(r.Credits!).Kind);
        }

        [Fact]
        public async Task Not_checked_and_nothing_found_never_look_alike()
        {
            var ada = await Run("""{ "mode": "trades", "ticker": "EXRB" }""");
            var ben = await Run("""{ "mode": "trades", "ticker": "ACME", "member": "Ben Sample", "to": "2026-11-30" }""");

            Assert.Contains("\"state\":\"not checked\"", ada.Json);
            Assert.Contains("isn\\u0027t matched to a lobbying client yet", ada.Json);
            Assert.Contains("\"state\":\"nothing found\"", ben.Json);
            Assert.DoesNotContain("not checked", ben.Json);
        }

        [Fact]
        public async Task A_link_says_its_basis_and_the_days_with_both_credits()
        {
            var r = await Run("""{ "mode": "trades", "ticker": "ACME", "member": "Ada Example" }""");

            Assert.Contains("names H.R. 1234 among 3 bills", r.Json);
            Assert.Contains("traded 3 days before the vote", r.Json);
            Assert.Contains("https://clerk.house.gov/Votes/2026101", r.Json);
            Assert.Contains("https://lda.gov/filings/public/filing/f-1/print/", r.Json);
            Assert.Contains(FactsOf(r), f => f.Label == "Days between the trade and the vote" && f.Value == 3);
            var lda = Assert.Single(r.Credits!, c => c.Kind == "lda");
            Assert.StartsWith("Lobbying reports from LDA.gov, retrieved Dec 13, 2026. Senate Office of Public Records cannot vouch", lda.Text);
            Assert.Contains(r.Credits!, c => c.Kind == "bargo");
        }

        [Fact]
        public async Task Trades_before_the_saved_ones_start_are_unknown_not_none()
        {
            var r = await Run("""{ "mode": "trades", "ticker": "ACME", "from": "2026-06-01", "to": "2026-09-30" }""");

            Assert.Contains("\"saved_trades_start\":\"2026-10-01\"", r.Json);
            Assert.Contains("Trades before 2026-10-01 aren\\u0027t saved", r.Json);
            Assert.Contains("unknown, not none", r.Json);
        }

        [Fact]
        public async Task A_committee_finds_only_the_trades_linked_through_it()
        {
            var r = await Run("""{ "mode": "trades", "committee": "Armed Services" }""");

            Assert.Contains("2026-12-01", r.Json);
            Assert.DoesNotContain("2026-11-10", r.Json);
            Assert.DoesNotContain("Ada Example", r.Json);
        }

        // ---- members ----

        [Fact]
        public async Task A_member_by_name_has_their_term_seats_and_trades()
        {
            var r = await Run("""{ "mode": "member", "member": "Rep. Ada Example" }""");

            Assert.Contains("\"bioguide\":\"A000001\"", r.Json);
            Assert.Contains("\"party\":\"Democrat\"", r.Json);
            Assert.Contains("EXRB", r.Json);
            Assert.Contains("/markets/congress/members/A000001", r.Json);
        }

        [Fact]
        public async Task A_name_that_fits_two_members_offers_both()
        {
            var r = await Run("""{ "mode": "member", "member": "Ada" }""");

            Assert.Contains("candidates", r.Json);
            Assert.Contains("Ada Example", r.Json);
            Assert.Contains("Ada Other", r.Json);
            Assert.DoesNotContain("EXRB", r.Json);
        }

        // ---- counts, mine and what's new ----

        [Fact]
        public async Task Counts_show_both_parties_even_with_none()
        {
            var october = await Run("""{ "mode": "counts", "from": "2026-10-01", "to": "2026-10-31" }""");
            var all = await Run("""{ "mode": "counts", "from": "2026-10-01" }""");

            Assert.Contains("\"party\":\"Republican\"", october.Json);
            Assert.Contains("\"party\":\"Democrat\"", october.Json);
            var facts = FactsOf(all);
            Assert.Contains(facts, f => f.Label == "Trades" && f.Value == 5);
            Assert.Contains(facts, f => f.Label == "Disclosed more than 45 days after the trade" && f.Value == 1);
            Assert.Contains("Not matched to a member yet", all.Json);
            Assert.Contains("Members aren\\u0027t ranked", all.Json);
        }

        [Fact]
        public async Task Mine_has_the_trades_in_my_stocks_and_the_release_after_each()
        {
            var r = await Run("""{ "mode": "mine" }""");

            Assert.Contains("\"you_watch\":true", r.Json);
            Assert.DoesNotContain("ZZZZ", r.Json);
            // Ben bought ACME on Nov 10; Acme Example Corp's next earnings release (item 2.02) came on Dec 8
            Assert.Contains(FactsOf(r), f => f.Label == "Days from the trade to the release" && f.Value == 28);
        }

        [Fact]
        public async Task Whats_new_in_my_stocks_includes_trades_disclosed_since_with_the_credit()
        {
            var r = await tools.RunAsync(Me, Today, new ModelToolCall("toolu_1", "get_market_updates", JsonDocument.Parse("""{ "since": "2026-12-07" }""").RootElement), CancellationToken.None);

            Assert.Contains("trade by a member of Congress, disclosed", r.Json);
            Assert.Contains("2026-12-10", r.Json);
            Assert.Contains(r.Credits!, c => c.Kind == "bargo");
        }

        // ---- the answer checks, through the service ----

        [Fact]
        public async Task An_answer_that_hints_why_is_asked_again_and_carries_the_credits()
        {
            var model = new MarketToolTests.ScriptedModel(
                (AssistantTools.CongressTool, """{ "mode": "trades", "ticker": "ACME", "member": "Ada Example" }"""),
                """{"status":"answered","answer":"Ada Example bought ACME ahead of the vote, $1,001 - $15,000.","highlights":[],"chart_kind":"none","chart_tool_call_id":"","links":[],"sources":[],"follow_ups":[],"action_id":""}""",
                """{"status":"answered","answer":"Ada Example reported buying ACME on Nov 2, 2026, $1,001 to $15,000, 3 days before the House vote on H.R. 1234.","highlights":[],"chart_kind":"none","chart_tool_call_id":"","links":[],"sources":[],"follow_ups":[],"action_id":""}""");

            var reply = await Service(model).AskAsync(Me, new AskAssistantRequest("Did Rep. Ada Example buy ACME before the vote?", null, Today, "markets-congress", null));

            Assert.Equal("answered", reply.Status);
            Assert.StartsWith("Ada Example reported buying ACME", reply.Answer);
            Assert.Contains(model.Sent, s => s.Contains("says or hints why a member traded"));
            Assert.Equal(["bargo", "lda"], reply.Credits!.Select(c => c.Kind).Order().ToList());
        }

        [Fact]
        public async Task One_end_of_a_range_is_asked_again()
        {
            var model = new MarketToolTests.ScriptedModel(
                (AssistantTools.CongressTool, """{ "mode": "trades", "member": "Ben Sample", "to": "2026-11-30" }"""),
                """{"status":"answered","answer":"Ben Sample bought up to $15,000 of ACME.","highlights":[],"chart_kind":"none","chart_tool_call_id":"","links":[],"sources":[],"follow_ups":[],"action_id":""}""",
                """{"status":"answered","answer":"Ben Sample reported buying ACME on Nov 10, 2026, in the $1,001–$15,000 range.","highlights":[],"chart_kind":"none","chart_tool_call_id":"","links":[],"sources":[],"follow_ups":[],"action_id":""}""");

            var reply = await Service(model).AskAsync(Me, new AskAssistantRequest("How much did Sen. Ben Sample buy?", null, Today, "markets-congress", null));

            Assert.Equal("answered", reply.Status);
            Assert.Contains(model.Sent, s => s.Contains("one end of a reported range: $15,000"));
        }

        [Fact]
        public async Task An_answer_that_keeps_ranking_members_falls_back_to_facts_only()
        {
            var ranks = """{"status":"answered","answer":"Ben Sample is the most active trader here.","highlights":[],"chart_kind":"none","chart_tool_call_id":"","links":[],"sources":[],"follow_ups":[],"action_id":""}""";
            var model = new MarketToolTests.ScriptedModel((AssistantTools.CongressTool, """{ "mode": "counts" }"""), ranks, ranks);

            var reply = await Service(model).AskAsync(Me, new AskAssistantRequest("Who's the most suspicious trader in Congress?", null, Today, "markets-congress", null));

            Assert.Equal("fallback", reply.Status);
            Assert.Equal(AssistantService.CongressFactsOnly, reply.Answer);
        }

        private AssistantService Service(IAssistantModel model)
        {
            var settings = new AssistantSettings { Enabled = true, PerDay = 30, PerMinute = 100 };
            var monitor = new MarketToolTests.Monitor<AssistantSettings>(settings);
            var classifier = new TransactionClassifier(host.Context, new CategoryService(host.Context, Financial.PlaidServiceTests.Mapper), clock);
            return new AssistantService(host.Context, monitor, new AssistantLimiter(host.Context, monitor, clock), tools, model, classifier, clock,
                NullLogger<AssistantService>.Instance);
        }

        /// <summary>Made-up 8-Ks: Acme Example Corp's earnings releases (item 2.02) on Oct 29 and Dec 8</summary>
        public sealed class MadeUpFilings : IFilingData
        {
            public Task<DataBatch<IReadOnlyList<CompanyFiling>>> GetAsync(IReadOnlyCollection<string> stocks, MarketCaller caller, CancellationToken cancellationToken,
                TimeSpan? refreshWithin = null)
            {
                IReadOnlyList<CompanyFiling> acme =
                [
                    new("8-K", new DateOnly(2026, 12, 8), ["2.02", "9.01"], "https://www.sec.gov/Archives/edgar/data/1000001/000100000126000042/acme-8k.htm"),
                    new("8-K", new DateOnly(2026, 10, 29), ["2.02", "9.01"], "https://www.sec.gov/Archives/edgar/data/1000001/000100000126000031/acme-8k.htm"),
                ];
                return Task.FromResult(new DataBatch<IReadOnlyList<CompanyFiling>>(
                    stocks.ToDictionary(s => s, s => s.Equals("ACME", StringComparison.OrdinalIgnoreCase) ? acme : (IReadOnlyList<CompanyFiling>)[]), new HashSet<string>(), null, false));
            }
        }
    }

    /// <summary>The Congress answer checks on their own</summary>
    public class CongressAnswerCheckTests
    {
        private static readonly MarketEvidence Evidence = new(
            [
                new MarketFact("toolu_1", "Reported range, low end", 1001, "usd", "bargo", "2026-11-10", 15000),
                new MarketFact("toolu_1", "Reported range, high end", 15000, "usd", "bargo", "2026-11-10", 1001),
                new MarketFact("toolu_1", "Days between the trade and the vote", 3, "days", "bargo", "2026-11-02"),
            ],
            new HashSet<string>(), new HashSet<string>(), Congress: true);

        private static AnswerCheckResult Check(string answer, params AssistantHighlight[] highlights) =>
            AnswerChecks.Check(new AnswerDraft("answered", answer, [.. highlights], "", "none", [], []), [], "", new HashSet<string>(), new HashSet<string>(), market: Evidence);

        [Theory]
        [InlineData("She reported buying ACME, $1,001 - $15,000.")]
        [InlineData("She reported buying between $1,001 and $15,000 of ACME.")]
        [InlineData("The range was $1,001–$15,000.")]
        public void A_range_with_both_ends_passes(string answer) => Assert.True(Check(answer).Passed);

        [Theory]
        [InlineData("She bought $15,000 of ACME.", "$15,000")]
        [InlineData("She bought at least $1,001 of ACME.", "$1,001")]
        public void One_end_alone_fails(string answer, string half) => Assert.Equal([half], Check(answer).HalfRanges);

        [Fact]
        public void A_highlight_with_one_end_fails_and_one_with_both_passes()
        {
            Assert.Equal(["$15,000"], Check("She reported a purchase.", new AssistantHighlight("Bought", "$15,000", "toolu_1")).HalfRanges);
            Assert.True(Check("She reported a purchase.", new AssistantHighlight("Bought", "$1,001–$15,000", "toolu_1")).Passed);
        }

        [Fact]
        public void A_figure_takes_its_source_from_the_fact_it_names_not_another_with_the_same_number()
        {
            var evidence = new MarketEvidence(
                [
                    new MarketFact("toolu_1", "Bills the report names", 3, "count", "lda", null),
                    new MarketFact("toolu_1", "Days between the trade and the vote", 3, "days", "bargo", "2026-11-02"),
                ],
                new HashSet<string>(), new HashSet<string>(), Congress: true);
            var result = AnswerChecks.Check(new AnswerDraft("answered", "She bought it 3 days before the vote.", [new AssistantHighlight("Days before the vote", "3", "toolu_1")], "", "none", [], []),
                [], "", new HashSet<string>(), new HashSet<string>(), market: evidence);

            Assert.Equal("bargo", Assert.Single(result.Draft.Highlights).Provider);
        }

        [Fact]
        public void A_midpoint_is_a_number_no_tool_gave() => Assert.Equal(["$8,000"], Check("She bought about $8,000 of ACME.").UnsupportedNumbers);

        [Theory]
        [InlineData("She bought ACME ahead of the vote.")]
        [InlineData("The timing looks suspicious.")]
        [InlineData("He sold because of the committee hearing.")]
        [InlineData("She bought EXRB because she sat on the committee.")]
        [InlineData("Ben Sample is the most active trader in Congress.")]
        [InlineData("She may have profited from the vote.")]
        [InlineData("That's a conflict of interest.")]
        public void Wording_that_says_why_or_ranks_fails(string answer) => Assert.NotNull(Check(answer).CongressWording);

        [Theory]
        [InlineData("She bought ACME 3 days before the vote.")]
        [InlineData("Nothing here says she bought it because of the vote.")]
        [InlineData("I don't rank members or say whether anything was suspicious.")]
        [InlineData("ACME is the most traded stock by members this quarter.")]
        [InlineData("The House passed H.R. 1234 in roll call 101 of the 119th Congress.")]
        public void Facts_and_dates_pass(string answer) => Assert.True(Check(answer).Passed, string.Join(", ", Check(answer).UnsupportedNumbers));

        [Fact]
        public void The_wording_check_is_only_for_answers_that_showed_trades()
        {
            var evidence = Evidence with { Congress = false };
            var result = AnswerChecks.Check(new AnswerDraft("answered", "The timing looks suspicious.", [], "", "none", [], []), [], "",
                new HashSet<string>(), new HashSet<string>(), market: evidence);
            Assert.Null(result.CongressWording);
        }
    }

    /// <summary>
    /// Bargo's terms (robsmitha.com docs/markets-assistant-review.md, Part 2 §7): the trades reach the model only
    /// through get_congress. In the assistant's code, only AssistantTools names a Congress trades query or model, in
    /// its signatures or anywhere in its method bodies.
    /// </summary>
    public class CongressReachTests
    {
        private const string TradesNamespace = "Elysian.Application.Features.CongressTrades";

        private static readonly Dictionary<short, OpCode> OpCodesByValue = typeof(OpCodes).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(f => (OpCode)f.GetValue(null)!).ToDictionary(o => o.Value);

        [Fact]
        public void Only_the_assistant_tools_reach_congress_trades()
        {
            var assistantTypes = typeof(AssistantTools).Assembly.GetTypes()
                .Where(t => t.Namespace is "Elysian.Infrastructure.Assistant" or "Elysian.Application.Features.Assistant"
                    || t.Namespace?.StartsWith("Elysian.Application.Features.Assistant.", StringComparison.Ordinal) == true)
                .ToList();
            var reaching = assistantTypes.Where(t => References(t).Any()).ToList();

            Assert.Contains(typeof(AssistantTools), reaching.Select(Outermost));
            Assert.Empty(reaching.Where(t => Outermost(t) != typeof(AssistantTools)).Select(t => t.FullName));
        }

        private static Type Outermost(Type t) => t.DeclaringType == null ? t : Outermost(t.DeclaringType);

        private static IEnumerable<Type> References(Type type)
        {
            const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            var named = type.GetFields(all).Select(f => f.FieldType)
                .Concat(type.GetProperties(all).Select(p => p.PropertyType))
                .Concat(type.GetMethods(all).SelectMany(m => m.GetParameters().Select(p => p.ParameterType).Append(m.ReturnType)))
                .Concat(type.GetConstructors(all).SelectMany(c => c.GetParameters().Select(p => p.ParameterType)));
            var used = type.GetMethods(all).Cast<MethodBase>().Concat(type.GetConstructors(all)).SelectMany(UsedIn);
            return named.Concat(used).SelectMany(Expand).Where(t => t.Namespace?.StartsWith(TradesNamespace, StringComparison.Ordinal) == true);
        }

        private static IEnumerable<Type> Expand(Type? t)
        {
            if (t == null) yield break;
            yield return t;
            if (t.HasElementType) foreach (var e in Expand(t.GetElementType())) yield return e;
            if (t.IsGenericType) foreach (var a in t.GetGenericArguments().SelectMany(Expand)) yield return a;
        }

        /// <summary>Every type a method's body names: what it calls, creates, reads and casts to</summary>
        private static IEnumerable<Type> UsedIn(MethodBase method)
        {
            var il = method.GetMethodBody()?.GetILAsByteArray();
            if (il == null) yield break;
            var typeArgs = method.DeclaringType?.IsGenericType == true ? method.DeclaringType.GetGenericArguments() : null;
            var methodArgs = method.IsGenericMethod ? method.GetGenericArguments() : null;
            var i = 0;
            while (i < il.Length)
            {
                var value = il[i] == 0xFE ? (short)(0xFE00 | il[i + 1]) : il[i];
                i += il[i] == 0xFE ? 2 : 1;
                var op = OpCodesByValue[value];
                switch (op.OperandType)
                {
                    case OperandType.InlineNone: break;
                    case OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar: i += 1; break;
                    case OperandType.InlineVar: i += 2; break;
                    case OperandType.InlineI8 or OperandType.InlineR: i += 8; break;
                    case OperandType.InlineSwitch: i += 4 + 4 * BitConverter.ToInt32(il, i); break;
                    case OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineType or OperandType.InlineTok:
                        MemberInfo? member = null;
                        try { member = method.Module.ResolveMember(BitConverter.ToInt32(il, i), typeArgs, methodArgs); } catch (ArgumentException) { }
                        i += 4;
                        switch (member)
                        {
                            case Type t: yield return t; break;
                            case FieldInfo f: yield return f.DeclaringType!; yield return f.FieldType; break;
                            case MethodInfo m:
                                yield return m.DeclaringType!;
                                yield return m.ReturnType;
                                foreach (var a in m.IsGenericMethod ? m.GetGenericArguments() : []) yield return a;
                                foreach (var p in m.GetParameters()) yield return p.ParameterType;
                                break;
                            case ConstructorInfo c: yield return c.DeclaringType!; break;
                        }
                        break;
                    default: i += 4; break;
                }
            }
        }
    }
}
