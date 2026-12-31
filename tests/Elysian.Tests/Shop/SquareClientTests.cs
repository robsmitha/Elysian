using System.Net;
using System.Text;
using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.Shop
{
    /// <summary>What is sent to Square and what is made of its answers. The shapes are those of Square's own SDK, version 2026-12-16.</summary>
    public class SquareClientTests
    {
        private sealed record Sent(HttpMethod Method, string Url, string? Authorization, string? Version, string Body);

        private sealed class Square(Func<Sent, (HttpStatusCode, string)> answer) : HttpMessageHandler
        {
            public List<Sent> Calls { get; } = [];

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var sent = new Sent(request.Method, request.RequestUri!.ToString(), request.Headers.Authorization?.ToString(), request.Headers.GetValues("Square-Version").Single(),
                    request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
                Calls.Add(sent);
                var (status, body) = answer(sent);
                return new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            }
        }

        /// <summary>A clock whose waits are over at once</summary>
        private sealed class NoWaiting : TimeProvider
        {
            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => base.CreateTimer(callback, state, TimeSpan.Zero, period);
        }

        private static SquareClient Client(Square square, string environment = "sandbox") =>
            new(new HttpClient(square), Options.Create(new SquareSettings { ApplicationId = "app-1", ApplicationSecret = "app-secret", Environment = environment }), new NoWaiting());

        [Fact]
        public void SendsTheOwnerToSquareToAllowReadingOnly()
        {
            var square = new Square(_ => default);
            Assert.Equal("https://connect.squareup.com/oauth2/authorize?client_id=app-1&scope=ITEMS_READ%20INVENTORY_READ%20MERCHANT_PROFILE_READ&session=false&state=bakery.abc",
                Client(square, "production").AuthorizationUrl("bakery.abc"));
            Assert.StartsWith("https://connect.squareupsandbox.com/", Client(square).AuthorizationUrl("x"));
            Assert.False(new SquareClient(new HttpClient(square), Options.Create(new SquareSettings { ApplicationId = "app-1" })).CanAuthorize);
        }

        [Fact]
        public async Task SwapsACodeForTokensRenewsThemAndEndsThem()
        {
            var square = new Square(s => (HttpStatusCode.OK, s.Url.EndsWith("/revoke") ? """{"success":true}"""
                : s.Body.Contains("refresh_token\":") ? """{"access_token":"at-2","token_type":"bearer","expires_at":"2027-02-28T00:00:00Z","merchant_id":"M1"}"""
                : """{"access_token":"at-1","token_type":"bearer","expires_at":"2027-01-30T00:00:00Z","merchant_id":"M1","refresh_token":"rt-1"}"""));
            var client = Client(square);

            var granted = await client.ExchangeCodeAsync(" code-1 ");
            Assert.Equal(("at-1", "rt-1", "M1"), (granted.AccessToken, granted.RefreshToken, granted.MerchantId));
            Assert.Equal(new DateTimeOffset(2027, 1, 30, 0, 0, 0, TimeSpan.Zero), granted.ExpiresAt);
            Assert.DoesNotContain("at-1", granted.ToString());
            Assert.DoesNotContain("rt-1", granted.ToString());
            // Kept when the answer doesn't repeat it
            Assert.Equal(("at-2", "rt-1"), ((await client.RefreshAsync("rt-1")).AccessToken, (await client.RefreshAsync("rt-1")).RefreshToken));
            await client.RevokeAsync("M1");

            using var first = JsonDocument.Parse(square.Calls[0].Body);
            Assert.Equal(("authorization_code", "code-1", "app-secret"), (first.RootElement.GetProperty("grant_type").GetString(), first.RootElement.GetProperty("code").GetString(), first.RootElement.GetProperty("client_secret").GetString()));
            Assert.Equal("Client app-secret", square.Calls[^1].Authorization);
            Assert.DoesNotContain("app-secret", square.Calls[^1].Body);
            Assert.All(square.Calls, c => Assert.Equal(SquareClient.ApiVersion, c.Version));
        }

        [Fact]
        public async Task ReadsEveryPageOfTheCatalog()
        {
            var square = new Square(s => (HttpStatusCode.OK, s.Url.Contains("cursor=next%3D") ? """
                {"objects":[{"type":"CATEGORY","id":"C1","category_data":{"name":"Bread"}},{"type":"IMAGE","id":"P1","image_data":{"url":"https://items.example.com/1.jpg"}},
                 {"type":"ITEM_OPTION","id":"O1","item_option_data":{"name":"sizes","display_name":"Size","values":[{"type":"ITEM_OPTION_VAL","id":"S","item_option_value_data":{"name":"Small"}}]}},
                 {"type":"ITEM","id":"GONE","is_deleted":true,"item_data":{"name":"Old"}}]}
                """ : """
                {"cursor":"next=","objects":[{"type":"ITEM","id":"I1","item_data":{"name":"Loaf","description":"old","description_plaintext":"Two days.","is_taxable":true,"product_type":"FOOD_AND_BEV",
                 "categories":[{"id":"C1","ordinal":1}],"image_ids":["P1"],"item_options":[{"item_option_id":"O1"}],"variations":[
                  {"type":"ITEM_VARIATION","id":"V2","item_variation_data":{"name":"Typed","ordinal":2,"pricing_type":"VARIABLE_PRICING"}},
                  {"type":"ITEM_VARIATION","id":"V1","item_variation_data":{"name":"Small","ordinal":1,"sku":"LOAF","upc":"036000291452","pricing_type":"FIXED_PRICING","price_money":{"amount":850,"currency":"USD"},
                   "track_inventory":true,"location_overrides":[{"location_id":"L2","track_inventory":false},{"location_id":"L1","sold_out":true}],"item_option_values":[{"item_option_id":"O1","item_option_value_id":"S"}]}}]}}]}
                """));

            var catalog = await Client(square).CatalogAsync("at-1", 5_000);

            Assert.Equal(["Bearer at-1", "Bearer at-1"], square.Calls.Select(c => c.Authorization));
            Assert.Contains("types=ITEM,CATEGORY,IMAGE,ITEM_OPTION", square.Calls[0].Url);
            var item = Assert.Single(catalog.Items);
            Assert.Equal(("Loaf", "Two days.", "C1", true, "FOOD_AND_BEV"), (item.Name, item.Description, item.CategoryId, item.Taxable, item.ProductType));
            Assert.Equal(["V1", "V2"], item.Variations.Select(v => v.Id));
            var one = item.Variations[0];
            Assert.Equal((850, "USD", "LOAF", "036000291452", true), (one.Amount, one.Currency, one.Sku, one.Upc, one.Counted));
            Assert.False(one.CountedAt["L2"]);
            Assert.Equal(["L1"], one.SoldOutAt);
            Assert.Null(item.Variations[1].Amount);
            Assert.Equal(("Bread", "https://items.example.com/1.jpg", "Size", "Small"), (catalog.Categories["C1"], catalog.Images["P1"], catalog.Options["O1"].Name, catalog.Options["O1"].Values["S"]));
        }

        [Fact]
        public async Task StopsReadingPastTheMostThereCanBe()
        {
            var square = new Square(_ => (HttpStatusCode.OK, """{"cursor":"on","objects":[{"type":"ITEM","id":"A","item_data":{"name":"A"}},{"type":"ITEM","id":"B","item_data":{"name":"B"}}]}"""));
            Assert.True((await Client(square).CatalogAsync("at", 3)).TooMany);
            Assert.Equal(2, square.Calls.Count);
        }

        [Fact]
        public async Task CountsWhatIsInStock()
        {
            var square = new Square(_ => (HttpStatusCode.OK, """{"counts":[{"catalog_object_id":"V1","location_id":"L1","state":"IN_STOCK","quantity":"12"},{"catalog_object_id":"V1","location_id":"L2","state":"WASTE","quantity":"3"}]}"""));
            var counts = await Client(square).CountsAsync("at", [.. Enumerable.Range(0, 501).Select(i => $"V{i}")], ["L1", "L2"]);
            Assert.Equal("12", Assert.Single(counts).Value);
            Assert.Equal(2, square.Calls.Count);
            Assert.Contains("\"states\":[\"IN_STOCK\"]", square.Calls[0].Body);
            Assert.Empty(await Client(square).CountsAsync("at", ["V1"], []));
        }

        [Fact]
        public async Task FindsAnItemWithWhatItIsMadeOf()
        {
            var square = new Square(s => (HttpStatusCode.OK, s.Url.EndsWith("batch-retrieve") ? """{"objects":[{"type":"CATEGORY","id":"C1","category_data":{"name":"Bread"}}]}"""
                : """{"items":[{"type":"ITEM","id":"I1","item_data":{"name":"Loaf","categories":[{"id":"C1"}],"variations":[{"type":"ITEM_VARIATION","id":"V1","item_variation_data":{"sku":"LOAF"}}]}}],"matched_variation_ids":["V1"]}"""));
            var found = await Client(square).FindAsync("at", "loaf");
            Assert.Equal(("Loaf", "Bread", "V1"), (found.Items[0].Name, found.Categories["C1"], found.Matched[0]));
            Assert.Contains("\"text_filter\":\"loaf\"", square.Calls[0].Body);
        }

        [Fact]
        public async Task TriesAgainWhenAskedTooOftenAndSaysWhatWentWrongWithoutTheToken()
        {
            var times = 0;
            var busy = new Square(_ => ++times < 3 ? (HttpStatusCode.TooManyRequests, "{}") : (HttpStatusCode.OK, """{"locations":[{"id":"L1","name":"Mill","status":"ACTIVE","business_name":"Bakery"},{"id":"L2","name":"Shut","status":"INACTIVE"}]}"""));
            Assert.Equal("Bakery", Assert.Single(await Client(busy).LocationsAsync("at")).BusinessName);

            var refused = new Square(_ => (HttpStatusCode.Unauthorized, """{"errors":[{"category":"AUTHENTICATION_ERROR","code":"ACCESS_TOKEN_REVOKED","detail":"at-secret"}]}"""));
            var said = await Assert.ThrowsAsync<SquareApiException>(() => Client(refused).LocationsAsync("at-secret"));
            Assert.True(said.IsRefused);
            Assert.Equal("ACCESS_TOKEN_REVOKED", said.Code);
            Assert.DoesNotContain("at-secret", said.Message);

            // A code is good once: it is never sent twice
            var down = new Square(_ => (HttpStatusCode.ServiceUnavailable, "down"));
            Assert.False((await Assert.ThrowsAsync<SquareApiException>(() => Client(down).ExchangeCodeAsync("c"))).IsRefused);
            Assert.Single(down.Calls);
        }
    }
}
