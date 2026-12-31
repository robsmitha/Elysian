using System.Text.RegularExpressions;

namespace Elysian.Application.Features.Shop
{
    /// <summary>
    /// One place items come from. It knows its own file by the headings, and puts its rows into the shape every
    /// source shares (<see cref="ShopImportValues"/>). Nothing after that, checking, duplicates, importing,
    /// photos or undoing, knows which source it was: adding one is adding a class here.
    /// </summary>
    public abstract class ShopImportSource(string key, string title)
    {
        /// <summary>What it is called in a kept import: never renamed</summary>
        public string Key { get; } = key;

        /// <summary>What the owner knows it as: "Shopify"</summary>
        public string Title { get; } = title;

        /// <summary>
        /// Whether something without a SKU or a barcode is the item of the same name the shop already has. True for a
        /// place that is copied from again and again; for a file nothing says it is the same thing.
        /// </summary>
        public virtual bool MatchesNames => false;

        /// <summary>The columns, when these are its headings; null when they aren't</summary>
        public abstract IReadOnlyList<ShopImportColumn>? Recognise(IReadOnlyList<string> headings, IReadOnlyList<ShopLocationName> locations);

        /// <summary>Puts right what only this source writes: which rows are one item, and words that mean something to it alone</summary>
        /// <param name="rows">All of them when the file is checked, and one item's when it is added</param>
        public virtual void Arrange(IReadOnlyList<ShopImportValues> rows) { }

        /// <summary>Matches headings by a list of names, first the ones to look at first</summary>
        protected static IReadOnlyList<ShopImportColumn>? Match(IReadOnlyList<string> headings, IReadOnlyList<string> needed, IReadOnlyList<(string Heading, string Field)> names,
            IReadOnlyList<ShopLocationName> locations, IReadOnlyList<string>? counts = null)
        {
            var keys = headings.Select(ShopImportFields.Key).ToList();
            if (!needed.All(n => n.Split('|').Any(keys.Contains)))
            {
                return null;
            }
            var found = new List<ShopImportColumn>();
            foreach (var (heading, field) in names)
            {
                var at = keys.IndexOf(heading);
                if (at >= 0 && found.All(c => c.Column != at) && (ShopImportFields.Find(field)!.Many || found.All(c => c.Field != field)))
                {
                    found.Add(new(at, field));
                }
            }
            for (var i = 0; i < keys.Count && counts != null; i++)
            {
                if (found.All(c => c.Column != i) && ShopImportNames.CountAt(headings[i], counts, locations) is { } at)
                {
                    found.Add(new(i, ShopImportFields.Count, at.LocationId, at.Sure));
                }
            }
            return found;
        }

        protected static IEnumerable<(string, string)> Choices(string name, string value) =>
            Enumerable.Range(1, 3).SelectMany(n => new[] { (string.Format(name, n), ShopImportFields.ChoiceName(n)), (string.Format(value, n), ShopImportFields.ChoiceValue(n)) });
    }

    /// <summary>The sources this platform knows</summary>
    public sealed class ShopImportSources(IEnumerable<ShopImportSource>? more = null)
    {
        /// <summary>A file no layout was recognised in</summary>
        public const string File = "file";

        private readonly IReadOnlyList<ShopImportSource> all =
            [new OwnImportSource(), new ShopifyImportSource(), new WooCommerceImportSource(), new SquareFileImportSource(), new EtsyImportSource(), new SquareAccountImportSource(), .. more ?? []];

        public ShopImportSource? Find(string key) => all.FirstOrDefault(s => s.Key == key);

        public (ShopImportSource Source, IReadOnlyList<ShopImportColumn> Columns)? Recognise(IReadOnlyList<string> headings, IReadOnlyList<ShopLocationName> locations) =>
            all.Select(s => (Source: s, Columns: s.Recognise(headings, locations))).Where(s => s.Columns != null).Select(s => ((ShopImportSource, IReadOnlyList<ShopImportColumn>)?)(s.Source, s.Columns!))
                .FirstOrDefault();
    }

