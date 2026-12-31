using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Services
{
    /// <summary>
    /// Square over HTTPS. The app secret and the tokens travel in bodies and headers and are never logged: the
    /// HttpClient is registered without the factory's loggers, and messages here are made from Square's own error
    /// code only.
    /// </summary>
    public class SquareClient(HttpClient httpClient, IOptions<SquareSettings> options, TimeProvider? timeProvider = null) : ISquareClient
    {
        /// <summary>The version of Square's API this was written against. Without it a change to the app's default could change the answers.</summary>
        public const string ApiVersion = "2026-12-16";

        /// <summary>Reading items, stock and the shop's name and places, and nothing else</summary>
        public const string Scopes = "ITEMS_READ INVENTORY_READ MERCHANT_PROFILE_READ";

        /// <summary>What Square lets one request ask about</summary>
        public const int MostAtOnce = 500;

        /// <summary>A cursor that never ends must not keep a request going for ever</summary>
        private const int MostPages = 200;

        private const int Tries = 3;

        private bool Sandbox => string.Equals(options.Value.Environment, "sandbox", StringComparison.OrdinalIgnoreCase);

        private string Base => Sandbox ? "https://connect.squareupsandbox.com" : "https://connect.squareup.com";

        public bool CanAuthorize => !string.IsNullOrWhiteSpace(options.Value.ApplicationId) && !string.IsNullOrWhiteSpace(options.Value.ApplicationSecret);

        // Where Square sends the person back to is the one address kept in the app's own settings at Square
        public string AuthorizationUrl(string state) =>
            $"{Base}/oauth2/authorize?client_id={Uri.EscapeDataString(options.Value.ApplicationId)}&scope={Uri.EscapeDataString(Scopes)}&session=false&state={Uri.EscapeDataString(state)}";

        public Task<SquareGrant> ExchangeCodeAsync(string code, CancellationToken cancellationToken = default) =>
            GrantAsync(new { client_id = options.Value.ApplicationId, client_secret = options.Value.ApplicationSecret, grant_type = "authorization_code", code = code.Trim() }, null, cancellationToken);

        public Task<SquareGrant> RefreshAsync(string refreshToken, CancellationToken cancellationToken = default) =>
            GrantAsync(new { client_id = options.Value.ApplicationId, client_secret = options.Value.ApplicationSecret, grant_type = "refresh_token", refresh_token = refreshToken }, refreshToken, cancellationToken);

        private async Task<SquareGrant> GrantAsync(object body, string? refreshToken, CancellationToken cancellationToken)
        {
            using var answer = await SendAsync(HttpMethod.Post, "/oauth2/token", null, body, cancellationToken);
            var root = answer.RootElement;
            if (Text(root, "access_token") is not { } access || Text(root, "merchant_id") is not { } merchant || (Text(root, "refresh_token") ?? refreshToken) is not { } refresh)
            {
                throw new SquareApiException("Square's answer to the sign-in did not include a token.");
            }
            return new(access, refresh, merchant,
                DateTimeOffset.TryParse(Text(root, "expires_at"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expires) ? expires : null);
        }

        public async Task RevokeAsync(string merchantId, CancellationToken cancellationToken = default)
        {
            using var answer = await SendAsync(HttpMethod.Post, "/oauth2/revoke", new("Client", options.Value.ApplicationSecret),
                new { client_id = options.Value.ApplicationId, merchant_id = merchantId }, cancellationToken);
        }

        public async Task<IReadOnlyList<SquareLocation>> LocationsAsync(string accessToken, CancellationToken cancellationToken = default)
        {
            using var answer = await SendAsync(HttpMethod.Get, "/v2/locations", Bearer(accessToken), null, cancellationToken);
            return [.. Array(answer.RootElement, "locations").Where(l => Text(l, "status") is null or "ACTIVE" && Text(l, "id") != null)
                .Select(l => new SquareLocation(Text(l, "id")!, Text(l, "name") ?? "Square", Text(l, "business_name")))];
        }

        public async Task<SquareCatalog> CatalogAsync(string accessToken, int most, CancellationToken cancellationToken = default)
        {
            var found = new Objects();
            string? cursor = null;
            for (var page = 0; page < MostPages; page++)
            {
                using var answer = await SendAsync(HttpMethod.Get, "/v2/catalog/list?types=ITEM,CATEGORY,IMAGE,ITEM_OPTION" + (cursor == null ? string.Empty : $"&cursor={Uri.EscapeDataString(cursor)}"),
                    Bearer(accessToken), null, cancellationToken);
                found.Add(Array(answer.RootElement, "objects"));
                if (found.Items.Count > most)
                {
                    return found.Catalog(tooMany: true);
                }
                if (Text(answer.RootElement, "cursor") is not { } next)
                {
                    return found.Catalog();
                }
                cursor = next;
            }
            return found.Catalog(tooMany: true);
        }

        public async Task<SquareCatalog> FindAsync(string accessToken, string text, CancellationToken cancellationToken = default)
        {
            var found = new Objects();
            List<string> matched;
            using (var answer = await SendAsync(HttpMethod.Post, "/v2/catalog/search-catalog-items", Bearer(accessToken), new { text_filter = text, limit = 10 }, cancellationToken))
            {
                found.Add(Array(answer.RootElement, "items"));
                matched = Strings(answer.RootElement, "matched_variation_ids");
            }
            // The answer names an item's category, photos and choices by id only
            var ids = found.Items.SelectMany(i => new[] { i.CategoryId }.Concat(i.ImageIds.Take(1)).Concat(i.OptionIds)).OfType<string>().Distinct().ToArray();
            if (ids.Length > 0)
            {
                using var related = await SendAsync(HttpMethod.Post, "/v2/catalog/batch-retrieve", Bearer(accessToken), new { object_ids = ids }, cancellationToken);
                found.Add(Array(related.RootElement, "objects").Where(o => Text(o, "type") != "ITEM"));
            }
            return found.Catalog() with { Matched = matched };
        }

        public async Task<IReadOnlyDictionary<(string VariationId, string LocationId), string>> CountsAsync(string accessToken, IReadOnlyList<string> variationIds, IReadOnlyList<string> locationIds,
            CancellationToken cancellationToken = default)
        {
            var counts = new Dictionary<(string, string), string>();
            foreach (var ids in locationIds.Count == 0 ? [] : variationIds.Chunk(MostAtOnce))
            {
                string? cursor = null;
                for (var page = 0; page < MostPages; page++)
                {
                    var body = new Dictionary<string, object> { ["catalog_object_ids"] = ids, ["location_ids"] = locationIds, ["states"] = new[] { "IN_STOCK" } };
                    if (cursor != null)
                    {
                        body["cursor"] = cursor;
                    }
                    using var answer = await SendAsync(HttpMethod.Post, "/v2/inventory/counts/batch-retrieve", Bearer(accessToken), body, cancellationToken);
                    foreach (var count in Array(answer.RootElement, "counts"))
                    {
                        if (Text(count, "catalog_object_id") is { } id && Text(count, "location_id") is { } at && Text(count, "quantity") is { } quantity && Text(count, "state") is null or "IN_STOCK")
                        {
                            counts[(Text(count, "catalog_object_id")!, Text(count, "location_id")!)] = Text(count, "quantity")!;
                        }
                    }
                    cursor = Text(answer.RootElement, "cursor");
                    if (cursor == null)
                    {
                        break;
                    }
                }
            }
            return counts;
        }

        /// <summary>What a page of Square's catalog holds, sorted into what this platform reads</summary>
        private sealed class Objects
        {
            public List<SquareItem> Items { get; } = [];
            private readonly Dictionary<string, string> categories = [], images = [];
            private readonly Dictionary<string, SquareOption> choices = [];

            public SquareCatalog Catalog(bool tooMany = false) => new(Items, categories, images, choices, tooMany);

            public void Add(IEnumerable<JsonElement> objects)
            {
                foreach (var o in objects)
                {
                    if (Text(o, "id") is not { } id || Flag(o, "is_deleted") == true)
                    {
                        continue;
                    }
                    switch (Text(o, "type"))
                    {
                        case "ITEM" when Data(o, "item_data") is { } item:
                            Items.Add(Item(id, item));
                            break;
                        case "CATEGORY" when Data(o, "category_data") is { } category && Text(category, "name") is { } name:
                            categories[id] = name;
                            break;
                        case "IMAGE" when Data(o, "image_data") is { } image && Text(image, "url") is { } url:
                            images[id] = url;
                            break;
                        case "ITEM_OPTION" when Data(o, "item_option_data") is { } option:
                            var values = Array(option, "values").Where(v => Text(v, "id") != null && Data(v, "item_option_value_data") is { } data && Text(data, "name") != null)
                                .ToDictionary(v => Text(v, "id")!, v => Text(Data(v, "item_option_value_data")!.Value, "name")!);
                            choices[id] = new(Text(option, "display_name") ?? Text(option, "name") ?? "Option", values);
                            break;
                    }
                }
            }

            private static SquareItem Item(string id, JsonElement item) => new(id, Text(item, "name") ?? string.Empty,
                Text(item, "description_plaintext") ?? Text(item, "description_html") ?? Text(item, "description"),
                (Data(item, "reporting_category") is { } reporting ? Text(reporting, "id") : null) ?? Array(item, "categories").Select(c => Text(c, "id")).FirstOrDefault(c => c != null) ?? Text(item, "category_id"),
                Strings(item, "image_ids"), Flag(item, "is_taxable"), Text(item, "product_type") ?? "REGULAR", Flag(item, "is_archived") == true,
                [.. Array(item, "item_options").Select(o => Text(o, "item_option_id")).OfType<string>()],
                [.. Array(item, "variations").Where(v => Text(v, "id") != null && Flag(v, "is_deleted") != true && Data(v, "item_variation_data") is not null)
                    .Select(v => Variation(Text(v, "id")!, Data(v, "item_variation_data")!.Value)).OrderBy(v => v.Ordinal)]);

            private static SquareVariation Variation(string id, JsonElement v)
            {
                var price = Text(v, "pricing_type") == "VARIABLE_PRICING" ? null : Data(v, "price_money");
                var at = Array(v, "location_overrides").Where(o => Text(o, "location_id") != null).ToList();
                return new(id, Text(v, "name"), Text(v, "sku"), Text(v, "upc"), (int)(Whole(v, "ordinal") ?? 0), price is { } money ? Whole(money, "amount") : null, price is { } paid ? Text(paid, "currency") : null,
                    Flag(v, "track_inventory") == true,
                    at.Where(o => Flag(o, "track_inventory") != null).GroupBy(o => Text(o, "location_id")!).ToDictionary(g => g.Key, g => Flag(g.First(), "track_inventory")!.Value),
                    [.. at.Where(o => Flag(o, "sold_out") == true).Select(o => Text(o, "location_id")!)],
                    Array(v, "item_option_values").Where(o => Text(o, "item_option_id") != null && Text(o, "item_option_value_id") != null).GroupBy(o => Text(o, "item_option_id")!)
                        .ToDictionary(g => g.Key, g => Text(g.First(), "item_option_value_id")!),
                    Strings(v, "image_ids"));
            }
        }

        private static AuthenticationHeaderValue Bearer(string token) => new("Bearer", token);

        private async Task<JsonDocument> SendAsync(HttpMethod method, string path, AuthenticationHeaderValue? authorization, object? body, CancellationToken cancellationToken)
        {
            for (var attempt = 1; ; attempt++)
            {
                using var request = new HttpRequestMessage(method, Base + path);
                request.Headers.Authorization = authorization;
                request.Headers.Add("Square-Version", ApiVersion);
                request.Content = body == null ? null : JsonContent.Create(body);

                HttpResponseMessage response;
                try
                {
                    response = await httpClient.SendAsync(request, cancellationToken);
                }
                catch (Exception ex) when (ex is HttpRequestException || (ex is TaskCanceledException && !cancellationToken.IsCancellationRequested))
                {
                    throw new SquareApiException($"Square could not be reached ({ex.GetType().Name}).", innerException: ex);
                }
                using (response)
                {
                    // Asked too often, or busy for a moment. A code is good once, so signing in isn't tried again.
                    if (attempt < Tries && !path.StartsWith("/oauth2/", StringComparison.Ordinal) && response.StatusCode is HttpStatusCode.TooManyRequests or HttpStatusCode.ServiceUnavailable or HttpStatusCode.BadGateway)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(attempt), timeProvider ?? TimeProvider.System, cancellationToken);
                        continue;
                    }
                    JsonDocument? answer = null;
                    try
                    {
                        answer = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
                    }
                    catch (JsonException)
                    {
                        // Reported below
                    }
                    if (response.IsSuccessStatusCode && answer?.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        return answer;
                    }
                    using (answer)
                    {
                        var code = answer?.RootElement.ValueKind == JsonValueKind.Object ? Array(answer.RootElement, "errors").Select(e => Text(e, "code")).FirstOrDefault() ?? Text(answer.RootElement, "type") : null;
                        throw new SquareApiException($"Square returned {(int)response.StatusCode}{(code == null ? string.Empty : $" ({code})")}.", (int)response.StatusCode, code);
                    }
                }
            }
        }

        // Read by hand, and leniently: one odd value in a catalog of thousands must not lose the rest

        private static string? Text(JsonElement of, string name) =>
            of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String && value.GetString() is { } text && !string.IsNullOrWhiteSpace(text) ? text : null;

        private static bool? Flag(JsonElement of, string name) =>
            of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var value) ? value.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => null } : null;

        private static long? Whole(JsonElement of, string name) =>
            of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;

        private static JsonElement? Data(JsonElement of, string name) =>
            of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Object ? value : null;

        private static IEnumerable<JsonElement> Array(JsonElement of, string name) =>
            of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.Object) : [];

        private static List<string> Strings(JsonElement of, string name) =>
            of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Array
                ? [.. value.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)] : [];
    }
}
