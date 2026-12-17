using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Assistant;
using Elysian.Application.Features.Assistant.Commands;
using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Investments.Models;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Assistant;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Assistant;
using Elysian.Tests.Investments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Elysian.Tests.Briefings.BriefingKit;

namespace Elysian.Tests.Briefings
{
    /// <summary>
    /// Asking about a briefing (robsmitha.com docs/market-briefings-review.md, Phase 2), with made-up stocks and people:
    /// Tuesday's digest has Acme Tools falling, a director buying Cedarwood Labs, and inflation.
    /// </summary>
    public static class BriefingAskKit
    {
        public const string Person = "person-1";

        /// <summary>Wednesday, 10 AM in New York: the day after the digest</summary>
        public static readonly DateTimeOffset WednesdayMorning = new(2027, 1, 13, 15, 0, 0, TimeSpan.Zero);
        public static readonly DateOnly Wednesday = new(2027, 1, 13);

        public static BriefingContent Content() => new()
        {
            Kind = BriefingKinds.Digest,
            Date = Tuesday,
            CoversFrom = new DateTimeOffset(2027, 1, 11, 12, 30, 0, TimeSpan.Zero),
            CoversTo = TuesdayDue,
            BuiltAt = TuesdayDue,
            PricesFrom = Monday,
            PricesLine = "Prices are Monday's close.",
            Items =
            [
                new BriefingItemModel
                {
                    Number = 1, Tier = 2, Symbol = "ACMT", Name = "Acme Tools Inc.", Heading = "Acme Tools, ACMT", Relation = "you hold it, 30% of your portfolio", Owned = true,
                    Lines = [new("move:ACMT:2027-01-11", "h1", BriefingEventKinds.BigMove, Monday, "Acme Tools closed down 4.2% on Monday, at $50.00.", null, "Finnhub, Monday's close.")],
                    Links = [new("Acme Tools on Markets", "/markets/stocks/ACMT")],
                    Then = new StockThenModel(50m, Monday, -4.2m, 100m, 5_000m, 30m),
                },
                new BriefingItemModel
                {
                    Number = 2, Tier = 2, Symbol = "CDRW", Name = "Cedarwood Labs", Heading = "Cedarwood Labs, CDRW", Relation = "on your watch list",
                    Lines = [new("insider:CDRW:Avery Sample:2027-01-08:P", "h2", BriefingEventKinds.InsiderBuy, Friday, "A director bought 2,000 shares at $11.50 on Jan 8.", null, "Form 4, filed Jan 11. SEC EDGAR.")],
                    Then = new StockThenModel(12m, Monday, 6.1m, null, null, null),
                },
                new BriefingItemModel
                {
                    Number = 3, Tier = 2, Topic = BriefingTopics.Economy, Heading = "Economy",
                    Lines = [new("econ:cpi:2026-12", "h3", BriefingEventKinds.EconomyOut, Monday, "Inflation (CPI) was 2.7% for December, up from 2.6%.", null, "BLS via FRED, Jan 11.")],
                },
            ],
            EmailCount = 3,
            FredNotice = true,
        };

        public static Briefing Seed(TestHost host, string userId, string publicId, string period = "2027-01-12")
        {
            var content = Content();
            var row = new Briefing
            {
                PublicId = publicId,
                UserId = userId,
                Kind = content.Kind,
                Period = period,
                State = BriefingStates.Sent,
                CreatedAt = TuesdayDue,
                DueAt = TuesdayDue,
                SendBy = TuesdayDue.AddHours(2),
                BuiltAt = TuesdayDue,
                DeliveredAt = TuesdayDue.AddMinutes(1),
                CoversFrom = content.CoversFrom,
                CoversTo = content.CoversTo,
                Content = BriefingBuilder.Serialize(content),
                ItemCount = content.Items.Count,
                EmailItemCount = content.EmailCount,
            };
            host.Context.Briefings.Add(row);
            host.Context.SaveChanges();
            return row;
        }

        /// <summary>Wednesday morning: Acme Tools is at $47.10 now</summary>
        public static InvestmentsModel Now() => new()
        {
            Market = Open(Wednesday),
            PricesAsOf = new DateTimeOffset(2027, 1, 13, 14, 55, 0, TimeSpan.Zero),
            Holdings = [Held("ACMT", "Acme Tools Inc.", 100, 47.10m, 29m, -1.5m), Held("BRCH", "Birch Foods Co.", 200, 20m, 20m, 0.5m)],
            Watch = [Watched("CDRW", "Cedarwood Labs", 12.40m, 1.2m)],
        };

