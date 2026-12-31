using System.Globalization;
using Elysian.Application.Interfaces;

namespace Elysian.Application.Features.Shop
{
    /// <summary>
    /// What a Square account sells, as rows of our own layout: from there it is looked over, matched and added the
    /// way a file is. A row is a variation, and what is the item's own is on each of its rows.
    /// </summary>
    public static class SquareItems
    {
        public const string Id = "Square id";
        public const string Kind = "Kind";
        public const string Currency = "Currency";
        public const string InStock = "In stock";

        /// <summary>What Square calls something kept on a shelf. The rest are bookings, gift cards, tickets and donations.</summary>
        public static readonly IReadOnlySet<string> Things = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "REGULAR", "FOOD_AND_BEV", "DIGITAL" };

        /// <param name="counts">By variation and place: as Square writes it</param>
        public static (ShopImportSheet Sheet, ShopImportMapping Mapping) Sheet(SquareCatalog catalog, IReadOnlyList<SquareLocation> places,
            IReadOnlyDictionary<(string VariationId, string LocationId), string> counts, IReadOnlyList<ShopLocationName> locations)
        {
            var columns = new List<(string Heading, string Field)> { (Id, ShopImportFields.Id), (ShopItemFiles.Item, ShopImportFields.Name), (ShopItemFiles.Category, ShopImportFields.Category),
                (ShopItemFiles.Price, ShopImportFields.Price), (ShopItemFiles.Description, ShopImportFields.Description) };
            for (var n = 1; n <= Domain.Data.ShopItem.MaxOptionGroups; n++)
            {
                columns.AddRange([(ShopItemFiles.Choice(n), ShopImportFields.ChoiceName(n)), (ShopItemFiles.Option(n), ShopImportFields.ChoiceValue(n))]);
            }
            columns.AddRange([(ShopItemFiles.Sku, ShopImportFields.Sku), (ShopItemFiles.Barcode, ShopImportFields.Barcode), (ShopItemFiles.Photos, ShopImportFields.Photo), (ShopItemFiles.Tax, ShopImportFields.Tax),
                (Kind, ShopImportFields.Type), (Currency, ShopImportFields.Currency), (InStock, ShopImportFields.InStock)]);

            // Only the places that count something have a column
            var counted = places.Where(p => counts.Keys.Any(k => k.LocationId == p.Id)).ToList();
            var headings = counted.Select(p => ShopItemFiles.HowManyAt(p.Name)).ToList();
            var at = headings.Select(h => ShopImportNames.CountAt(h, ["howmanyat"], locations)!.Value).ToList();
            var known = at.Any(a => a.LocationId != null);
            var mapping = columns.Select((c, i) => new ShopImportColumn(i, c.Field))
                // Where some of the places are the shop's and some aren't, those that aren't are left for the owner to say
                .Concat(at.Select((a, i) => (a, Column: columns.Count + i)).Where(x => x.a.LocationId != null || !known).Select(x => new ShopImportColumn(x.Column, ShopImportFields.Count, x.a.LocationId, x.a.Sure)));

            var number = 1;
            var rows = catalog.Items.Where(i => !i.Archived).SelectMany(item =>
            {
                var options = Options(catalog, item);
                return item.Variations.Select(v => new ShopImportLine(++number,
                [
                    item.Id, item.Name, item.CategoryId is { } category ? catalog.Categories.GetValueOrDefault(category) ?? string.Empty : string.Empty, Price(v), item.Description ?? string.Empty,
                    .. Enumerable.Range(0, Domain.Data.ShopItem.MaxOptionGroups).SelectMany(n => n < options.Count ? new[] { options[n].Name, options[n].Of(v) } : [string.Empty, string.Empty]),
                    v.Sku?.Trim() ?? string.Empty, v.Upc?.Trim() ?? string.Empty,
                    string.Join(' ', item.ImageIds.Concat(v.ImageIds).Distinct().Select(i => catalog.Images.GetValueOrDefault(i)).OfType<string>()),
                    item.Taxable switch { true => "Yes", false => "No", _ => string.Empty }, item.ProductType, v.Currency ?? string.Empty, Out(v, places) ? "No" : string.Empty,
                    .. counted.Select(p => Count(v, p, counts)),
                ]));
            }).ToList();
            return (new([.. columns.Select(c => c.Heading), .. headings], rows), new(SquareAccountImportSource.SourceKey, ShopImportMatchedBy.Layout, [.. mapping]));
        }

        /// <summary>Whether a place counts how many it has of something</summary>
        public static bool CountedAt(SquareVariation variation, string placeId) => variation.CountedAt.TryGetValue(placeId, out var own) ? own : variation.Counted;

        /// <summary>What there is to choose, and which each variation is</summary>
        private static IReadOnlyList<(string Name, Func<SquareVariation, string> Of)> Options(SquareCatalog catalog, SquareItem item)
        {
            if (item.Variations.Count < 2 && item.OptionIds.Count == 0)
            {
                return [];
            }
            var made = item.OptionIds.Where(id => catalog.Options.ContainsKey(id) && item.Variations.Any(v => v.Options.ContainsKey(id))).ToList();
            // Named one by one instead of by size and color, or by more of those than an item here can have
            return made.Count is 0 or > Domain.Data.ShopItem.MaxOptionGroups
                ? item.Variations.Count < 2 ? [] : [("Option", v => v.Name ?? string.Empty)]
                : [.. made.Select(id => (catalog.Options[id].Name, new Func<SquareVariation, string>(v => v.Options.TryGetValue(id, out var value) ? catalog.Options[id].Values.GetValueOrDefault(value) ?? string.Empty : string.Empty)))];
        }

        /// <summary>In dollars and cents. Of another currency only the name matters: its items are refused.</summary>
        private static string Price(SquareVariation variation) => variation.Amount is { } cents ? (cents / 100m).ToString("0.00", CultureInfo.InvariantCulture) : string.Empty;

        /// <summary>Marked sold out at every place, and counted at none: a count says it better where there is one</summary>
        private static bool Out(SquareVariation variation, IReadOnlyList<SquareLocation> places) =>
            places.Count > 0 && places.All(p => variation.SoldOutAt.Contains(p.Id) && !CountedAt(variation, p.Id));

        private static string Count(SquareVariation variation, SquareLocation place, IReadOnlyDictionary<(string, string), string> counts)
        {
            if (!CountedAt(variation, place.Id))
            {
                return string.Empty;
            }
            // Square says to take what is marked sold out as none, whatever was counted
            return variation.SoldOutAt.Contains(place.Id) ? "0" : counts.GetValueOrDefault((variation.Id, place.Id)) ?? string.Empty;
        }
    }
}