    /// <summary>Our own layout: the template, and what "Download as a file" writes. Items copied from Square are put in it too.</summary>
    public sealed class OwnImportSource() : ShopImportSource("own", "Our template")
    {
        public override IReadOnlyList<ShopImportColumn>? Recognise(IReadOnlyList<string> headings, IReadOnlyList<ShopLocationName> locations) =>
            Match(headings, [ShopImportFields.Key(ShopItemFiles.Item), ShopImportFields.Key(ShopItemFiles.Line), ShopImportFields.Key(ShopItemFiles.OnSite)],
            [
                (ShopImportFields.Key(ShopItemFiles.Item), ShopImportFields.Name), (ShopImportFields.Key(ShopItemFiles.Category), ShopImportFields.Category),
                (ShopImportFields.Key(ShopItemFiles.Price), ShopImportFields.Price), (ShopImportFields.Key(ShopItemFiles.SalePrice), ShopImportFields.SalePrice),
                (ShopImportFields.Key(ShopItemFiles.Description), ShopImportFields.Description), (ShopImportFields.Key(ShopItemFiles.Line), ShopImportFields.Line),
                .. Choices("choice{0}", "option{0}"),
                (ShopImportFields.Key(ShopItemFiles.Sku), ShopImportFields.Sku), (ShopImportFields.Key(ShopItemFiles.Barcode), ShopImportFields.Barcode),
                (ShopImportFields.Key(ShopItemFiles.Cost), ShopImportFields.Cost), (ShopImportFields.Key(ShopItemFiles.HowMany), ShopImportFields.Count),
                (ShopImportFields.Key(ShopItemFiles.Supplier), ShopImportFields.Supplier), (ShopImportFields.Key(ShopItemFiles.SupplierCode), ShopImportFields.SupplierCode),
                (ShopImportFields.Key(ShopItemFiles.Photos), ShopImportFields.Photo), (ShopImportFields.Key(ShopItemFiles.OnSite), ShopImportFields.OnSite),
                (ShopImportFields.Key(ShopItemFiles.Tax), ShopImportFields.Tax), (ShopImportFields.Key(ShopItemFiles.Pickup), ShopImportFields.Pickup),
                (ShopImportFields.Key(ShopItemFiles.Delivery), ShopImportFields.Delivery), (ShopImportFields.Key(ShopItemFiles.Shipping), ShopImportFields.Shipping),
                (ShopImportFields.Key(ShopItemFiles.WebAddress), ShopImportFields.Join),
            ], locations, ["howmanyat"]);

        public override void Arrange(IReadOnlyList<ShopImportValues> rows)
        {
            foreach (var row in rows)
            {
                row.Ignored = row.Text(ShopImportFields.Name)?.StartsWith(ShopItemFiles.Example, StringComparison.OrdinalIgnoreCase) == true;
            }
        }
    }

    /// <summary>A Shopify product export, as it is now ("URL handle") and as it was for years ("Handle")</summary>
    public sealed class ShopifyImportSource() : ShopImportSource("shopify", "Shopify")
    {
        public override IReadOnlyList<ShopImportColumn>? Recognise(IReadOnlyList<string> headings, IReadOnlyList<ShopLocationName> locations) =>
            Match(headings, ["urlhandle|handle", "title", "option1name", "option1value"],
            [
                ("urlhandle", ShopImportFields.Join), ("handle", ShopImportFields.Join), ("title", ShopImportFields.Name), ("description", ShopImportFields.Description), ("bodyhtml", ShopImportFields.Description),
                // What the shop calls a thing before what Shopify's own long list does
                ("type", ShopImportFields.Category), ("collection", ShopImportFields.Category), ("productcategory", ShopImportFields.Category),
                .. Choices("option{0}name", "option{0}value"),
                ("price", ShopImportFields.Price), ("variantprice", ShopImportFields.Price), ("compareatprice", ShopImportFields.BeforePrice), ("variantcompareatprice", ShopImportFields.BeforePrice),
                ("sku", ShopImportFields.Sku), ("variantsku", ShopImportFields.Sku), ("barcode", ShopImportFields.Barcode), ("barcodes", ShopImportFields.Barcode), ("variantbarcode", ShopImportFields.Barcode),
                ("costperitem", ShopImportFields.Cost), ("inventoryquantity", ShopImportFields.Count), ("variantinventoryqty", ShopImportFields.Count),
                ("inventorytracker", ShopImportFields.Counted), ("variantinventorytracker", ShopImportFields.Counted),
                ("continuesellingwhenoutofstock", ShopImportFields.KeepSelling), ("variantinventorypolicy", ShopImportFields.KeepSelling),
                ("productimageurl", ShopImportFields.Photo), ("imagesrc", ShopImportFields.Photo), ("variantimageurl", ShopImportFields.Photo), ("variantimage", ShopImportFields.Photo),
                ("imagealttext", ShopImportFields.PhotoAlt), ("status", ShopImportFields.OnSite), ("publishedononlinestore", ShopImportFields.OnSite), ("published", ShopImportFields.OnSite),
                ("chargetax", ShopImportFields.Tax), ("varianttaxable", ShopImportFields.Tax),
            ], locations);

