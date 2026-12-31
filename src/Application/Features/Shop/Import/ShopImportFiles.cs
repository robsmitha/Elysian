using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Elysian.Application.Features.Shop
{
    /// <param name="Number">Its row in the file, as a spreadsheet numbers them</param>
    /// <param name="Cells">As many as there are headings</param>
    public sealed record ShopImportLine(int Number, IReadOnlyList<string> Cells);

    /// <summary>A file read into headings and rows of text, before anything is made of it</summary>
    public sealed record ShopImportSheet(IReadOnlyList<string> Headings, IReadOnlyList<ShopImportLine> Rows);

    /// <summary>A file that can't be read, and why, in words for the owner</summary>
    public sealed class ShopImportFileException(string message) : Exception(message);

    /// <summary>
    /// Reads a list of items from what an owner has: CSV with commas, semicolons or tabs, or the first sheet of
    /// an Excel file. An Excel file is a zip of XML, so how much it may unpack to is limited, no outside
    /// reference in it is followed, and its formulas are never run: only the answers saved with them are read.
    /// </summary>
    public static class ShopImportFiles
    {
        public const int MaxBytes = 10 * 1024 * 1024;
        public const int MaxRows = 10_000;
        public const int MaxColumns = 200;
        public const int MaxUnpackedBytes = 150 * 1024 * 1024;

        /// <summary>The most a spreadsheet keeps in one cell</summary>
        public const int MaxCell = 32_767;

        /// <summary>How far down the headings are looked for: some files start with a title or a note</summary>
        private const int HeadingRows = 15;

        public const string Empty = "There is nothing in that file.";
        public const string NoRows = "That file has headings and no items under them.";
        public const string TooBig = "That file is over 10 MB. Split it in two and import each part.";
        public const string TooManyRows = "That file has more than 10,000 rows. Split it in two and import each part.";
        public const string OldExcel = "That is an old kind of Excel file, or one with a password. Open it in Excel, choose Save As, pick “Excel Workbook (.xlsx)” with no password, and choose the new file.";
        public const string NotReadable = "That file couldn't be read. Save it as CSV or as an Excel workbook (.xlsx) and choose it again.";
        public const string NotAList = "That doesn't look like a list of items. Choose a CSV or Excel (.xlsx) file.";

        /// <param name="known">How much a row looks like headings: how many of its cells are names of things an item has</param>
        public static ShopImportSheet Read(byte[] file, Func<IReadOnlyList<string>, int>? known = null)
        {
            if (file.Length == 0)
            {
                throw new ShopImportFileException(Empty);
            }
            if (file.Length > MaxBytes)
            {
                throw new ShopImportFileException(TooBig);
            }
            if (file.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xD0, 0xCF, 0x11, 0xE0]))
            {
                throw new ShopImportFileException(OldExcel);
            }
            var rows = file.AsSpan().StartsWith((ReadOnlySpan<byte>)[0x50, 0x4B, 0x03, 0x04]) ? ReadExcel(file) : ReadText(file);
            return Headed(rows, known ?? (_ => 0));
        }

        /// <summary>Finds the row of headings, and lines every row under it up with them</summary>
        private static ShopImportSheet Headed(List<ShopImportLine> rows, Func<IReadOnlyList<string>, int> known)
        {
            rows = [.. rows.Where(r => r.Cells.Any(c => c.Length > 0))];
            if (rows.Count == 0)
            {
                throw new ShopImportFileException(Empty);
            }
            static int Filled(ShopImportLine row) => row.Cells.Count(c => c.Length > 0);
            var first = rows.Take(HeadingRows).ToList();
            var best = first.MaxBy(r => known(r.Cells))!;
            // With no name it knows, the first row that fills more than one cell: a title fills one
            var head = known(best.Cells) > 0 ? best : first.FirstOrDefault(r => Filled(r) > 1) ?? first[0];
            // What is past the last heading has no name, and an empty heading over something still holds it
            var width = Math.Min(rows.Where(r => r.Number >= head.Number).Max(r => LastFilled(r.Cells)) + 1, MaxColumns);
            string Cell(ShopImportLine row, int i) => i < row.Cells.Count ? row.Cells[i] : string.Empty;
            var used = Enumerable.Range(0, width).Where(i => rows.Any(r => r.Number >= head.Number && Cell(r, i).Length > 0)).ToList();
            var headings = used.Select(i => Cell(head, i) is { Length: > 0 } name ? name.Length > 200 ? name[..200] : name : $"Column {ColumnName(i)}").ToList();
            var under = rows.Where(r => r.Number > head.Number).Select(r => new ShopImportLine(r.Number, [.. used.Select(i => Cell(r, i))]))
                .Where(r => r.Cells.Any(c => c.Length > 0)).ToList();
            return under.Count switch
            {
                0 => throw new ShopImportFileException(NoRows),
                > MaxRows => throw new ShopImportFileException(TooManyRows),
                _ => new(headings, under),
            };
        }

        private static int LastFilled(IReadOnlyList<string> cells)
        {
            for (var i = cells.Count - 1; i >= 0; i--)
            {
                if (cells[i].Length > 0)
                {
                    return i;
                }
            }
            return -1;
        }

        /// <summary>A column as a spreadsheet names it: A to Z, then AA</summary>
        private static string ColumnName(int index) => index < 26 ? $"{(char)('A' + index)}" : ColumnName(index / 26 - 1) + (char)('A' + index % 26);

        /// <summary>Text as it is kept: no control characters but line breaks, trimmed, and without the mark that keeps a cell from being a formula</summary>
        private static string Clean(string value)
        {
            var text = value.Length > MaxCell ? value[..MaxCell] : value;
            if (text.Any(c => char.IsControl(c) && c is not ('\n' or '\r' or '\t')))
            {
                text = new string([.. text.Where(c => !char.IsControl(c) || c is '\n' or '\r' or '\t')]);
            }
            text = text.Trim().Trim('\uFEFF', '\u00A0', '\u200B').Trim();
            return text.Length > 1 && text[0] == '\'' && "=+-@".Contains(text[1]) ? text[1..] : text;
        }

        // ---- CSV

        private static List<ShopImportLine> ReadText(byte[] file)
        {
            var text = Decode(file);
            // A zero byte is in no text: a picture, a PDF or a program with its name changed
            if (text.Contains('\0') || text.StartsWith("%PDF", StringComparison.Ordinal) || text.TrimStart().StartsWith("<", StringComparison.Ordinal))
            {
                throw new ShopImportFileException(NotAList);
            }
            var start = 0;
            char? told = null;
            // Excel's own way of saying what is between the cells
            if (text.Length > 5 && text.StartsWith("sep=", StringComparison.OrdinalIgnoreCase) && (text[5] is '\r' or '\n'))
            {
                told = text[4];
                start = text.IndexOf('\n') + 1;
            }
            return ParseCsv(text, start, told ?? Separator(text, start), start > 0 ? 2 : 1);
        }

        private static string Decode(byte[] file)
        {
            if (file.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            {
                return Encoding.UTF8.GetString(file, 3, file.Length - 3);
            }
            if (file.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFF, 0xFE]))
            {
                return Encoding.Unicode.GetString(file, 2, file.Length - 2);
            }
            if (file.AsSpan().StartsWith((ReadOnlySpan<byte>)[0xFE, 0xFF]))
            {
                return Encoding.BigEndianUnicode.GetString(file, 2, file.Length - 2);
            }
            try
            {
                return new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(file);
            }
            catch (DecoderFallbackException)
            {
                // What older Excel on Windows saves as plain CSV
                return CodePagesEncodingProvider.Instance.GetEncoding(1252)!.GetString(file);
            }
        }

        /// <summary>What is between the cells: whichever of the usual ones is outside quotes most on the first lines that have any</summary>
        private static char Separator(string text, int start)
        {
            Dictionary<char, int> counts = new() { [','] = 0, [';'] = 0, ['\t'] = 0 };
            var (quoted, lines) = (false, 0);
            for (var i = start; i < text.Length && lines < 5; i++)
            {
                var c = text[i];
                if (c == '"')
                {
                    quoted = !quoted;
                }
                else if (!quoted && c == '\n')
                {
                    lines++;
                }
                else if (!quoted && counts.TryGetValue(c, out var n))
                {
                    counts[c] = n + 1;
                }
            }
            return counts.MaxBy(c => c.Value).Key;
        }

        private static List<ShopImportLine> ParseCsv(string text, int start, char separator, int number)
        {
            var rows = new List<ShopImportLine>();
            var cells = new List<string>();
            var cell = new StringBuilder();
            var quoted = false;

            void EndCell()
            {
                if (cells.Count < MaxColumns)
                {
                    cells.Add(Clean(cell.ToString()));
                }
                cell.Clear();
            }

            void EndRow()
            {
                EndCell();
                if (cells.Any(c => c.Length > 0))
                {
                    rows.Add(new(number, cells));
                    if (rows.Count > MaxRows + HeadingRows)
                    {
                        throw new ShopImportFileException(TooManyRows);
                    }
                }
                number++;
                cells = [];
            }

            for (var i = start; i < text.Length; i++)
            {
                var c = text[i];
                if (quoted)
                {
                    if (c != '"')
                    {
                        cell.Append(c);
                    }
                    else if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        cell.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                // Only at a cell's start: a quote in the middle of one (a 6" pot) is only a quote
                else if (c == '"' && string.IsNullOrWhiteSpace(cell.ToString()))
                {
                    cell.Clear();
                    quoted = true;
                }
                else if (c == separator)
                {
                    EndCell();
                }
                else if (c is '\n' or '\r')
                {
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }
                    EndRow();
                }
                else
                {
                    cell.Append(c);
                }
            }
            if (cell.Length > 0 || cells.Count > 0)
            {
                EndRow();
            }
            return rows;
        }

        // ---- Excel

        private static readonly XmlReaderSettings Xml = new()
        {
            DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, IgnoreComments = true, IgnoreProcessingInstructions = true, MaxCharactersFromEntities = 1024,
        };

        private static List<ShopImportLine> ReadExcel(byte[] file)
        {
            try
            {
                using var zip = new ZipArchive(new MemoryStream(file, writable: false), ZipArchiveMode.Read);
                var budget = new Budget();
                var sheet = FirstSheet(zip, budget) ?? throw new ShopImportFileException(NotAList);
                var (dates, strings) = (DateStyles(zip, budget), SharedStrings(zip, budget));
                using var reader = Open(sheet, budget);
                return Rows(reader, strings, dates);
            }
            catch (Exception ex) when (ex is InvalidDataException or XmlException or NotSupportedException or EndOfStreamException)
            {
                throw new ShopImportFileException(NotReadable);
            }
        }

        private static ZipArchiveEntry? Entry(ZipArchive zip, string path) =>
            zip.Entries.FirstOrDefault(e => string.Equals(e.FullName.Replace('\\', '/').TrimStart('/'), path, StringComparison.OrdinalIgnoreCase));

        private static XmlReader Open(ZipArchiveEntry entry, Budget budget) => XmlReader.Create(new Limited(entry.Open(), budget), Xml);

        /// <summary>The first sheet as the workbook orders them, which isn't always the one in sheet1.xml</summary>
        private static ZipArchiveEntry? FirstSheet(ZipArchive zip, Budget budget)
        {
            string? id = null;
            if (Entry(zip, "xl/workbook.xml") is { } workbook)
            {
                using var reader = Open(workbook, budget);
                while (id == null && reader.Read())
                {
                    if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "sheet" && (reader.GetAttribute("state") ?? "visible") == "visible")
                    {
                        id = Attribute(reader, "id");
                    }
                }
            }
            if (id != null && Entry(zip, "xl/_rels/workbook.xml.rels") is { } relations)
            {
                using var reader = Open(relations, budget);
                while (reader.Read())
                {
                    if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "Relationship" && reader.GetAttribute("Id") == id && reader.GetAttribute("Target") is { } target)
                    {
                        return Entry(zip, target.StartsWith('/') ? target.TrimStart('/') : $"xl/{target}");
                    }
                }
            }
            return Entry(zip, "xl/worksheets/sheet1.xml");
        }

        /// <summary>An attribute by its name alone, whatever its namespace's prefix</summary>
        private static string? Attribute(XmlReader reader, string name)
        {
            for (var i = 0; i < reader.AttributeCount; i++)
            {
                reader.MoveToAttribute(i);
                if (reader.LocalName == name)
                {
                    var value = reader.Value;
                    reader.MoveToElement();
                    return value;
                }
            }
            reader.MoveToElement();
            return null;
        }

        private static List<string> SharedStrings(ZipArchive zip, Budget budget)
        {
            var strings = new List<string>();
            if (Entry(zip, "xl/sharedStrings.xml") is { } entry)
            {
                using var reader = Open(entry, budget);
                while (reader.Read())
                {
                    if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "si")
                    {
                        strings.Add(Words(reader));
                    }
                }
            }
            return strings;
        }

        /// <summary>The words of a string, which may be in pieces of different looks; not how it is pronounced, which can sit beside them</summary>
        private static string Words(XmlReader reader)
        {
            if (reader.IsEmptyElement)
            {
                return string.Empty;
            }
            var (words, depth, aside) = (new StringBuilder(), reader.Depth, 0);
            while (reader.Read() && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth))
            {
                if (reader.LocalName == "rPh" && !reader.IsEmptyElement)
                {
                    aside += reader.NodeType == XmlNodeType.Element ? 1 : reader.NodeType == XmlNodeType.EndElement ? -1 : 0;
                }
                else if (aside == 0 && words.Length <= MaxCell && (reader.NodeType is XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.CDATA))
                {
                    words.Append(reader.Value);
                }
            }
            return words.ToString();
        }

        /// <summary>Which of the workbook's looks show a number as a date</summary>
        private static HashSet<int> DateStyles(ZipArchive zip, Budget budget)
        {
            var (formats, dates, index, inside) = (new Dictionary<int, bool>(), new HashSet<int>(), 0, false);
            if (Entry(zip, "xl/styles.xml") is not { } entry)
            {
                return dates;
            }
            using var reader = Open(entry, budget);
            while (reader.Read())
            {
                if (reader.LocalName == "cellXfs")
                {
                    inside = reader.NodeType == XmlNodeType.Element && !reader.IsEmptyElement;
                }
                else if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "numFmt" && int.TryParse(reader.GetAttribute("numFmtId"), out var id))
                {
                    var code = reader.GetAttribute("formatCode") ?? string.Empty;
                    formats[id] = code.Contains('y', StringComparison.OrdinalIgnoreCase) && code.Contains('m', StringComparison.OrdinalIgnoreCase);
                }
                else if (inside && reader.NodeType == XmlNodeType.Element && reader.LocalName == "xf")
                {
                    if (int.TryParse(reader.GetAttribute("numFmtId"), out var format) && (format is >= 14 and <= 17 or 22 || formats.GetValueOrDefault(format)))
                    {
                        dates.Add(index);
                    }
                    index++;
                }
            }
            return dates;
        }

        private static List<ShopImportLine> Rows(XmlReader reader, List<string> strings, HashSet<int> dates)
        {
            var rows = new List<ShopImportLine>();
            var number = 0;
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "row")
                {
                    continue;
                }
                number = int.TryParse(reader.GetAttribute("r"), out var said) && said > number ? said : number + 1;
                if (reader.IsEmptyElement)
                {
                    continue;
                }
                var (cells, depth) = (new List<string>(), reader.Depth);
                while (reader.Read() && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth))
                {
                    if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "c")
                    {
                        var at = ColumnOf(reader.GetAttribute("r")) ?? cells.Count;
                        var (kind, style) = (reader.GetAttribute("t"), int.TryParse(reader.GetAttribute("s"), out var s) ? s : 0);
                        var value = Value(reader, kind, dates.Contains(style), strings);
                        if (at < MaxColumns)
                        {
                            while (cells.Count <= at)
                            {
                                cells.Add(string.Empty);
                            }
                            cells[at] = Clean(value);
                        }
                    }
                }
                if (cells.Any(c => c.Length > 0))
                {
                    rows.Add(new(number, cells));
                    if (rows.Count > MaxRows + HeadingRows)
                    {
                        throw new ShopImportFileException(TooManyRows);
                    }
                }
            }
            return rows;
        }

        /// <summary>"C7" is the third column, counted from 0</summary>
        private static int? ColumnOf(string? reference)
        {
            var column = 0;
            foreach (var c in reference ?? string.Empty)
            {
                if (!char.IsAsciiLetter(c) || column > 20_000)
                {
                    break;
                }
                column = column * 26 + (char.ToUpperInvariant(c) - 'A' + 1);
            }
            return column == 0 ? null : column - 1;
        }

        private static string Value(XmlReader reader, string? kind, bool date, List<string> strings)
        {
            if (reader.IsEmptyElement)
            {
                return string.Empty;
            }
            var (raw, words, depth) = (string.Empty, string.Empty, reader.Depth);
            // Reading an element's words leaves the reader on its end, so nothing after it is stepped over
            while (reader.Read() && !(reader.NodeType == XmlNodeType.EndElement && reader.Depth == depth))
            {
                if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "v")
                {
                    raw = Words(reader);
                }
                else if (reader.NodeType == XmlNodeType.Element && reader.LocalName == "is")
                {
                    words = Words(reader);
                }
            }
            switch (kind)
            {
                case "s":
                    return int.TryParse(raw, out var index) && index >= 0 && index < strings.Count ? strings[index] : string.Empty;
                case "inlineStr":
                    return words;
                case "b":
                    return raw == "1" ? "TRUE" : "FALSE";
                case "e":
                    return string.Empty;
                case "str":
                    return raw;
            }
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) || !double.IsFinite(number))
            {
                return raw;
            }
            if (date && number is >= 1 and < 2_958_466)
            {
                return DateTime.FromOADate(number).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            }
            // Written out in full, never as 8.85E+11, and as the price that was typed, not the nearest fraction to it
            return Math.Abs(number) < 1e15 ? ((decimal)number).ToString("0.##########", CultureInfo.InvariantCulture) : raw;
        }

        /// <summary>How much more may be unpacked, over every part of the file</summary>
        private sealed class Budget
        {
            public long Left = MaxUnpackedBytes;
        }

        private sealed class Limited(Stream inner, Budget budget) : Stream
        {
            public override int Read(byte[] buffer, int offset, int count) => Took(inner.Read(buffer, offset, count));

            public override int Read(Span<byte> buffer) => Took(inner.Read(buffer));

            private int Took(int read) => (budget.Left -= read) < 0 ? throw new ShopImportFileException(NotReadable) : read;

            protected override void Dispose(bool disposing)
            {
                if (disposing)
                {
                    inner.Dispose();
                }
                base.Dispose(disposing);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