        public static string Answer(string answer, string highlights = "[]", string links = "[]") =>
            $$"""{ "status": "answered", "answer": {{JsonSerializer.Serialize(answer)}}, "highlights": {{highlights}}, "chart_kind": "none", "chart_tool_call_id": "", "links": {{links}}, "sources": [], "follow_ups": [], "action_id": "" }""";
    }

    // ---- Marks, mutes and the page

    public sealed class BriefingMarkTests : IDisposable
    {
        private const string Person = BriefingAskKit.Person;
        private readonly BriefingClock clock = new(BriefingAskKit.WednesdayMorning);
        private readonly TestHost host;
        private readonly QuerySender sender = new();
        private readonly string id = BriefingTokens.NewPublicId();

        public BriefingMarkTests()
        {
            host = new TestHost(TestHost.Principal(Person, "pat"), clock: clock);
            var user = TestHost.User(1, Person, "pat");
            user.Email = "pat@example.com";
            host.Context.Users.Add(user);
            var other = TestHost.User(2, "person-2", "sam");
            other.Email = "sam@example.com";
            host.Context.Users.Add(other);
            host.Context.SaveChanges();
            BriefingAskKit.Seed(host, Person, id);
            sender.Answer<GetInvestmentsQuery, InvestmentsModel>(_ => BriefingAskKit.Now());
        }

        public void Dispose() => host.Dispose();

        private Task<List<BriefingMarkModel>> Mark(int item, bool? useful, string? briefing = null) =>
            new MarkBriefingItemCommandHandler(host.Context, host.ClaimsPrincipalAccessor, clock).Handle(new MarkBriefingItemCommand(briefing ?? id, item, useful), default);

        private BriefingPages Pages()
        {
            var builder = new BriefingBuilder(host.Context, new FixedTenantSettings<BriefingsSettings>(
                new BriefingsSettings { FromEmailAddress = "Example <briefings@example.com>", SiteUrl = "https://example.com" }));
            return new BriefingPages(host.Context, host.ClaimsPrincipalAccessor, builder, Options.Create(new BriefingsSettings { Tenants = ["test"] }), host.TenantAccessor, clock);
        }

        [Fact]
        public async Task An_item_has_one_mark_that_can_change_or_come_off()
        {
            await Mark(1, true);
            await Mark(1, false);
            Assert.Equal([new BriefingMarkModel(1, false), new BriefingMarkModel(2, true)], await Mark(2, true));

            // Kept with what the item was about, for counting later
            var acme = await host.Context.BriefingFeedback.AsNoTracking().SingleAsync(f => f.ItemNumber == 1);
            Assert.Equal((BriefingSections.Moves, "ACMT"), (acme.Section, acme.Symbol));

            Assert.Equal([new BriefingMarkModel(2, true)], await Mark(1, null));
            // Taking off a mark that isn't there is fine
            Assert.Equal([new BriefingMarkModel(2, true)], await Mark(1, null));
        }

        [Fact]
        public async Task Only_the_owner_can_mark_and_only_an_item_that_is_there()
        {
            var missing = await Assert.ThrowsAsync<NotFoundException>(() => Mark(9, true));
            Assert.Equal("That item isn't in this briefing.", missing.Message);
            await Assert.ThrowsAsync<NotFoundException>(() => Mark(1, true, "not-an-id"));

            host.ClaimsPrincipalAccessor.Principal = TestHost.Principal("person-2", "sam");
            await Assert.ThrowsAsync<NotFoundException>(() => Mark(1, true));
            Assert.Empty(host.Context.BriefingFeedback);

            Assert.False(new MarkBriefingItemCommandValidator().Validate(new MarkBriefingItemCommand(id, 0, true)).IsValid);
        }

