using System.Globalization;

namespace Elysian.Application.Features.Briefings
{
    /// <summary>How a briefing writes numbers and dates. Every figure is the server's; this only formats it.</summary>
    public static class BriefingText
    {
        private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

        /// <summary>"Mon Jan 11", with the year when it isn't <paramref name="today"/>'s</summary>
        public static string Day(DateOnly date, DateOnly today) =>
            date.Year == today.Year ? date.ToString("ddd MMM d", Us) : date.ToString("ddd MMM d, yyyy", Us);

        /// <summary>"Jan 11", with the year when it isn't <paramref name="today"/>'s</summary>
        public static string Short(DateOnly date, DateOnly today) =>
            date.Year == today.Year ? date.ToString("MMM d", Us) : date.ToString("MMM d, yyyy", Us);

        /// <summary>"Monday"</summary>
        public static string Weekday(DateOnly date) => date.ToString("dddd", Us);

        /// <summary>"Jan 12"</summary>
        public static string MonthDay(DateOnly date) => date.ToString("MMM d", Us);

        /// <summary>"Tuesday, January 12, 2027"</summary>
        public static string Long(DateOnly date) => date.ToString("dddd, MMMM d, yyyy", Us);

        /// <summary>"December" for a month's figures</summary>
        public static string Month(DateOnly month) => month.ToString("MMMM", Us);

        /// <summary>"tomorrow, Wed Jan 13" or "Monday, Jan 18"</summary>
        public static string When(DateOnly date, DateOnly today) =>
            date == today.AddDays(1) ? $"tomorrow, {Day(date, today)}" : $"{Weekday(date)}, {Short(date, today)}";

        /// <summary>"7:30 AM"</summary>
        public static string Time(TimeOnly time) => time.ToString("h:mm tt", Us);

        /// <summary>"$41.20", "$1,234.50"</summary>
        public static string Price(decimal value) => value.ToString("$#,##0.00", Us);

        /// <summary>"$0.42" for a dividend; "$0.0625" keeps a fourth decimal when it has one</summary>
        public static string PerShare(decimal value) =>
            decimal.Round(value, 2) == value ? value.ToString("$#,##0.00", Us) : value.ToString("$#,##0.00##", Us);

        /// <summary>"$8,412" for a person's own amounts</summary>
        public static string Dollars(decimal value) => decimal.Round(value, 0, MidpointRounding.AwayFromZero).ToString("$#,##0", Us);

        /// <summary>"about $494,000": three significant figures, for a sum worked out from a filing</summary>
        public static string About(decimal value)
        {
            if (value <= 0) return Dollars(value);
            var digits = (int)Math.Floor(Math.Log10((double)value)) + 1;
            var keep = Math.Max(0, digits - 3);
            var unit = (decimal)Math.Pow(10, keep);
            return $"about {Dollars(decimal.Round(value / unit, 0, MidpointRounding.AwayFromZero) * unit)}";
        }

        /// <summary>"$5.21 billion", "$812.4 million": a company's figure as a source gave it, only shortened</summary>
        /// <param name="places">More places, so two figures that differ don't read the same</param>
        public static string Big(decimal value, int places = 0)
        {
            var size = Math.Abs(value);
            if (size >= 1_000_000_000m) return $"{(value < 0 ? "-" : "")}{(size / 1_000_000_000m).ToString("$#,##0." + new string('0', 2 + places), Us)} billion";
            if (size >= 1_000_000m) return $"{(value < 0 ? "-" : "")}{(size / 1_000_000m).ToString("$#,##0." + new string('0', 1 + places), Us)} million";
            return Dollars(value);
        }

        /// <summary>Two figures shortened alike, with places added until they read differently (or they're equal)</summary>
        public static (string A, string B) Big(decimal a, decimal b)
        {
            for (var places = 0; places < 3; places++)
            {
                var (x, y) = (Big(a, places), Big(b, places));
                if (x != y || a == b) return (x, y);
            }
            return (Big(a, 3), Big(b, 3));
        }

        /// <summary>"12,000"</summary>
        public static string Count(decimal value) =>
            decimal.Round(value, 0) == value ? value.ToString("#,##0", Us) : value.ToString("#,##0.###", Us);

        /// <summary>"4.1%" from a percent, one decimal, no sign</summary>
        public static string Percent(decimal percent) =>
            Math.Abs(decimal.Round(percent, 1, MidpointRounding.AwayFromZero)).ToString("0.0", Us) + "%";

        /// <summary>"12%" for a share of a portfolio, or "less than 1%"</summary>
        public static string Share(decimal percent) =>
            percent < 1 ? "less than 1%" : decimal.Round(percent, 0, MidpointRounding.AwayFromZero).ToString("0", Us) + "%";

        /// <summary>"4.00%" for a rate as FRED gives it</summary>
        public static string Rate(decimal percent) => percent.ToString("0.00", Us) + "%";

        /// <summary>"0.8" percentage points</summary>
        public static string Points(decimal points) => Math.Abs(decimal.Round(points, 1, MidpointRounding.AwayFromZero)).ToString("0.0", Us);

        /// <summary>"up 4.1%" or "down 4.1%" or "unchanged"</summary>
        public static string UpDown(decimal percent) =>
            decimal.Round(percent, 1, MidpointRounding.AwayFromZero) switch
            {
                > 0 => $"up {Percent(percent)}",
                < 0 => $"down {Percent(percent)}",
                _ => "unchanged",
            };

        /// <summary>"rose 0.3%", "fell 0.3%", "was unchanged"</summary>
        public static string RoseFell(decimal percent) =>
            decimal.Round(percent, 1, MidpointRounding.AwayFromZero) switch
            {
                > 0 => $"rose {Percent(percent)}",
                < 0 => $"fell {Percent(percent)}",
                _ => "was unchanged",
            };

        /// <summary>"before the open", "after the close", or null when not given</summary>
        public static string? Hour(string? hour) => hour switch
        {
            Investments.Models.EarningsHours.BeforeOpen => "before the open",
            Investments.Models.EarningsHours.AfterClose => "after the close",
            _ => null,
        };

        /// <summary>"1 update", "5 updates"</summary>
        public static string Plural(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count} {many}";

        /// <summary>"a, b and c"; with <paramref name="serial"/>, "a, b, and c"</summary>
        public static string And(IReadOnlyList<string> parts, bool serial = false) => parts.Count switch
        {
            0 => string.Empty,
            1 => parts[0],
            2 => $"{parts[0]} and {parts[1]}",
            _ => $"{string.Join(", ", parts.Take(parts.Count - 1))}{(serial ? "," : "")} and {parts[^1]}",
        };

        public static string Capital(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];

        public static string Lower(string text) =>
            text.Length == 0 || (text.Length > 1 && char.IsUpper(text[1])) ? text : char.ToLowerInvariant(text[0]) + text[1..];

        /// <summary>A masked address for a page: "y•••@example.com"</summary>
        public static string? Mask(string? email)
        {
            if (string.IsNullOrWhiteSpace(email)) return null;
            var at = email.IndexOf('@');
            return at <= 0 ? "•••" : $"{email[0]}•••{email[at..]}";
        }
    }
}
