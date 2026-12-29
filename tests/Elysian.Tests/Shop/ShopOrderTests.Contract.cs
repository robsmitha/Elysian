using Elysian.Application.Features.Shop;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace Elysian.Tests.Shop
{
    /// <summary>
    /// The shape of what a shop's public pages send and are sent, as JSON: the names are the contract between
    /// this package and the pages, which live in another repository and are tested there against a stand-in.
    /// Each request below is written as the page writes it, read as the host reads it, answered by the real
    /// handler, and written as the host writes it. A name changed on either side fails here.
    /// </summary>
    public partial class ShopOrderTests
    {
        /// <summary>The host's own reader and writer (its HttpRequestDataCustomExtensions): camelCase and nothing else</summary>
        private static readonly JsonSerializerOptions HostJson = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

        private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json, HostJson)!;

        private static JsonElement Written<T>(T answer, string name)
        {
            var json = JsonSerializer.Serialize(answer, HostJson);
            // Set to a folder, each answer is also kept there for the pages' own tests to read
            if (Environment.GetEnvironmentVariable("ELYSIAN_SHOP_CONTRACT_OUT") is { Length: > 0 } folder)
            {
                Directory.CreateDirectory(folder);
                File.WriteAllText(Path.Combine(folder, $"{name}.json"), JsonSerializer.Serialize(JsonDocument.Parse(json), new JsonSerializerOptions { WriteIndented = true }));
            }
            return JsonDocument.Parse(json).RootElement;
        }

        private static void Has(JsonElement element, params string[] names)
        {
            var has = element.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
            Assert.Empty(names.Where(name => !has.Contains(name)));
        }

        private async Task<JsonElement> QuoteAs(string json, string name)
        {
            var asked = Read<GetShopQuoteQuery>(json);
            return Written(await new GetShopQuoteQueryHandler(Carts(host.Context)).Handle(asked, default), name);
        }

        private async Task<JsonElement> OrderAs(string json, string name) =>
            Written(await Place(Read<CreateShopOrderCommand>(json) with { RemoteIp = "203.0.113.7" }), name);

        private static readonly string[] QuoteNames =
        [
            "ok", "problemCode", "problem", "method", "methods", "locations", "locationId", "locationName", "timeZone", "lines", "subtotalCents", "discountCents",
            "discountCode", "discountProblem", "feeCents", "taxCents", "tipCents", "totalCents", "windows", "windowStart", "asksTip", "tipPercents", "minimumCents",
            "freeOverCents", "shippingDays", "test", "currency",
        ];

        private static readonly string[] OrderNames =
        [
            "number", "status", "method", "locationName", "locationAddress", "locationPhone", "windowStart", "windowEnd", "timeZone", "when", "customerName", "address",
            "recipientName", "lines", "subtotalCents", "discountCents", "discountCode", "feeCents", "taxCents", "tipCents", "totalCents", "refundedCents", "payUrl",
            "holdEndsAt", "waits", "canCancel", "trackingCarrier", "trackingNumber", "trackingUrl", "test", "currency",
        ];

        private string CartJson(string rest) =>
            $$"""
            {
              "lines": [
                { "itemId": "{{bouquet}}", "variantId": "{{bouquetVariant}}", "addOns": [], "quantity": 2, "note": null },
                { "itemId": "{{card}}", "variantId": "{{cardVariant}}", "addOns": [], "quantity": 1, "note": "Happy birthday" }
              ],
              {{rest}}
            }
            """;

        [Fact]
        public async Task A_cart_as_the_page_sends_it_is_quoted_with_the_names_the_page_reads()
        {
            var setting = new ShopSetting { ShopSettingId = Guid.NewGuid(), TipsOnPickup = true };
            host.Context.ShopSettings.Add(setting);
            await host.Context.SaveChangesAsync();

            // Nothing chosen yet: every choice is null, as the page writes one it doesn't have
            var first = await QuoteAs(CartJson("""
                "method": null, "locationId": null, "postalCode": null, "region": null, "discountCode": null, "tipPercent": null, "tipCents": null, "windowStart": null
                """), "quote-nothing-chosen");
            Has(first, QuoteNames);
            Assert.Equal(["pickup", "delivery"], first.GetProperty("methods").EnumerateArray().Select(m => m.GetString()));

            var quote = await QuoteAs(CartJson("""
                "method": "pickup", "locationId": null, "postalCode": null, "region": null, "discountCode": null, "tipPercent": 10, "tipCents": null, "windowStart": null
                """), "quote-pickup");

            Has(quote, QuoteNames);
            Assert.Equal((true, "pickup", "America/New_York", true), (quote.GetProperty("ok").GetBoolean(), quote.GetProperty("method").GetString(),
                quote.GetProperty("timeZone").GetString(), quote.GetProperty("asksTip").GetBoolean()));
            Has(quote.GetProperty("locations")[0], "id", "name", "line1", "city", "region", "postalCode", "pickup", "delivery", "paused", "service");
            Has(quote.GetProperty("lines")[0], "name", "options", "addOns", "unitCents", "quantity", "totalCents", "problem");
            var window = quote.GetProperty("windows")[0];
            Has(window, "start", "end", "full");
            // A time is written as a moment a browser's Date reads, and is sent back the same
            Assert.Equal(First, DateTimeOffset.Parse(window.GetProperty("start").GetString()!));
            Assert.Equal(JsonValueKind.Number, quote.GetProperty("tipPercents")[0].ValueKind);

            // A ZIP code nobody delivers to: the code says where on the page the words go
            var refused = await QuoteAs(CartJson("""
                "method": "delivery", "locationId": null, "postalCode": "90210", "region": null, "discountCode": null, "tipPercent": null, "tipCents": null, "windowStart": null
                """), "quote-zip-refused");
            Assert.Equal((false, ShopQuoteProblems.Zip), (refused.GetProperty("ok").GetBoolean(), refused.GetProperty("problemCode").GetString()));
            Assert.False(string.IsNullOrWhiteSpace(refused.GetProperty("problem").GetString()));
        }

        [Fact]
        public async Task An_order_as_the_page_sends_it_is_held_and_its_own_page_is_answered_with_the_names_the_page_reads()
        {
            var total = (await Quote(Cart(lines: [new ShopCartLineInput(bouquet, bouquetVariant, null, 2, null), new ShopCartLineInput(card, cardVariant, null, 1, "Happy birthday")]))).TotalCents;

            // What it comes to is no longer what the customer was shown: the answer carries the cart as it now is
            var changed = await OrderAs(CartJson($$"""
                "method": "pickup", "locationId": null, "postalCode": null, "region": null, "discountCode": null, "tipPercent": null, "tipCents": null,
                "windowStart": "{{First:yyyy-MM-ddTHH:mm:ss}}+00:00",
                "name": "Ana Reyes", "email": "ana@example.com", "phone": null, "addressLine1": null, "addressLine2": null, "city": null, "recipientName": null,
                "recipientPhone": null, "cardMessage": null, "hidePrices": false, "instructions": null, "expectedTotalCents": {{total - 100}},
                "clientRequestId": "7c1d2e3f-0000-4d57-9a55-3f5a3f0f8a22", "turnstileToken": "turnstile-token", "website": ""
                """), "order-start-changed");
            Assert.Equal(ShopOrderOutcomes.Changed, changed.GetProperty("outcome").GetString());
            Has(changed.GetProperty("quote"), QuoteNames);

            var started = await OrderAs(CartJson($$"""
                "method": "pickup", "locationId": null, "postalCode": null, "region": null, "discountCode": null, "tipPercent": null, "tipCents": null,
                "windowStart": "{{First:yyyy-MM-ddTHH:mm:ss}}+00:00",
                "name": "Ana Reyes", "email": "ana@example.com", "phone": null, "addressLine1": null, "addressLine2": null, "city": null, "recipientName": null,
                "recipientPhone": null, "cardMessage": null, "hidePrices": false, "instructions": "Ring the bell", "expectedTotalCents": {{total}},
                "clientRequestId": "0b0e6a1c-6f0e-4d57-9a55-3f5a3f0f8a11", "turnstileToken": "turnstile-token", "website": ""
                """), "order-start-pay");

            Has(started, "outcome", "payUrl", "token", "message", "quote");
            Assert.Equal(ShopOrderOutcomes.Pay, started.GetProperty("outcome").GetString());
            var token = started.GetProperty("token").GetString()!;
            Assert.Matches("^[A-Za-z0-9_-]{43}$", token);
            Assert.StartsWith("https://", started.GetProperty("payUrl").GetString());

            // The order's own page asks with the key, and calls it off with the key
            var waiting = Written(await new GetShopOrderQueryHandler(host.Context, Payments(host.Context), Microsoft.Extensions.Logging.Abstractions.NullLogger<GetShopOrderQueryHandler>.Instance, clock)
                .Handle(Read<GetShopOrderQuery>($$"""{ "token": "{{token}}" }"""), default), "order-pending");
            Has(waiting, OrderNames);
            Assert.Equal((ShopOrderStatuses.Pending, "pickup"), (waiting.GetProperty("status").GetString(), waiting.GetProperty("method").GetString()));
            Assert.StartsWith("https://", waiting.GetProperty("payUrl").GetString());

            Pay();
            var paid = Written(await Mine(token), "order-paid");
            Has(paid, OrderNames);
            Assert.Equal((ShopOrderStatuses.New, true, total), (paid.GetProperty("status").GetString(), paid.GetProperty("canCancel").GetBoolean(), paid.GetProperty("totalCents").GetInt64()));
            Assert.Equal(JsonValueKind.Null, paid.GetProperty("payUrl").ValueKind);
            Has(paid.GetProperty("lines")[1], "name", "options", "addOns", "quantity", "totalCents", "noteLabel", "note", "refundedQuantity");
            Assert.Equal(("What should it say?", "Happy birthday"), (paid.GetProperty("lines")[1].GetProperty("noteLabel").GetString(), paid.GetProperty("lines")[1].GetProperty("note").GetString()));

            clock.Now = clock.Now.AddMinutes(1);
            var cancelled = Written(await new CancelShopOrderCommandHandler(host.Context, Payments(host.Context), Actions(host.Context))
                .Handle(Read<CancelShopOrderCommand>($$"""{ "token": "{{token}}" }"""), default), "order-cancelled");
            Has(cancelled, OrderNames);
            Assert.Equal((ShopOrderStatuses.Cancelled, total), (cancelled.GetProperty("status").GetString(), cancelled.GetProperty("refundedCents").GetInt64()));
        }

        [Fact]
        public async Task A_booking_as_the_page_sends_it_is_quoted_and_held_with_the_names_the_page_reads()
        {
            await Serve(place: ShopServicePlaces.Either, deposit: 2000);
            string Line() => $$"""{ "itemId": "{{consult}}", "variantId": "{{consultVariant}}", "addOns": [], "quantity": 1, "note": null }""";

            // A day asked for, and no time yet: the days there are, and that day's times
            var quote = await QuoteAs($$"""
                { "lines": [{{Line()}}], "method": null, "locationId": null, "postalCode": null, "region": null, "discountCode": null, "tipPercent": null, "tipCents": null,
                  "windowStart": null, "serviceAt": "shop", "day": "2026-12-26" }
                """, "quote-service-day");

            Has(quote, [.. QuoteNames, "depositCents", "serviceAt", "servicePlaces", "durationMinutes", "days", "day", "cancelHours"]);
            Assert.Equal(("service", "shop", "2026-12-26", 60, 2000L, 24), (quote.GetProperty("method").GetString(), quote.GetProperty("serviceAt").GetString(),
                quote.GetProperty("day").GetString(), quote.GetProperty("durationMinutes").GetInt32(), quote.GetProperty("depositCents").GetInt64(), quote.GetProperty("cancelHours").GetInt32()));
            Assert.Equal(["shop", "customer"], quote.GetProperty("servicePlaces").EnumerateArray().Select(p => p.GetString()));
            Assert.Contains("2026-12-28", quote.GetProperty("days").EnumerateArray().Select(d => d.GetString()));
            Assert.All(quote.GetProperty("windows").EnumerateArray(), w => Assert.Equal(new DateOnly(2026, 12, 26), DateOnly.FromDateTime(DateTimeOffset.Parse(w.GetProperty("start").GetString()!).ToOffset(TimeSpan.FromHours(-5)).DateTime)));
            Assert.True(quote.GetProperty("locations")[0].GetProperty("service").GetBoolean());
            Assert.False(quote.GetProperty("asksTip").GetBoolean());

            // Booked at the customer's own address, which is then asked for with a phone number
            var started = await OrderAs($$"""
                { "lines": [{{Line()}}], "method": null, "locationId": null, "postalCode": "12534", "region": null, "discountCode": null, "tipPercent": null, "tipCents": null,
                  "windowStart": "{{Two:yyyy-MM-ddTHH:mm:ss}}+00:00", "serviceAt": "customer", "day": "2026-12-24",
                  "name": "Ana Reyes", "email": "ana@example.com", "phone": "518 555 0100", "addressLine1": "4 Warren Street", "addressLine2": null, "city": "Hudson",
                  "recipientName": null, "recipientPhone": null, "cardMessage": null, "hidePrices": false, "instructions": null, "expectedTotalCents": 5000,
                  "clientRequestId": "5a5b5c5d-1111-4d57-9a55-3f5a3f0f8a33", "turnstileToken": "turnstile-token", "website": "" }
                """, "booking-start-pay");
            Assert.Equal(ShopOrderOutcomes.Pay, started.GetProperty("outcome").GetString());

            Pay();
            var booked = Written(await Mine(started.GetProperty("token").GetString()), "booking-paid");
            Has(booked, [.. OrderNames, "depositCents", "serviceAt"]);
            Assert.Equal(("service", "customer", 2000L, 5000L), (booked.GetProperty("method").GetString(), booked.GetProperty("serviceAt").GetString(),
                booked.GetProperty("depositCents").GetInt64(), booked.GetProperty("totalCents").GetInt64()));
            // Two in the afternoon on the day itself is inside the day's notice the shop asks for
            Assert.False(booked.GetProperty("canCancel").GetBoolean());
            Assert.Equal(1, await host.OtherContext().ShopOrders.CountAsync(o => o.Method == ShopMethods.Service && o.ServiceAt == ShopServicePlaces.Customer));
        }
    }
}