        public override void Arrange(IReadOnlyList<ShopImportValues> rows)
        {
            foreach (var row in rows)
            {
                // "gtin:0036000291452;upc:036000291452": the same thing said several ways
                if (row.Text(ShopImportFields.Barcode) is { } codes && codes.IndexOfAny([';', ':']) >= 0)
                {
                    var all = codes.Split(';', StringSplitOptions.RemoveEmptyEntries).Select(c => c[(c.IndexOf(':') + 1)..].Trim()).ToList();
                    row.Set(ShopImportFields.Barcode, all.FirstOrDefault(c => ShopBarcodes.Clean(c) != null) ?? all.FirstOrDefault());
                }
                // A thing Shopify doesn't count is written as having none
                if (row.Has(ShopImportFields.Counted) && row.Text(ShopImportFields.Counted) is null or "FALSE" or "false")
                {
                    row.Counts.Clear();
                }
                // What Shopify writes for something with nothing to choose
                if (row.Choices.Count == 1 && row.Choices[0].Value == "Default Title")
                {
                    row.Choices.Clear();
                }
                row.Category(LastPart);
            }
        }

        internal static string LastPart(string category) => category.Split('>')[^1].Trim();
    }

    /// <summary>A WooCommerce product export. A product with variations is a row for itself and one for each of them.</summary>
    public sealed partial class WooCommerceImportSource() : ShopImportSource("woocommerce", "WooCommerce")
    {
        private const string Orphan = "The product this is a variation of isn't in the file. Export every product and try again.";
        private const string CantSell = "This is a kind of product that is sold somewhere else, or a set of others. Add it by hand.";

        public override IReadOnlyList<ShopImportColumn>? Recognise(IReadOnlyList<string> headings, IReadOnlyList<ShopLocationName> locations) =>
            Match(headings, ["type", "sku", "name", "regularprice", "published"],
            [
                ("id", ShopImportFields.Id), ("type", ShopImportFields.Type), ("parent", ShopImportFields.Parent), ("sku", ShopImportFields.Sku), ("name", ShopImportFields.Name),
                ("published", ShopImportFields.OnSite), ("shortdescription", ShopImportFields.Line), ("description", ShopImportFields.Description), ("categories", ShopImportFields.Category),
                ("regularprice", ShopImportFields.Price), ("saleprice", ShopImportFields.SalePrice), ("datesalepricestarts", ShopImportFields.SaleStarts), ("datesalepriceends", ShopImportFields.SaleEnds),
                ("taxstatus", ShopImportFields.Tax), ("instock", ShopImportFields.InStock), ("stock", ShopImportFields.Count), ("lowstockamount", ShopImportFields.LowStock),
                ("backordersallowed", ShopImportFields.KeepSelling), ("images", ShopImportFields.Photo), ("gtinupceanorisbn", ShopImportFields.Barcode), ("costofgoods", ShopImportFields.Cost),
                .. Choices("attribute{0}name", "attribute{0}values"),
            ], locations);

