using System.Globalization;
using System.Text.Json;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.Stays
{
    /// <summary>A tax added to a stay</summary>
    /// <param name="Percent">8.5 is eight and a half per cent</param>
    /// <param name="OnCleaning">Whether it is charged on the cleaning fee as well as the nights</param>
    public sealed record StayTax(string Name, decimal Percent, bool OnCleaning = false);

    /// <summary>Everything about a property that a price or a "can these dates be booked" depends on</summary>
    /// <param name="NightlyCents">Null when the owner hasn't set a price: nothing can be booked</param>
    /// <param name="WeekendNights">Days of the week (0 is Sunday) whose night costs the weekend rate</param>
    /// <param name="CheckInDays">Days of the week a stay may start on; empty for any</param>
    public sealed record StayPricing(long? NightlyCents, long? WeekendCents, IReadOnlyList<int> WeekendNights, long CleaningCents,
        IReadOnlyList<StayTax> Taxes, int MinNights, int MaxNights, int MinNoticeDays, int MaxAdvanceDays, IReadOnlyList<int> CheckInDays, int MaxGuests)
    {
        public bool Bookable => NightlyCents is > 0;

        /// <summary>The first day a guest booking today could arrive</summary>
        public DateOnly FirstCheckIn(DateOnly today) => today.AddDays(Math.Max(0, MinNoticeDays));

        /// <summary>The last day a stay booked today could end</summary>
        public DateOnly LastCheckOut(DateOnly today) => today.AddDays(Math.Max(1, MaxAdvanceDays));
    }

    /// <param name="LastNight">The last night it covers</param>
    /// <param name="MinNights">The shortest stay that starts in it; null for the property's own</param>
    public sealed record StaySeason(string Name, DateOnly FirstNight, DateOnly LastNight, long NightlyCents, long? WeekendCents, int? MinNights);

    /// <param name="Season">The seasonal rate that priced it, or null for the property's usual rate</param>
    public sealed record StayQuoteNight(DateOnly Night, long Cents, string? Season);

    public sealed record StayQuoteTax(string Name, decimal Percent, long Cents);

    /// <summary>What a stay costs, worked out here and nowhere else. Whole cents throughout.</summary>
    /// <param name="CheckOut">The day the guest leaves; its night is not one of the stay's</param>
    public sealed record StayQuote(DateOnly CheckIn, DateOnly CheckOut, int Nights, int Guests, IReadOnlyList<StayQuoteNight> PerNight,
        long NightsCents, long CleaningCents, IReadOnlyList<StayQuoteTax> Taxes, long TaxCents, long TotalCents, string Currency);

    public static class StayQuoteProblems
    {
        public const string NotBookable = "not-bookable";
        public const string Dates = "dates";
        public const string Past = "past";
        public const string TooSoon = "too-soon";
        public const string TooFar = "too-far";
        public const string TooShort = "too-short";
        public const string TooLong = "too-long";
        public const string CheckInDay = "check-in-day";
        public const string Guests = "guests";
        public const string Taken = "taken";
    }

    /// <param name="Problem">One of <see cref="StayQuoteProblems"/>, or null when there is a quote</param>
    /// <param name="Message">The problem in words a guest can act on</param>
    public sealed record StayQuoteResult(StayQuote? Quote, string? Problem = null, string? Message = null)
    {
        public bool Ok => Quote != null;

        public static StayQuoteResult No(string problem, string message) => new(null, problem, message);
    }

    /// <summary>
    /// Works out what a stay costs and whether its dates follow the property's rules. Pure: it is given
    /// everything it needs, today's date included, and reads nothing. Whether the nights are free is not its
    /// question; the calendar answers that.
    /// </summary>
    public static class StayQuoteCalculator
    {
        public const string Currency = "usd";

        private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

        /// <param name="today">Today's date where the property is</param>
        /// <param name="forOwner">An owner entering a stay themselves is held to none of the rules made for guests: only the price is worked out</param>
        public static StayQuoteResult Quote(StayPricing pricing, IReadOnlyList<StaySeason> seasons, DateOnly checkIn, DateOnly checkOut, int guests,
            DateOnly today, bool forOwner = false)
        {
            if (!pricing.Bookable)
            {
                return StayQuoteResult.No(StayQuoteProblems.NotBookable, "This place can't be booked online yet. Please get in touch and we'll help.");
            }
            if (checkOut <= checkIn)
            {
                return StayQuoteResult.No(StayQuoteProblems.Dates, "Choose a check-out date after your check-in date.");
            }
            var nights = checkOut.DayNumber - checkIn.DayNumber;
            if (nights > StayBooking.MaxNights)
            {
                return StayQuoteResult.No(StayQuoteProblems.TooLong, $"The longest stay here is {Nights(Math.Min(pricing.MaxNights, StayBooking.MaxNights))}.");
            }

            if (!forOwner)
            {
                if (guests < 1 || guests > pricing.MaxGuests)
                {
                    return StayQuoteResult.No(StayQuoteProblems.Guests, pricing.MaxGuests == 1 ? "This place sleeps one guest." : $"This place sleeps up to {pricing.MaxGuests} guests.");
                }
                if (checkIn < today)
                {
                    return StayQuoteResult.No(StayQuoteProblems.Past, "That check-in date has passed. Please choose another.");
                }
                if (checkIn < pricing.FirstCheckIn(today))
                {
                    return StayQuoteResult.No(StayQuoteProblems.TooSoon, $"The earliest check-in is {Day(pricing.FirstCheckIn(today))}.");
                }
                if (checkOut > pricing.LastCheckOut(today))
                {
                    return StayQuoteResult.No(StayQuoteProblems.TooFar, $"Stays can be booked up to {Day(pricing.LastCheckOut(today))} for now.");
                }
                if (pricing.CheckInDays.Count > 0 && !pricing.CheckInDays.Contains((int)checkIn.DayOfWeek))
                {
                    return StayQuoteResult.No(StayQuoteProblems.CheckInDay, $"Stays here start on a {DayNames(pricing.CheckInDays)}.");
                }
                var shortest = Math.Max(1, SeasonFor(seasons, checkIn)?.MinNights ?? pricing.MinNights);
                if (nights < shortest)
                {
                    return StayQuoteResult.No(StayQuoteProblems.TooShort, $"The shortest stay for these dates is {Nights(shortest)}.");
                }
                if (nights > pricing.MaxNights)
                {
                    return StayQuoteResult.No(StayQuoteProblems.TooLong, $"The longest stay here is {Nights(pricing.MaxNights)}.");
                }
            }

            var perNight = new List<StayQuoteNight>(nights);
            for (var night = checkIn; night < checkOut; night = night.AddDays(1))
            {
                var season = SeasonFor(seasons, night);
                var weekend = pricing.WeekendNights.Contains((int)night.DayOfWeek);
                var cents = season != null
                    ? weekend ? season.WeekendCents ?? season.NightlyCents : season.NightlyCents
                    : weekend ? pricing.WeekendCents ?? pricing.NightlyCents!.Value : pricing.NightlyCents!.Value;
                perNight.Add(new StayQuoteNight(night, cents, season?.Name));
            }

            var nightsCents = perNight.Sum(n => n.Cents);
            var cleaning = Math.Max(0, pricing.CleaningCents);
            var taxes = pricing.Taxes
                .Select(t => new StayQuoteTax(t.Name, t.Percent, Percent(nightsCents + (t.OnCleaning ? cleaning : 0), t.Percent)))
                .ToList();
            var taxCents = taxes.Sum(t => t.Cents);

            return new StayQuoteResult(new StayQuote(checkIn, checkOut, nights, guests, perNight, nightsCents, cleaning, taxes, taxCents,
                nightsCents + cleaning + taxCents, Currency));
        }

        /// <summary>The seasonal rate a night falls in. Where two cover it, the one that starts later counts; of two that start together, the shorter.</summary>
        public static StaySeason? SeasonFor(IReadOnlyList<StaySeason> seasons, DateOnly night) =>
            seasons.Where(s => s.FirstNight <= night && night <= s.LastNight)
                .OrderByDescending(s => s.FirstNight).ThenBy(s => s.LastNight).ThenBy(s => s.Name, StringComparer.Ordinal)
                .FirstOrDefault();

        /// <summary>A percentage of an amount, to the nearest cent, a half going up</summary>
        public static long Percent(long cents, decimal percent) =>
            (long)Math.Round(cents * percent / 100m, 0, MidpointRounding.AwayFromZero);

        /// <summary>The least a night can cost from today on: what "from $180 a night" is made from</summary>
        public static long? FromCents(StayPricing pricing, IReadOnlyList<StaySeason> seasons, DateOnly today)
        {
            if (!pricing.Bookable)
            {
                return null;
            }
            var last = pricing.LastCheckOut(today);
            return seasons.Where(s => s.LastNight >= today && s.FirstNight < last)
                .SelectMany(s => new[] { s.NightlyCents, s.WeekendCents ?? s.NightlyCents })
                .Append(pricing.NightlyCents!.Value)
                .Append(pricing.WeekendCents ?? pricing.NightlyCents!.Value)
                .Where(c => c > 0)
                .Min();
        }

        private static string Nights(int nights) => nights == 1 ? "one night" : $"{nights} nights";

        private static string Day(DateOnly date) => date.ToString("dddd, MMMM d", English);

        private static string DayNames(IReadOnlyList<int> days)
        {
            var names = days.Distinct().Order().Select(d => English.DateTimeFormat.GetDayName((DayOfWeek)d)).ToList();
            return names.Count == 1 ? names[0] : string.Join(", ", names.Take(names.Count - 1)) + " or " + names[^1];
        }
    }

    public static class StayPricingRead
    {
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public static IReadOnlyList<StayTax> Taxes(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return [];
            }
            try
            {
                return JsonSerializer.Deserialize<List<StayTax>>(json, Json) ?? [];
            }
            catch (JsonException)
            {
                // Unreadable taxes must not stop a property's page or its calendar; nothing is added, and saving them again puts it right
                return [];
            }
        }

        public static string? TaxesJson(IReadOnlyList<StayTax> taxes) => taxes.Count == 0 ? null : JsonSerializer.Serialize(taxes, Json);

        public static string QuoteJson(StayQuote quote) => JsonSerializer.Serialize(quote, Json);

        public static StayQuote? Quote(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }
            try
            {
                return JsonSerializer.Deserialize<StayQuote>(json, Json);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public static StayPricing Pricing(this StayProperty property) => new(property.NightlyRateCents, property.WeekendRateCents, property.WeekendNights,
            property.CleaningFeeCents, Taxes(property.TaxesJson), property.MinNights, property.MaxNights, property.MinNoticeDays, property.MaxAdvanceDays,
            property.CheckInDays, property.MaxGuests);

        public static StaySeason ToSeason(this StayRate rate) => new(rate.Name, rate.FirstNight, rate.LastNight, rate.NightlyRateCents, rate.WeekendRateCents, rate.MinNights);

        /// <summary>Today's date where the property is: a night there is a date on its own calendar, whatever zone the guest or the server is in</summary>
        public static DateOnly Today(this StayProperty property, TimeProvider timeProvider)
        {
            var zone = TimeZoneInfo.TryFindSystemTimeZoneById(property.TimeZone, out var found) ? found : TimeZoneInfo.Utc;
            return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(timeProvider.GetUtcNow(), zone).DateTime);
        }
    }
}