        [Fact]
        public async Task The_past_list_counts_marks_and_the_page_has_them_with_its_starters_and_the_questions_asked_from_it()
        {
            await Mark(1, true);
            await Mark(2, false);
            await Mark(3, true);
            var briefingId = (await host.Context.Briefings.SingleAsync()).BriefingId;
            var asked = new AssistantConversation
            {
                AssistantConversationId = Guid.NewGuid(), UserId = Person, Surface = "drawer", Title = "What has changed since this briefing?",
                StartedAt = clock.Now, LastAt = clock.Now, BriefingId = briefingId,
            };
            host.Context.AssistantConversations.AddRange(asked, new AssistantConversation
            {
                AssistantConversationId = Guid.NewGuid(), UserId = Person, Surface = "drawer", Title = "How much did I spend on coffee?", StartedAt = clock.Now, LastAt = clock.Now,
            });
            await host.Context.SaveChangesAsync();

            var past = Assert.Single((await Pages().SettingsAsync(default)).Past);
            Assert.Equal((2, 1), (past.Useful, past.NotUseful));

            var page = await new GetBriefingQueryHandler(host.Context, host.ClaimsPrincipalAccessor, sender).Handle(new GetBriefingQuery(id), default);
            Assert.Equal(3, page.Marks.Count);
            Assert.Contains("What has changed since this briefing?", page.Starters);
            Assert.Equal([1, 2, 3], page.ItemStarters.Select(s => s.Item));
            Assert.All(page.ItemStarters, s => Assert.InRange(s.Questions.Count, 1, 3));
            Assert.Equal(asked.AssistantConversationId, Assert.Single(page.Questions).Id);
        }

        [Fact]
        public async Task A_mute_is_listed_and_comes_off_and_taking_off_one_thats_not_there_is_fine()
        {
            host.Context.BriefingMutes.Add(new BriefingMute { UserId = Person, Section = BriefingSections.Moves, Symbol = "ACMT", CreatedAt = clock.Now });
            await host.Context.SaveChangesAsync();
            var listed = Assert.Single((await Pages().SettingsAsync(default)).Mutes);
            Assert.Equal("ACMT's price moves and 52-week highs and lows", listed.Words);

            var handler = new UnmuteBriefingCommandHandler(host.Context, host.ClaimsPrincipalAccessor, Pages());
            Assert.Empty((await handler.Handle(new UnmuteBriefingCommand(BriefingSections.Moves, "acmt"), default)).Mutes);
            Assert.Empty((await handler.Handle(new UnmuteBriefingCommand(BriefingSections.Moves, "ACMT"), default)).Mutes);

            var validator = new UnmuteBriefingCommandValidator();
            Assert.True(validator.Validate(new UnmuteBriefingCommand(BriefingSections.Headlines, "ACMT")).IsValid);
            Assert.False(validator.Validate(new UnmuteBriefingCommand(BriefingSections.Economy, "ACMT")).IsValid);
            Assert.False(validator.Validate(new UnmuteBriefingCommand(BriefingSections.Moves, "not a symbol!")).IsValid);
        }
    }

    public class BriefingMuteRuleTests
    {
        private static BriefingRules Muting(BriefingRules rules, params string[] keys) => rules with { Muted = new HashSet<string>(keys, StringComparer.Ordinal) };

        [Fact]
        public void A_muted_section_for_a_stock_is_left_out_and_a_correction_to_what_was_told_still_comes()
        {
            var facts = Facts() with { Insiders = new() { ["ACMT"] = [Purchase("Jordan Example", Friday, 5_000, 40m, filed: Monday)] } };
            var insiders = Rules(BriefingSections.Insiders);

            Assert.Empty(BriefingEvents.Find(facts, Muting(insiders, BriefingMutes.Key(BriefingSections.Insiders, "ACMT")), Monday, NothingTold));

            var key = "insider:ACMT:Jordan Example:2027-01-08:P";
            var corrected = Assert.Single(BriefingEvents.Find(facts, Muting(insiders, BriefingMutes.Key(BriefingSections.Insiders, "ACMT")), Monday,
                Told((key, "what it said before", Monday)))).Line;
            Assert.Equal(BriefingMarks.Corrected, corrected.Mark);

            // Another stock's mute, or another section's, leaves it in
            Assert.Single(BriefingEvents.Find(facts, Muting(insiders, BriefingMutes.Key(BriefingSections.Insiders, "BRCH")), Monday, NothingTold));
            Assert.Single(BriefingEvents.Find(facts, Muting(insiders, BriefingMutes.Key(BriefingSections.Moves, "ACMT")), Monday, NothingTold));
        }