        public override void Arrange(IReadOnlyList<ShopImportValues> rows)
        {
            static string Kind(ShopImportValues row) => (row.Text(ShopImportFields.Type) ?? "simple").Split(',')[0].Trim().ToLowerInvariant();
            static string Id(ShopImportValues row) => $"id:{row.Text(ShopImportFields.Id) ?? $"row{row.Number}"}";
            var parents = rows.Where(r => Kind(r) != "variation").ToList();
            var bySku = parents.Where(r => r.Text(ShopImportFields.Sku) != null).GroupBy(r => r.Text(ShopImportFields.Sku)!, StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => Id(g.First()), StringComparer.OrdinalIgnoreCase);
            var ids = parents.Select(Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var parted = new HashSet<string>();
            foreach (var row in rows)
            {
                // Written as they were typed, with \n for a new line
                row.Set(ShopImportFields.Description, row.Text(ShopImportFields.Description)?.Replace("\\n", "\n"));
                row.Set(ShopImportFields.Line, row.Text(ShopImportFields.Line)?.Replace("\\n", " "));
                row.Category(all => ShopifyImportSource.LastPart(Commas().Split(all)[0].Replace("\\,", ",")));
                if (row.Counts.Count == 0 && row.Text(ShopImportFields.InStock) is { } stocked && ShopImportText.YesNo(stocked) == false)
                {
                    row.SoldOut = true;
                }
                if (Kind(row) != "variation")
                {
                    row.Group = Id(row);
                    if (Kind(row) is "external" or "grouped")
                    {
                        row.Refused = CantSell;
                    }
                    continue;
                }
                var parent = row.Text(ShopImportFields.Parent) ?? string.Empty;
                row.Group = ids.Contains(parent) ? ids.First(i => string.Equals(i, parent, StringComparison.OrdinalIgnoreCase)) : bySku.GetValueOrDefault(parent);
                if (row.Group == null)
                {
                    (row.Group, row.Refused) = ($"row{row.Number}", Orphan);
                    continue;
                }
                parted.Add(row.Group);
                // "Hoodie - Blue" is the parent's name with its choices after it
                row.Set(ShopImportFields.Name, null);
            }
            foreach (var row in parents)
            {
                if (parted.Contains(row.Group!))
                {
                    row.Heads = true;
                }
                else if (Kind(row) == "variable")
                {
                    row.Lists.AddRange(row.Choices.Select(c => new ShopImportList(c.Name, [.. Commas().Split(c.Value).Select(v => v.Replace("\\,", ",").Trim()).Where(v => v.Length > 0)])));
                }
                // What a simple product is made of is not something to choose
                row.Choices.Clear();
            }
        }

        /// <summary>A comma between things, and not one within a name, which is written "\,"</summary>
        [GeneratedRegex(@"(?<!\\),")]
        internal static partial Regex Commas();
    }

    /// <summary>A Square item library export: a row for each variation, and a count for each location</summary>
    public sealed partial class SquareFileImportSource() : ShopImportSource("square", "Square")
    {
        public override IReadOnlyList<ShopImportColumn>? Recognise(IReadOnlyList<string> headings, IReadOnlyList<ShopLocationName> locations) =>
            Match(headings, ["token", "itemname", "variationname"],
            [
                ("itemname", ShopImportFields.Name), ("variationname", ShopImportFields.Variation), ("description", ShopImportFields.Description), ("sku", ShopImportFields.Sku),
                ("categories", ShopImportFields.Category), ("category", ShopImportFields.Category), ("reportingcategory", ShopImportFields.Category), ("price", ShopImportFields.Price), ("gtin", ShopImportFields.Barcode),
                ("defaultunitcost", ShopImportFields.Cost), .. Choices("optionname{0}", "optionvalue{0}"),
            ], locations, ["currentquantity"]);

