using System.Text;
using Elysian.Application.Features.Shop;
using Elysian.Domain.Data;

namespace Elysian.Tests.Shop
{
    /// <summary>What a file's columns are taken to be, and the items made of its rows, before anything is saved</summary>
    public class ShopImportItemTests
    {
        private static readonly ShopLocationName Mill = new(Guid.NewGuid(), "Mill Street"), Quay = new(Guid.NewGuid(), "Quay Road");
        private static readonly ShopImportSources Sources = new();

        internal static (string Source, IReadOnlyList<ShopImportDraft> Drafts, IReadOnlyList<ShopImportColumn> Columns) Read(string csv, params ShopLocationName[] places)
        {
            if (places.Length == 0)
            {
                places = [Mill];
            }
            var sheet = ShopImportFiles.Read(Encoding.UTF8.GetBytes(csv), ShopImportNames.Known);
            var known = Sources.Recognise(sheet.Headings, places);
            var mapping = known is { } k ? new ShopImportMapping(k.Source.Key, "layout", k.Columns) : new ShopImportMapping("file", "names", ShopImportNames.Match(sheet.Headings, sheet.Rows, places));
            var rows = sheet.Rows.Select(r => ShopImportValues.Read(r.Number, r.Cells, null, mapping, sheet.Headings)).ToList();
            known?.Source.Arrange(rows);
            return (mapping.Source, [.. ShopImportItems.Group(rows).Select((g, i) => { var d = ShopImportItems.Build(g, places.Length == 1 ? places[0].Id : null); d.Index = i; return d; })], mapping.Columns);
        }

        private static string Fields(string headings, string row = "a") =>
            string.Join(' ', ShopImportNames.Match(headings.Split(','), [new(2, row.Split(',').Concat(Enumerable.Repeat("", 20)).Take(headings.Split(',').Length).ToList())], [Mill]).Select(c => c.Field + (c.Sure ? "" : "?")));

        [Theory]
        [InlineData("1,234.50", 123450L, null)]
        [InlineData("$1,234.50", 123450L, null)]
        [InlineData("US$ 8", 800L, null)]
        [InlineData("8.5 USD", 850L, null)]
        [InlineData("12.5000", 1250L, null)]
        [InlineData(".99", 99L, null)]
        [InlineData("Free", 0L, null)]
        [InlineData("", null, null)]
        [InlineData("12,50", null, "12.50")]
        [InlineData("1.234,5", null, "1234.50")]
        [InlineData("12.345", null, "12.35")]
        public void Money_is_read_as_it_is_typed_and_asked_about_when_it_could_be_two_things(string typed, long? cents, string? fix)
        {
            var read = ShopImportText.Money(typed);
            Assert.Equal((cents, fix, fix != null), (read.Value, read.Fix, read.Problem != null));
        }

        [Theory]
        [InlineData("€12")]
        [InlineData("CA$12")]
        [InlineData("12 GBP")]
        [InlineData("call us")]
        [InlineData("-5")]
        [InlineData("1,23,4")]
        [InlineData("999999999")]
        public void What_isnt_a_price_in_dollars_is_said_and_never_guessed(string typed)
        {
            var read = ShopImportText.Money(typed);
            Assert.Null(read.Value);
            Assert.NotNull(read.Problem);
            Assert.Null(read.Fix);
        }

