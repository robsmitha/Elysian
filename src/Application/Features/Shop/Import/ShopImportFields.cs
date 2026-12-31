using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Elysian.Application.Features.Shop
{
    /// <param name="Key">What it is called in a kept matching: never renamed</param>
    /// <param name="Many">More than one column can hold it: photos, and a count for each location</param>
    /// <param name="Offered">An owner can choose it for a column. The rest are only for a layout that knows what they mean.</param>
    public sealed record ShopImportField(string Key, string Title, bool Many = false, bool Offered = true);

    /// <summary>What a column of a file can be</summary>
    public static class ShopImportFields
    {
        public const string Name = "name";
        public const string Line = "line";
        public const string Description = "description";
        public const string Category = "category";
        public const string Price = "price";
        public const string SalePrice = "salePrice";
        public const string BeforePrice = "beforePrice";
        public const string SaleStarts = "saleStarts";
        public const string SaleEnds = "saleEnds";
        public const string Sku = "sku";
        public const string Barcode = "barcode";
        public const string Cost = "cost";
        public const string Supplier = "supplier";
        public const string SupplierCode = "supplierCode";
        public const string Count = "count";
        public const string Choice = "choice";
        public const string Photo = "photo";
        public const string PhotoAlt = "photoAlt";
        public const string Join = "join";
        public const string OnSite = "onSite";
        public const string Tax = "tax";
        public const string Pickup = "pickup";
        public const string Delivery = "delivery";
        public const string Shipping = "shipping";
        public const string KeepSelling = "keepSelling";
        public const string LowStock = "lowStock";

        // Only for the layouts that have them
        public const string Id = "id";
        public const string Type = "type";
        public const string Parent = "parent";
        public const string InStock = "inStock";
        public const string Counted = "counted";
        public const string Variation = "variation";
        public const string Currency = "currency";

        public static string ChoiceName(int n) => $"choiceName{n}";

        public static string ChoiceValue(int n) => $"choiceValue{n}";

        public static readonly IReadOnlyList<ShopImportField> All =
        [
            new(Name, "Name"), new(Price, "Price"), new(Description, "Description"), new(Category, "Category", Many: true), new(Photo, "Photo address", Many: true),
            new(Count, "How many in stock", Many: true), new(Sku, "SKU"), new(Barcode, "Barcode"), new(Cost, "What it costs you"),
            new(Supplier, "Who you buy it from"), new(SupplierCode, "The supplier's code for it"),
            new(Choice, "A choice, such as size", Many: true),
            new(ChoiceName(1), "Choice 1: its name"), new(ChoiceValue(1), "Choice 1: the option"), new(ChoiceName(2), "Choice 2: its name"), new(ChoiceValue(2), "Choice 2: the option"),
            new(ChoiceName(3), "Choice 3: its name"), new(ChoiceValue(3), "Choice 3: the option"),
            new(Join, "What joins an item’s rows"), new(SalePrice, "Sale price"), new(BeforePrice, "Price before a sale"), new(SaleStarts, "Sale starts"), new(SaleEnds, "Sale ends"),
            new(Line, "Line under its name"), new(PhotoAlt, "What a photo shows"), new(OnSite, "On your site", Many: true), new(Tax, "Charge sales tax"),
            new(Pickup, "Can be collected"), new(Delivery, "Can be delivered"), new(Shipping, "Can be shipped"), new(KeepSelling, "Keep selling when it runs out"),
            new(LowStock, "Tell me when it is down to"),
            new(Id, "Its id", Offered: false), new(Type, "Its kind", Offered: false), new(Parent, "What it is part of", Offered: false), new(InStock, "In stock", Offered: false),
            new(Counted, "Counted", Offered: false), new(Variation, "Variation", Offered: false), new(Currency, "Currency", Offered: false),
        ];

        private static readonly IReadOnlyDictionary<string, ShopImportField> ByKey = All.ToDictionary(f => f.Key);

        public static ShopImportField? Find(string? key) => key == null ? null : ByKey.GetValueOrDefault(key);

        /// <summary>A heading as it is compared: letters and digits only, in lower case</summary>
        public static string Key(string heading) => new([.. heading.ToLowerInvariant().Where(char.IsLetterOrDigit)]);

        /// <summary>A mark of a file's headings: the same for the next file with the same columns in the same order</summary>
        public static string HeadingsKey(IEnumerable<string> headings) =>
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\u001F', headings.Select(Key)))));
    }

    /// <param name="Column">Which column, counted from 0</param>
    /// <param name="Field">One of <see cref="ShopImportFields"/></param>
    /// <param name="LocationId">For a count: which location's; left out, the one chosen for the import</param>
    /// <param name="Sure">False for a match to be looked at</param>
    public sealed record ShopImportColumn(int Column, string Field, Guid? LocationId = null, bool Sure = true);

    /// <summary>How the matching was arrived at</summary>
    public static class ShopImportMatchedBy
    {
        /// <summary>As this shop's last file with the same headings was</summary>
        public const string Before = "before";
        public const string Layout = "layout";
        public const string Assistant = "assistant";
        public const string Names = "names";
        public const string Owner = "owner";
    }

    /// <param name="Source">The layout it was recognised as, or "file"</param>
    /// <param name="Columns">The columns that are used, the first of several for one thing being the one looked at first</param>
    public sealed record ShopImportMapping(string Source, string By, IReadOnlyList<ShopImportColumn> Columns)
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public string ToJson() => JsonSerializer.Serialize(this, Json);

        public static ShopImportMapping Read(string json) => JsonSerializer.Deserialize<ShopImportMapping>(json, Json)!;
    }

    /// <summary>What an owner chose for an import</summary>
    /// <param name="Duplicates">For items the shop already has: one of <see cref="ShopImportDuplicates"/></param>
    /// <param name="Stock">Change the counts of items that are updated too</param>
    /// <param name="OnSite">Put new items on the site; otherwise they come in hidden</param>
    /// <param name="LocationId">Whose the counts are, for a column that doesn't say</param>
    public sealed record ShopImportOptions(string Duplicates = ShopImportDuplicates.Skip, bool Stock = false, bool OnSite = false, Guid? LocationId = null)
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public string ToJson() => JsonSerializer.Serialize(this, Json);

        public static ShopImportOptions Read(string json) => JsonSerializer.Deserialize<ShopImportOptions>(json, Json)!;
    }

    public static class ShopImportDuplicates
    {
        public const string Skip = "skip";
        public const string Update = "update";
        public const string Add = "add";

        public static readonly IReadOnlyList<string> All = [Skip, Update, Add];
    }

    /// <summary>
    /// Matches a file's columns by their names, for one no layout knows: common names for each thing first,
    /// then a word within a longer name, then what the cells look like. Anything but the first is marked to be
    /// looked at.
    /// </summary>
    public static class ShopImportNames
    {
        private static readonly (string Field, string[] Names)[] Exact =
        [
            (ShopImportFields.Name, ["name", "title", "item", "itemname", "itemtitle", "product", "productname", "producttitle"]),
            (ShopImportFields.Price, ["price", "regularprice", "retailprice", "unitprice", "sellingprice", "priceusd", "usd", "amount", "msrp", "rrp", "itemprice", "variantprice"]),
            (ShopImportFields.SalePrice, ["saleprice", "discountprice", "discountedprice", "specialprice", "pricenow"]),
            (ShopImportFields.BeforePrice, ["compareatprice", "pricewas", "originalprice", "variantcompareatprice"]),
            (ShopImportFields.SaleStarts, ["salestarts", "salestart", "salestartdate", "salefrom"]),
            (ShopImportFields.SaleEnds, ["saleends", "saleend", "saleenddate", "saleto", "saleuntil"]),
            (ShopImportFields.Description, ["description", "details", "longdescription", "productdescription", "itemdescription", "body", "bodyhtml", "fulldescription"]),
            (ShopImportFields.Line, ["lineunderitsname", "shortdescription", "summary", "subtitle", "tagline"]),
            (ShopImportFields.Category, ["category", "categories", "collection", "department", "dept", "productcategory", "productgroup", "producttype"]),
            (ShopImportFields.Sku, ["sku", "itemcode", "productcode", "stockcode", "partnumber", "itemnumber", "variantsku", "styleid", "stylenumber", "itemno", "productid", "itemid", "mpn"]),
            (ShopImportFields.Barcode, ["barcode", "upc", "ean", "gtin", "isbn", "upccode", "eancode", "ean13", "upca", "gtin13", "gtin14", "upcean", "variantbarcode", "barcodenumber"]),
            (ShopImportFields.Cost, ["cost", "costperitem", "wholesaleprice", "wholesale", "unitcost", "costprice", "itemcost"]),
            (ShopImportFields.Supplier, ["supplier", "suppliername", "vendor", "vendorname", "defaultvendorname", "wholesaler"]),
            (ShopImportFields.SupplierCode, ["suppliercode", "supplierscode", "suppliersku", "vendorcode", "vendorsku", "defaultvendorcode"]),
            (ShopImportFields.Count, ["quantity", "qty", "stock", "howmany", "inventory", "onhand", "instock", "stockquantity", "inventoryquantity", "available", "quantityonhand", "count", "stocklevel", "qtyonhand"]),
            (ShopImportFields.Photo, ["photo", "photos", "image", "images", "imageurl", "imagelink", "picture", "photourl", "photoaddresses", "imagesrc", "imageurls", "mainimage", "additionalimagelink"]),
            (ShopImportFields.PhotoAlt, ["imagealttext", "alttext", "photodescription"]),
            (ShopImportFields.Join, ["handle", "itemgroupid", "webaddress", "parentsku", "urlhandle", "groupid", "stylecode"]),
            (ShopImportFields.OnSite, ["onyoursite", "status", "published", "visible", "active"]),
            (ShopImportFields.Tax, ["salestax", "taxable", "chargetax"]),
            (ShopImportFields.Pickup, ["pickup"]), (ShopImportFields.Delivery, ["delivery", "localdelivery"]), (ShopImportFields.Shipping, ["shipping", "ships"]),
            (ShopImportFields.Choice, ["size", "color", "colour", "flavor", "flavour", "scent", "material", "pattern", "style", "finish"]),
            (ShopImportFields.LowStock, ["lowstock", "reorderpoint", "lowstockamount", "reorderlevel", "minstock"]),
            (ShopImportFields.ChoiceName(1), ["choice1", "option1name", "optionname1"]), (ShopImportFields.ChoiceValue(1), ["option1", "option1value", "optionvalue1"]),
            (ShopImportFields.ChoiceName(2), ["choice2", "option2name", "optionname2"]), (ShopImportFields.ChoiceValue(2), ["option2", "option2value", "optionvalue2"]),
            (ShopImportFields.ChoiceName(3), ["choice3", "option3name", "optionname3"]), (ShopImportFields.ChoiceValue(3), ["option3", "option3value", "optionvalue3"]),
        ];

        /// <summary>A word of a longer heading. In order: "Wholesale price" is a cost before it is a price.</summary>
        private static readonly (string Field, string Word)[] Within =
        [
            (ShopImportFields.Cost, "cost"), (ShopImportFields.Cost, "wholesale"), (ShopImportFields.SalePrice, "saleprice"), (ShopImportFields.Barcode, "barcode"), (ShopImportFields.Barcode, "gtin"),
            (ShopImportFields.Barcode, "upc"), (ShopImportFields.Sku, "sku"), (ShopImportFields.Price, "price"), (ShopImportFields.Photo, "imageurl"), (ShopImportFields.Photo, "photo"), (ShopImportFields.Photo, "image"),
            (ShopImportFields.Description, "description"), (ShopImportFields.Category, "category"), (ShopImportFields.Count, "quantity"), (ShopImportFields.Count, "qty"), (ShopImportFields.Count, "stock"),
            (ShopImportFields.Name, "itemname"), (ShopImportFields.Name, "productname"), (ShopImportFields.Name, "title"), (ShopImportFields.Choice, "color"), (ShopImportFields.Choice, "colour"), (ShopImportFields.Choice, "size"),
        ];

        private static readonly Dictionary<string, string> ByName = Exact.SelectMany(e => e.Names.Select(n => (n, e.Field))).ToDictionary(e => e.n, e => e.Field);

        /// <summary>How many of a row's cells are the name of something an item has: what tells headings from a title above them</summary>
        public static int Known(IReadOnlyList<string> cells) => cells.Count(c => c.Length is > 0 and <= 60 && ByName.ContainsKey(ShopImportFields.Key(c)));

        /// <param name="rows">The first of the rows, for a column whose name says nothing</param>
        public static IReadOnlyList<ShopImportColumn> Match(IReadOnlyList<string> headings, IReadOnlyList<ShopImportLine> rows, IReadOnlyList<ShopLocationName> locations)
        {
            var found = new Dictionary<int, ShopImportColumn>();
            var taken = new HashSet<string>();
            void Take(int column, string field, bool sure, Guid? location = null)
            {
                if (!found.ContainsKey(column) && (ShopImportFields.Find(field)!.Many || taken.Add(field)))
                {
                    found[column] = new(column, field, location, sure);
                }
            }

            var keys = headings.Select(ShopImportFields.Key).ToList();
            for (var i = 0; i < keys.Count; i++)
            {
                if (ByName.TryGetValue(keys[i], out var field))
                {
                    Take(i, field, sure: true);
                }
                else if (CountAt(headings[i], ["howmanyat", "quantityat", "stockat", "qtyat", "currentquantity"], locations) is { } at)
                {
                    Take(i, ShopImportFields.Count, at.Sure, at.LocationId);
                }
            }
            for (var i = 0; i < keys.Count; i++)
            {
                foreach (var (field, word) in Within)
                {
                    if (keys[i].Contains(word))
                    {
                        Take(i, field, sure: false);
                        break;
                    }
                }
            }
            // What the cells look like, for what nothing has been found for yet
            for (var i = 0; i < keys.Count; i++)
            {
                var cells = rows.Take(20).Select(r => r.Cells[i]).Where(c => c.Length > 0).ToList();
                if (found.ContainsKey(i) || cells.Count == 0)
                {
                    continue;
                }
                if (cells.All(c => c.StartsWith("https://", StringComparison.OrdinalIgnoreCase) && LooksLikePhoto(c)))
                {
                    Take(i, ShopImportFields.Photo, sure: false);
                }
                else if (!taken.Contains(ShopImportFields.Barcode) && cells.All(c => c.Length >= 12 && ShopBarcodes.Clean(c) != null))
                {
                    Take(i, ShopImportFields.Barcode, sure: false);
                }
                else if (!taken.Contains(ShopImportFields.Price) && cells.All(c => c.StartsWith('$')))
                {
                    Take(i, ShopImportFields.Price, sure: false);
                }
            }
            return [.. found.Values.OrderBy(c => c.Column)];
        }

        private static bool LooksLikePhoto(string url) =>
            Uri.TryCreate(url.Split(' ', ',', '\n')[0], UriKind.Absolute, out var uri) && new[] { ".jpg", ".jpeg", ".png", ".webp" }.Any(e => uri.AbsolutePath.EndsWith(e, StringComparison.OrdinalIgnoreCase));

        /// <summary>A count whose heading ends with a location's name. Sure when the shop has that location.</summary>
        public static (Guid? LocationId, bool Sure)? CountAt(string heading, IReadOnlyList<string> starts, IReadOnlyList<ShopLocationName> locations)
        {
            var key = ShopImportFields.Key(heading);
            if (starts.FirstOrDefault(s => key.StartsWith(s, StringComparison.Ordinal)) is not { } start)
            {
                return null;
            }
            var location = locations.FirstOrDefault(l => ShopImportFields.Key(l.Name) == key[start.Length..]);
            return (location?.Id, location != null || locations.Count == 1);
        }
    }
}
