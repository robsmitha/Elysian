using System.IO.Compression;
using System.Text;
using Elysian.Application.Features.Shop;

namespace Elysian.Tests.Shop
{
    /// <summary>Reading what an owner has, whatever saved it, and refusing what isn't a list with a reason</summary>
    public class ShopImportFileTests
    {
        private static ShopImportSheet Csv(string text, Encoding? encoding = null) => ShopImportFiles.Read((encoding ?? new UTF8Encoding(false)).GetBytes(text));

        private static string Why(byte[] file) => Assert.Throws<ShopImportFileException>(() => ShopImportFiles.Read(file)).Message;

        /// <summary>An Excel file as one is made: a zip of these parts</summary>
        internal static byte[] Excel(string sheet, string? strings = null, string? styles = null, string? workbook = null, string? relations = null, string path = "xl/worksheets/sheet1.xml")
        {
            using var file = new MemoryStream();
            using (var zip = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true))
            {
                void Add(string name, string? text)
                {
                    if (text != null)
                    {
                        using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                        writer.Write(text);
                    }
                }
                const string main = "xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"";
                Add("[Content_Types].xml", "<Types/>");
                Add("xl/workbook.xml", workbook);
                Add("xl/_rels/workbook.xml.rels", relations);
                Add("xl/sharedStrings.xml", strings == null ? null : $"<sst {main}>{strings}</sst>");
                Add("xl/styles.xml", styles == null ? null : $"<styleSheet {main}>{styles}</styleSheet>");
                Add(path, sheet.StartsWith("<!DOCTYPE") ? sheet : $"<worksheet {main}><sheetData>{sheet}</sheetData></worksheet>");
            }
            return file.ToArray();
        }

        [Theory]
        [InlineData("Name,Price\r\nLoaf,8\r\n")]
        [InlineData("Name;Price\nLoaf;8")]
        [InlineData("Name\tPrice\rLoaf\t8\r")]
        [InlineData("sep=;\r\nName;Price\r\nLoaf;8")]
        [InlineData("\uFEFFName,Price\r\n\r\n , \r\nLoaf,8\r\n,\r\n")]
        public void Rows_are_read_whatever_is_between_the_cells(string text)
        {
            var sheet = Csv(text);
            Assert.Equal(["Name", "Price"], sheet.Headings);
            Assert.Equal(["Loaf", "8"], Assert.Single(sheet.Rows).Cells);
        }

        [Fact]
        public void Quotes_line_breaks_and_a_row_shorter_than_the_headings_are_read_as_they_were_meant()
        {
            var sheet = Csv("Name,Description,Price\n\"Loaf, large\",\"Flour.\n\nSaid \"\"best\"\"\",8\nPot,6\" wide\n");
            Assert.Equal(["Loaf, large", "Flour.\n\nSaid \"best\"", "8"], sheet.Rows[0].Cells);
            Assert.Equal(["Pot", "6\" wide", ""], sheet.Rows[1].Cells);
            // As a spreadsheet numbers them: a row is a row however many lines are in it
            Assert.Equal([2, 3], sheet.Rows.Select(r => r.Number));
        }

        [Fact]
        public void Every_usual_way_of_writing_letters_is_understood()
        {
            const string text = "Name,Price\nCrème brûlée,8\n";
            foreach (var encoding in new[] { new UTF8Encoding(true), Encoding.Unicode, Encoding.BigEndianUnicode, CodePagesEncodingProvider.Instance.GetEncoding(1252)! })
            {
                Assert.Equal("Crème brûlée", ShopImportFiles.Read([.. encoding.GetPreamble(), .. encoding.GetBytes(text)]).Rows[0].Cells[0]);
            }
        }

        [Fact]
        public void Headings_are_found_under_a_title_and_a_column_with_none_is_given_its_letter()
        {
            var sheet = ShopImportFiles.Read(Encoding.UTF8.GetBytes("Corner Street Bakery\n\nAs of,May\nName,Price,,Unused\nLoaf,8,yes,\n"), cells => cells.Count(c => c is "Name" or "Price"));
            Assert.Equal(["Name", "Price", "Column C", "Unused"], sheet.Headings);
            Assert.Equal((5, "yes"), (sheet.Rows[0].Number, sheet.Rows[0].Cells[2]));
            // With no heading it knows, the first row that isn't a title
            Assert.Equal(["Naam", "Prijs"], Csv("My list\nNaam,Prijs\nBrood,8\n").Headings);
        }

        [Fact]
        public void The_mark_that_kept_a_cell_from_being_a_formula_is_taken_off_again()
        {
            var sheet = Csv("Name,SKU\n'=Loaf,'-12\n'tis bread,7\n");
            Assert.Equal(["=Loaf", "-12"], sheet.Rows[0].Cells);
            Assert.Equal("'tis bread", sheet.Rows[1].Cells[0]);
        }

