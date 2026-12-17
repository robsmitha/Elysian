using Elysian.Application.Exceptions;
using Elysian.Application.Features.CongressTrades.Commands;
using Elysian.Application.Features.CongressTrades.Models;
using Elysian.Application.Features.CongressTrades.Queries;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.CongressTrades
{
    /// <summary>
    /// The trades table a page at a time and the "Needs your choice" tabs (robsmitha.com docs/congress-trades-plan.md,
    /// "The page, easier to read"): paging by trade with a total, the search, the filters, what the review says about
    /// each choice, marking several names at once, and taking a choice back. Made-up members, companies and trades.
    /// </summary>
    public sealed class CongressTradesListTests : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 15, 15, 40, 0, TimeSpan.Zero);
        private const string Ada = "Z000001";
        private const string Bo = "Z000002";

        private readonly TestHost host = new();
        private readonly PlatformContext platform;
        private readonly Clock clock = new(Now);
        private readonly IOptions<CongressTradesSettings> licensed = Options.Create(new CongressTradesSettings { Tenants = [TestHost.Tenant.Identifier!] });

        public CongressTradesListTests()
        {
            platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(host.DatabaseName).Options);
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        private Task<TradeListModel> ListAsync(GetCongressTradesQuery query) =>
            new GetCongressTradesQueryHandler(host.Context, host.ClaimsPrincipalAccessor, licensed, host.TenantAccessor).Handle(query, default);

        private Task<TradeListModel> RowsAsync(int page = 1, int size = 10, string? search = null, bool linked = false, string? slug = null, DateOnly? on = null) =>
            ListAsync(new GetCongressTradesQuery(null, null, page, Search: search, Linked: linked, Slug: slug, DisclosedOn: on, PageSize: size));

        private Task<CongressReviewModel> ReviewAsync() =>
            new GetCongressTradesReviewQueryHandler(host.Context, host.ClaimsPrincipalAccessor, licensed, host.TenantAccessor).Handle(new GetCongressTradesReviewQuery(), default);

        private CongressTrade Trade(string slug, string ticker, string asset, string traded, string disclosed, string? related = null)
        {
            var ada = slug == "ada-example";
            var trade = new CongressTrade
            {
                Fingerprint = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"), MemberSlug = slug, MemberName = ada ? "Ada Example" : "Bo Sample",
                Chamber = ada ? "house" : "senate", State = "ZZ", District = ada ? 1 : null, Ticker = ticker, Asset = asset, Type = "purchase",
                AmountRange = "$1,001 - $15,000", TransactionDate = DateOnly.Parse(traded), DisclosureDate = DateOnly.Parse(disclosed),
                Bioguide = ada ? Ada : Bo, RelatedState = related, RelatedAt = Now, FirstSeenAt = Now, LastSeenAt = Now,
            };
            host.Context.CongressTrades.Add(trade);
            return trade;
        }

        /// <summary>Ada's filing of Nov 20 (two trades) and of Nov 10 (one); Bo's of Nov 15 (two)</summary>
        private async Task SeedTradesAsync()
        {
            Trade("ada-example", "EXMP", "Example Widgets Inc", "2026-11-02", "2026-11-20");
            Trade("ada-example", "SMPL", "Sample Foods Corp", "2026-11-05", "2026-11-20", RelatedModel.HasLinks);
            Trade("ada-example", "EXMP", "Example Widgets Inc", "2026-10-28", "2026-11-10");
            Trade("bo-sample", "TEST", "Testing Tools Co", "2026-10-30", "2026-11-15", RelatedModel.NothingFound);
            Trade("bo-sample", "EXMP", "Example Widgets Inc", "2026-10-29", "2026-11-15");
            await host.Context.SaveChangesAsync();
        }

        private async Task SeedMembersAsync()
        {
            platform.CongressMembers.AddRange(
                new CongressMember { Bioguide = Ada, FirstName = "Ada", LastName = "Example", OfficialName = "Ada Example", Current = true,
                    Terms = [new CongressMemberTerm { Bioguide = Ada, Chamber = "house", State = "ZZ", District = 1, Party = "Independent", Start = new(2025, 1, 3), End = new(2027, 1, 3) }] },
                new CongressMember { Bioguide = Bo, FirstName = "Bo", LastName = "Sample", OfficialName = "Bo Sample", Current = false,
                    Terms = [new CongressMemberTerm { Bioguide = Bo, Chamber = "house", State = "ZZ", District = 2, Party = "Independent", Start = new(2019, 1, 3), End = new(2023, 1, 3) },
                        new CongressMemberTerm { Bioguide = Bo, Chamber = "senate", State = "ZZ", Party = "Independent", Start = new(2023, 1, 3), End = new(2026, 11, 30) }] });
            await platform.SaveChangesAsync();
        }

        private LobbyingClientMatch Client(string ticker, string company, string name, string status = LobbyingClientMatch.Suggested) =>
            new() { Ticker = ticker, Company = company, ClientKey = Application.Features.CongressTrades.LobbyingNames.Key(name), ClientName = name, Records = 2,
                Status = status, DecidedAt = status == LobbyingClientMatch.Suggested ? null : Now.AddDays(-3), UpdatedAt = Now };

        [Fact]
        public async Task Trades_come_a_page_at_a_time_one_row_each_newest_disclosure_first_with_the_total()
        {
            await SeedTradesAsync();

            var first = await RowsAsync(size: 2);
            Assert.Equal((5, (int?)2, true), (first.Total!.Value, first.PageSize, first.More));
            Assert.Empty(first.Groups);
            Assert.Equal([("ada-example", "SMPL"), ("ada-example", "EXMP")], first.Rows.Select(r => (r.Member.Slug, r.Trade.Ticker)));
            Assert.All(first.Rows, r => Assert.Equal(2, r.FilingTrades));

            var second = await RowsAsync(page: 2, size: 2);
            Assert.Equal(["bo-sample", "bo-sample"], second.Rows.Select(r => r.Member.Slug));

            var last = await RowsAsync(page: 3, size: 2);
            var row = Assert.Single(last.Rows);
            Assert.Equal((new DateOnly(2026, 11, 10), 1, false), (row.Trade.DisclosureDate, row.FilingTrades, last.More));

            var past = await RowsAsync(page: 4, size: 2);
            Assert.Equal((5, 0), (past.Total!.Value, past.Rows.Count));
        }

        [Fact]
        public async Task Without_a_page_size_the_list_is_members_disclosure_days_as_before()
        {
            await SeedTradesAsync();

            var list = await ListAsync(new GetCongressTradesQuery(null, null));

            Assert.Equal(3, list.Groups.Count);
            Assert.Empty(list.Rows);
            Assert.Null(list.Total);
        }

        [Fact]
        public async Task A_search_finds_a_member_by_name_a_stock_by_ticker_or_a_company_by_name()
        {
            await SeedTradesAsync();

            Assert.Equal(2, (await RowsAsync(search: "Bo Sample")).Total);
            Assert.Equal(3, (await RowsAsync(search: "sample")).Total);
            Assert.Equal(3, (await RowsAsync(search: "Rep. Ada")).Total);
            Assert.Equal(3, (await RowsAsync(search: "exmp")).Total);
            Assert.Equal(3, (await RowsAsync(search: "widgets")).Total);
            Assert.Equal(1, (await RowsAsync(search: "testing tools")).Total);
            Assert.Equal(0, (await RowsAsync(search: "nobody here")).Total);
        }

        [Fact]
        public async Task Only_trades_with_links_and_one_filing_narrow_the_list()
        {
            await SeedTradesAsync();

            var linked = await RowsAsync(linked: true);
            Assert.Equal("SMPL", Assert.Single(linked.Rows).Trade.Ticker);

            var filing = await RowsAsync(slug: "ada-example", on: new DateOnly(2026, 11, 20));
            Assert.Equal(["SMPL", "EXMP"], filing.Rows.Select(r => r.Trade.Ticker));
        }

        [Theory]
        [InlineData(0, false)]
        [InlineData(10, true)]
        [InlineData(100, true)]
        [InlineData(101, false)]
        public void A_page_holds_one_to_a_hundred_trades(int size, bool valid)
        {
            Assert.Equal(valid, new GetCongressTradesQueryValidator().Validate(new GetCongressTradesQuery(null, null, PageSize: size)).IsValid);
        }

        [Fact]
        public void A_search_is_at_most_a_hundred_characters()
        {
            Assert.False(new GetCongressTradesQueryValidator().Validate(new GetCongressTradesQuery(null, null, Search: new string('a', 101))).IsValid);
        }

        [Fact]
        public async Task The_review_puts_the_persons_stocks_first_and_says_which_names_are_exact()
        {
            await SeedTradesAsync();
            host.Context.WatchListItems.Add(new WatchListItem { UserId = host.ClaimsPrincipalAccessor.UserId!, Symbol = "SMPL", Name = "Sample Foods Corp", AddedAt = Now });
            host.Context.LobbyingClientMatches.AddRange(
                Client("EXMP", "Example Widgets Inc", "EXAMPLE WIDGETS INC."),
                Client("EXMP", "Example Widgets Inc", "EXAMPLE WIDGETS SERVICES"),
                Client("SMPL", "Sample Foods Corp", "SAMPLE FOODS"),
                Client("TEST", "Testing Tools Co", "TESTING TOOLS CO", LobbyingClientMatch.Approved));
            await host.Context.SaveChangesAsync();

            var review = await ReviewAsync();

            // Waiting first; among them the watched stock, then the most traded; the exact name before the longer one
            Assert.Equal(["SAMPLE FOODS", "EXAMPLE WIDGETS INC.", "EXAMPLE WIDGETS SERVICES", "TESTING TOOLS CO"], review.Clients.Select(c => c.ClientName));
            Assert.Equal([true, true, false, true], review.Clients.Select(c => c.Exact));
            Assert.Equal([1, 3, 3, 1], review.Clients.Select(c => c.Trades));
            Assert.True(review.Clients[0].Watching);
            Assert.False(review.Clients[1].Watching || review.Clients[1].Held);
            Assert.Equal((LobbyingClientMatch.Approved, (DateTimeOffset?)Now.AddDays(-3)), (review.Clients[3].Status, review.Clients[3].DecidedAt));
        }

        [Fact]
        public async Task The_review_gives_the_dates_a_name_traded_each_members_years_and_the_names_already_decided()
        {
            await SeedMembersAsync();
            await SeedTradesAsync();
            host.Context.CongressMemberMatches.AddRange(
                new CongressMemberMatch { MemberSlug = "ada-example", Status = CongressMemberMatch.NeedsReview, Candidates = $"{Ada},{Bo}", UpdatedAt = Now },
                new CongressMemberMatch { MemberSlug = "bo-sample", Bioguide = Bo, Source = CongressMemberMatch.User, Status = CongressMemberMatch.Matched, UpdatedAt = Now.AddDays(-1) });
            await host.Context.SaveChangesAsync();

            var review = await ReviewAsync();

            var waiting = Assert.Single(review.Members);
            Assert.Equal(("ada-example", 3, (DateOnly?)new DateOnly(2026, 10, 28), (DateOnly?)new DateOnly(2026, 11, 5)),
                (waiting.Slug, waiting.Trades, waiting.FirstTraded, waiting.LastTraded));
            Assert.Equal([("Ada Example", (int?)2025, (int?)null), ("Bo Sample", 2019, 2026)],
                waiting.Candidates.Select(c => (c.Name, c.FirstYear, c.LastYear)));

            var decided = Assert.Single(review.DecidedMembers);
            Assert.Equal(("bo-sample", 2, "Bo Sample", "senate"), (decided.Slug, decided.Trades, decided.Chosen!.Name, decided.Chosen.Chamber));
        }

        [Fact]
        public async Task Several_names_are_marked_at_once_and_their_trades_linked_again()
        {
            await SeedTradesAsync();
            host.Context.LobbyingClientMatches.AddRange(Client("EXMP", "Example Widgets Inc", "EXAMPLE WIDGETS INC."), Client("SMPL", "Sample Foods Corp", "SAMPLE FOODS"));
            await host.Context.SaveChangesAsync();

            await new SaveLobbyingClientMatchesCommandHandler(host.Context, clock).Handle(new SaveLobbyingClientMatchesCommand(
                [new LobbyingClientChoice("exmp", "Example Widgets, Inc.", true), new LobbyingClientChoice("SMPL", "SAMPLE FOODS", true)]), default);

            var saved = await host.OtherContext().LobbyingClientMatches.ToListAsync();
            Assert.All(saved, m => Assert.Equal((LobbyingClientMatch.Approved, (DateTimeOffset?)Now), (m.Status, m.DecidedAt)));
            var trades = await host.OtherContext().CongressTrades.ToListAsync();
            Assert.All(trades.Where(t => t.Ticker is "EXMP" or "SMPL"), t => Assert.Null(t.RelatedAt));
            Assert.NotNull(trades.Single(t => t.Ticker == "TEST").RelatedAt);
        }

        [Fact]
        public async Task One_name_that_isnt_there_saves_none_of_them()
        {
            host.Context.LobbyingClientMatches.Add(Client("EXMP", "Example Widgets Inc", "EXAMPLE WIDGETS INC."));
            await host.Context.SaveChangesAsync();

            await Assert.ThrowsAsync<NotFoundException>(() => new SaveLobbyingClientMatchesCommandHandler(host.Context, clock).Handle(
                new SaveLobbyingClientMatchesCommand([new LobbyingClientChoice("EXMP", "EXAMPLE WIDGETS INC.", true), new LobbyingClientChoice("EXMP", "SOMEONE ELSE", true)]), default));

            Assert.Equal(LobbyingClientMatch.Suggested, (await host.OtherContext().LobbyingClientMatches.SingleAsync()).Status);
        }

        [Fact]
        public void Marking_several_needs_one_to_a_hundred_names()
        {
            var validator = new SaveLobbyingClientMatchesCommandValidator();
            Assert.False(validator.Validate(new SaveLobbyingClientMatchesCommand([])).IsValid);
            Assert.False(validator.Validate(new SaveLobbyingClientMatchesCommand([.. Enumerable.Range(0, 101).Select(i => new LobbyingClientChoice("EXMP", $"NAME {i}", true))])).IsValid);
            Assert.False(validator.Validate(new SaveLobbyingClientMatchesCommand([new LobbyingClientChoice("", "EXAMPLE", true)])).IsValid);
            Assert.True(validator.Validate(new SaveLobbyingClientMatchesCommand([new LobbyingClientChoice("EXMP", "EXAMPLE", true)])).IsValid);
        }

        [Fact]
        public async Task A_lobbying_choice_taken_back_waits_again()
        {
            await SeedTradesAsync();
            host.Context.LobbyingClientMatches.Add(Client("EXMP", "Example Widgets Inc", "EXAMPLE WIDGETS INC.", LobbyingClientMatch.Rejected));
            await host.Context.SaveChangesAsync();

            await new SaveLobbyingClientMatchCommandHandler(host.Context, clock).Handle(new SaveLobbyingClientMatchCommand("EXMP", "EXAMPLE WIDGETS INC.", false, Reopen: true), default);

            var match = await host.OtherContext().LobbyingClientMatches.SingleAsync();
            Assert.Equal((LobbyingClientMatch.Suggested, (DateTimeOffset?)null), (match.Status, match.DecidedAt));
            Assert.All(await host.OtherContext().CongressTrades.Where(t => t.Ticker == "EXMP").ToListAsync(), t => Assert.Null(t.RelatedAt));
        }

        [Fact]
        public async Task A_member_choice_taken_back_waits_again_and_leaves_its_trades_unmatched()
        {
            await SeedMembersAsync();
            await SeedTradesAsync();
            host.Context.CongressMemberMatches.Add(new CongressMemberMatch { MemberSlug = "bo-sample", Bioguide = Bo, Source = CongressMemberMatch.User,
                Status = CongressMemberMatch.Matched, Candidates = Bo, UpdatedAt = Now.AddDays(-1) });
            await host.Context.SaveChangesAsync();

            await new SaveCongressMemberMatchCommandHandler(host.Context, clock).Handle(new SaveCongressMemberMatchCommand("bo-sample", null, Reopen: true), default);

            var match = await host.OtherContext().CongressMemberMatches.SingleAsync();
            Assert.Equal(((string?)null, CongressMemberMatch.Auto, CongressMemberMatch.NeedsReview, Now), (match.Bioguide, match.Source, match.Status, match.UpdatedAt));
            Assert.All(await host.OtherContext().CongressTrades.Where(t => t.MemberSlug == "bo-sample").ToListAsync(),
                t => Assert.Equal(((string?)null, (DateTimeOffset?)null), (t.Bioguide, t.RelatedAt)));
            Assert.Equal("bo-sample", Assert.Single((await ReviewAsync()).Members).Slug);
        }

        [Fact]
        public void Taking_a_member_choice_back_names_no_member()
        {
            var validator = new SaveCongressMemberMatchCommandValidator();
            Assert.False(validator.Validate(new SaveCongressMemberMatchCommand("bo-sample", Bo, Reopen: true)).IsValid);
            Assert.True(validator.Validate(new SaveCongressMemberMatchCommand("bo-sample", null, Reopen: true)).IsValid);
            Assert.True(validator.Validate(new SaveCongressMemberMatchCommand("bo-sample", Bo)).IsValid);
        }
    }
}
