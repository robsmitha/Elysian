using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Stays
{
    /// <summary>A tax added to a stay</summary>
    /// <param name="Percent">8.5 is eight and a half per cent</param>
    /// <param name="OnCleaning">Whether it is charged on the cleaning fee as well as the nights</param>
    /// <param name="OnExtras">Whether it is charged on the pet fee and on extras as well</param>
    public sealed record StayTax(string Name, decimal Percent, bool OnCleaning = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool OnExtras = false);

    /// <summary>Everything about a property that a price or a "can these dates be booked" depends on</summary>
    /// <param name="NightlyCents">Null when the owner hasn't set a price: nothing can be booked</param>
    /// <param name="WeekendNights">Days of the week (0 is Sunday) whose night costs the weekend rate</param>
    /// <param name="CheckInDays">Days of the week a stay may start on; empty for any</param>
    public sealed record StayPricing(long? NightlyCents, long? WeekendCents, IReadOnlyList<int> WeekendNights, long CleaningCents,
        IReadOnlyList<StayTax> Taxes, int MinNights, int MaxNights, int MinNoticeDays, int MaxAdvanceDays, IReadOnlyList<int> CheckInDays, int MaxGuests)
    {
        /// <summary>Days of the week a stay may end on; empty for any</summary>
        public IReadOnlyList<int> CheckOutDays { get; init; } = [];

        public StayDiscounts Discounts { get; init; } = new();

        /// <summary>How many guests the nightly price is for; null for all of them</summary>
        public int? ExtraGuestAfter { get; init; }

        public long ExtraGuestCents { get; init; }

        public long PetFeeCents { get; init; }

        /// <summary>One of <see cref="StayPer"/></summary>
        public string PetFeePer { get; init; } = StayPer.Stay;

        /// <summary>"yes", "no" or "ask"; null where the owner hasn't said</summary>
        public string? Pets { get; init; }

        public int? MaxPets { get; init; }

        /// <summary>Prices the owner set for single nights. Each comes before a season and the usual price.</summary>
        public IReadOnlyDictionary<DateOnly, long> NightPrices { get; init; } = new Dictionary<DateOnly, long>();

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

    /// <summary>Money off a stay's nights</summary>
    /// <param name="Name">"A week or more", or the code a guest typed</param>
    /// <param name="Cents">What it took off</param>
    public sealed record StayQuoteDiscount(string Name, int? Percent, long Cents);

    /// <param name="Per">One of <see cref="StayPer"/></param>
    /// <param name="UnitCents">What one costs, for one stay, night, guest or pet</param>
    public sealed record StayQuoteExtra(Guid Id, string Name, string Per, long UnitCents, long Cents);

    /// <summary>What a stay costs, worked out here and nowhere else. Whole cents throughout.</summary>
    /// <param name="CheckOut">The day the guest leaves; its night is not one of the stay's</param>
    /// <param name="NightsCents">The nights before anything is taken off</param>
    public sealed record StayQuote(DateOnly CheckIn, DateOnly CheckOut, int Nights, int Guests, IReadOnlyList<StayQuoteNight> PerNight,
        long NightsCents, long CleaningCents, IReadOnlyList<StayQuoteTax> Taxes, long TaxCents, long TotalCents, string Currency)
    {
        // Each of these is left out where the stay has none of it, so a plain stay's quote is what it always was

        /// <summary>The one discount the stay got</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public StayQuoteDiscount? Discount { get; init; }

        /// <summary>How many guests past the number the price is for</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int ExtraGuests { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public long ExtraGuestsCents { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int Pets { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public long PetCents { get; init; }

        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public IReadOnlyList<StayQuoteExtra>? Extras { get; init; }

        /// <summary>What the guest's code took off</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public StayQuoteDiscount? Code { get; init; }
    }

    /// <param name="Percent">Or <paramref name="Cents"/>: one of the two</param>
    public sealed record StayCodeTerms(string Code, int? Percent, long? Cents);

    /// <summary>What a stay is asked for with, beyond its dates and guests</summary>
    /// <param name="Pets">Service animals aren't counted</param>
    /// <param name="Extras">The ones chosen, at the owner's own prices; their totals are worked out here</param>
    /// <param name="Kept">Nights already booked at a price, when a stay is being changed: they keep it</param>
    /// <param name="BookedOn">The day the stay was first booked, when it is being changed: what a discount for booking early or late goes by</param>
    public sealed record StayAsk(int Pets = 0, IReadOnlyList<StayQuoteExtra>? Extras = null, StayCodeTerms? Code = null,
        IReadOnlyDictionary<DateOnly, StayQuoteNight>? Kept = null, DateOnly? BookedOn = null);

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
        public const string CheckOutDay = "check-out-day";
        public const string Pets = "pets";
        public const string Code = "code";
        public const string Price = "price";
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
            DateOnly today, bool forOwner = false, StayAsk? ask = null)
        {
            ask ??= new();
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
                if (pricing.CheckOutDays.Count > 0 && !pricing.CheckOutDays.Contains((int)checkOut.DayOfWeek))
                {
                    return StayQuoteResult.No(StayQuoteProblems.CheckOutDay, $"Stays here end on a {DayNames(pricing.CheckOutDays)}.");
                }
                if (ask.Pets > 0 && pricing.Pets == StayRules.No)
                {
                    return StayQuoteResult.No(StayQuoteProblems.Pets, "Pets can't stay here. A service animal is always welcome and isn't counted as a pet.");
                }
                if (ask.Pets > 0 && ask.Pets > (pricing.MaxPets ?? StayRules.MostPets))
                {
                    var most = pricing.MaxPets ?? StayRules.MostPets;
                    return StayQuoteResult.No(StayQuoteProblems.Pets, $"This place takes up to {(most == 1 ? "one pet" : $"{most} pets")}. Service animals aren't counted.");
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
                if (ask.Kept != null && ask.Kept.TryGetValue(night, out var kept))
                {
                    perNight.Add(kept);
                    continue;
                }
                perNight.Add(NightOf(pricing, seasons, night));
            }

            var nightsCents = perNight.Sum(n => n.Cents);
            var discount = DiscountFor(pricing.Discounts, checkIn, nights, ask.BookedOn ?? today, nightsCents);
            var afterDiscount = nightsCents - (discount?.Cents ?? 0);
            var code = ask.Code is { } terms ? new StayQuoteDiscount(terms.Code, terms.Percent,
                Math.Clamp(terms.Percent is { } percent ? Percent(afterDiscount, percent) : terms.Cents ?? 0, 0, afterDiscount)) : null;
            var extraGuests = pricing.ExtraGuestAfter is { } included && pricing.ExtraGuestCents > 0 ? Math.Max(0, guests - included) : 0;
            var extraGuestsCents = extraGuests * pricing.ExtraGuestCents * nights;
            var cleaning = Math.Max(0, pricing.CleaningCents);
            var pets = Math.Max(0, ask.Pets);
            var petCents = pets == 0 ? 0 : Math.Max(0, pricing.PetFeeCents) * Times(pricing.PetFeePer, nights, guests, pets);
            var extras = (ask.Extras ?? []).Select(e => e with { Cents = e.UnitCents * Times(e.Per, nights, guests, pets) }).ToList();
            var extrasCents = extras.Sum(e => e.Cents);

            // What a guest pays to sleep there: every tax is on this, and on the fees each says
            var staying = afterDiscount - (code?.Cents ?? 0) + extraGuestsCents;
            var taxes = pricing.Taxes
                .Select(t => new StayQuoteTax(t.Name, t.Percent, Percent(staying + (t.OnCleaning ? cleaning : 0) + (t.OnExtras ? petCents + extrasCents : 0), t.Percent)))
                .ToList();
            var taxCents = taxes.Sum(t => t.Cents);

            return new StayQuoteResult(new StayQuote(checkIn, checkOut, nights, guests, perNight, nightsCents, cleaning, taxes, taxCents,
                staying + cleaning + petCents + extrasCents + taxCents, Currency)
            {
                Discount = discount,
                Code = code,
                ExtraGuests = extraGuests,
                ExtraGuestsCents = extraGuestsCents,
                Pets = pets,
                PetCents = petCents,
                Extras = extras.Count == 0 ? null : extras,
            });
        }

        /// <summary>What one night costs before any discount: its own price, the season's, or the usual one. For a property with a nightly price.</summary>
        public static StayQuoteNight NightOf(StayPricing pricing, IReadOnlyList<StaySeason> seasons, DateOnly night)
        {
            if (pricing.NightPrices.TryGetValue(night, out var own))
            {
                return new StayQuoteNight(night, own, null);
            }
            var season = SeasonFor(seasons, night);
            var weekend = pricing.WeekendNights.Contains((int)night.DayOfWeek);
            var cents = season != null
                ? weekend ? season.WeekendCents ?? season.NightlyCents : season.NightlyCents
                : weekend ? pricing.WeekendCents ?? pricing.NightlyCents!.Value : pricing.NightlyCents!.Value;
            return new StayQuoteNight(night, cents, season?.Name);
        }

        /// <summary>How many times a fee is charged</summary>
        public static int Times(string? per, int nights, int guests, int pets) => per switch
        {
            StayPer.Night => nights,
            StayPer.Guest => guests,
            StayPer.Pet => pets,
            _ => 1,
        };

        /// <summary>The one discount that saves the guest most. They are never added together.</summary>
        private static StayQuoteDiscount? DiscountFor(StayDiscounts discounts, DateOnly checkIn, int nights, DateOnly bookedOn, long nightsCents)
        {
            var offered = new List<(string Name, int Percent)>();
            if (discounts.WeekPercent is { } week && nights >= StayDiscounts.WeekNights)
            {
                offered.Add(("A week or more", week));
            }
            if (discounts.MonthPercent is { } month && nights >= StayDiscounts.MonthNights)
            {
                offered.Add(("Four weeks or more", month));
            }
            if (discounts is { LastMinuteDays: { } days, LastMinutePercent: { } late } && checkIn.DayNumber - bookedOn.DayNumber <= days)
            {
                offered.Add(("Last minute", late));
            }
            if (discounts is { EarlyMonths: { } months, EarlyPercent: { } early } && checkIn >= bookedOn.AddMonths(months))
            {
                offered.Add(("Booked early", early));
            }
            return offered.Count == 0 ? null : offered.Select(o => new StayQuoteDiscount(o.Name, o.Percent, Percent(nightsCents, o.Percent))).MaxBy(d => d.Cents);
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
                .Concat(pricing.NightPrices.Where(n => n.Key >= today && n.Key < last).Select(n => n.Value))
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
            property.CheckInDays, property.MaxGuests)
        {
            CheckOutDays = property.CheckOutDays(),
            Discounts = property.Discounts(),
            ExtraGuestAfter = property.ExtraGuestAfter,
            ExtraGuestCents = property.ExtraGuestCents,
            PetFeeCents = property.PetFeeCents,
            PetFeePer = property.PetFeePer ?? StayPer.Stay,
            Pets = property.Rules().Pets,
            MaxPets = property.Rules().MaxPets,
        };

        /// <summary>
        /// The same, with the prices set for single nights, and with today's notice as it stands at this hour:
        /// once the property's latest time to book has passed, the first day a guest could arrive is a day later.
        /// </summary>
        public static async Task<StayPricing> PricingNowAsync(this ElysianContext context, StayProperty property, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            var pricing = property.Pricing();
            return pricing with
            {
                MinNoticeDays = pricing.MinNoticeDays + (property.BookBy is { } by && property.Now(timeProvider).TimeOfDay >= by.ToTimeSpan() ? 1 : 0),
                NightPrices = await context.StayNightPrices.AsNoTracking().Where(n => n.StayPropertyId == property.StayPropertyId)
                    .ToDictionaryAsync(n => n.Night, n => n.Cents, cancellationToken),
            };
        }

        public static StaySeason ToSeason(this StayRate rate) => new(rate.Name, rate.FirstNight, rate.LastNight, rate.NightlyRateCents, rate.WeekendRateCents, rate.MinNights);

        /// <summary>Today's date where the property is: a night there is a date on its own calendar, whatever zone the guest or the server is in</summary>
        public static DateOnly Today(this StayProperty property, TimeProvider timeProvider) => DateOnly.FromDateTime(property.Now(timeProvider));

        /// <summary>The date and time on the property's own clock</summary>
        public static DateTime Now(this StayProperty property, TimeProvider timeProvider) => TimeZoneInfo.ConvertTime(timeProvider.GetUtcNow(), property.Zone()).DateTime;

        public static TimeZoneInfo Zone(this StayProperty property) => TimeZoneInfo.TryFindSystemTimeZoneById(property.TimeZone, out var found) ? found : TimeZoneInfo.Utc;
    }
}
