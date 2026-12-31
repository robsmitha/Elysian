using Elysian.Application.Exceptions;
using Elysian.Application.Features.Shop;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Shop
{
    /// <summary>A connected Square account: allowing it, copying what it sells, finding one thing in it, and ending it</summary>
    public partial class ShopCatalogTests
    {
        private sealed class SquareStub : ISquareClient
        {
            public bool CanAuthorize { get; set; } = true;
            public SquareCatalog Sells { get; set; } = new([], new Dictionary<string, string>(), new Dictionary<string, string>(), new Dictionary<string, SquareOption>());
            public List<SquareLocation> Places { get; } = [new("L1", "Mill Street", "The Mill Bakery")];
            public Dictionary<(string, string), string> Counts { get; } = [];
            public SquareApiException? Fails { get; set; }
            public SquareApiException? FailsRenewing { get; set; }
            public List<string> Tokens { get; } = [];
            public List<string> Renewed { get; } = [];
            public List<string> Ended { get; } = [];

            private T Say<T>(string token, T answer)
            {
                Tokens.Add(token);
                return Fails == null ? answer : throw Fails;
            }

            public string AuthorizationUrl(string state) => $"https://connect.squareup.com/oauth2/authorize?state={state}";
            public Task<SquareGrant> ExchangeCodeAsync(string code, CancellationToken cancellationToken = default) => Task.FromResult(Say(code, new SquareGrant("access-1", "renew-1", "M1", new(2027, 1, 29, 12, 0, 0, TimeSpan.Zero))));
            public Task<SquareGrant> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default)
            {
                Renewed.Add(refreshToken);
                return FailsRenewing == null ? Task.FromResult(new SquareGrant("access-2", refreshToken, "M1", new(2027, 3, 1, 12, 0, 0, TimeSpan.Zero))) : throw FailsRenewing;
            }
            public Task RevokeAsync(string merchantId, CancellationToken cancellationToken = default)
            {
                Ended.Add(merchantId);
                return Fails == null ? Task.CompletedTask : throw Fails;
            }
            public Task<IReadOnlyList<SquareLocation>> LocationsAsync(string accessToken, CancellationToken cancellationToken = default) => Task.FromResult(Say<IReadOnlyList<SquareLocation>>(accessToken, Places));
            public Task<SquareCatalog> CatalogAsync(string accessToken, int most, CancellationToken cancellationToken = default) => Task.FromResult(Say(accessToken, Sells));
            public Task<SquareCatalog> FindAsync(string accessToken, string text, CancellationToken cancellationToken = default) => Task.FromResult(Say(accessToken, Sells));
            public Task<IReadOnlyDictionary<(string VariationId, string LocationId), string>> CountsAsync(string accessToken, IReadOnlyList<string> variationIds, IReadOnlyList<string> locationIds, CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyDictionary<(string VariationId, string LocationId), string>>(Counts.Where(c => variationIds.Contains(c.Key.Item1)).ToDictionary());
        }

        private readonly SquareStub square = new();
        private readonly AccessTokenProtector keeper = new(Options.Create(new PlaidSettings { TokenEncryptionKey = Convert.ToBase64String(new byte[32]) }));
        private readonly MemoryCache squareSeen = new(new MemoryCacheOptions());

        private SquareAccounts Accounts(bool keyed = true) => new(host.Context, square, keyed ? keeper : new AccessTokenProtector(Options.Create(new PlaidSettings())), NullLogger<SquareAccounts>.Instance, new Clock(() => importNow));

        private Task<SquareConnectionModel> SquareStatusAsync() => new GetSquareConnectionQueryHandler(Accounts(), square, squareSeen, host.TenantAccessor).Handle(new GetSquareConnectionQuery(), CancellationToken.None);

        private async Task<string> StartSquareAsync()
        {
            var url = (await new StartSquareConnectionCommandHandler(host.Context, Accounts(), square, host.ClaimsPrincipalAccessor, host.TenantAccessor).Handle(new StartSquareConnectionCommand(), CancellationToken.None)).Url;
            return url[(url.IndexOf("state=") + 6)..];
        }

        private Task<SquareConnectionModel> FinishSquareAsync(string state)
        {
            var mediator = new Mock<ISender>();
            mediator.Setup(m => m.Send(It.IsAny<GetSquareConnectionQuery>(), It.IsAny<CancellationToken>())).Returns(SquareStatusAsync);
            return new CompleteSquareConnectionCommandHandler(host.Context, Accounts(), square, host.ClaimsPrincipalAccessor, mediator.Object, NullLogger<CompleteSquareConnectionCommandHandler>.Instance)
                .Handle(new CompleteSquareConnectionCommand("code-1", state), CancellationToken.None);
        }

        private async Task ConnectSquareAsync() => await FinishSquareAsync(await StartSquareAsync());

        private Task<ShopImportModel> CopySquareAsync() => new CopySquareItemsCommandHandler(host.Context, Accounts(), square, Imports()).Handle(new CopySquareItemsCommand(), CancellationToken.None);

        private Task<ShopFindModel> FindAsync(string text) => new FindShopItemQueryHandler(host.Context, Accounts(), square).Handle(new FindShopItemQuery(text), CancellationToken.None);

        private static SquareVariation Variation(string id, string? name = null, long? amount = 800, string? sku = null, string? upc = null, bool counted = false, string currency = "USD", string[]? soldOutAt = null, params (string, string)[] options) =>
            new(id, name, sku, upc, 0, amount, currency, counted, new Dictionary<string, bool>(), soldOutAt ?? [], options.ToDictionary(o => o.Item1, o => o.Item2), []);

        private static SquareItem Sold(string id, string name, params SquareVariation[] variations) => new(id, name, null, null, [], null, "REGULAR", false, [], variations);

        private void Sells(params SquareItem[] items) => square.Sells = new(items, new Dictionary<string, string> { ["C1"] = "Bread" }, new Dictionary<string, string> { ["P1"] = "https://items.example.com/1.jpg" },
            new Dictionary<string, SquareOption> { ["O1"] = new("Size", new Dictionary<string, string> { ["S"] = "Small", ["L"] = "Large" }) });

        [Fact]
        public async Task Square_is_connected_once_by_the_person_who_started_and_its_tokens_are_kept_encrypted()
        {
            var state = await StartSquareAsync();
            Assert.StartsWith($"{TestHost.Tenant.Identifier}.", state);
            await Assert.ThrowsAsync<CustomValidationException>(() => FinishSquareAsync(state + "0"));

            var connected = await FinishSquareAsync(state);

            Assert.Equal((true, true, "The Mill Bakery", (string?)null), (connected.Available, connected.Connected, connected.Account, connected.Error));
            var row = await host.Context.OAuthTokens.SingleAsync(t => t.OAuthProvider == OAuthProviders.Square);
            Assert.DoesNotContain("access-1", row.AccessToken);
            Assert.DoesNotContain("renew-1", row.RefreshToken);
            Assert.Equal(("access-1", "renew-1"), (keeper.Unprotect(row.AccessToken), keeper.Unprotect(row.RefreshToken!)));
            // Used up
            await Assert.ThrowsAsync<CustomValidationException>(() => FinishSquareAsync(state));
            Assert.DoesNotContain("code-1", new CompleteSquareConnectionCommand("code-1", state).ToString());
        }

        [Fact]
        public async Task A_sign_in_that_took_too_long_or_failed_leaves_a_working_connection_alone()
        {
            await ConnectSquareAsync();
            var late = await StartSquareAsync();
            importNow = importNow.AddMinutes(11);
            await Assert.ThrowsAsync<CustomValidationException>(() => FinishSquareAsync(late));

            var failed = await StartSquareAsync();
            square.Fails = new SquareApiException("Square could not be reached.");
            var said = await Assert.ThrowsAsync<CustomValidationException>(() => FinishSquareAsync(failed));
            Assert.Contains(SquareAccounts.NotReached, said.Errors.SelectMany(e => e.Value));
            Assert.Equal("access-1", keeper.Unprotect((await host.Context.OAuthTokens.SingleAsync()).AccessToken));
        }

        [Fact]
        public async Task Without_an_app_or_a_key_to_keep_tokens_with_it_is_not_offered()
        {
            square.CanAuthorize = false;
            Assert.False((await SquareStatusAsync()).Available);
            await Assert.ThrowsAsync<ConflictException>(StartSquareAsync);
            square.CanAuthorize = true;
            Assert.False(Accounts(keyed: false).Available);
            Assert.True((await SquareStatusAsync()) is { Available: true, Connected: false });
        }

        [Fact]
        public async Task Its_token_is_renewed_weekly_while_it_is_used()
        {
            await ConnectSquareAsync();
            await Accounts().AskAsync(t => square.LocationsAsync(t), CancellationToken.None);
            Assert.Empty(square.Renewed);

            importNow = importNow.AddDays(8);
            await Accounts().AskAsync(t => square.LocationsAsync(t), CancellationToken.None);
            await Accounts().AskAsync(t => square.LocationsAsync(t), CancellationToken.None);
            Assert.Equal(["renew-1"], square.Renewed);
            Assert.Equal("access-2", square.Tokens[^1]);

            // Square is down when it is due: the one there is still works
            importNow = importNow.AddDays(8);
            square.FailsRenewing = new SquareApiException("Square returned 503.", 503);
            await Accounts().AskAsync(t => square.LocationsAsync(t), CancellationToken.None);
            Assert.Equal("access-2", square.Tokens[^1]);

            // Long unused, and Square won't renew it: said as what it is
            importNow = importNow.AddDays(90);
            square.FailsRenewing = new SquareApiException("Square returned 400.", 400);
            Assert.Equal(SquareAccounts.Refused, (await Assert.ThrowsAsync<ConflictException>(() => Accounts().AskAsync(t => square.LocationsAsync(t), CancellationToken.None))).Message);
        }

        [Fact]
        public async Task Access_taken_away_at_Square_is_said_and_disconnecting_forgets_it_whatever_Square_answers()
        {
            await ConnectSquareAsync();
            squareSeen.Clear();
            square.Fails = new SquareApiException("Square returned 401.", 401, "ACCESS_TOKEN_REVOKED");
            Assert.True(await SquareStatusAsync() is { Connected: true, Error: SquareAccounts.Refused });

            var after = await new DisconnectSquareCommandHandler(host.Context, Accounts(), square, NullLogger<DisconnectSquareCommandHandler>.Instance).Handle(new DisconnectSquareCommand(), CancellationToken.None);
            Assert.False(after.Connected);
            Assert.Equal(["M1"], square.Ended);
            Assert.Empty(host.Context.OAuthTokens);
            Assert.Equal(SquareAccounts.NotConnected, (await Assert.ThrowsAsync<ConflictException>(CopySquareAsync)).Message);
        }

        [Fact]
        public async Task What_Square_sells_is_looked_over_and_added_like_a_file()
        {
            await LocationAsync();
            await ConnectSquareAsync();
            Sells(
                Sold("ONE", "Loaf", Variation("V1", "Regular", 850, "LOAF", "036000291452", counted: true)) with { CategoryId = "C1", ImageIds = ["P1"], Description = "Two days.", Taxable = false },
                Sold("TWO", "Tee", Variation("V2", "Small", 2000, options: ("O1", "S")), Variation("V3", "Large", 2200, options: ("O1", "L"))) with { OptionIds = ["O1"] },
                Sold("THREE", "Jam", Variation("V4", "Plum"), Variation("V5", "Quince")),
                Sold("FOUR", "Haircut", Variation("V6")) with { ProductType = "APPOINTMENTS_SERVICE" },
                Sold("FIVE", "Tea", Variation("V7", currency: "CAD")),
                Sold("SIX", "Old", Variation("V8")) with { Archived = true });
            square.Counts[("V1", "L1")] = "12";

            var read = await CopySquareAsync();

            Assert.Equal((SquareAccountImportSource.SourceKey, "Square", false), (read.Source, read.SourceTitle, read.NeedsLocation));
            Assert.Equal((5, 2), (read.Check!.Items, read.Check.Stopped));
            Assert.Equal([12, null, null], read.Check.Shown.Take(3).Select(i => i.Count));
            Assert.Contains(read.Check.Shown[3].Problems, p => p.Message.Contains("isn't an item"));
            Assert.Contains(read.Check.Shown[4].Problems, p => p.Message.Contains("CAD"));

            await StartAsync(read);
            await RunAsync();

            var items = await host.Context.ShopItems.Include(i => i.Variants).ToDictionaryAsync(i => i.Name);
            Assert.Equal(["Jam", "Loaf", "Tee"], items.Keys.Order());
            var loaf = items["Loaf"];
            Assert.Equal((850, "Two days.", false, ShopItemStatuses.Hidden), (loaf.PriceCents, loaf.Description, loaf.Taxable, loaf.Status));
            Assert.Equal(("LOAF", "036000291452"), (loaf.Variants.Single().Sku, loaf.Variants.Single().Barcode));
            // Square's own id is never an address on the site
            Assert.Equal("loaf", loaf.Slug);
            Assert.Equal("Size", ShopOptions.Read(items["Tee"].OptionsJson).Single().Name);
            Assert.Equal(["Plum", "Quince"], ShopOptions.Read(items["Jam"].OptionsJson).Single().Values.Select(v => v.Name));
            Assert.Equal(12, (await host.Context.ShopStock.SingleAsync()).Available);
        }

        [Fact]
        public async Task Copying_again_skips_what_came_before_by_its_name_when_it_has_no_code()
        {
            await ConnectSquareAsync();
            Sells(Sold("ONE", "Mug", Variation("V1")), Sold("TWO", "mug", Variation("V2")), Sold("THREE", "Bowl", Variation("V3")));
            await StartAsync(await CopySquareAsync());
            await RunAsync();
            // Two things of one name in one account are two items
            Assert.Equal(3, await host.Context.ShopItems.CountAsync());

            importNow = importNow.AddDays(1);
            foreach (var item in host.Context.ShopItems)
            {
                item.CreatedAt = importNow.AddDays(-1);
            }
            await host.Context.SaveChangesAsync();
            Sells(Sold("THREE", "Bowl", Variation("V3")), Sold("FOUR", "Plate", Variation("V4")));
            var again = await CopySquareAsync();
            Assert.Equal((1, 1), (again.Check!.Skipping, again.Check.Adding));
        }

        [Fact]
        public void Places_that_are_not_the_shops_are_left_for_its_owner_to_say()
        {
            var (mill, quay) = (new ShopLocationName(Guid.NewGuid(), "Mill Street"), new ShopLocationName(Guid.NewGuid(), "Quay"));
            Sells(Sold("ONE", "Loaf", Variation("V1", counted: true, soldOutAt: ["L2"])));
            var counts = new Dictionary<(string, string), string> { [("V1", "L1")] = "12", [("V1", "L2")] = "3" };
            IReadOnlyList<SquareLocation> places = [new("L1", "mill street", null), new("L2", "Farm", null), new("L3", "Unused", null)];

            var (sheet, mapping) = SquareItems.Sheet(square.Sells, places, counts, [mill, quay]);
            var count = Assert.Single(mapping.Columns, c => c.Field == ShopImportFields.Count);
            Assert.Equal((mill.Id, "How many at mill street"), (count.LocationId, sheet.Headings[count.Column]));
            // Marked sold out there, so none, whatever was counted
            Assert.Equal(["12", "0"], sheet.Rows[0].Cells.TakeLast(2));

            // None of them known: every one is a count, and whose they are is asked
            var none = SquareItems.Sheet(square.Sells, places, counts, [quay, new(Guid.NewGuid(), "Pier")]).Mapping.Columns.Where(c => c.Field == ShopImportFields.Count).ToList();
            Assert.Equal(2, none.Count);
            Assert.All(none, c => Assert.True(c is { LocationId: null, Sure: false }));
        }

        [Fact]
        public async Task An_account_with_nothing_or_far_too_much_says_so()
        {
            await ConnectSquareAsync();
            Assert.Equal(CopySquareItemsCommandHandler.Nothing, (await Assert.ThrowsAsync<ConflictException>(CopySquareAsync)).Message);
            square.Sells = square.Sells with { TooMany = true };
            Assert.Equal(CopySquareItemsCommandHandler.TooMany, (await Assert.ThrowsAsync<ConflictException>(CopySquareAsync)).Message);
        }

        [Fact]
        public async Task One_item_is_looked_for_in_the_shop_first_and_then_at_Square()
        {
            Sells(Sold("ONE", "Rye loaf", Variation("V1", "Small", 500), Variation("V2", "Large", 900, "RYE-L", "042100005264")) with { CategoryId = "C1" }, Sold("TWO", "Lesson", Variation("V3")) with { ProductType = "EVENT" });
            // Not connected: only the shop, and the number is still filled in
            var alone = await FindAsync("0 42100 00526 4");
            Assert.Equal((0, 0, false, "042100005264"), (alone.Yours.Count, alone.Square.Count, alone.AskedSquare, alone.Barcode));

            await ConnectSquareAsync();
            var found = await FindAsync("042100005264");
            Assert.Equal(new ShopSquareFound("Rye loaf", null, 900, "RYE-L", "042100005264", "Bread", 2), Assert.Single(found.Square));

            host.Context.ShopItems.Add(new ShopItem { ShopItemId = Guid.NewGuid(), Name = "Rye", Slug = "rye", OptionsJson = "[]", Variants = [new ShopVariant { ShopVariantId = Guid.NewGuid(), Key = "", Barcode = "042100005264" }] });
            await host.Context.SaveChangesAsync();
            square.Tokens.Clear();
            var mine = await FindAsync("42100005264");
            Assert.True(Assert.Single(mine.Yours) is { Name: "Rye", ByCode: true });
            Assert.Empty(square.Tokens);

            // By name both are asked, and Square being away takes nothing from the shop's own answer
            Assert.Single((await FindAsync("rye")).Square);
            square.Fails = new SquareApiException("Square returned 503.", 503);
            var away = await FindAsync("rye");
            Assert.Equal((1, SquareAccounts.NotReached), (away.Yours.Count, away.Note));
            await Assert.ThrowsAsync<CustomValidationException>(() => FindAsync(" "));
        }

        [Fact]
        public void Only_an_owner_connects_Square()
        {
            string Policy(Type t) => ((AuthorizeAttribute)Attribute.GetCustomAttribute(t, typeof(AuthorizeAttribute))!).Policy;
            Assert.All([typeof(StartSquareConnectionCommand), typeof(CompleteSquareConnectionCommand), typeof(DisconnectSquareCommand)], t => Assert.Equal(PolicyNames.MemberWrite, Policy(t)));
            Assert.All([typeof(CopySquareItemsCommand), typeof(FindShopItemQuery)], t => Assert.Equal(PolicyNames.ProductWrite, Policy(t)));
        }
    }
}