        [Fact]
        public void An_Excel_file_is_read_by_its_first_sheet_with_numbers_as_they_were_typed()
        {
            const string workbook = """<workbook xmlns:r="x"><sheets><sheet name="Notes" state="hidden" r:id="rId1"/><sheet name="Items" r:id="rId7"/></sheets></workbook>""";
            const string relations = """<Relationships><Relationship Id="rId1" Target="worksheets/sheet1.xml"/><Relationship Id="rId7" Target="/xl/worksheets/sheet9.xml"/></Relationships>""";
            var file = Excel(
                """
                <row r="1"><c r="A1" t="s"><v>0</v></c><c r="B1" t="inlineStr"><is><t>Price</t></is></c><c r="C1" t="str"><f>A9</f><v>Barcode</v></c><c r="E1" t="s"><v>1</v></c></row>
                <row r="4"><c r="A4" t="s"><v>2</v></c><c r="B4"><v>19.989999999999998</v></c><c r="C4"><v>8.85000000001E+11</v></c><c r="D4" t="b"><v>1</v></c><c r="E4" s="1"><v>46387</v></c></row>
                <row r="5"><c r="A5"/><c r="B5" t="e"><v>#REF!</v></c></row>
                """,
                "<si><t>Name</t></si><si><t>Sale starts</t></si><si><r><t>Sourdough</t></r><r><t xml:space=\"preserve\"> loaf</t></r><rPh sb=\"0\" eb=\"1\"><t>SAO</t></rPh></si>",
                "<numFmts><numFmt numFmtId=\"164\" formatCode=\"yyyy\\-mm\\-dd\"/></numFmts><cellStyleXfs><xf numFmtId=\"164\"/></cellStyleXfs><cellXfs><xf numFmtId=\"0\"/><xf numFmtId=\"164\"/></cellXfs>",
                workbook, relations, "xl/worksheets/sheet9.xml");

            var sheet = ShopImportFiles.Read(file);
            Assert.Equal(["Name", "Price", "Barcode", "Column D", "Sale starts"], sheet.Headings);
            var row = Assert.Single(sheet.Rows);
            Assert.Equal((4, "Sourdough loaf,19.99,885000000001,TRUE,2026-12-31"), (row.Number, string.Join(',', row.Cells)));
        }

        [Fact]
        public void What_isnt_a_list_is_refused_with_what_to_do_about_it()
        {
            Assert.Equal(ShopImportFiles.Empty, Why([]));
            Assert.Equal(ShopImportFiles.Empty, Why(" \n,,\n"u8.ToArray()));
            Assert.Equal(ShopImportFiles.NoRows, Why("Name,Price\n"u8.ToArray()));
            Assert.Equal(ShopImportFiles.OldExcel, Why([0xD0, 0xCF, 0x11, 0xE0, 1, 2]));
            Assert.Equal(ShopImportFiles.TooBig, Why(new byte[ShopImportFiles.MaxBytes + 1]));
            Assert.Equal(ShopImportFiles.NotAList, Why([0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 13]));
            Assert.Equal(ShopImportFiles.NotAList, Why("<html><body>Sign in</body></html>"u8.ToArray()));
            Assert.Equal(ShopImportFiles.NotReadable, Why([0x50, 0x4B, 3, 4, 9, 9, 9]));
            Assert.Equal(ShopImportFiles.TooManyRows, Why(Encoding.UTF8.GetBytes("Name\n" + string.Concat(Enumerable.Repeat("Loaf\n", ShopImportFiles.MaxRows + 1)))));
        }

        [Fact]
        public void An_Excel_file_cant_unpack_without_end_or_reach_outside_itself()
        {
            // Small as a zip, far too much once unpacked
            var bomb = Excel($"<row><c t=\"inlineStr\"><is><t>{new string('a', ShopImportFiles.MaxUnpackedBytes + 1000)}</t></is></c></row>");
            Assert.True(bomb.Length < ShopImportFiles.MaxBytes);
            Assert.Equal(ShopImportFiles.NotReadable, Why(bomb));
            Assert.Equal(ShopImportFiles.NotReadable, Why(Excel("<!DOCTYPE x [<!ENTITY y SYSTEM \"file:///c:/windows/win.ini\">]><worksheet><sheetData><row><c t=\"str\"><v>&y;</v></c></row></sheetData></worksheet>")));
            // A document or a slide show is a zip too
            Assert.Equal(ShopImportFiles.NotAList, Why(Excel("", path: "word/document.xml")));
        }
    }
}