        [Fact]
        public void Barcodes_counts_dates_and_yes_or_no_are_read_however_a_system_writes_them()
        {
            // A UPC that lost its first zero, one Excel shortened, and one with a wrong digit
            Assert.Equal("036000291452", ShopImportText.Barcode("36000291452").Value);
            Assert.Equal(ShopImportText.Spreadsheet, ShopImportText.Barcode("8.85E+11").Problem);
            Assert.Equal((ShopBarcodes.WrongDigit, ""), (ShopImportText.Barcode("036000291453").Problem, ShopImportText.Barcode("036000291453").Fix));
            Assert.Equal((12, 0, 1200, null), (ShopImportText.Count("12.0").Value, ShopImportText.Count("-3").Value, ShopImportText.Count("1,200").Value, ShopImportText.Count("Not stocked").Value));
            Assert.Equal(("", "2"), (ShopImportText.Count("lots").Fix, ShopImportText.Count("2.5").Fix));
            foreach (var date in new[] { "2027-01-31", "1/31/2027", "2027-01-31 00:00:00", "Jan 31, 2027", "2027-01-31T00:00:00" })
            {
                Assert.Equal(new DateOnly(2027, 1, 31), ShopImportText.Date(date).Value);
            }
            Assert.NotNull(ShopImportText.Date("31/01/2027").Problem);
            Assert.Equal((true, false, null), (ShopImportText.YesNo("Active"), ShopImportText.YesNo("archived"), ShopImportText.YesNo("maybe")));
            Assert.Equal(ShopImportText.CodeKey(" 00ab 12"), ShopImportText.CodeKey("AB12"));
            Assert.Equal("000", ShopImportText.CodeKey("000"));
        }

        [Fact]
        public void A_description_in_html_becomes_paragraphs_with_nothing_left_that_could_run()
        {
            Assert.Equal("Flour & water.\n\nTwo days.\n\n- Vegan\n- Large\n\nAsk us",
                ShopImportText.Plain("<div><p>Flour &amp; water.</p>\n<p>Two\n days.</p><ul><li>Vegan</li><li><b>Large</b></li></ul><script>alert(1)</script><style>p{}</style><a href=\"javascript:x\">Ask us</a></div>"));
            Assert.Equal("Under 5 < 6 lbs", ShopImportText.Plain("Under 5 < 6 lbs"));
            Assert.Equal("One\n\nTwo", ShopImportText.Plain("One\r\n\r\n\r\nTwo  "));
            Assert.Null(ShopImportText.Plain("<p>&nbsp;</p>"));
        }

        [Fact]
        public void Columns_are_matched_by_common_names_and_a_guess_is_marked()
        {
            Assert.Equal("name price sku barcode count category", Fields("Product Name,Retail Price,Item Code,UPC,On Hand,Department"));
            // "Wholesale" is what it cost before it is what it costs, and a second price isn't taken for the first
            Assert.Equal("name cost price? ", Fields("Title,Wholesale Price,Our price today,Notes") + " ");
            Assert.Equal("name photo? barcode?", Fields("Naam,Foto,Code", "Brood,https://shop.example.com/a.jpg,036000291452").Replace("Naam", "").Insert(0, "name ").Replace("name name", "name"));
            Assert.Equal("name count choice", Fields("Item,Stock at Mill Street,Size"));
        }

        [Fact]
        public void A_file_made_by_hand_joins_rows_by_name_and_size_and_leaves_the_rest_apart()
        {
            var (source, drafts, _) = Read("Item,Size,Color,Price,Qty\nTee,S,Red,20,5\nTee,L,Red,22,3\n,L,Blue,22,1\nMug,,,8,\nMug,,,9,\n");
            Assert.Equal(("file", 3), (source, drafts.Count));
            Assert.Equal(["Size", "Color"], drafts[0].Choices);
            Assert.Equal(["S/Red", "L/Red", "L/Blue"], drafts[0].Variants.Select(v => string.Join('/', v.Options)));
            Assert.Equal((2200L, false), (drafts[0].PriceCents, drafts[0].Stopped));
            Assert.Equal([5, 3, 1], drafts[0].Variants.Select(v => v.Counts.Single().Quantity));
            // Two with one name and nothing to choose are two items
            Assert.Equal([800L, 900L], drafts.Skip(1).Select(d => d.PriceCents));
        }

