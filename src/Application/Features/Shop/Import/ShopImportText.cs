using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using Elysian.Application.Features.Stays;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.Shop
{
    /// <summary>What a cell came to: a value, or what is wrong with it and, where one is likely, what to put instead</summary>
    /// <param name="Fix">What to put in the cell to put it right: "" to leave it empty, null when only its owner can say</param>
    public readonly record struct ShopImportRead<T>(T? Value, string? Problem = null, string? Fix = null) where T : struct;

    /// <summary>Reading what people type into spreadsheets: money, counts, dates, yes and no, and descriptions in HTML</summary>
    public static partial class ShopImportText
    {
        public const string NotMoney = "That isn't a price we can read.";
        public const string OtherMoney = "That price isn't in US dollars, which is what your shop sells in.";
        public const string Decimal = "This could be read two ways, so please check it.";
        public const string NotCount = "That isn't a whole number.";
        public const string NotDate = "That isn't a date we can read. Write it like 2027-01-31.";
        public const string Spreadsheet = "A spreadsheet has shortened this barcode, and its last digits are lost. Type it again from the label, or leave it out.";

        [GeneratedRegex(@"^(?:\d{1,3}(?:,\d{3})+|\d+)?(?:\.\d+)?$")]
        private static partial Regex American();

        /// <summary>12,50 or 1.234,50: how most of Europe writes it, and never how a thousand is written here</summary>
        [GeneratedRegex(@"^(\d{1,3}(?:\.\d{3})+|\d+),(\d{1,2})$")]
        private static partial Regex European();

        public static ShopImportRead<long> Money(string? cell)
        {
            var text = (cell ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                return new(null);
            }
            if (text.Any(c => c is '€' or '£' or '¥' or '₹') || OtherCode().IsMatch(text))
            {
                return new(null, OtherMoney);
            }
            text = Dollars().Replace(text, string.Empty).Replace(" ", string.Empty).Replace("\u00A0", string.Empty);
            if (string.Equals(text, "free", StringComparison.OrdinalIgnoreCase))
            {
                return new(0);
            }
            if (European().Match(text) is { Success: true } other)
            {
                return new(null, Decimal, $"{other.Groups[1].Value.Replace(".", string.Empty)}.{other.Groups[2].Value.PadRight(2, '0')}");
            }
            if (text.Length == 0 || text == "." || !American().IsMatch(text) || !decimal.TryParse(text.Replace(",", string.Empty), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount))
            {
                return new(null, NotMoney);
            }
            if (amount * 100 > ShopItem.MaxPriceCents)
            {
                return new(null, $"A price is between nothing and {ShopMoney.Format(ShopItem.MaxPriceCents)}.");
            }
            var cents = decimal.Round(amount * 100, 0, MidpointRounding.AwayFromZero);
            // 12.5000 is 12.50. 12.345 is a price that nobody is charged.
            return cents == amount * 100 ? new((long)cents) : new(null, "A price goes to the cent.", (cents / 100).ToString("0.00", CultureInfo.InvariantCulture));
        }

        [GeneratedRegex(@"^\s*(?:US\s*\$|USD\s*\$?|\$)|\s*(?:USD|\$)\s*$", RegexOptions.IgnoreCase)]
        private static partial Regex Dollars();

        [GeneratedRegex(@"\b(?:EUR|GBP|CAD|AUD|NZD|JPY|CHF|SEK|NOK|DKK|INR|MXN|BRL|ZAR)\b|\b[CA]\$", RegexOptions.IgnoreCase)]
        private static partial Regex OtherCode();

        /// <summary>A count. Below nothing is nothing: another shop's oversold count isn't one to bring here.</summary>
        public static ShopImportRead<int> Count(string? cell, int most = ShopStock.MaxCount)
        {
            var text = (cell ?? string.Empty).Trim().Replace(",", string.Empty);
            if (text.Length == 0 || text.Equals("not stocked", StringComparison.OrdinalIgnoreCase) || text.Equals("n/a", StringComparison.OrdinalIgnoreCase) || text == "-")
            {
                return new(null);
            }
            if (!decimal.TryParse(text, NumberStyles.AllowDecimalPoint | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number))
            {
                return new(null, NotCount, string.Empty);
            }
            if (number != decimal.Truncate(number))
            {
                return new(null, NotCount, decimal.Truncate(number).ToString(CultureInfo.InvariantCulture));
            }
            return number > most ? new(null, $"Type a whole number between 0 and {most:N0}.") : new((int)Math.Max(0, number));
        }

        public static ShopImportRead<DateOnly> Date(string? cell)
        {
            var text = (cell ?? string.Empty).Trim();
            if (text.Length == 0)
            {
                return new(null);
            }
            string[] exact = ["yyyy-MM-dd", "yyyy-MM-dd HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ss", "yyyy-MM-dd'T'HH:mm:ssK", "yyyy/MM/dd", "M/d/yyyy", "M/d/yyyy H:mm", "MMM d, yyyy", "MMMM d, yyyy", "d MMM yyyy", "d MMMM yyyy"];
            return DateTimeOffset.TryParseExact(text, exact, CultureInfo.GetCultureInfo("en-US"), DateTimeStyles.AssumeUniversal, out var date) && date.Year is >= 2000 and < 2100
                ? new(DateOnly.FromDateTime(date.DateTime)) : new(null, NotDate, string.Empty);
        }

        /// <summary>Yes or no however it was said: what each shop system writes for on, off, for sale and still being worked on</summary>
        public static bool? YesNo(string? cell) => (cell ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "yes" or "y" or "true" or "1" or "x" or "on" or "active" or "visible" or "published" or "taxable" or "continue" or "notify" => true,
            "no" or "n" or "false" or "0" or "-1" or "off" or "draft" or "archived" or "hidden" or "inactive" or "unlisted" or "none" or "shipping" or "deny" or "2" => false,
            _ => null,
        };

        /// <summary>A code as it is compared: whatever its case, its spaces and the zeros in front of it</summary>
        public static string CodeKey(string code)
        {
            var key = new string([.. code.ToUpperInvariant().Where(c => !char.IsWhiteSpace(c))]);
            var bare = key.TrimStart('0');
            return bare.Length == 0 ? key : bare;
        }

        /// <summary>A barcode as it is kept, with the zeros a spreadsheet took from its front put back where its last digit proves them</summary>
        public static (string? Value, string? Problem, string? Fix) Barcode(string? cell)
        {
            var text = (cell ?? string.Empty).Trim();
            if (text.EndsWith(".0", StringComparison.Ordinal))
            {
                text = text[..^2];
            }
            if (text.Length == 0)
            {
                return (null, null, null);
            }
            if (Shortened().IsMatch(text))
            {
                return (null, Spreadsheet, string.Empty);
            }
            return ShopBarcodes.WithZeros(text) is { } whole ? (whole, null, null)
                : ShopBarcodes.Problem(text) is { } problem ? (null, problem, string.Empty) : (ShopBarcodes.Clean(text), null, null);
        }

        [GeneratedRegex(@"^\d(?:[.,]\d+)?E\+?\d+$", RegexOptions.IgnoreCase)]
        private static partial Regex Shortened();

        /// <summary>A description as plain paragraphs. What is between tags is kept and the tags are not, so nothing in it can ever be more than words.</summary>
        public static string? Plain(string? cell)
        {
            if (string.IsNullOrWhiteSpace(cell))
            {
                return null;
            }
            var text = cell;
            if (Tag().IsMatch(text))
            {
                text = Unseen().Replace(text, " ");
                // A new line in HTML is a space; what makes a line there is a tag
                text = text.Replace("\r", string.Empty).Replace('\n', ' ');
                text = Bullet().Replace(text, "\n- ");
                text = Paragraph().Replace(text, "\n\n");
                text = Break().Replace(text, "\n");
                text = Tag().Replace(text, string.Empty);
            }
            text = WebUtility.HtmlDecode(text).Replace('\u00A0', ' ');
            text = string.Join('\n', text.Split('\n').Select(line => Spaces().Replace(line, " ").Trim()));
            return StayProperties.CleanText(text)?.Trim() is { Length: > 0 } clean ? clean : null;
        }

        [GeneratedRegex(@"</?[a-zA-Z][^<>]{0,2000}>|<!--.*?-->", RegexOptions.Singleline)]
        private static partial Regex Tag();

        [GeneratedRegex(@"<(script|style|head|template)\b.*?(?:</\1\s*>|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
        private static partial Regex Unseen();

        [GeneratedRegex(@"<li\b[^<>]*>\s*", RegexOptions.IgnoreCase)]
        private static partial Regex Bullet();

        [GeneratedRegex(@"</?(?:p|h[1-6]|ul|ol|table|section|article|blockquote)\b[^<>]*>", RegexOptions.IgnoreCase)]
        private static partial Regex Paragraph();

        [GeneratedRegex(@"<br\b[^<>]*>|</?(?:div|tr)\b[^<>]*>", RegexOptions.IgnoreCase)]
        private static partial Regex Break();

        [GeneratedRegex(@"[ \t]{2,}")]
        private static partial Regex Spaces();

        /// <summary>The start of something too long, ended at a word</summary>
        public static string Shorten(string text, int most)
        {
            var cut = text[..most];
            var space = cut.LastIndexOfAny([' ', '\n']);
            return (space > most / 2 ? cut[..space] : cut).TrimEnd(' ', ',', ';', '\n');
        }

        /// <summary>The addresses in a cell, however they are put beside each other: a space, a comma, a line or a bar</summary>
        public static IReadOnlyList<string> Addresses(string? cell) =>
            [.. AddressBreak().Split((cell ?? string.Empty).Trim()).Select(a => a.Trim().TrimEnd(',', ';', '|')).Where(a => a.Length > 0)];

        // A comma can be in an address, so one is only between two when what is after it starts another
        [GeneratedRegex(@"\s+|[,;|]+(?=\s*https?://)", RegexOptions.IgnoreCase)]
        private static partial Regex AddressBreak();
    }
}