        [Fact]
        public void Muted_headlines_for_a_stock_are_left_off_its_item()
        {
            var facts = Facts(Portfolio(alerts: [new("ACMT", AlertKinds.BigMove, true, 50m, -4.2m, null, null, null)])) with
            {
                News = new NewsModel
                {
                    Items = [new NewsItemModel(1, "Acme Tools names a new chief executive", "Example Wire", new DateTimeOffset(2027, 1, 11, 18, 0, 0, TimeSpan.Zero),
                        "https://news.example.com/acme", ["ACMT"], false)],
                },
            };
            BriefingContent Compose(BriefingRules rules) => BriefingComposer.Compose(facts, BriefingEvents.Find(facts, rules, Monday, NothingTold),
                new ComposeContext(BriefingKinds.Digest, Tuesday, new DateTimeOffset(2027, 1, 11, 12, 30, 0, TimeSpan.Zero), TuesdayDue, TuesdayDue.AddMinutes(-30),
                    rules, 8, false, Monday, false))!;
            var rules = Rules(BriefingSections.Moves, BriefingSections.Headlines);

            Assert.Single(Assert.Single(Compose(rules).Items).Headlines);
            var quiet = Assert.Single(Compose(Muting(rules, BriefingMutes.Key(BriefingSections.Headlines, "ACMT"))).Items);
            Assert.Empty(quiet.Headlines);
            Assert.Single(quiet.Lines);
        }
    }

    // ---- get_briefing, and proposing a follow or a mute

    public sealed class BriefingToolTests : IDisposable
    {
        private const string Person = BriefingAskKit.Person;
        private static readonly DateOnly Wednesday = BriefingAskKit.Wednesday;
        private readonly BriefingClock clock = new(BriefingAskKit.WednesdayMorning);
        private readonly TestHost host;
        private readonly QuerySender sender = new();
        private readonly MarketToolTests.MarketModules modules = new();
        private readonly AssistantTools tools;
        private readonly string id = BriefingTokens.NewPublicId();

        public BriefingToolTests()
        {
            host = new TestHost(TestHost.Principal(Person, "pat"), clock: clock);
            BriefingAskKit.Seed(host, Person, id);
            sender.Answer<GetInvestmentsQuery, InvestmentsModel>(_ => BriefingAskKit.Now());
            sender.Handle(new GetBriefingQueryHandler(host.Context, host.ClaimsPrincipalAccessor, sender));
            sender.Answer<SearchInvestmentSymbolsQuery, SymbolSearchModel>(q => new SymbolSearchModel
            {
                Results = q.Q == "ELMW" ? [new SymbolResultModel("ELMW", "Elmwood Gears Inc.", HoldingKinds.Stock, false, false)] : [],
            });
            tools = new AssistantTools(host.Context, null!, null!, null!, null!, clock, null, null, sender, modules);
        }

        public void Dispose() => host.Dispose();

        private Task<ToolOutcome> Run(string tool, string input = "{}", AssistantTools? with = null, PlannerScope? scope = null) =>
            (with ?? tools).RunAsync(Person, Wednesday, new ModelToolCall("toolu_1", tool, JsonDocument.Parse(input).RootElement), CancellationToken.None, scope);

        private AssistantActions Actions() => new(host.Context, tools, null!, null!, null!, clock, NullLogger<AssistantActions>.Instance);

        private static List<MarketFact> FactsOf(ToolOutcome r)
        {
            using var doc = JsonDocument.Parse(r.Json);
            var facts = new List<MarketFact>();
            AnswerChecks.CollectFacts(doc.RootElement, "toolu_1", facts);
            return facts;
        }

        [Fact]
        public async Task A_briefing_is_read_only_when_the_question_came_from_the_persons_own()
        {
            Assert.Contains(await tools.DefinitionsForAsync(default), d => d.Name == AssistantTools.BriefingTool);
            var none = await Run(AssistantTools.BriefingTool);
            Assert.True(none.IsError);
            Assert.Contains("No briefing is open", none.Json);

            Assert.Null(await tools.AboutBriefingAsync(Person, "not-an-id", 1, default));
            Assert.Null(await tools.AboutBriefingAsync("person-2", id, 1, default));
            Assert.True((await Run(AssistantTools.BriefingTool)).IsError);

            var about = await tools.AboutBriefingAsync(Person, id, 2, default);
            Assert.Equal((Tuesday, 2, "Cedarwood Labs, CDRW"), (about!.Date, about.Item, about.ItemHeading));
            // An item it doesn't have: the briefing, with no item
            Assert.Null((await tools.AboutBriefingAsync(Person, id, 9, default))!.Item);

            // Without the markets module there's no briefing to read
            var off = new AssistantTools(host.Context, null!, null!, null!, null!, clock, null, null, sender, new MarketToolTests.MarketModules { On = false });
            Assert.Null(await off.AboutBriefingAsync(Person, id, 1, default));
            Assert.DoesNotContain(await off.DefinitionsForAsync(default), d => d.Name == AssistantTools.BriefingTool);
        }