        [Fact]
        public void A_shopify_export_is_known_old_or_new_with_its_variants_photos_and_sale()
        {
            var (source, drafts, columns) = Read(
                """
                Handle,Title,Body (HTML),Vendor,Product Category,Type,Tags,Published,Option1 Name,Option1 Value,Option2 Name,Option2 Value,Variant SKU,Variant Inventory Tracker,Variant Inventory Qty,Variant Inventory Policy,Variant Price,Variant Compare At Price,Variant Taxable,Variant Barcode,Image Src,Image Position,Image Alt Text,Cost per item,Status
                tee,Tee,"<p>Soft.</p>",Us,Apparel > Shirts,Shirts,a,TRUE,Size,Small,Color,Red,TEE-S,shopify,5,deny,20.00,25.00,TRUE,036000291452,https://cdn.example.com/tee.jpg,1,A red tee,4.10,active
                tee,,,,,,,,,Large,,Red,TEE-L,shopify,-2,deny,20.00,25.00,TRUE,,https://cdn.example.com/tee-2.jpg,2,,,
                tee,,,,,,,,,,,,,,,,,,,,https://cdn.example.com/tee-3.jpg,3,,,
                mug,Mug,,Us,Home > Mugs,,,FALSE,Title,Default Title,,,MUG,,0,continue,8.00,,FALSE,,,,,,active
                """);
            Assert.Equal(("shopify", 2), (source, drafts.Count));
            Assert.All(columns, c => Assert.True(c.Sure));
            var (tee, mug) = (drafts[0], drafts[1]);
            Assert.Empty(tee.Problems);
            Assert.Equal(("Tee", "Soft.", "Shirts", "tee", true), (tee.Name, tee.Description, tee.Category, tee.Slug, tee.OnSite));
            // Only named on the first of its rows
            Assert.Equal(["Size", "Color"], tee.Choices.Where(c => c.Length > 0));
            Assert.Equal([(2500L, 2000L, "TEE-S", 5), (2500, 2000, "TEE-L", 0)], tee.Variants.Select(v => (v.PriceCents!.Value, v.SalePriceCents!.Value, v.Sku!, v.Counts.Single().Quantity)));
            Assert.Equal((410L, "036000291452"), (tee.Variants[0].CostCents, tee.Variants[0].Barcode));
            Assert.Equal([("https://cdn.example.com/tee.jpg", "A red tee"), ("https://cdn.example.com/tee-2.jpg", null), ("https://cdn.example.com/tee-3.jpg", (string?)null)], tee.Photos.Select(p => (p.Url, p.Alt)));
            // Nothing to choose, not counted there, off the site there, and the shop's own long list of categories where it has no type
            Assert.Empty(mug.Choices);
            Assert.Empty(mug.Variants.Single().Counts);
            Assert.Equal(("Mugs", false, false, true), (mug.Category, mug.OnSite, mug.Taxable, mug.KeepSelling));

            var now = Read("Title,URL handle,Description,Type,Status,SKU,Barcodes,Option1 name,Option1 value,Price,Compare-at price,Inventory tracker,Inventory quantity,Product image URL\nLoaf,loaf,Bread.,Bread,Draft,LOAF,gtin:0;upc:036000291452,Title,Default Title,8.00,,shopify,4,https://cdn.example.com/l.jpg\n");
            Assert.Equal(("shopify", "036000291452", false, 4), (now.Source, now.Drafts[0].Variants[0].Barcode, now.Drafts[0].OnSite, now.Drafts[0].Variants[0].Counts.Single().Quantity));
        }

