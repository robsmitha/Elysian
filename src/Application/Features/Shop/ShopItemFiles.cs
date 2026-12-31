using System.Globalization;
using System.Text;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Studio.Commands;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Shop
{
    /// <param name="Text">The file's words; the page adds the mark that tells Excel they are UTF-8</param>
    public sealed record ShopItemsFile(string FileName, string Text);

    /// <summary>
    /// A shop's items as a file: the layout of our own that a download is written in and an import reads
    /// exactly. One row for each combination, the rows of one item together; what is the item's own is on the
    /// first of them.
    /// </summary>
    public static class ShopItemFiles
    {
        public const string Item = "Item";
        public const string WebAddress = "Web address";
        public const string Category = "Category";
        public const string Price = "Price";
        public const string SalePrice = "Sale price";
        public const string Line = "Line under its name";
        public const string Description = "Description";
        public const string Sku = "SKU";
        public const string Barcode = "Barcode";
        public const string Cost = "Cost";
        public const string Supplier = "Supplier";
        public const string SupplierCode = "Supplier's code";
        public const string HowMany = "How many";
        public const string Photos = "Photo addresses";
        public const string OnSite = "On your site";
        public const string Tax = "Sales tax";
        public const string Pickup = "Pickup";
        public const string Delivery = "Delivery";
        public const string Shipping = "Shipping";

        /// <summary>How the template's own rows start: they show how it is filled in, and are left out when it is imported</summary>
        public const string Example = "Example: ";

        /// <summary>The template: every column, and two items showing how one with sizes and one without are written</summary>
        public static string Template(IReadOnlyList<string> locations)
        {
            var columns = Columns(locations);
            string Written(params (string Column, string Value)[] cells) => Row(columns.Select(c =>
                cells.FirstOrDefault(x => x.Column == c || (x.Column == HowMany && c.StartsWith(HowMany, StringComparison.Ordinal))).Value));
            return Row(columns)
                + Written((Item, $"{Example}Sourdough loaf"), (Category, "Bread"), (Price, "8.00"), (Description, "Flour, water, salt, and two days."), (Sku, "LOAF"), (HowMany, "12"),
                    (Photos, "https://www.example.com/loaf.jpg"), (OnSite, "Yes"), (Tax, "Yes"), (Pickup, "Yes"), (Delivery, "Yes"), (Shipping, "No"))
                + Written((Item, $"{Example}T-shirt"), (Category, "Clothes"), (Price, "20.00"), (Choice(1), "Size"), (Option(1), "Small"), (Choice(2), "Color"), (Option(2), "Red"), (Sku, "TEE-S-R"), (HowMany, "5"))
                + Written((Item, $"{Example}T-shirt"), (Price, "22.00"), (Choice(1), "Size"), (Option(1), "Large"), (Choice(2), "Color"), (Option(2), "Red"), (Sku, "TEE-L-R"), (HowMany, "3"));
        }

        public static string Choice(int number) => $"Choice {number}";

        public static string Option(int number) => $"Option {number}";

        public static string HowManyAt(string location) => $"{HowMany} at {location}";

        /// <summary>The columns, in order. A shop with several locations has a count for each.</summary>
        public static IReadOnlyList<string> Columns(IReadOnlyList<string> locations) =>
        [
            Item, Category, Price, SalePrice, Description, Line,
            .. Enumerable.Range(1, ShopItem.MaxOptionGroups).SelectMany(n => new[] { Choice(n), Option(n) }),
            Sku, Barcode, Cost, Supplier, SupplierCode, .. locations.Count > 1 ? locations.Select(HowManyAt) : [HowMany],
            Photos, OnSite, Tax, Pickup, Delivery, Shipping, WebAddress,
        ];

        public static string Row(IEnumerable<string?> cells) => string.Join(',', cells.Select(StudioContactFiles.Cell)) + "\r\n";

        internal static string? Money(long? cents) => cents is { } c ? (c / 100m).ToString("0.00", CultureInfo.InvariantCulture) : null;

        private static string YesNo(bool value) => value ? "Yes" : "No";

        /// <param name="counts">What a location can still sell of a combination; null where it isn't counted</param>
        public static string Csv(IReadOnlyList<ShopItem> items, IReadOnlyDictionary<Guid, string> categories, IReadOnlyList<ShopLocationName> locations,
            Func<Guid, Guid, int?> counts, Func<Guid, IEnumerable<string>> photos, IReadOnlyDictionary<Guid, string>? suppliers = null)
        {
            var text = new StringBuilder(Row(Columns([.. locations.Select(l => l.Name)])));
            foreach (var item in items)
            {
                var groups = ShopOptions.Read(item.OptionsJson);
                var first = true;
                foreach (var variant in item.Variants.Where(v => !v.IsDeleted).OrderBy(v => v.SortOrder).ThenBy(v => v.ShopVariantId))
                {
                    var picked = variant.Key.Length == 0 ? [] : variant.Key.Split('.');
                    string? Own(string? value) => first ? value : null;
                    text.Append(Row(
                    [
                        item.Name, Own(item.ShopCategoryId is { } id ? categories.GetValueOrDefault(id) : null), Money(variant.Price(item)),
                        Money(variant.PriceCents != null ? variant.SalePriceCents : item.SalePriceCents), Own(item.Description), Own(item.Summary),
                        .. Enumerable.Range(0, ShopItem.MaxOptionGroups).SelectMany(n => new[]
                        {
                            n < groups.Count ? groups[n].Name : null,
                            n < groups.Count && n < picked.Length ? groups[n].Values.FirstOrDefault(v => v.Id == picked[n])?.Name : null,
                        }),
                        variant.Sku, variant.Barcode, Money(variant.CostCents),
                        Own(item.ShopSupplierId is { } from ? suppliers?.GetValueOrDefault(from) : null), variant.SupplierCode,
                        .. locations.Count == 0 ? [null] : locations.Select(l => item.TracksStock ? counts(variant.ShopVariantId, l.Id)?.ToString(CultureInfo.InvariantCulture) : null),
                        Own(string.Join(" ", photos(item.ShopItemId))), Own(YesNo(item.Status == ShopItemStatuses.Active)), Own(YesNo(item.Taxable)),
                        Own(YesNo(item.Pickup)), Own(YesNo(item.Delivery)), Own(YesNo(item.Shipping)), item.Slug,
                    ]));
                    first = false;
                }
            }
            return text.ToString();
        }
    }

    /// <summary>Some of the shop's items as a file, or all of them. Services aren't in it: there is nothing to import them back into.</summary>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record DownloadShopItemsQuery(IReadOnlyList<Guid>? Ids = null) : IRequest<ShopItemsFile>;

    public class DownloadShopItemsQueryValidator : AbstractValidator<DownloadShopItemsQuery>
    {
        public DownloadShopItemsQueryValidator() =>
            RuleFor(v => v.Ids).Must(ids => (ids?.Count ?? 0) <= ShopItem.MaxPerSite).WithMessage($"Choose between 1 and {ShopItem.MaxPerSite} items.");
    }

    public class DownloadShopItemsQueryHandler(ElysianContext context, ShopCatalogReader reader, TimeProvider? timeProvider = null) : IRequestHandler<DownloadShopItemsQuery, ShopItemsFile>
    {
        public const string OnlyServices = "Services can't be put in a file, and those are all you chose.";

        public async Task<ShopItemsFile> Handle(DownloadShopItemsQuery request, CancellationToken cancellationToken)
        {
            var ids = request.Ids ?? [];
            var items = await context.ShopItems.AsNoTracking().Include(i => i.Variants)
                .Where(i => i.Kind == ShopItemKinds.Good && (ids.Count == 0 || ids.Contains(i.ShopItemId)))
                .OrderBy(i => i.SortOrder).ThenBy(i => i.Name).ThenBy(i => i.ShopItemId).ToListAsync(cancellationToken);
            if (items.Count == 0 && ids.Count > 0)
            {
                throw new ConflictException(OnlyServices);
            }
            var categories = await context.ShopCategories.AsNoTracking().ToDictionaryAsync(c => c.ShopCategoryId, c => c.Name, cancellationToken);
            var locations = await context.ShopLocationNamesAsync(cancellationToken);
            var stock = (await context.ShopStock.AsNoTracking().Select(s => new { s.ShopVariantId, s.BusinessLocationId, s.Available }).ToListAsync(cancellationToken))
                .ToDictionary(s => (s.ShopVariantId, s.BusinessLocationId), s => s.Available);
            var photos = await reader.PhotosAsync([.. items.Select(i => i.ShopItemId)], cancellationToken);

            var text = ShopItemFiles.Csv(items, categories, locations, (variant, place) => stock.GetValueOrDefault((variant, place)),
                item => photos[item].Where(p => p.SrcBase != null && p.Widths.Count > 0).Select(p => $"{p.SrcBase}/{p.Widths[^1]}.webp"),
                await context.ShopSuppliers.AsNoTracking().ToDictionaryAsync(s => s.ShopSupplierId, s => s.Name, cancellationToken));
            return new($"items-{(timeProvider ?? TimeProvider.System).GetUtcNow():yyyy-MM-dd}.csv", text);
        }
    }
}