        [Fact]
        public async Task Then_figures_are_the_briefings_signed_by_their_words_and_figures_now_are_not()
        {
            await tools.AboutBriefingAsync(Person, id, 1, default);
            var r = await Run(AssistantTools.BriefingTool);

            Assert.False(r.IsError, r.Json);
            var facts = FactsOf(r);
            // "closed down 4.2%" is a fall, on Monday's close, from the Jan 12 briefing
            Assert.Contains(facts, f => f.Value == -4.2m && f.Unit == "percent" && f.Provider == "finnhub" && f.Date == "2027-01-11" && f.Briefing == "2027-01-12");
            Assert.Contains(facts, f => f.Value == 50m && f.Unit == "usd" && f.Briefing == "2027-01-12");
            Assert.Contains(facts, f => f.Label == "Your shares" && f.Value == 100m && f.Provider == "bank" && f.Briefing == "2027-01-12");
            // The other items' first lines too: the insider's shares are SEC's, inflation is FRED's
            Assert.Contains(facts, f => f.Value == 2_000m && f.Unit == "shares" && f.Provider == "sec" && f.Briefing == "2027-01-12");
            Assert.Contains(facts, f => f.Value == 2.7m && f.Provider == "fred");
            // Now is now
            var now = Assert.Single(facts, f => f.Label == "Price now" && f.Value == 47.10m);
            Assert.Null(now.Briefing);

            using var doc = JsonDocument.Parse(r.Json);
            var items = doc.RootElement.GetProperty("then").GetProperty("items");
            Assert.True(items[0].TryGetProperty("lines", out _));
            Assert.True(items[1].TryGetProperty("first_line", out _));
            Assert.Contains("/markets/briefings/" + id, r.Json);
            Assert.Contains(r.Credits ?? [], c => c.Kind == "fred");
        }

        [Fact]
        public async Task An_item_it_doesnt_have_is_refused_and_with_no_item_every_item_is_in_full()
        {
            await tools.AboutBriefingAsync(Person, id, null, default);
            var wrong = await Run(AssistantTools.BriefingTool, """{ "item": 9 }""");
            Assert.True(wrong.IsError);
            Assert.Contains("has no item 9", wrong.Json);

            var all = await Run(AssistantTools.BriefingTool);
            using var doc = JsonDocument.Parse(all.Json);
            Assert.All(doc.RootElement.GetProperty("then").GetProperty("items").EnumerateArray(), i => Assert.True(i.TryGetProperty("lines", out _)));
        }

        [Fact]
        public async Task Following_a_stock_is_only_proposed_until_confirmed_and_undo_takes_it_off_again()
        {
            var r = await Run(AssistantTools.FollowTool, """{ "symbol": "elmw" }""");

            Assert.False(r.IsError, r.Json);
            Assert.Empty(host.Context.WatchListItems);
            var action = await host.Context.AssistantActions.SingleAsync();
            Assert.Equal((AssistantActionKind.Follow, "Add ELMW to your watch list"), (action.Kind, action.Summary));

            Assert.Equal("done", (await Actions().ConfirmAsync(Person, action.AssistantActionId, null)).Outcome);
            var item = await host.Context.WatchListItems.AsNoTracking().SingleAsync();
            Assert.Equal(("ELMW", "Elmwood Gears Inc.", HoldingKinds.Stock), (item.Symbol, item.Name, item.Kind));

            Assert.Equal("undone", (await Actions().UndoAsync(Person, action.AssistantActionId)).Outcome);
            Assert.Empty(host.Context.WatchListItems);
        }