        [Fact]
        public void A_woocommerce_export_joins_variations_to_their_parent_by_id_or_sku()
        {
            var (source, drafts, _) = Read(
                """
                ID,Type,SKU,Name,Published,"Is featured?","Short description",Description,"Date sale price starts","Date sale price ends","Tax status","In stock?",Stock,"Backorders allowed?","Sale price","Regular price",Categories,Images,Parent,"Attribute 1 name","Attribute 1 value(s)","GTIN, UPC, EAN, or ISBN"
                10,variable,HOOD,Hoodie,1,0,Warm,"Line one\nLine two",,,taxable,1,,0,,,"Clothing > Hoodies, Clothing","https://w.example.com/h.jpg, https://w.example.com/h2.jpg",,Size,"S, M",
                11,variation,HOOD-S,"Hoodie - S",1,0,,,,,taxable,1,4,0,35,40,,,id:10,Size,S,
                12,variation,HOOD-M,"Hoodie - M",1,0,,,,,taxable,0,,0,35,40,,,HOOD,Size,M,
                13,simple,CAP,Cap,0,0,,,2027-01-01,2027-01-31,none,1,9,1,8,10,Hats,,,Material,Wool,
                14,external,EXT,Elsewhere,1,0,,,,,taxable,1,,0,,5,,,,,,
                15,variation,LOST,"Lost - S",1,0,,,,,taxable,1,,0,,5,,,id:99,Size,S,
                16,variable,BAG,Bag,1,0,,,,,taxable,1,,0,,30,,,,Color,"Red, Blue\, dark",
                """);
            Assert.Equal(("woocommerce", 5), (source, drafts.Count));
            var hoodie = drafts[0];
            Assert.Empty(hoodie.Problems);
            Assert.Equal(("Hoodie", "Warm", "Line one\nLine two", "Hoodies", 2), (hoodie.Name, hoodie.Line, hoodie.Description, hoodie.Category, hoodie.Photos.Count));
            Assert.Equal([("S", 4000L, 3500L, false), ("M", 4000, 3500, true)], hoodie.Variants.Select(v => (v.Options[0], v.PriceCents!.Value, v.SalePriceCents!.Value, v.SoldOut)));
            var cap = drafts[1];
            // What it is made of isn't something to choose
            Assert.Empty(cap.Choices);
            Assert.Equal((false, false, true, new DateOnly(2027, 1, 1)), (cap.OnSite, cap.Taxable, cap.KeepSelling, cap.SaleStartsOn));
            Assert.All(drafts.Skip(2).Take(2), d => Assert.True(d.Stopped));
            Assert.Equal(["Red", "Blue, dark"], drafts[4].Variants.Select(v => v.Options[0]));
        }

        [Fact]
        public void A_square_export_is_one_item_for_each_name_with_a_count_for_each_location()
        {
            var (source, drafts, columns) = Read(
                "Token,Item Name,Variation Name,SKU,Description,Categories,Price,GTIN,Current Quantity Mill Street,Current Quantity Quay Road,Tax - Sales Tax (8%)\n"
                + "A,Loaf,Regular,LOAF,Good,Bread (#X1),8.00,,3,4,Y\nB,Latte,Small,L-S,,Drinks,4.00,,,,Y\nC,Latte,Large,L-L,,Drinks,5.00,,,,Y\nD,Cake,Regular,,,Cakes,Variable,,,,Y\n", Mill, Quay);
            Assert.Equal(("square", 3), (source, drafts.Count));
            Assert.Equal([Mill.Id, Quay.Id], columns.Where(c => c.Field == ShopImportFields.Count).Select(c => c.LocationId!.Value));
            Assert.Equal(("Bread", 0), (drafts[0].Category, drafts[0].Choices.Count));
            Assert.Equal([(Mill.Id, 3), (Quay.Id, 4)], drafts[0].Variants[0].Counts);
            Assert.Equal(["Small", "Large"], drafts[1].Variants.Select(v => v.Options[0]));
            // Typed in at the till: it comes in with no price, and says so
            Assert.Equal((false, ShopImportItems.NoPrice), (drafts[2].Stopped, drafts[2].Problems.Single().Message));
        }

        [Fact]
        public void A_list_of_the_owners_own_may_say_dept_for_the_category()
        {
            var (_, drafts, _) = Read("Product,Dept,Price\nLoaf,Bread,8\n");
            Assert.Equal("Bread", drafts.Single().Category);
        }

