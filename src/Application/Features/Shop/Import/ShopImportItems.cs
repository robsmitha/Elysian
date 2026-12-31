using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Elysian.Application.Features.Testimonials;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.Shop
{
    /// <param name="Cell">Its column in the file, so what is wrong with it can be put right there</param>
    public sealed record ShopImportChoice(int? Cell, string Name, string Value);

    /// <summary>A choice whose options are all in one cell: every one of them is offered</summary>
    public sealed record ShopImportList(string Name, IReadOnlyList<string> Values);

    public sealed record ShopImportPicture(string Url, string? Alt);

    /// <summary>One row, as what each of its cells is: the shape every source's rows are put into</summary>
    public sealed class ShopImportValues(int number)
    {
        private readonly Dictionary<string, (string? Text, int? Cell)> one = [];

        /// <summary>Its row in the file</summary>
        public int Number { get; } = number;

        public List<(int Cell, string Text, Guid? LocationId)> Counts { get; } = [];
        public List<ShopImportChoice> Choices { get; } = [];
        public List<ShopImportList> Lists { get; } = [];
        public List<ShopImportPicture> Photos { get; } = [];

        /// <summary>Which rows are one item, when its source says; otherwise the column that joins them does, or a shared name</summary>
        public string? Group { get; set; }

        /// <summary>It says what the item is and isn't something to buy: the other rows are</summary>
        public bool Heads { get; set; }

        public bool SoldOut { get; set; }

        /// <summary>Not an item at all, such as an example left in our template</summary>
        public bool Ignored { get; set; }

        /// <summary>Why its source can't bring it</summary>
        public string? Refused { get; set; }

        /// <summary>To be looked at, and not in the way</summary>
        public List<string> Notes { get; } = [];

        public bool Has(string field) => one.ContainsKey(field);

        public string? Text(string field) => one.GetValueOrDefault(field).Text;

        public int? Cell(string field) => one.GetValueOrDefault(field).Cell;

        public void Set(string field, string? text) => one[field] = (string.IsNullOrWhiteSpace(text) ? null : text, Cell(field));

        public void Category(Func<string, string> read)
        {
            if (Text(ShopImportFields.Category) is { } category)
            {
                Set(ShopImportFields.Category, read(category));
            }
        }

        /// <summary>Whether it says anything of an item but what it looks like: a Shopify file has rows with only another photo</summary>
        public bool OnlyPhotos => Photos.Count > 0 && Choices.Count == 0 && Lists.Count == 0
            && new[] { ShopImportFields.Name, ShopImportFields.Price, ShopImportFields.Sku, ShopImportFields.Barcode }.All(f => Text(f) == null);

        /// <summary>Reads a row's cells by the matching, with what its owner put right in place of what was in them</summary>
        public static ShopImportValues Read(int number, IReadOnlyList<string> cells, IReadOnlyDictionary<int, string>? fixes, ShopImportMapping mapping, IReadOnlyList<string> headings)
        {
            var row = new ShopImportValues(number);
            string At(int column) => fixes != null && fixes.TryGetValue(column, out var put) ? put : column < cells.Count ? cells[column] : string.Empty;
            var alt = mapping.Columns.FirstOrDefault(c => c.Field == ShopImportFields.PhotoAlt) is { } described ? At(described.Column).Trim() : string.Empty;
            foreach (var column in mapping.Columns)
            {
                var text = At(column.Column).Trim();
                switch (column.Field)
                {
                    case ShopImportFields.Count:
                        if (text.Length > 0)
                        {
                            row.Counts.Add((column.Column, text, column.LocationId));
                        }
                        break;
                    case ShopImportFields.Photo:
                        // The words are about the first of them
                        foreach (var url in ShopImportText.Addresses(text).Where(url => row.Photos.All(p => p.Url != url)))
                        {
                            row.Photos.Add(new(url, row.Photos.Count == 0 && alt.Length > 0 ? alt : null));
                        }
                        break;
                    case ShopImportFields.Choice:
                        if (text.Length > 0)
                        {
                            row.Choices.Add(new(column.Column, headings[column.Column], text));
                        }
                        break;
                    case ShopImportFields.OnSite when row.Text(ShopImportFields.OnSite) != null:
                        // Said in two columns: off in either is off
                        if (ShopImportText.YesNo(text) == false)
                        {
                            row.Set(ShopImportFields.OnSite, text);
                        }
                        break;
                    default:
                        // More than one column for it: the first with something in it
                        if (row.Text(column.Field) == null)
                        {
                            row.one[column.Field] = (text.Length == 0 ? null : text, column.Column);
                        }
                        break;
                }
            }
            for (var n = 1; n <= ShopItem.MaxOptionGroups; n++)
            {
                if (row.Text(ShopImportFields.ChoiceValue(n)) is { } value)
                {
                    row.Choices.Add(new(row.Cell(ShopImportFields.ChoiceValue(n)), row.Text(ShopImportFields.ChoiceName(n)) ?? string.Empty, value));
                }
            }
            return row;
        }
    }

    /// <param name="Column">The cell it is about, or null when it is about the item</param>
    /// <param name="Found">What is in it</param>
    /// <param name="Fix">What to put instead: "" for nothing, null when only its owner can say</param>
    /// <param name="Guessed">The fix is the assistant's idea, not something the cell itself says</param>
    /// <param name="Stops">The item can't be brought in as it is. Otherwise it can, and this is worth knowing.</param>
    public sealed record ShopImportProblem(int Row, int? Column, string Message, string? Found = null, string? Fix = null, bool Stops = true, bool Guessed = false);

    public sealed record ShopImportVariant(int Row, IReadOnlyList<string> Options, long? PriceCents, long? SalePriceCents, string? Sku, string? Barcode, long? CostCents,
        IReadOnlyList<(Guid LocationId, int Quantity)> Counts, bool SoldOut)
    {
        /// <summary>What the supplier calls it</summary>
        public string? SupplierCode { get; init; }
    }

    /// <summary>What becomes of an item of the file</summary>
    public static class ShopImportFates
    {
        public const string Add = "add";
        public const string Update = "update";
        public const string Skip = "skip";
        public const string Fail = "fail";
    }

    /// <summary>One item, as the file has it. Nothing of it is saved yet.</summary>
    public sealed class ShopImportDraft
    {
        /// <summary>Which item of the file it is, counted from 0</summary>
        public int Index { get; set; }
        public required IReadOnlyList<int> Rows { get; init; }
        public string Name { get; set; } = string.Empty;
        public string? Line { get; set; }
        public string? Description { get; set; }
        public string? Category { get; set; }

        /// <summary>Who it is bought from, by name</summary>
        public string? Supplier { get; set; }
        public string? Slug { get; set; }
        public IReadOnlyList<string> Choices { get; set; } = [];
        public List<ShopImportVariant> Variants { get; } = [];
        public IReadOnlyList<ShopImportPicture> Photos { get; set; } = [];

        /// <summary>What it says of being on the site: false for a draft elsewhere, null when it doesn't say</summary>
        public bool? OnSite { get; set; }
        public bool? Taxable { get; set; }
        public bool? Pickup { get; set; }
        public bool? Delivery { get; set; }
        public bool? Shipping { get; set; }
        public bool? KeepSelling { get; set; }
        public int? LowStockAt { get; set; }
        public DateOnly? SaleStartsOn { get; set; }
        public DateOnly? SaleEndsOn { get; set; }

        public List<ShopImportProblem> Problems { get; } = [];
        public bool Stopped => Problems.Any(p => p.Stops);

        /// <summary>One of <see cref="ShopImportFates"/>, once it has been compared with the shop</summary>
        public string Fate { get; set; } = ShopImportFates.Add;
        public Guid? Same { get; set; }

        /// <summary>What most of it costs, which is the item's price; the others have their own</summary>
        public long PriceCents => Variants.Where(v => v.PriceCents != null).GroupBy(v => v.PriceCents!.Value).OrderByDescending(g => g.Count()).Select(g => g.Key).FirstOrDefault();

        public void Problem(int row, int? column, string message, string? found = null, string? fix = null) =>
            Problems.Add(new(row, column, message, found is { Length: > 200 } ? found[..200] + "…" : found, fix));

        public void Note(int row, string message, int? column = null, string? found = null) => Problems.Add(new(row, column, message, found is { Length: > 200 } ? found[..200] + "…" : found, null, Stops: false));
    }

    /// <summary>Makes items of a file's rows, and says what is wrong with each. Nothing here reads or writes the shop.</summary>
    public static class ShopImportItems
    {
        public const string NoName = "It has no name.";
        public const string NoPrice = "It has no price, so it will come in hidden.";
        public const string NoLocation = "Choose which location the counts are for.";
        public const string SameTwice = "The same choices are in the file twice for this item.";
        public const string NotHttps = "A photo's address has to start with https://, so this one is left out.";

        /// <summary>Which rows are one item, in the order they first come</summary>
        public static IReadOnlyList<IReadOnlyList<ShopImportValues>> Group(IReadOnlyList<ShopImportValues> rows)
        {
            var (groups, byKey) = (new List<List<ShopImportValues>>(), new Dictionary<string, List<ShopImportValues>>(StringComparer.OrdinalIgnoreCase));
            foreach (var row in rows.Where(r => !r.Ignored))
            {
                var name = SiteTestimonials.CleanLine(row.Text(ShopImportFields.Name));
                var chooses = row.Choices.Count > 0;
                var key = row.Group is { } group ? $"g:{group}" : row.Text(ShopImportFields.Join) is { } join ? $"j:{join.Trim()}" : chooses && name != null ? $"n:{name}" : null;
                // A row with choices and no name is another of the item above it: how people type a list by hand
                if (key == null && name == null && (chooses || row.OnlyPhotos) && groups.Count > 0)
                {
                    groups[^1].Add(row);
                }
                else if (key != null && byKey.TryGetValue(key, out var same))
                {
                    same.Add(row);
                }
                else
                {
                    groups.Add([row]);
                    if (key != null)
                    {
                        byKey[key] = groups[^1];
                    }
                }
            }
            return groups;
        }

        /// <param name="location">Whose a count is, for a column that doesn't say; null when it is still to be chosen</param>
        public static ShopImportDraft Build(IReadOnlyList<ShopImportValues> rows, Guid? location)
        {
            var draft = new ShopImportDraft { Rows = [.. rows.Select(r => r.Number)] };
            var first = rows[0];
            // The first of its rows to say a thing says it for the item
            (string? Text, int Row, int? Cell) Say(string field) =>
                rows.FirstOrDefault(r => r.Text(field) != null) is { } row ? (row.Text(field), row.Number, row.Cell(field)) : (null, first.Number, first.Cell(field));
            foreach (var row in rows)
            {
                if (row.Refused != null)
                {
                    draft.Problem(row.Number, null, row.Refused);
                }
                foreach (var note in row.Notes)
                {
                    draft.Note(row.Number, note);
                }
            }

            string? Limited(string field, Func<string?, string?> clean, int most, string what)
            {
                var (text, row, cell) = Say(field);
                var value = clean(text);
                if (value?.Length > most)
                {
                    draft.Problem(row, cell, $"{what} must be {most:N0} characters or fewer. This is {value.Length:N0}.", value, ShopImportText.Shorten(value, most));
                }
                return value;
            }
            bool? YesNo(string field) => ShopImportText.YesNo(Say(field).Text);
            T? Read<T>(string field, Func<string?, ShopImportRead<T>> read) where T : struct
            {
                var (text, row, cell) = Say(field);
                var value = read(text);
                if (value.Problem != null)
                {
                    draft.Problem(row, cell, value.Problem, text, value.Fix);
                }
                return value.Value;
            }

            draft.Name = Limited(ShopImportFields.Name, t => SiteTestimonials.CleanLine(ShopImportText.Plain(t)), ShopItem.MaxNameLength, "A name") ?? string.Empty;
            if (draft.Name.Length == 0)
            {
                draft.Problem(first.Number, first.Cell(ShopImportFields.Name), NoName);
            }
            draft.Line = Limited(ShopImportFields.Line, t => SiteTestimonials.CleanLine(ShopImportText.Plain(t)?.Replace('\n', ' ')), ShopItem.MaxSummaryLength, "The line under its name");
            draft.Description = Limited(ShopImportFields.Description, ShopImportText.Plain, ShopItem.MaxDescriptionLength, "A description");
            draft.Category = Limited(ShopImportFields.Category, t => SiteTestimonials.CleanLine(t), ShopCategory.MaxNameLength, "A category");
            draft.Supplier = Limited(ShopImportFields.Supplier, t => SiteTestimonials.CleanLine(t), ShopSupplier.MaxNameLength, "A supplier's name");
            draft.Slug = Say(ShopImportFields.Join).Text?.Trim().ToLowerInvariant() is { } slug && ShopCatalogs.IsSlug(slug, ShopItem.MaxSlugLength) ? slug : null;
            (draft.OnSite, draft.Taxable, draft.KeepSelling) = (YesNo(ShopImportFields.OnSite), YesNo(ShopImportFields.Tax), YesNo(ShopImportFields.KeepSelling));
            (draft.Pickup, draft.Delivery, draft.Shipping) = (YesNo(ShopImportFields.Pickup), YesNo(ShopImportFields.Delivery), YesNo(ShopImportFields.Shipping));
            if ((draft.Pickup, draft.Delivery, draft.Shipping) == (false, false, false))
            {
                draft.Problem(first.Number, first.Cell(ShopImportFields.Pickup), ShopCatalogs.NeedsWay, "No", "Yes");
            }
            draft.LowStockAt = Read(ShopImportFields.LowStock, t => ShopImportText.Count(t));
            (draft.SaleStartsOn, draft.SaleEndsOn) = (Read(ShopImportFields.SaleStarts, ShopImportText.Date), Read(ShopImportFields.SaleEnds, ShopImportText.Date));

            Variants(draft, rows, location);
            Photos(draft, rows);
            if (!draft.Stopped && draft.Variants.All(v => (v.PriceCents ?? 0) == 0))
            {
                draft.Note(first.Number, NoPrice, first.Cell(ShopImportFields.Price));
            }
            return draft;
        }

        private static void Variants(ShopImportDraft draft, IReadOnlyList<ShopImportValues> rows, Guid? location)
        {
            var sold = rows.Where(r => !r.Heads && !(r.OnlyPhotos && r != rows[0])).ToList();
            // Some systems say what a choice is called on an item's first row only
            var called = new Dictionary<int, string>();
            foreach (var row in sold)
            {
                for (var i = 0; i < row.Choices.Count; i++)
                {
                    if (row.Choices[i].Cell is not { } cell)
                    {
                        continue;
                    }
                    if (row.Choices[i].Name.Length > 0)
                    {
                        called.TryAdd(cell, row.Choices[i].Name);
                    }
                    else if (called.TryGetValue(cell, out var name))
                    {
                        row.Choices[i] = row.Choices[i] with { Name = name };
                    }
                }
            }
            if (sold.Count == 0)
            {
                sold = [rows[0]];
            }
            var names = new List<string>();
            foreach (var choice in sold.SelectMany(r => r.Choices).Select(c => c.Name).Concat(sold.SelectMany(r => r.Lists).Select(l => l.Name)))
            {
                var name = SiteTestimonials.CleanLine(choice) ?? "Option";
                if (!names.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    names.Add(name);
                }
            }
            if (names.Count == 0 && sold.Count > 1)
            {
                draft.Problem(sold[1].Number, null, "It is in the file more than once with nothing to tell the rows apart. Match the column with its size or color, or remove the extra rows.");
                sold = [sold[0]];
            }
            draft.Choices = names;

            var asked = false;
            foreach (var row in sold)
            {
                long? Money(string field)
                {
                    var read = ShopImportText.Money(row.Text(field));
                    if (read.Problem != null)
                    {
                        draft.Problem(row.Number, row.Cell(field), read.Problem, row.Text(field), read.Fix);
                    }
                    return read.Value;
                }
                var (price, sale, before, cost) = (Money(ShopImportFields.Price), Money(ShopImportFields.SalePrice), Money(ShopImportFields.BeforePrice), Money(ShopImportFields.Cost));
                // Said the other way round: what it costs now, and what it did before
                if (before > price && sale == null)
                {
                    (price, sale) = (before, price);
                }
                if (sale != null && (price == null || sale >= price || sale == 0))
                {
                    // The same as the price, or more, isn't a sale; it is how some systems write "no sale"
                    sale = null;
                }
                var sku = SiteTestimonials.CleanLine(row.Text(ShopImportFields.Sku));
                if (sku?.Length > ShopVariant.MaxSkuLength)
                {
                    draft.Problem(row.Number, row.Cell(ShopImportFields.Sku), $"A code must be {ShopVariant.MaxSkuLength} characters or fewer.", sku, sku[..ShopVariant.MaxSkuLength]);
                }
                var (barcode, wrong, fix) = ShopImportText.Barcode(row.Text(ShopImportFields.Barcode));
                if (wrong != null)
                {
                    draft.Problem(row.Number, row.Cell(ShopImportFields.Barcode), wrong, row.Text(ShopImportFields.Barcode), fix);
                }
                var counts = new Dictionary<Guid, int>();
                foreach (var (cell, text, at) in row.Counts)
                {
                    var read = ShopImportText.Count(text);
                    if (read.Problem != null)
                    {
                        draft.Problem(row.Number, cell, read.Problem, text, read.Fix);
                    }
                    else if (read.Value is { } many)
                    {
                        if ((at ?? location) is { } place)
                        {
                            counts[place] = Math.Min(ShopStock.MaxCount, counts.GetValueOrDefault(place) + many);
                        }
                        else if (!asked)
                        {
                            asked = true;
                            draft.Problem(row.Number, null, NoLocation);
                        }
                    }
                }

                var picked = new List<string>();
                foreach (var name in names)
                {
                    var choice = row.Choices.FirstOrDefault(c => string.Equals(SiteTestimonials.CleanLine(c.Name) ?? "Option", name, StringComparison.OrdinalIgnoreCase));
                    var value = SiteTestimonials.CleanLine(choice?.Value);
                    if (value == null && row.Lists.All(l => !string.Equals(l.Name, name, StringComparison.OrdinalIgnoreCase)))
                    {
                        draft.Problem(row.Number, choice?.Cell, $"It doesn't say which {name}, and other rows of this item do.");
                    }
                    else if (value?.Length > ShopOptions.MaxNameLength)
                    {
                        draft.Problem(row.Number, choice!.Cell, $"An option's name must be {ShopOptions.MaxNameLength} characters or fewer.", value, ShopImportText.Shorten(value, ShopOptions.MaxNameLength));
                    }
                    picked.Add(value ?? string.Empty);
                }
                IReadOnlyList<(Guid, int)> stock = [.. counts.Select(c => (c.Key, c.Value))];
                foreach (var options in Every(row, names, picked))
                {
                    draft.Variants.Add(new(row.Number, options, price, sale, sku, barcode, cost, stock, row.SoldOut)
                    {
                        SupplierCode = SiteTestimonials.CleanLine(row.Text(ShopImportFields.SupplierCode)) is { } code ? code[..Math.Min(code.Length, ShopSupplier.MaxCodeLength)] : null,
                    });
                }
            }

            var inputs = names.Select((name, i) => new ShopOptionGroupInput(null, name,
                [.. draft.Variants.Select(v => v.Options[i]).Where(v => v.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Select(v => new ShopOptionValueInput(null, v))])).ToList();
            if (!draft.Stopped && ShopOptions.Problem(inputs) is { } tooMany)
            {
                draft.Problem(rows[0].Number, null, tooMany);
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var twice in draft.Variants.Where(v => names.Count > 0 && !seen.Add(string.Join('\u001F', v.Options))).Take(3).ToList())
            {
                draft.Problem(twice.Row, null, $"{SameTwice} ({string.Join(", ", twice.Options)})");
            }
        }

        /// <summary>A row is one combination, unless its cell lists the options: then it is every one of them. Stopped just past what an item can have.</summary>
        private static IEnumerable<IReadOnlyList<string>> Every(ShopImportValues row, IReadOnlyList<string> names, List<string> picked)
        {
            IEnumerable<List<string>> all = [[]];
            for (var i = 0; i < names.Count; i++)
            {
                var at = i;
                var values = row.Lists.FirstOrDefault(l => string.Equals(l.Name, names[at], StringComparison.OrdinalIgnoreCase))?.Values ?? [picked[at]];
                all = all.SelectMany(so => values.Select(v => new List<string>([.. so, v])));
            }
            return all.Take(ShopItem.MaxVariants + 1);
        }

        private static void Photos(ShopImportDraft draft, IReadOnlyList<ShopImportValues> rows)
        {
            var photos = new List<ShopImportPicture>();
            foreach (var row in rows)
            {
                foreach (var photo in row.Photos.Where(p => photos.All(q => q.Url != p.Url)))
                {
                    if (!photo.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || photo.Url.Length > ShopImportPhoto.MaxUrlLength)
                    {
                        draft.Note(row.Number, NotHttps, found: photo.Url);
                    }
                    else
                    {
                        photos.Add(photo with { Alt = photo.Alt?.Length > 300 ? ShopImportText.Shorten(photo.Alt, 300) : photo.Alt });
                    }
                }
            }
            if (photos.Count > ShopItem.MaxPhotos)
            {
                draft.Note(rows[0].Number, $"It has {photos.Count} photos, and an item shows up to {ShopItem.MaxPhotos}. The first {ShopItem.MaxPhotos} come in.");
            }
            draft.Photos = [.. photos.Take(ShopItem.MaxPhotos)];
        }
    }

    /// <summary>The shop as an import compares a file with it</summary>
    public sealed class ShopImportShop(IReadOnlyList<ShopItem> items, IReadOnlyList<ShopCategory> categories, IReadOnlyList<ShopLocationName> locations)
    {
        private readonly ILookup<string, ShopItem> bySku = Codes(items, v => v.Sku == null ? null : ShopImportText.CodeKey(v.Sku));
        private readonly ILookup<string, ShopItem> byBarcode = Codes(items, v => v.Barcode == null ? null : ShopImportText.CodeKey(v.Barcode));
        private readonly HashSet<string> names = new(items.Select(i => i.Name), StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<Guid, ShopItem> byId = items.ToDictionary(i => i.ShopItemId);

        public IReadOnlyList<ShopCategory> Categories { get; } = categories;
        public IReadOnlyList<ShopLocationName> Locations { get; } = locations;

        /// <summary>Items that are known by their name alone: one that was here before the import, and the only one called that</summary>
        public ILookup<string, ShopItem>? ByName { get; init; }

        /// <summary>How many more items it can hold</summary>
        public int Room { get; set; } = Math.Max(0, ShopItem.MaxPerSite - items.Count);

        public ShopItem? Find(Guid id) => byId.GetValueOrDefault(id);

        private static ILookup<string, ShopItem> Codes(IReadOnlyList<ShopItem> items, Func<ShopVariant, string?> code) =>
            items.SelectMany(i => i.Variants.Where(v => !v.IsDeleted).Select(v => (Code: code(v), Item: i))).Where(c => c.Code != null).Distinct().ToLookup(c => c.Code!, c => c.Item);

        /// <summary>Whether the shop has it already: by SKU, then by barcode. Two answers is a problem, and never a guess.</summary>
        public (ShopItem? Item, string? Problem) Same(ShopImportDraft draft)
        {
            var bySkus = draft.Variants.Where(v => v.Sku != null).SelectMany(v => bySku[ShopImportText.CodeKey(v.Sku!)]).Distinct().ToList();
            var byBarcodes = draft.Variants.Where(v => v.Barcode != null).SelectMany(v => byBarcode[ShopImportText.CodeKey(v.Barcode!)]).Distinct().ToList();
            if (bySkus.Count > 1 || (bySkus.Count == 0 && byBarcodes.Count > 1))
            {
                var two = bySkus.Count > 1 ? bySkus : byBarcodes;
                return (null, $"Its {(bySkus.Count > 1 ? "SKUs" : "barcodes")} are on two items in your shop: {two[0].Name} and {two[1].Name}.");
            }
            if (bySkus.Count == 1 && byBarcodes.FirstOrDefault(i => i != bySkus[0]) is { } other)
            {
                return (null, $"Its SKU is on {bySkus[0].Name} in your shop and its barcode is on {other.Name}. Change one of them.");
            }
            var called = bySkus.Count + byBarcodes.Count == 0 && draft.Variants.All(v => v.Sku == null && v.Barcode == null) ? ByName?[draft.Name.ToLowerInvariant()].ToList() : null;
            return (bySkus.FirstOrDefault() ?? byBarcodes.FirstOrDefault() ?? (called?.Count == 1 ? called[0] : null), null);
        }

        /// <summary>Says what becomes of each item, and finds what is wrong between them: a code used twice, no room, too many categories</summary>
        public void Compare(IReadOnlyList<ShopImportDraft> drafts, ShopImportOptions options, Func<ShopImportDraft, string, int, int?> cellOf)
        {
            var (skus, barcodes) = (new Dictionary<string, (int Item, int Row)>(), new Dictionary<string, (int Item, int Row)>());
            var (room, claimed) = (Room, new Dictionary<Guid, int>());
            var headings = Categories.Select(c => c.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var draft in drafts)
            {
                foreach (var variant in draft.Variants)
                {
                    void Once(Dictionary<string, (int Item, int Row)> codes, string? code, string field, string what)
                    {
                        if (code == null)
                        {
                            return;
                        }
                        var key = ShopImportText.CodeKey(code);
                        if (!codes.TryAdd(key, (draft.Index, variant.Row)) && codes[key].Item != draft.Index)
                        {
                            draft.Problem(variant.Row, cellOf(draft, field, variant.Row), $"The same {what} is on row {codes[key].Row}, for something else.", code, string.Empty);
                        }
                    }
                    Once(skus, variant.Sku, ShopImportFields.Sku, "SKU");
                    Once(barcodes, variant.Barcode, ShopImportFields.Barcode, "barcode");
                }

                var (same, problem) = options.Duplicates == ShopImportDuplicates.Add ? (null, null) : Same(draft);
                draft.Same = same?.ShopItemId;
                if (problem != null)
                {
                    draft.Problem(draft.Rows[0], null, problem);
                }
                else if (same != null && options.Duplicates == ShopImportDuplicates.Update && !claimed.TryAdd(same.ShopItemId, draft.Rows[0]))
                {
                    draft.Problem(draft.Rows[0], null, $"This and row {claimed[same.ShopItemId]} are both {same.Name} in your shop.");
                }
                else if (same != null && options.Duplicates == ShopImportDuplicates.Update && ShopImportWriter.Plan(same, draft).Problem is { } wont)
                {
                    draft.Problem(draft.Rows[0], null, wont);
                }

                if (same != null && options.Duplicates == ShopImportDuplicates.Skip)
                {
                    // It isn't coming in, so nothing that is wrong with it is in the way
                    draft.Problems.Clear();
                    draft.Fate = ShopImportFates.Skip;
                    continue;
                }
                if (same == null && !draft.Stopped && --room < 0)
                {
                    draft.Problem(draft.Rows[0], null, $"Your shop can hold {ShopItem.MaxPerSite} items, and it would be past that with this one.");
                }
                draft.Fate = draft.Stopped ? ShopImportFates.Fail : same != null ? ShopImportFates.Update : ShopImportFates.Add;
                if (draft.Fate == ShopImportFates.Fail)
                {
                    continue;
                }
                if (draft.Category is { } category && !headings.Contains(category))
                {
                    if (headings.Count >= ShopCategory.MaxPerSite)
                    {
                        draft.Note(draft.Rows[0], $"Your shop has {ShopCategory.MaxPerSite} categories, which is the most it can hold, so it comes in under none.", found: category);
                    }
                    else
                    {
                        headings.Add(category);
                    }
                }
                if (same == null && names.Contains(draft.Name) && draft.Variants.All(v => v.Sku == null && v.Barcode == null))
                {
                    draft.Note(draft.Rows[0], "Your shop has an item with this name, and this one has no SKU or barcode to say whether it is the same. It will be added.");
                }
            }
        }
    }

    /// <summary>Puts an item of a file into the shop's own rows</summary>
    public static class ShopImportWriter
    {
        public const string OtherChoices = "Its choices aren't the same as the item's in your shop. Change them on the item first, or add this as a new item.";
        public const string WhichChoice = "The item in your shop comes in choices, and this doesn't say which one it is.";

        private static string? Named(string? name) => SiteTestimonials.CleanLine(name);

        /// <summary>The choices an item has once the file's are on it, or why they can't be</summary>
        public static (IReadOnlyList<ShopOptionGroup> Groups, string? Problem) Plan(ShopItem item, ShopImportDraft draft)
        {
            var groups = ShopOptions.Read(item.OptionsJson);
            var variants = item.Variants.Where(v => !v.IsDeleted).ToList();
            var known = draft.Variants.All(v => ByCode(variants, v) != null);
            if (draft.Choices.Count == 0)
            {
                return groups.Count == 0 || known ? (groups, null) : (groups, WhichChoice);
            }
            if (groups.Count != draft.Choices.Count || !groups.All(g => draft.Choices.Contains(g.Name, StringComparer.OrdinalIgnoreCase)))
            {
                return known ? (groups, null) : (groups, OtherChoices);
            }
            var wider = groups.Select(g =>
            {
                var at = At(draft, g.Name);
                return new ShopOptionGroupInput(g.Id, g.Name, [.. g.Values.Select(v => new ShopOptionValueInput(v.Id, v.Name)), .. draft.Variants.Select(v => v.Options[at])
                    .Distinct(StringComparer.OrdinalIgnoreCase).Where(v => g.Values.All(have => !string.Equals(have.Name, v, StringComparison.OrdinalIgnoreCase))).Select(v => new ShopOptionValueInput(null, v))]);
            }).ToList();
            return ShopOptions.Problem(wider) is { } problem ? (groups, problem) : (ShopOptions.Clean(wider, groups), null);
        }

        private static int At(ShopImportDraft draft, string name) => draft.Choices.Select((c, i) => (c, i)).First(c => string.Equals(c.c, name, StringComparison.OrdinalIgnoreCase)).i;

        private static ShopVariant? ByCode(IReadOnlyList<ShopVariant> variants, ShopImportVariant row) =>
            variants.FirstOrDefault(v => row.Sku != null && v.Sku != null && ShopImportText.CodeKey(v.Sku) == ShopImportText.CodeKey(row.Sku))
            ?? variants.FirstOrDefault(v => row.Barcode != null && v.Barcode != null && ShopImportText.CodeKey(v.Barcode) == ShopImportText.CodeKey(row.Barcode));

        /// <summary>
        /// Fills an item in from the file: a new one, or one the shop has. What the file doesn't say is left as it
        /// was. Answers with which of its combinations each of the file's became.
        /// </summary>
        public static IReadOnlyList<(ShopVariant Variant, ShopImportVariant From)> Fill(ShopItem item, ShopImportDraft draft, bool adding, DateOnly today)
        {
            (item.Name, item.Summary, item.Description) = (draft.Name, draft.Line ?? item.Summary, draft.Description ?? item.Description);
            (item.Taxable, item.LowStockAt) = (draft.Taxable ?? item.Taxable, draft.LowStockAt ?? item.LowStockAt);
            var ways = (draft.Pickup ?? item.Pickup, draft.Delivery ?? item.Delivery, draft.Shipping ?? item.Shipping);
            if (ways != (false, false, false))
            {
                (item.Pickup, item.Delivery, item.Shipping) = ways;
            }
            if (draft.KeepSelling is { } keep && (item.WhenOut != ShopWhenOut.Preorder || adding))
            {
                item.WhenOut = keep ? ShopWhenOut.Continue : ShopWhenOut.Stop;
            }

            var groups = adding
                ? ShopOptions.Clean([.. draft.Choices.Select((name, i) => new ShopOptionGroupInput(null, name,
                    [.. draft.Variants.Select(v => v.Options[i]).Distinct(StringComparer.OrdinalIgnoreCase).Select(v => new ShopOptionValueInput(null, v))]))], [])
                : Plan(item, draft).Groups;
            item.OptionsJson = ShopOptions.ToJson(groups);
            item.Reconcile(groups);
            var variants = item.Variants.Where(v => !v.IsDeleted).ToList();

            ShopVariant? For(ShopImportVariant row)
            {
                if (groups.Count == 0)
                {
                    return variants.Single();
                }
                if (draft.Choices.Count != groups.Count || !groups.All(g => draft.Choices.Contains(g.Name, StringComparer.OrdinalIgnoreCase)))
                {
                    return ByCode(variants, row);
                }
                var ids = groups.Select(g => g.Values.FirstOrDefault(v => string.Equals(v.Name, row.Options[At(draft, g.Name)], StringComparison.OrdinalIgnoreCase))?.Id);
                return variants.FirstOrDefault(v => v.Key == string.Join('.', ids));
            }

            var made = draft.Variants.Select(row => (Variant: For(row), From: row)).Where(m => m.Variant != null).Select(m => (m.Variant!, m.From)).ToList();
            var named = made.Select(m => m.Item1).ToHashSet();
            if (adding)
            {
                item.PriceCents = draft.PriceCents;
                // Combinations the choices would make and the file doesn't have aren't something the shop sells
                foreach (var other in variants.Where(v => !named.Contains(v)))
                {
                    other.IsHidden = true;
                }
            }
            // The file has all of it, so what most of it costs is the item's price. Otherwise the item's stays, and what differs is that combination's own.
            var whole = adding || variants.All(named.Contains);
            var priced = made.Where(m => m.From.PriceCents != null).ToList();
            if (whole && priced.Count > 0)
            {
                item.PriceCents = draft.PriceCents;
                var sales = priced.Where(m => m.From.PriceCents == item.PriceCents).Select(m => m.From.SalePriceCents).Distinct().ToList();
                item.SalePriceCents = sales.Count == 1 ? sales[0] : null;
            }
            foreach (var (variant, from) in made)
            {
                (variant.Sku, variant.Barcode, variant.CostCents) = (from.Sku ?? variant.Sku, from.Barcode ?? variant.Barcode, from.CostCents ?? variant.CostCents);
                variant.SupplierCode = from.SupplierCode ?? variant.SupplierCode;
                variant.IsSoldOut = from.SoldOut || (variant.IsSoldOut && !adding);
                if (from.PriceCents is { } price)
                {
                    var own = (price, from.SalePriceCents) != (item.PriceCents, item.SalePriceCents);
                    (variant.PriceCents, variant.SalePriceCents) = (own ? price : null, own ? from.SalePriceCents : null);
                }
            }
            var onSale = item.SalePriceCents != null || variants.Any(v => v.SalePriceCents != null);
            if (onSale)
            {
                (item.SaleStartsOn, item.SaleEndsOn) = (draft.SaleStartsOn, draft.SaleEndsOn);
            }
            item.SaleOn = onSale && (item.SaleStartsOn == null || item.SaleStartsOn <= today) && (item.SaleEndsOn == null || item.SaleEndsOn >= today);
            return made;
        }

        /// <summary>
        /// A mark of what an item says. The one kept when it was added is compared with this when the import is
        /// undone: the same, and nobody has changed it. Not of when it was last saved, which publishing also touches,
        /// nor of whether it is on the site, which is not a change to it.
        /// </summary>
        public static string Fingerprint(ShopItem item)
        {
            var said = JsonSerializer.Serialize(new
            {
                item.Name, item.Summary, item.Description, item.PriceCents, item.SalePriceCents, item.OptionsJson, item.AddOnsJson, item.NoteLabel,
                Variants = item.Variants.Where(v => !v.IsDeleted).OrderBy(v => v.Key, StringComparer.Ordinal).Select(v => string.Create(CultureInfo.InvariantCulture, $"{v.Key}|{v.PriceCents}|{v.SalePriceCents}|{v.Sku}|{v.Barcode}|{v.CostCents}")
                    // Only when there is one, so that the mark of something imported before suppliers were kept is still its mark
                    + (v.SupplierCode == null ? "" : $"|{v.SupplierCode}")),
            });
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(said)));
        }
    }
}