        [Fact]
        public async Task A_stock_on_the_list_one_finnhub_doesnt_have_or_a_full_list_isnt_proposed_and_a_held_one_needs_no_search()
        {
            host.Context.WatchListItems.Add(new WatchListItem { UserId = Person, Symbol = "CDRW", Name = "Cedarwood Labs", Kind = HoldingKinds.Stock, AddedAt = clock.Now });
            await host.Context.SaveChangesAsync();

            Assert.Contains("already on the watch list", (await Run(AssistantTools.FollowTool, """{ "symbol": "CDRW" }""")).Json);
            Assert.Contains("doesn\\u0027t have ZZQX", (await Run(AssistantTools.FollowTool, """{ "symbol": "ZZQX" }""")).Json);
            Assert.True((await Run(AssistantTools.FollowTool, """{ "symbol": "not a symbol!" }""")).IsError);

            HoldingSeeds.Brokerage(host, Person, 1, "mine", ("ACMT", 100, 4_710, "equity"));
            sender.Sent.Clear();
            Assert.False((await Run(AssistantTools.FollowTool, """{ "symbol": "ACMT" }""")).IsError);
            Assert.DoesNotContain(typeof(SearchInvestmentSymbolsQuery), sender.Sent);

            for (var i = 0; i < WatchListItem.MaxPerPerson - 1; i++)
            {
                host.Context.WatchListItems.Add(new WatchListItem { UserId = Person, Symbol = $"W{(char)('A' + i)}", Name = "Example", Kind = HoldingKinds.Stock, AddedAt = clock.Now });
            }
            await host.Context.SaveChangesAsync();
            Assert.Contains("watch list is full", (await Run(AssistantTools.FollowTool, """{ "symbol": "ELMW" }""")).Json);
        }

        [Fact]
        public async Task Leaving_a_section_out_is_proposed_confirmed_and_undone_and_needs_briefings_set_up()
        {
            Assert.Contains("set up market briefings", (await Run(AssistantTools.MuteTool, """{ "symbol": "ACMT", "section": "moves" }""")).Json);
            host.Context.BriefingSettings.Add(BriefingPages.Defaults(Person));
            await host.Context.SaveChangesAsync();
            Assert.Contains("section must be one of", (await Run(AssistantTools.MuteTool, """{ "symbol": "ACMT", "section": "economy" }""")).Json);

            var r = await Run(AssistantTools.MuteTool, """{ "symbol": "acmt", "section": "moves" }""");

            Assert.False(r.IsError, r.Json);
            Assert.Empty(host.Context.BriefingMutes);
            var action = await host.Context.AssistantActions.SingleAsync();
            Assert.Equal((AssistantActionKind.Mute, "Leave ACMT's price moves and 52-week highs and lows out of your briefings"), (action.Kind, action.Summary));

            Assert.Equal("done", (await Actions().ConfirmAsync(Person, action.AssistantActionId, null)).Outcome);
            var mute = await host.Context.BriefingMutes.AsNoTracking().SingleAsync();
            Assert.Equal((BriefingSections.Moves, "ACMT"), (mute.Section, mute.Symbol));
            Assert.Contains("already leave out", (await Run(AssistantTools.MuteTool, """{ "symbol": "ACMT", "section": "moves" }""")).Json);

            Assert.Equal("undone", (await Actions().UndoAsync(Person, action.AssistantActionId)).Outcome);
            Assert.Empty(host.Context.BriefingMutes);
        }

        [Fact]
        public async Task The_planner_and_a_site_without_markets_can_propose_neither()
        {
            var planner = await Run(AssistantTools.FollowTool, """{ "symbol": "ELMW" }""", scope: new PlannerScope(Guid.NewGuid(), []));
            Assert.True(planner.IsError);

            var off = new AssistantTools(host.Context, null!, null!, null!, null!, clock, null, null, sender, new MarketToolTests.MarketModules { On = false });
            var r = await Run(AssistantTools.MuteTool, """{ "symbol": "ACMT", "section": "moves" }""", off);
            Assert.True(r.IsError);
            Assert.Contains("no tool called propose_mute", r.Json);
            Assert.DoesNotContain(await off.DefinitionsForAsync(default), d => d.Name == AssistantTools.FollowTool);
            Assert.Empty(host.Context.AssistantActions);
        }

        [Fact]
        public void The_drawer_sends_only_a_briefings_id_and_an_items_number()
        {
            var validator = new AskAssistantCommandValidator();
            Assert.True(validator.Validate(new AskAssistantCommand("What changed?", null, null, "markets-briefing", null, Briefing: id, Item: 2)).IsValid);
            Assert.False(validator.Validate(new AskAssistantCommand("What changed?", null, null, "markets-briefing", null, Briefing: "../briefings/2", Item: 2)).IsValid);
            Assert.False(validator.Validate(new AskAssistantCommand("What changed?", null, null, "markets-briefing", null, Briefing: id, Item: 0)).IsValid);
        }
    }

