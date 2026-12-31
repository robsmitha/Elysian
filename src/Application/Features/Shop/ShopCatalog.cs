using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Stays;
using Elysian.Application.Features.Stories;
using Elysian.Application.Features.Testimonials;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    // ---- What a customer chooses between, and paid extras: kept on the item as JSON

    /// <summary>One thing to pick of a choice: "Large"</summary>
    public sealed record ShopOptionValue(string Id, string Name);

    /// <summary>One choice an item asks for: "Size", with its values in the order they are offered</summary>
    public sealed record ShopOptionGroup(string Id, string Name, IReadOnlyList<ShopOptionValue> Values);

    /// <summary>One paid extra: "Gift wrap", for an amount that may be nothing</summary>
    public sealed record ShopAddOn(string Id, string Name, long PriceCents, bool SoldOut = false);

    /// <summary>A set of extras a customer picks from: at least <paramref name="Min"/> of them and at most <paramref name="Max"/></summary>
    public sealed record ShopAddOnGroup(string Id, string Name, int Min, int Max, IReadOnlyList<ShopAddOn> Items);

    // ---- The same, as the admin app sends them: an id is the one it was given, or left out for something new

    public sealed record ShopOptionValueInput(string? Id, string? Name);

    public sealed record ShopOptionGroupInput(string? Id, string? Name, IReadOnlyList<ShopOptionValueInput>? Values);

    public sealed record ShopAddOnInput(string? Id, string? Name, long PriceCents, bool SoldOut = false);

    public sealed record ShopAddOnGroupInput(string? Id, string? Name, int Min, int Max, IReadOnlyList<ShopAddOnInput>? Items);

    /// <summary>What there is to choose on an item, read, checked and turned into the combinations it can be bought in</summary>
    public static class ShopOptions
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public const int MaxNameLength = 60;

        public static IReadOnlyList<ShopOptionGroup> Read(string? json) => Parse<List<ShopOptionGroup>>(json) ?? [];

        public static IReadOnlyList<ShopAddOnGroup> ReadAddOns(string? json) => Parse<List<ShopAddOnGroup>>(json) ?? [];

        public static string? ToJson(IReadOnlyList<ShopOptionGroup> groups) => groups.Count == 0 ? null : JsonSerializer.Serialize(groups, Json);

        public static string? ToJson(IReadOnlyList<ShopAddOnGroup> groups) => groups.Count == 0 ? null : JsonSerializer.Serialize(groups, Json);

        private static T? Parse<T>(string? json) where T : class
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }
            try
            {
                return JsonSerializer.Deserialize<T>(json, Json);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>A short id of our own making: never one a browser chose, so it is safe in a key and in a page</summary>
        public static string NewId() => Guid.NewGuid().ToString("N")[..8];

        /// <summary>What is wrong with the choices as typed, in words for the owner; null when nothing is</summary>
        public static string? Problem(IReadOnlyList<ShopOptionGroupInput>? groups)
        {
            groups ??= [];
            if (groups.Count > ShopItem.MaxOptionGroups)
            {
                return $"An item can have up to {ShopItem.MaxOptionGroups} choices, such as size and colour.";
            }
            var combinations = 1;
            foreach (var group in groups)
            {
                var name = SiteTestimonials.CleanLine(group.Name);
                if (name == null)
                {
                    return "Give each choice a name, such as Size.";
                }
                if (name.Length > MaxNameLength)
                {
                    return $"A choice's name must be {MaxNameLength} characters or fewer.";
                }
                var values = group.Values ?? [];
                if (values.Count == 0)
                {
                    return $"Add at least one option to {name}, or remove it.";
                }
                if (values.Count > ShopItem.MaxOptionValues)
                {
                    return $"{name} can have up to {ShopItem.MaxOptionValues} options.";
                }
                var names = values.Select(v => SiteTestimonials.CleanLine(v.Name)).ToList();
                if (names.Any(n => n == null))
                {
                    return $"Give each option of {name} a name.";
                }
                if (names.Any(n => n!.Length > MaxNameLength))
                {
                    return $"An option's name must be {MaxNameLength} characters or fewer.";
                }
                if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
                {
                    return $"{name} has the same option twice.";
                }
                combinations *= values.Count;
            }
            if (groups.Select(g => SiteTestimonials.CleanLine(g.Name)).Distinct(StringComparer.OrdinalIgnoreCase).Count() != groups.Count)
            {
                return "Two choices have the same name.";
            }
            return combinations > ShopItem.MaxVariants
                ? $"That makes {combinations} combinations, and an item can have up to {ShopItem.MaxVariants}. Remove an option or a choice."
                : null;
        }

        /// <summary>
        /// The choices as they are kept. Something that was there keeps its id, so the combinations made of
        /// it keep their prices; anything new is given one. An id that isn't one of the item's own is not trusted.
        /// </summary>
        public static IReadOnlyList<ShopOptionGroup> Clean(IReadOnlyList<ShopOptionGroupInput>? groups, IReadOnlyList<ShopOptionGroup> current)
        {
            var groupIds = current.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
            var valueIds = current.SelectMany(g => g.Values).Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
            var used = new HashSet<string>(StringComparer.Ordinal);
            string Keep(string? id, HashSet<string> known) => id != null && known.Contains(id) && used.Add(id) ? id : NewId();

            return [.. (groups ?? []).Select(g => new ShopOptionGroup(Keep(g.Id, groupIds), SiteTestimonials.CleanLine(g.Name)!,
                [.. (g.Values ?? []).Select(v => new ShopOptionValue(Keep(v.Id, valueIds), SiteTestimonials.CleanLine(v.Name)!))]))];
        }

        /// <summary>Every combination of the choices, as keys, in the order a list shows them. One empty key when there is nothing to choose.</summary>
        public static IReadOnlyList<string> Keys(IReadOnlyList<ShopOptionGroup> groups)
        {
            IEnumerable<string> keys = [string.Empty];
            foreach (var group in groups)
            {
                var values = group.Values;
                keys = keys.SelectMany(key => values.Select(v => key.Length == 0 ? v.Id : $"{key}.{v.Id}")).ToList();
            }
            return [.. keys];
        }

        /// <summary>A combination in words: "Large, Red". Empty for an item with nothing to choose.</summary>
        public static string Label(IReadOnlyList<ShopOptionGroup> groups, string key)
        {
            if (key.Length == 0)
            {
                return string.Empty;
            }
            var ids = key.Split('.');
            return string.Join(", ", groups.Select((g, i) => i < ids.Length ? g.Values.FirstOrDefault(v => v.Id == ids[i])?.Name : null).Where(n => n != null));
        }

        /// <summary>What is wrong with the extras as typed, in words for the owner; null when nothing is</summary>
        public static string? Problem(IReadOnlyList<ShopAddOnGroupInput>? groups)
        {
            groups ??= [];
            if (groups.Count > ShopItem.MaxAddOnGroups)
            {
                return $"An item can have up to {ShopItem.MaxAddOnGroups} sets of extras.";
            }
            foreach (var group in groups)
            {
                var name = SiteTestimonials.CleanLine(group.Name);
                if (name == null)
                {
                    return "Give each set of extras a name, such as Add a card.";
                }
                if (name.Length > MaxNameLength)
                {
                    return $"A name must be {MaxNameLength} characters or fewer.";
                }
                var items = group.Items ?? [];
                if (items.Count == 0)
                {
                    return $"Add at least one extra to {name}, or remove it.";
                }
                if (items.Count > ShopItem.MaxAddOns)
                {
                    return $"{name} can have up to {ShopItem.MaxAddOns} extras.";
                }
                var names = items.Select(v => SiteTestimonials.CleanLine(v.Name)).ToList();
                if (names.Any(n => n == null))
                {
                    return $"Give each extra in {name} a name.";
                }
                if (names.Any(n => n!.Length > MaxNameLength))
                {
                    return $"An extra's name must be {MaxNameLength} characters or fewer.";
                }
                if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count)
                {
                    return $"{name} has the same extra twice.";
                }
                if (items.Any(i => i.PriceCents < 0 || i.PriceCents > ShopItem.MaxPriceCents))
                {
                    return $"An extra costs between nothing and {ShopMoney.Format(ShopItem.MaxPriceCents)}.";
                }
                if (group.Min < 0 || group.Max < 1 || group.Min > group.Max || group.Max > items.Count)
                {
                    return $"{name}: say how many a customer may choose, from none up to all {items.Count}.";
                }
            }
            return null;
        }

        public static IReadOnlyList<ShopAddOnGroup> Clean(IReadOnlyList<ShopAddOnGroupInput>? groups, IReadOnlyList<ShopAddOnGroup> current)
        {
            var groupIds = current.Select(g => g.Id).ToHashSet(StringComparer.Ordinal);
            var itemIds = current.SelectMany(g => g.Items).Select(v => v.Id).ToHashSet(StringComparer.Ordinal);
            var used = new HashSet<string>(StringComparer.Ordinal);
            string Keep(string? id, HashSet<string> known) => id != null && known.Contains(id) && used.Add(id) ? id : NewId();

            return [.. (groups ?? []).Select(g => new ShopAddOnGroup(Keep(g.Id, groupIds), SiteTestimonials.CleanLine(g.Name)!, g.Min, g.Max,
                [.. (g.Items ?? []).Select(i => new ShopAddOn(Keep(i.Id, itemIds), SiteTestimonials.CleanLine(i.Name)!, i.PriceCents, i.SoldOut))]))];
        }
    }

    public static class ShopMoney
    {
        /// <summary>Every shop sells in US dollars for now: one place to change when that stops being so</summary>
        public const string Currency = "usd";

        /// <summary>"$12.50", or "$12" for a whole amount</summary>
        public static string Format(long cents) =>
            cents % 100 == 0 ? (cents / 100m).ToString("$#,##0", CultureInfo.GetCultureInfo("en-US")) : (cents / 100m).ToString("$#,##0.00", CultureInfo.GetCultureInfo("en-US"));
    }

    // ---- What the admin app is shown

    /// <param name="Items">How many items are listed under it, on the site or not</param>
    public sealed record ShopCategoryModel(Guid Id, string Slug, string Name, string? Description, bool Hidden, int Items);

    /// <summary>An item as a list shows it</summary>
    /// <param name="FromCents">The least it can be bought for, among the combinations on offer</param>
    /// <param name="Varies">Some combination costs more than that</param>
    /// <param name="SoldOut">Nothing of it can be bought: every combination on offer is marked sold out</param>
    /// <param name="Variants">How many combinations it is offered in</param>
    public sealed record ShopItemSummaryModel(Guid Id, string Slug, string Name, Guid? CategoryId, string Kind, string Status, long FromCents, bool Varies,
        bool SoldOut, int Variants, StayPhotoModel? Photo, int Photos, DateTimeOffset ModifiedAt)
    {
        /// <summary>Every SKU and barcode of it, so the list can be searched by one</summary>
        public IReadOnlyList<string> Codes { get; init; } = [];

        /// <summary>It is running low at some location</summary>
        public bool Low { get; init; }

        /// <summary>It is on sale now, from this much; null when it isn't</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public long? SaleFromCents { get; init; }
    }

    /// <summary>One of the shop's locations, for a page that asks how many each has</summary>
    public sealed record ShopLocationName(Guid Id, string Name);

    /// <summary>The limits the catalogue's screens work within, and what they offer to choose from</summary>
    public sealed record ShopCatalogLimits(int MaxItems, int MaxCategories, int MaxPhotos, int MaxOptionGroups, int MaxOptionValues, int MaxVariants,
        int MaxAddOnGroups, int MaxAddOns, long MaxPriceCents, string Currency, string PhotoCategory);

    /// <param name="Categories">In the order the site lists them</param>
    /// <param name="Items">Every item, in the order the site lists them within its heading</param>
    /// <param name="OnSite">False when a change is saved and the live site doesn't show it yet</param>
    /// <param name="Address">The site's address, for a link to its pages, or null for a site with none</param>
    public sealed record ShopCatalogModel(IReadOnlyList<ShopCategoryModel> Categories, IReadOnlyList<ShopItemSummaryModel> Items, bool OnSite, string? Address,
        ShopCatalogLimits Limits)
    {
        /// <summary>The site can book services: the catalogue offers to add one</summary>
        public bool Services { get; init; }

        /// <summary>Where the shop sells from, in its own order</summary>
        public IReadOnlyList<ShopLocationName> Locations { get; init; } = [];
    }

    /// <param name="Label">The combination in words: "Large, Red"; empty for an item with nothing to choose</param>
    /// <param name="PriceCents">A price of its own; null when it costs what the item does</param>
    /// <param name="CostCents">What it cost the shop. Only ever in what an owner or an editor is sent.</param>
    public sealed record ShopVariantModel(Guid Id, string Key, string Label, long? PriceCents, string? Sku, bool Hidden, bool SoldOut, string? Barcode = null, long? CostCents = null)
    {
        /// <summary>What it costs while the item is on sale, for one with a price of its own</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public long? SalePriceCents { get; init; }

        /// <summary>What its supplier calls it</summary>
        public string? SupplierCode { get; init; }
    }

    /// <summary>An item's sale, whether or not it has begun</summary>
    /// <param name="On">The site and the cart have the sale price now</param>
    public sealed record ShopItemSaleModel(long? PriceCents, DateOnly? StartsOn, DateOnly? EndsOn, bool On);

    /// <summary>What an item does when it runs out, and at how many it is running low</summary>
    /// <param name="LowStockAt">Its own number; null for the shop's</param>
    /// <param name="ShopLowStockAt">The shop's number; null when it has none</param>
    /// <param name="Waiting">For a preorder: the customers waiting for it; null when nobody is</param>
    public sealed record ShopItemWhenOutModel(string WhenOut, int? LeadDays, DateOnly? AvailableOn, int? MostPastZero, int? LowStockAt, int? ShopLowStockAt, ShopItemWaiting? Waiting);

    /// <param name="SiteAddress">The site's address, for a link to the item's page, or null for a site with none</param>
    public sealed record ShopItemModel(Guid Id, string Slug, string Name, string? Summary, string? Description, Guid? CategoryId, string Kind, string Status,
        long PriceCents, bool Taxable, bool TracksStock, string? NoteLabel, bool NoteRequired, bool Pickup, bool Delivery, bool Shipping, int? PrepMinutes,
        int? DurationMinutes, IReadOnlyList<ShopOptionGroup> Options, IReadOnlyList<ShopVariantModel> Variants, IReadOnlyList<ShopAddOnGroup> AddOns,
        IReadOnlyList<StayPhotoModel> Photos, DateTimeOffset ModifiedAt, bool OnSite, string? SiteAddress,
        IReadOnlyList<ShopCategoryModel> Categories, ShopCatalogLimits Limits)
    {
        /// <summary>For a service: where it is done, one of <see cref="ShopServicePlaces"/></summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string? ServicePlace { get; init; }

        /// <summary>For a service: what is paid online to book it, when that is less than its price. Null when it is paid for in full.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public long? DepositCents { get; init; }

        /// <summary>Its sale price and days. Null for an item that has none.</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ShopItemSaleModel? Sale { get; init; }

        /// <summary>Null for a service, which has no stock</summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public ShopItemWhenOutModel? RunningOut { get; init; }

        /// <summary>Where the shop sells from, in its own order</summary>
        public IReadOnlyList<ShopLocationName> Locations { get; init; } = [];


        /// <summary>Who it is bought from; null for nobody in particular</summary>
        public Guid? SupplierId { get; init; }    }

    public static partial class ShopCatalogs
    {
        public const string ItemNotFound = "That item isn't here any more.";
        public const string NotAService = "That is something you sell, not a service you book.";
        public const string NoServices = "Booking services isn't part of this site's plan.";
        public const string CategoryNotFound = "That category isn't here any more.";
        public const string TooManyItems = "Your shop has 500 items, which is the most it can hold. Delete one before adding another.";
        public const string TooManyCategories = "Your shop has 40 categories, which is the most it can hold. Delete one before adding another.";
        public const string SlugTaken = "Something else already has that address. Choose a different one.";
        public const string NoSuchPhoto = "One of those photos isn't in your library any more. Choose another or remove it.";
        public const string NoSuchLocation = "One of those locations isn't here any more. Reload the page and try again.";
        public const string NoSuchCategory = "That category isn't here any more. Choose another.";
        public const string NeedsPrice = "Give this item a price before putting it on your site.";
        public const string NeedsWay = "Say at least one way a customer can get this item: pickup, delivery or shipping.";
        public const string NoSuchVariant = "One of those combinations isn't on this item any more. Reload the page and try again.";
        public const string AllHidden = "At least one combination has to be on offer. Hide the item instead.";

        /// <summary>The collection an item's photos are filed under in the site's library. Every shop template has it.</summary>
        public const string PhotoCategory = "products";

        public static readonly ShopCatalogLimits Limits = new(ShopItem.MaxPerSite, ShopCategory.MaxPerSite, ShopItem.MaxPhotos, ShopItem.MaxOptionGroups,
            ShopItem.MaxOptionValues, ShopItem.MaxVariants, ShopItem.MaxAddOnGroups, ShopItem.MaxAddOns, ShopItem.MaxPriceCents, ShopMoney.Currency, PhotoCategory);

        [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$")]
        private static partial Regex SlugPattern();

        public static bool IsSlug(string? slug, int max) => !string.IsNullOrEmpty(slug) && slug.Length <= max && SlugPattern().IsMatch(slug);

        public static string SlugFrom(string name, string fallback)
        {
            var slug = StorySlugs.FromTitle(name);
            return slug == "story" ? fallback : slug;
        }

        /// <summary><paramref name="slug"/>, or it with "-2", "-3"... when one of <paramref name="taken"/> already is it</summary>
        public static string Unique(string slug, IReadOnlyCollection<string> taken)
        {
            if (!taken.Contains(slug))
            {
                return slug;
            }
            for (var n = 2; ; n++)
            {
                var candidate = $"{slug}-{n}";
                if (!taken.Contains(candidate))
                {
                    return candidate;
                }
            }
        }

        public static async Task<string> UniqueItemSlugAsync(this ElysianContext context, string slug, CancellationToken cancellationToken) =>
            Unique(slug, await context.ShopItems.Where(i => i.Slug == slug || i.Slug.StartsWith(slug + "-")).Select(i => i.Slug).ToListAsync(cancellationToken));

        public static async Task<string> UniqueCategorySlugAsync(this ElysianContext context, string slug, CancellationToken cancellationToken) =>
            Unique(slug, await context.ShopCategories.Where(c => c.Slug == slug || c.Slug.StartsWith(slug + "-")).Select(c => c.Slug).ToListAsync(cancellationToken));

        /// <summary>One of this site's items, with its combinations. Another site's is not found: the tenant filter leaves it out.</summary>
        public static async Task<ShopItem> ShopItemAsync(this ElysianContext context, Guid id, CancellationToken cancellationToken) =>
            await context.ShopItems.Include(i => i.Variants).FirstOrDefaultAsync(i => i.ShopItemId == id, cancellationToken) ?? throw new NotFoundException(ItemNotFound);

        public static async Task<ShopCategory> ShopCategoryAsync(this ElysianContext context, Guid id, CancellationToken cancellationToken) =>
            await context.ShopCategories.FirstOrDefaultAsync(c => c.ShopCategoryId == id, cancellationToken) ?? throw new NotFoundException(CategoryNotFound);

        /// <summary>What a combination costs: its own price, or the item's</summary>
        public static long Price(this ShopVariant variant, ShopItem item) => variant.PriceCents ?? item.PriceCents;

        /// <summary>The combinations on offer, in the order of the item's choices</summary>
        public static IReadOnlyList<ShopVariant> Offered(this ShopItem item) =>
            [.. item.Variants.Where(v => !v.IsDeleted && !v.IsHidden).OrderBy(v => v.SortOrder).ThenBy(v => v.ShopVariantId)];

        /// <summary>
        /// Makes an item's combinations match its choices. One that is still possible keeps its row, and so
        /// its price, its count and the orders that name it; a new one is added costing what the item does;
        /// one that can no longer be made is marked deleted, never removed.
        /// </summary>
        public static void Reconcile(this ShopItem item, IReadOnlyList<ShopOptionGroup> groups)
        {
            var keys = ShopOptions.Keys(groups);
            var current = item.Variants.Where(v => !v.IsDeleted).ToDictionary(v => v.Key, StringComparer.Ordinal);
            for (var i = 0; i < keys.Count; i++)
            {
                if (current.Remove(keys[i], out var kept))
                {
                    kept.SortOrder = i;
                }
                else
                {
                    item.Variants.Add(new ShopVariant { ShopVariantId = Guid.NewGuid(), ShopItemId = item.ShopItemId, Key = keys[i], SortOrder = i });
                }
            }
            foreach (var gone in current.Values)
            {
                gone.IsDeleted = true;
            }
        }

        public static ShopVariantModel ToModel(this ShopVariant variant, IReadOnlyList<ShopOptionGroup> groups) =>
            new(variant.ShopVariantId, variant.Key, ShopOptions.Label(groups, variant.Key), variant.PriceCents, variant.Sku, variant.IsHidden, variant.IsSoldOut,
                variant.Barcode, variant.CostCents) { SalePriceCents = variant.SalePriceCents, SupplierCode = variant.SupplierCode };

        public static ShopItemSummaryModel ToSummary(this ShopItem item, IEnumerable<StayPhotoModel> photos, bool low = false)
        {
            var offered = item.Offered();
            var prices = offered.Select(v => v.Price(item)).DefaultIfEmpty(item.PriceCents).ToList();
            var shown = photos.ToList();
            return new(item.ShopItemId, item.Slug, item.Name, item.ShopCategoryId, item.Kind, item.Status, prices.Min(), prices.Max() > prices.Min(),
                offered.Count > 0 && offered.All(v => v.IsSoldOut), offered.Count, shown.FirstOrDefault(), shown.Count, item.ModifiedAt)
            {
                Low = low,
                SaleFromCents = offered.Any(v => v.PriceBefore(item) != null) ? offered.Min(v => v.PriceNow(item)) : null,
                Codes = [.. item.Variants.Where(v => !v.IsDeleted).OrderBy(v => v.SortOrder).SelectMany(v => new[] { v.Sku, v.Barcode }).OfType<string>().Distinct()],
            };
        }

        public static async Task<IReadOnlyList<ShopLocationName>> ShopLocationNamesAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            await context.BusinessLocations.AsNoTracking().OrderBy(l => l.SortOrder).ThenBy(l => l.Name).Select(l => new ShopLocationName(l.BusinessLocationId, l.Name)).ToListAsync(cancellationToken);
    }
}