        public override void Arrange(IReadOnlyList<ShopImportValues> rows)
        {
            foreach (var row in rows)
            {
                // Typed in at the till each time: there is no price to bring
                if (string.Equals(row.Text(ShopImportFields.Price), "variable", StringComparison.OrdinalIgnoreCase))
                {
                    row.Set(ShopImportFields.Price, null);
                }
                row.Category(all => Tokens().Replace(ShopifyImportSource.LastPart(all.Split(',')[0]), string.Empty).Trim());
                row.Group = row.Text(ShopImportFields.Name) is { } name ? $"name:{name.ToLowerInvariant()}" : null;
            }
            foreach (var item in rows.Where(r => r.Group != null).GroupBy(r => r.Group).Where(g => g.Count() > 1 && g.All(r => r.Choices.Count == 0)))
            {
                foreach (var row in item)
                {
                    row.Choices.Add(new(row.Cell(ShopImportFields.Variation), "Option", row.Text(ShopImportFields.Variation) ?? string.Empty));
                }
            }
        }

        /// <summary>"Bread (#ABC123)": the mark Square puts after a category's name</summary>
        [GeneratedRegex(@"\s*\(#[^)]*\)$")]
        private static partial Regex Tokens();
    }

    /// <summary>
    /// A connected Square account: what <see cref="SquareItems"/> writes, which is our own layout with what only
    /// Square says beside it. Never recognised in a file, because it doesn't come from one.
    /// </summary>
    public sealed class SquareAccountImportSource() : ShopImportSource(SourceKey, "Square")
    {
        public const string SourceKey = "square-account";

        private const string NotAThing = "This is something Square sells that isn't an item, such as a booking or a gift card. Add it by hand if you want it here.";

        public override bool MatchesNames => true;

        public override IReadOnlyList<ShopImportColumn>? Recognise(IReadOnlyList<string> headings, IReadOnlyList<ShopLocationName> locations) => null;

        public override void Arrange(IReadOnlyList<ShopImportValues> rows)
        {
            foreach (var row in rows)
            {
                row.Group = $"id:{row.Text(ShopImportFields.Id) ?? $"row{row.Number}"}";
                if (row.Text(ShopImportFields.Type) is { } kind && !SquareItems.Things.Contains(kind))
                {
                    row.Refused = NotAThing;
                }
                else if (row.Text(ShopImportFields.Currency) is { } currency && !string.Equals(currency, "USD", StringComparison.OrdinalIgnoreCase))
                {
                    row.Refused = $"Its price is in {currency}, and your shop sells in US dollars.";
                }
                row.SoldOut = row.Text(ShopImportFields.InStock) is { } stocked && ShopImportText.YesNo(stocked) == false;
            }
        }
    }

    /// <summary>An Etsy export of active listings: one price, one count and one SKU for each, whatever it comes in</summary>
    public sealed class EtsyImportSource() : ShopImportSource("etsy", "Etsy")
    {
        private const string OnePrice = "Etsy's file has one price for this and no count for each choice. Look over its choices once it is in.";

        public override IReadOnlyList<ShopImportColumn>? Recognise(IReadOnlyList<string> headings, IReadOnlyList<ShopLocationName> locations) =>
            Match(headings, ["title", "currencycode", "materials|tags", "image1"],
            [
                ("title", ShopImportFields.Name), ("description", ShopImportFields.Description), ("price", ShopImportFields.Price), ("currencycode", ShopImportFields.Currency),
                ("quantity", ShopImportFields.Count), ("sku", ShopImportFields.Sku), .. Enumerable.Range(1, 10).Select(n => ($"image{n}", ShopImportFields.Photo)),
                .. Choices("variation{0}name", "variation{0}values"),
            ], locations);

        public override void Arrange(IReadOnlyList<ShopImportValues> rows)
        {
            foreach (var row in rows)
            {
                row.Group = $"row{row.Number}";
                if (row.Text(ShopImportFields.Currency) is { } currency && !string.Equals(currency, "USD", StringComparison.OrdinalIgnoreCase))
                {
                    row.Refused = $"Its price is in {currency}, and your shop sells in US dollars.";
                }
                row.Lists.AddRange(row.Choices.Select(c => new ShopImportList(c.Name, [.. c.Value.Split(',').Select(v => v.Trim()).Where(v => v.Length > 0)])));
                row.Choices.Clear();
                if (row.Lists.Count > 0)
                {
                    row.Counts.Clear();
                    row.Set(ShopImportFields.Sku, null);
                    row.Notes.Add(OnePrice);
                }
            }
        }
    }
}