    // ---- The then-and-now check, and a whole question from a briefing

    public class ThenAndNowCheckTests
    {
        private static readonly HashSet<string> None = [];

        private static MarketFact Then(decimal value, string unit) => new("toolu_1", "x", value, unit, "finnhub", "2027-01-11", Briefing: "2027-01-12");
        private static MarketFact Now(decimal value, string unit) => new("toolu_2", "x", value, unit, "finnhub", "2027-01-13");

        private static AnswerCheckResult Check(string answer, params MarketFact[] facts) =>
            AnswerChecks.Check(new AnswerDraft("answered", answer, [], "", "none", [], []), [], "q", None, None, null,
                new MarketEvidence(facts, new HashSet<string>(), new HashSet<string>()));

        [Fact]
        public void A_briefing_figure_said_as_if_current_is_refused_and_one_said_with_when_it_was_is_fine()
        {
            var fell = Then(-4.2m, "percent");

            var r = Check("Acme Tools fell 4.2%.", fell);
            Assert.Equal(["4.2%"], r.StaleFigures);
            Assert.False(r.Passed);

            Assert.True(Check("In your Jan 12 briefing, Acme Tools had fallen 4.2%.", fell).Passed);
            Assert.True(Check("Acme Tools fell 4.2% on Monday.", fell).Passed);
            Assert.True(Check("Your briefing said Acme Tools fell 4.2%.", fell).Passed);
            // A figure a newer result also gave isn't only the briefing's
            Assert.True(Check("Acme Tools fell 4.2%.", fell, Now(-4.2m, "percent")).Passed);
            // A figure from now needs no date
            Assert.True(Check("Acme Tools is at $47.10.", fell, Now(47.10m, "usd")).Passed);
            // Without a briefing, nothing changes
            Assert.True(Check("Acme Tools fell 4.2%.", Now(-4.2m, "percent")).Passed);
        }

        [Fact]
        public void A_highlight_from_a_briefing_says_which_briefing()
        {
            var draft = new AnswerDraft("answered", "In your Jan 12 briefing, Acme Tools had closed down 4.2%.",
                [new AssistantHighlight("Acme Tools, Monday", "-4.2%") { CallId = "toolu_1" }], "", "none", [], []);

            var r = AnswerChecks.Check(draft, [], "q", None, None, null, new MarketEvidence([Then(-4.2m, "percent")], new HashSet<string>(), new HashSet<string>()));

            var h = Assert.Single(r.Draft.Highlights);
            Assert.Equal(("2027-01-12", "2027-01-11", "finnhub"), (h.Briefing, h.AsOf, h.Provider));
        }

        [Fact]
        public void A_refused_number_is_named_by_its_kind_never_its_value()
        {
            Assert.Equal("money", AnswerChecks.KindOfNumber("$1,234.56"));
            Assert.Equal("money-scaled", AnswerChecks.KindOfNumber("$2.1 billion"));
            Assert.Equal("percent", AnswerChecks.KindOfNumber("4.2%"));
            Assert.Equal("scaled", AnswerChecks.KindOfNumber("12.4 million"));
            Assert.Equal("decimal", AnswerChecks.KindOfNumber("3.5"));
            Assert.Equal("whole", AnswerChecks.KindOfNumber("1,200"));
        }
    }

    public sealed class BriefingAskServiceTests : IDisposable
    {
        private const string Person = BriefingAskKit.Person;
        private readonly BriefingClock clock = new(BriefingAskKit.WednesdayMorning);
        private readonly TestHost host;
        private readonly QuerySender sender = new();
        private readonly AssistantTools tools;
        private readonly string id = BriefingTokens.NewPublicId();

        public BriefingAskServiceTests()
        {
            host = new TestHost(TestHost.Principal(Person, "pat"), clock: clock);
            BriefingAskKit.Seed(host, Person, id);
            sender.Answer<GetInvestmentsQuery, InvestmentsModel>(_ => BriefingAskKit.Now());
            sender.Handle(new GetBriefingQueryHandler(host.Context, host.ClaimsPrincipalAccessor, sender));
            tools = new AssistantTools(host.Context, null!, null!, null!, null!, clock, null, null, sender, new MarketToolTests.MarketModules());
        }

        public void Dispose() => host.Dispose();

