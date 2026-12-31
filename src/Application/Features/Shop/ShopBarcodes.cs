using Elysian.Domain.Data;

namespace Elysian.Application.Features.Shop
{
    /// <summary>
    /// The number under a barcode: 8, 12, 13 or 14 digits, the last of which proves the others. A shop's own
    /// labels that aren't one of these go in the SKU.
    /// </summary>
    public static class ShopBarcodes
    {
        public const string NotOne = "A barcode is the 8, 12, 13 or 14 digits printed under the bars. Put a code of your own in SKU.";
        public const string WrongDigit = "One of the digits of that barcode is wrong. Check it against the label.";

        /// <summary>What is wrong with what was typed, or null for nothing typed and for a real one</summary>
        public static string? Problem(string? typed)
        {
            var digits = Digits(typed);
            return digits.Length == 0 && string.IsNullOrWhiteSpace(typed) ? null
                : digits.Length is not (8 or 12 or 13 or 14) || !digits.All(char.IsAsciiDigit) ? NotOne
                : Clean(typed) == null ? WrongDigit : null;
        }

        /// <summary>The number as it is kept: digits only, a short UPC written out in full. Null for nothing, and for what isn't one.</summary>
        public static string? Clean(string? typed)
        {
            var digits = Digits(typed);
            return digits.Length is not (8 or 12 or 13 or 14) || !digits.All(char.IsAsciiDigit) ? null
                : Proves(digits) ? digits
                : digits.Length == 8 && WrittenOut(digits) is { } full && Proves(full) ? full
                : null;
        }

        /// <summary>The same product whichever way its number was written: a scanner may add or drop leading zeros</summary>
        public static string Key(string barcode) => barcode.TrimStart('0');

        /// <summary>
        /// Puts back zeros a spreadsheet took off the front. Only when exactly one length makes the check digit
        /// right, and only for a number long enough that it can't be a shop's own short code.
        /// </summary>
        public static string? WithZeros(string? typed)
        {
            var digits = Digits(typed);
            // 10 and 11 digits are a UPC of 12 that lost one or two; fewer could be anything
            return digits.Length is 10 or 11 && digits.All(char.IsAsciiDigit) && Proves(digits.PadLeft(12, '0')) ? digits.PadLeft(12, '0') : null;
        }

        private static string Digits(string? typed) => new([.. (typed ?? string.Empty).Where(c => !char.IsWhiteSpace(c) && c != '-')]);

        /// <summary>The last digit is what the rest come to: threes and ones from the right</summary>
        private static bool Proves(string digits)
        {
            var sum = 0;
            for (var i = 0; i < digits.Length - 1; i++)
            {
                sum += (digits[^(i + 2)] - '0') * (i % 2 == 0 ? 3 : 1);
            }
            return (10 - sum % 10) % 10 == digits[^1] - '0' && digits.Any(d => d != '0');
        }

        /// <summary>The eight digits on a small package (UPC-E) as the twelve they stand for</summary>
        private static string? WrittenOut(string d)
        {
            if (d[0] is not ('0' or '1'))
            {
                return null;
            }
            var middle = d[6] switch
            {
                '0' or '1' or '2' => $"{d[1]}{d[2]}{d[6]}0000{d[3]}{d[4]}{d[5]}",
                '3' => $"{d[1]}{d[2]}{d[3]}00000{d[4]}{d[5]}",
                '4' => $"{d[1]}{d[2]}{d[3]}{d[4]}00000{d[5]}",
                _ => $"{d[1]}{d[2]}{d[3]}{d[4]}{d[5]}0000{d[6]}",
            };
            return $"{d[0]}{middle}{d[7]}";
        }
    }
}
