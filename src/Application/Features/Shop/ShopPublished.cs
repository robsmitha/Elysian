using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Elysian.Application.Features.Blog;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    public sealed record PublishedShopCategory(Guid Id, string Slug, string Name, string? Description);

    /// <summary>An item as a list of them draws it: enough for a card, and the mark its own page is kept under</summary>
    /// <param name="Category">The slug of the heading it is under; left out for one under none</param>
    /// <param name="FromCents">The least it can be bought for</param>
    /// <param name="Varies">Some combination costs more: the card says "from". Left out when every one costs the same.</param>
    /// <param name="SoldOut">Nothing of it can be bought anywhere. Left out when something can.</param>
    /// <param name="Kind">"service" for something booked for a time. Left out for goods.</param>
    /// <param name="Photo">Its first photo, drawn with no layout shift; left out for an item with none</param>
    /// <param name="Rev">Its page's document is kept at the edge under this mark (<c>EdgeKeys.ShopItem</c>)</param>
    public sealed record PublishedItemCard(Guid Id, string Slug, string Name, string? Summary, string? Category, long FromCents, bool? Varies, bool? SoldOut,
        string? Kind, PublishedPhoto? Photo, string Rev)
    {
        /// <summary>For a service: how long it takes, for its card to say. Left out for goods.</summary>
        public int? DurationMinutes { get; init; }

        /// <summary>Some of it is on sale. Left out when none is.</summary>
        public bool? OnSale { get; init; }

        /// <summary>What it cost before the sale, when it is one price now and was one price before. Left out otherwise.</summary>
        public long? WasCents { get; init; }

        /// <summary>None are left, and it can be ordered for this day. Left out for anything else.</summary>
        public DateOnly? PreorderFrom { get; init; }

        /// <summary>"Buy 2, get 1 free". Left out when no such offer is on it.</summary>
        public string? Offer { get; init; }
    }

    /// <summary>
    /// What a shop's lists are drawn from: its headings and a card for every item on the site, in its owner's
    /// order. Prices here are for showing: what an order costs is always worked out again by the backend.
    /// </summary>
    public sealed record PublishedCatalog(string Currency, IReadOnlyList<PublishedShopCategory> Categories, IReadOnlyList<PublishedItemCard> Items)
    {
        public static readonly PublishedCatalog None = new(ShopMoney.Currency, [], []);
    }

    /// <param name="Key">The ids of the option values it is made of, joined with "."; empty when there is nothing to choose</param>
    /// <param name="SoldOut">Left out when it can be bought</param>
    public sealed record PublishedVariant(Guid Id, string Key, long PriceCents, bool? SoldOut)
    {
        /// <summary>What it cost before the sale it is in. Left out when it isn't on sale.</summary>
        public long? WasCents { get; init; }

        /// <summary>The number under its barcode, for search engines. Left out when it has none.</summary>
        public string? Gtin { get; init; }
    }

    public sealed record PublishedItemNote(string Label, bool Required);

    /// <summary>
    /// Everything an item's own page draws and its script needs to put it in a cart. A combination that is
    /// not on offer is not here at all.
    /// </summary>
    /// <param name="PriceCents">The least it can be bought for</param>
    /// <param name="TracksStock">A location may have run out: the page's script asks before saying it can be bought. Left out when nothing is counted.</param>
    public sealed record PublishedShopItem(Guid Id, string Slug, string Name, string? Summary, string? Description, string? Category, string? CategoryName,
        string Kind, long PriceCents, string Currency, IReadOnlyList<PublishedPhoto> Photos, IReadOnlyList<ShopOptionGroup> Options,
        IReadOnlyList<PublishedVariant> Variants, IReadOnlyList<ShopAddOnGroup> AddOns, PublishedItemNote? Note, bool Pickup, bool Delivery, bool Shipping,
        bool? TracksStock, int? PrepMinutes, int? DurationMinutes)
    {
        /// <summary>For a service: where it is done, one of <see cref="ShopServicePlaces"/>. Left out for goods.</summary>
        public string? ServicePlace { get; init; }

        /// <summary>For a service booked with a deposit: what is paid online. Left out when it is paid for in full.</summary>
        public long? DepositCents { get; init; }

        /// <summary>None were left anywhere when this was published, and it can be ordered for this day. Left out for anything else.</summary>
        public DateOnly? PreorderFrom { get; init; }

        /// <summary>None were left anywhere when this was published, and orders are still taken. Left out for anything else.</summary>
        public bool? Backorder { get; init; }

        /// <summary>
        /// There may be more to say of it once the page is drawn: that few are left, or when it is ready. The page
        /// keeps a line for it and asks (<c>GetShopItemNowQuery</c>). Left out for one with nothing to say, whose page asks nothing.
        /// </summary>
        public bool? Asks { get; init; }

        /// <summary>"Buy 2, get 1 free". Left out when no such offer is on it.</summary>
        public string? Offer { get; init; }

        /// <summary>The shop switched off "Tell me when it's back". Left out when its page may ask.</summary>
        public bool? NoTell { get; init; }
    }

    /// <summary>One item's page as the edge holds it: under which mark, and whether the edge already has it</summary>
    /// <param name="Written">The mark the edge was last given for this item; the document is written again only when it differs</param>
    public sealed record PublishedItemDocument(Guid Id, string Rev, string Json, string? Written);

    /// <summary>Everything of a shop that goes to the edge: the list, and a document for each item's page</summary>
    public sealed record ShopPublication(PublishedCatalog Catalog, IReadOnlyList<PublishedItemDocument> Items)
    {
        public static readonly ShopPublication None = new(PublishedCatalog.None, []);
    }

    public static class PublishedCatalogs
    {
        /// <summary>The key the published content says "there are things for sale" under: how many, and a mark that changes when any of them does</summary>
        public const string ContentKey = "catalog";

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        public static string ToJson(this PublishedCatalog catalog) => JsonSerializer.Serialize(catalog, Json);

        private static string Mark(string json) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json)))[..16].ToLowerInvariant();

        /// <summary>
        /// Every item on the site as the edge draws it. An item is on the site when it is active, has
        /// something on offer, and is not under a hidden heading. A photo that has been deleted or isn't ready
        /// is left out, so a page never shows a broken image. A site with no items costs one small read.
        /// </summary>
        public static async Task<ShopPublication> PublishedShopAsync(this ElysianContext context, CancellationToken cancellationToken, TimeProvider? clock = null)
        {
            var items = await context.ShopItems.AsNoTracking()
                .Where(i => i.Status == ShopItemStatuses.Active)
                .Include(i => i.Variants)
                .OrderBy(i => i.SortOrder).ThenBy(i => i.Name).ThenBy(i => i.ShopItemId)
                .Take(ShopItem.MaxPerSite)
                .ToListAsync(cancellationToken);
            if (items.Count == 0)
            {
                return ShopPublication.None;
            }

            var categories = await context.ShopCategories.AsNoTracking()
                .OrderBy(c => c.SortOrder).ThenBy(c => c.Name).ThenBy(c => c.ShopCategoryId)
                .ToListAsync(cancellationToken);
            var hidden = categories.Where(c => c.IsHidden).Select(c => c.ShopCategoryId).ToHashSet();
            var shownCategories = categories.Where(c => !c.IsHidden).ToDictionary(c => c.ShopCategoryId);
            items = [.. items.Where(i => i.Offered().Count > 0 && !(i.ShopCategoryId is { } category && hidden.Contains(category)))];
            if (items.Count == 0)
            {
                return ShopPublication.None;
            }

            var ids = items.Select(i => i.ShopItemId).ToList();
            var links = await context.ShopItemPhotos.AsNoTracking()
                .Where(l => ids.Contains(l.ShopItemId))
                .OrderBy(l => l.SortOrder)
                .Select(l => new { l.ShopItemId, l.PhotoId })
                .ToListAsync(cancellationToken);
            var photoIds = links.Select(l => l.PhotoId).Distinct().ToList();
            // Only this site's photos: the tenant filter leaves out everyone else's
            var photos = (await context.Photos.AsNoTracking().Where(p => photoIds.Contains(p.PhotoId) && p.Status == PhotoStatus.Ready).ToListAsync(cancellationToken))
                .Where(p => p.Version > 0 && p.Width > 0 && p.Height > 0 && p.VariantWidths.Count > 0)
                .ToDictionary(p => p.PhotoId, p => new PublishedPhoto(p.PhotoId, p.Version, [.. p.VariantWidths.Order()], p.Width!.Value, p.Height!.Value, p.AltText));
            var byItem = links.ToLookup(l => l.ShopItemId, l => l.PhotoId);

            // Only an item that does something when it runs out is looked at here: any other says the same whatever is left
            var setting = await context.ShopSettingAsync(cancellationToken);
            var fewLeft = items.Any(i => i.TracksStock) && setting.ShowFewLeft;
            var today = items.Any(i => i.TracksStock && i.WhenOut != ShopWhenOut.Stop) ? await context.ShopTodayAsync(clock ?? TimeProvider.System, cancellationToken) : default;
            var past = items.Where(i => i.TracksStock && i.WhenOut != ShopWhenOut.Stop).ToDictionary(i => i.ShopItemId, i => i.PastZero(today));
            var gone = past.Count == 0 ? [] : await context.NoneLeftAsync(past.Where(p => p.Value != null).Select(p => p.Key).ToList(), cancellationToken);

            // Offers that work by themselves on certain items: some are their price, and some a line of words beside it
            var offers = (await context.RunningOffersAsync(cancellationToken)).Where(o => o.IsShown()).ToList();

            var cards = new List<PublishedItemCard>(items.Count);
            var documents = new List<PublishedItemDocument>(items.Count);
            foreach (var item in items)
            {
                var offered = item.Offered();
                var category = item.ShopCategoryId is { } id && shownCategories.TryGetValue(id, out var found) ? found : null;
                var shown = byItem[item.ShopItemId].Where(photos.ContainsKey).Select(p => photos[p]).Take(ShopItem.MaxPhotos).ToList();
                long Now(ShopVariant v) => offers.Count == 0 ? v.PriceNow(item)
                    : ShopOffers.Price(offers, item.ShopItemId, item.ShopCategoryId, v.PriceNow(item), v.PriceBefore(item) != null);
                long? Was(ShopVariant v) => Now(v) < v.Price(item) ? v.Price(item) : null;
                var prices = offered.Select(Now).ToList();
                var before = offered.Select(v => v.Price(item)).ToList();
                bool? onSale = offered.Any(v => Was(v) != null) ? true : null;
                var words = offers.Count == 0 ? null : ShopOffers.WordsFor(offers, item.ShopItemId, item.ShopCategoryId, onSale == true);
                long? was = onSale == true && prices.Distinct().Count() == 1 && before.Distinct().Count() == 1 ? before[0] : null;
                var promise = gone.Contains(item.ShopItemId) ? past[item.ShopItemId] : null;
                var preorderFrom = promise is { Preorder: true } ? promise.ReadyFrom : null;
                var soldOut = offered.All(v => v.IsSoldOut);
                var note = item.NoteLabel == null ? null : new PublishedItemNote(item.NoteLabel, item.NoteRequired);
                var document = new PublishedShopItem(item.ShopItemId, item.Slug, item.Name, item.Summary, item.Description, category?.Slug, category?.Name,
                    item.Kind, prices.Min(), ShopMoney.Currency, shown, ShopOptions.Read(item.OptionsJson),
                    [.. offered.Select(v => new PublishedVariant(v.ShopVariantId, v.Key, Now(v), v.IsSoldOut ? true : null) { WasCents = Was(v), Gtin = v.Barcode })],
                    ShopOptions.ReadAddOns(item.AddOnsJson), note, item.Pickup, item.Delivery, item.Shipping, item.TracksStock ? true : null,
                    item.PrepMinutes, item.DurationMinutes)
                {
                    ServicePlace = item.Kind == ShopItemKinds.Service ? item.ServicePlace ?? ShopServicePlaces.Shop : null,
                    DepositCents = item.Kind == ShopItemKinds.Service && item.DepositCents is { } deposit && deposit < prices.Min() ? deposit : null,
                    PreorderFrom = soldOut ? null : preorderFrom,
                    Backorder = !soldOut && promise is { Preorder: false } ? true : null,
                    Offer = words,
                    NoTell = setting.TellWhenBack || item.Kind == ShopItemKinds.Service ? null : true,
                    Asks = item.TracksStock && !soldOut && (fewLeft || past.GetValueOrDefault(item.ShopItemId) != null) ? true : null,
                };
                var json = JsonSerializer.Serialize(document, Json);
                var rev = Mark(json);
                documents.Add(new PublishedItemDocument(item.ShopItemId, rev, json, item.EdgeRev));
                cards.Add(new PublishedItemCard(item.ShopItemId, item.Slug, item.Name, item.Summary, category?.Slug, prices.Min(),
                    prices.Max() > prices.Min() ? true : null, soldOut ? true : null, item.Kind == ShopItemKinds.Service ? item.Kind : null,
                    shown.FirstOrDefault(), rev) { DurationMinutes = item.Kind == ShopItemKinds.Service ? item.DurationMinutes : null, OnSale = onSale, WasCents = was, PreorderFrom = soldOut ? null : preorderFrom, Offer = words });
            }

            // Only the headings with something under them have a page
            var used = cards.Select(c => c.Category).Where(c => c != null).ToHashSet(StringComparer.Ordinal);
            return new ShopPublication(
                new PublishedCatalog(ShopMoney.Currency,
                    [.. categories.Where(c => !c.IsHidden && used.Contains(c.Slug)).Select(c => new PublishedShopCategory(c.ShopCategoryId, c.Slug, c.Name, c.Description))],
                    cards),
                documents);
        }

        /// <summary>Of these items, the ones no shown location has any of: every combination on offer is counted everywhere it is sold, and at nought</summary>
        private static async Task<HashSet<Guid>> NoneLeftAsync(this ElysianContext context, IReadOnlyList<Guid> items, CancellationToken cancellationToken)
        {
            var places = await context.BusinessLocations.AsNoTracking().Where(l => !l.IsHidden).Select(l => l.BusinessLocationId).ToListAsync(cancellationToken);
            var variants = await context.ShopVariants.AsNoTracking().Where(v => items.Contains(v.ShopItemId) && !v.IsHidden && !v.IsSoldOut)
                .Select(v => new { v.ShopItemId, v.ShopVariantId }).ToListAsync(cancellationToken);
            var ids = variants.Select(v => v.ShopVariantId).ToList();
            var stock = (await context.ShopStock.AsNoTracking().Where(s => ids.Contains(s.ShopVariantId)).ToListAsync(cancellationToken))
                .ToDictionary(s => (s.ShopVariantId, s.BusinessLocationId));
            bool None(Guid variant) => places.Count > 0 && places.All(p => stock.GetValueOrDefault((variant, p)) is { } s && (s.NotSold || s.IsSoldOut || s.Available <= 0));
            return [.. variants.GroupBy(v => v.ShopItemId).Where(g => g.All(v => None(v.ShopVariantId))).Select(g => g.Key)];
        }

        /// <summary>
        /// Published content that says whether the site has things for sale: how many, and a mark made from all
        /// of them, so changing one makes a new version and the edge draws its pages again. With none the key
        /// is left out, so a site that sells nothing publishes exactly what it would have before there was a
        /// catalogue.
        /// </summary>
        /// <param name="ordering">
        /// Some way of ordering is switched on, so the site draws its cart. Left out of what is published when
        /// it isn't; a site with nothing for sale says nothing about ordering either.
        /// </param>
        /// <param name="tips">Which of the ways ask for a tip, so a cart can leave room for the question. Left out when none does.</param>
        public static string WithCatalog(string contentJson, PublishedCatalog catalog, IReadOnlyList<string>? ways = null, IReadOnlyList<string>? tips = null)
        {
            if (catalog.Items.Count == 0 && !contentJson.Contains($"\"{ContentKey}\"", StringComparison.Ordinal))
            {
                return contentJson;
            }
            var root = JsonNode.Parse(contentJson)!.AsObject();
            root.Remove(ContentKey);
            if (catalog.Items.Count > 0)
            {
                var key = new JsonObject { ["items"] = catalog.Items.Count, ["rev"] = Mark(catalog.ToJson()) };
                // The ways an order can reach a customer, when there are any: the site draws its cart, and an
                // item's page says only the ways that are both its own and the shop's
                if (ways is { Count: > 0 })
                {
                    key["ordering"] = true;
                    key["ways"] = new JsonArray([.. ways.Select(w => (JsonNode)w)]);
                    if (tips is { Count: > 0 })
                    {
                        key["tips"] = new JsonArray([.. tips.Select(w => (JsonNode)w)]);
                    }
                }
                root[ContentKey] = key;
            }
            return root.ToJsonString(SiteTemplate.JsonOptions);
        }

        /// <summary>
        /// Writes a shop's list for one version, and first the page of every item the edge doesn't have as it
        /// now is. An item's page is kept under a mark made from what it says, so one that hasn't changed is
        /// not written again, and an older version of the site still finds the pages it was published with.
        /// </summary>
        public static async Task WriteShopAsync(this ISiteContentEdge edge, ElysianContext context, string tenantIdentifier, int version, CancellationToken cancellationToken)
        {
            var shop = await context.PublishedShopAsync(cancellationToken);
            if (shop.Catalog.Items.Count == 0)
            {
                return;
            }

            var changed = shop.Items.Where(i => i.Rev != i.Written).ToList();
            if (changed.Count > 0)
            {
                await edge.WriteShopItemsAsync(tenantIdentifier, [.. changed.Select(i => (i.Id, i.Rev, i.Json))], cancellationToken);
                // Noted only once the edge has them: cut off before this, the next publish writes them again
                var ids = changed.Select(i => i.Id).ToList();
                var marks = changed.ToDictionary(i => i.Id, i => i.Rev);
                foreach (var row in await context.ShopItems.Where(i => ids.Contains(i.ShopItemId)).ToListAsync(cancellationToken))
                {
                    row.EdgeRev = marks[row.ShopItemId];
                }
                await context.SaveChangesAsync(cancellationToken);
            }
            await edge.WriteCatalogAsync(tenantIdentifier, version, shop.Catalog.ToJson(), cancellationToken);
        }
    }
}