        private AssistantService Service(IAssistantModel model, LineLogger? log = null)
        {
            var settings = new AssistantSettings { Enabled = true, PerDay = 30, PerMinute = 100 };
            var monitor = new MarketToolTests.Monitor<AssistantSettings>(settings);
            var classifier = new TransactionClassifier(host.Context, new CategoryService(host.Context, Financial.PlaidServiceTests.Mapper), clock);
            ILogger<AssistantService> logger = log == null ? NullLogger<AssistantService>.Instance : new Logger<AssistantService>(new LoggerFactory([log]));
            return new AssistantService(host.Context, monitor, new AssistantLimiter(host.Context, monitor, clock), tools, model, classifier, clock, logger,
                history: new AssistantHistory(host.Context, clock));
        }

        private AskAssistantRequest Ask(string question, int? item = 1) =>
            new(question, null, BriefingAskKit.Wednesday, "markets-briefing", null, Briefing: id, BriefingItem: item);

        [Fact]
        public async Task A_question_from_a_briefing_says_so_reads_it_and_is_listed_on_its_page()
        {
            await new AssistantHistory(host.Context, clock).SetKeepAsync(Person, true);
            var model = new MarketToolTests.ScriptedModel(
                (AssistantTools.BriefingTool, "{}"),
                BriefingAskKit.Answer("In your Jan 12 briefing, Acme Tools had closed down **4.2%** at $50.00. It's at $47.10 now.",
                    """[ { "label": "In the briefing", "value": "-4.2%", "call_id": "CALL" } ]""",
                    $$"""[ { "label": "Your briefing", "to": "/markets/briefings/{{id}}" } ]"""));

            var reply = await Service(model).AskAsync(Person, Ask("What has changed since?"));

            Assert.Equal("answered", reply.Status);
            Assert.Contains("Asked from the person's market briefing of Tuesday, Jan 12, 2027, about item 1 (Acme Tools, ACMT). Call get_briefing first.", model.Sent[0]);
            Assert.Equal("2027-01-12", Assert.Single(reply.Highlights).Briefing);
            Assert.Contains(reply.Links, l => l.To == "/markets/briefings/" + id);
            var kept = await host.Context.AssistantConversations.AsNoTracking().SingleAsync();
            Assert.Equal((await host.Context.Briefings.SingleAsync()).BriefingId, kept.BriefingId);

            // Someone else's id: answered as if from no briefing
            var other = new MarketToolTests.ScriptedModel(BriefingAskKit.Answer("Fine."));
            await Service(other).AskAsync(Person, Ask("What has changed since?") with { Briefing = BriefingTokens.NewPublicId() });
            Assert.DoesNotContain("market briefing", other.Sent[0]);
        }

        [Fact]
        public async Task A_briefing_figure_said_as_current_is_sent_back_once_and_the_log_has_the_checks_name_only()
        {
            var log = new LineLogger();
            var model = new MarketToolTests.ScriptedModel(
                (AssistantTools.BriefingTool, "{}"),
                BriefingAskKit.Answer("Acme Tools fell 4.2%."),
                BriefingAskKit.Answer("Acme Tools fell 4.2% on Monday, as your Jan 12 briefing said."));

            var reply = await Service(model, log).AskAsync(Person, Ask("Why did it fall?"));

            Assert.Equal("Acme Tools fell 4.2% on Monday, as your Jan 12 briefing said.", reply.Answer);
            Assert.Contains(model.Sent, m => m.Contains("these figures are the briefing's"));
            var line = Assert.Single(log.Lines, l => l.Contains("retryFor="));
            Assert.Contains("retryFor=thenAndNow", line);
            Assert.Contains("briefing=True", line);
            Assert.DoesNotContain("4.2", line);
            Assert.DoesNotContain(id, line);
        }

        [Fact]
        public async Task A_refused_number_is_logged_by_its_kind_never_its_value()
        {
            var log = new LineLogger();
            var model = new MarketToolTests.ScriptedModel(
                (AssistantTools.BriefingTool, "{}"),
                BriefingAskKit.Answer("Your Jan 12 briefing had Acme Tools at $999.99."),
                BriefingAskKit.Answer("Your Jan 12 briefing had Acme Tools at $50.00."));

            var reply = await Service(model, log).AskAsync(Person, Ask("What was the price?"));

            Assert.Equal("Your Jan 12 briefing had Acme Tools at $50.00.", reply.Answer);
            var line = Assert.Single(log.Lines, l => l.Contains("retryFor="));
            Assert.Contains("refused=money", line);
            Assert.DoesNotContain("999", line);
        }
    }
}