        [Fact]
        public void An_etsy_export_brings_its_photos_and_says_its_choices_need_a_look()
        {
            var (source, drafts, _) = Read(
                "TITLE,DESCRIPTION,PRICE,CURRENCY_CODE,QUANTITY,TAGS,MATERIALS,IMAGE1,IMAGE2,VARIATION 1 TYPE,VARIATION 1 NAME,VARIATION 1 VALUES,SKU\n"
                + "Ring,Silver,40,USD,3,a,b,https://i.example.com/1.jpg,https://i.example.com/2.jpg,x,Size,\"6,7,8\",\"R6,R7\"\nPot,Clay,20,USD,2,,,,,,,,POT\nCup,Clay,20,EUR,2,,,,,,,,CUP\n");
            Assert.Equal("etsy", source);
            Assert.Equal((3, 2, false, 1), (drafts[0].Variants.Count, drafts[0].Photos.Count, drafts[0].Stopped, drafts[0].Problems.Count));
            Assert.All(drafts[0].Variants, v => Assert.True(v.Sku == null && v.Counts.Count == 0));
            Assert.Equal(("POT", 2), (drafts[1].Variants[0].Sku, drafts[1].Variants[0].Counts.Single().Quantity));
            Assert.True(drafts[2].Stopped);
        }

        [Fact]
        public void Our_template_reads_back_as_nothing_and_with_its_examples_renamed_as_two_items()
        {
            Assert.Empty(Read(ShopItemFiles.Template(["Mill Street"])).Drafts);
            var (source, drafts, _) = Read(ShopItemFiles.Template(["Mill Street", "Quay Road"]).Replace("Example: ", ""), Mill, Quay);
            Assert.Equal(("own", 2), (source, drafts.Count));
            Assert.All(drafts, d => Assert.Empty(d.Problems));
            Assert.Equal((2, 2), (drafts[0].Variants[0].Counts.Count, drafts[1].Variants.Count));
        }

        [Fact]
        public void What_cant_come_in_is_said_with_the_cell_and_what_to_put_there()
        {
            var (_, drafts, _) = Read($"Name,Price,Barcode,Size,Photo\n,8,,,\n{new string('n', 70)} {new string('m', 80)},8,,,\nLoaf,\"12,50\",8.85E+11,,http://a.example.com/x.jpg\nTee,20,,S,\nTee,20,,S,\nTee,20,,,\n");
            Assert.Equal(ShopImportItems.NoName, drafts[0].Problems.Single().Message);
            Assert.Equal((0, new string('n', 70)), (drafts[1].Problems.Single().Column, drafts[1].Problems.Single().Fix));
            Assert.Equal([("12.50", true), ("", true), (null, false)], drafts[2].Problems.Select(p => (p.Fix, p.Stops)));
            Assert.Contains(drafts[3].Problems, p => p.Message.StartsWith(ShopImportItems.SameTwice));

            var many = Read("Name,Size,Price\n" + string.Concat(Enumerable.Range(0, 21).Select(i => $"Tee,Size {i},20\n"))).Drafts.Single();
            Assert.Contains("up to 20 options", many.Problems.Single().Message);
        }

        [Fact]
        public void A_source_nobody_knew_of_is_one_class_and_needs_nothing_else()
        {
            var sources = new ShopImportSources([new Till()]);
            var headings = new[] { "PLU", "What", "Pence" };
            var (source, columns) = sources.Recognise(headings, [Mill])!.Value;
            var row = ShopImportValues.Read(2, ["17", "Loaf", "800"], null, new ShopImportMapping(source.Key, "layout", columns), headings);
            source.Arrange([row]);
            var draft = ShopImportItems.Build([row], null);
            Assert.Equal(("till", "Loaf", 800L, "17", false), (source.Key, draft.Name, draft.PriceCents, draft.Variants[0].Sku, draft.Stopped));
            Assert.Same(source, sources.Find("till"));
        }

        /// <summary>A till that writes its prices in the smallest coin</summary>
        internal sealed class Till() : ShopImportSource("till", "A till")
        {
            public override IReadOnlyList<ShopImportColumn>? Recognise(IReadOnlyList<string> headings, IReadOnlyList<ShopLocationName> locations) =>
                Match(headings, ["plu", "pence"], [("plu", ShopImportFields.Sku), ("what", ShopImportFields.Name), ("pence", ShopImportFields.Price)], locations);

            public override void Arrange(IReadOnlyList<ShopImportValues> rows)
            {
                foreach (var row in rows)
                {
                    row.Set(ShopImportFields.Price, (decimal.Parse(row.Text(ShopImportFields.Price)!) / 100).ToString("0.00"));
                }
            }
        }
    }
}
