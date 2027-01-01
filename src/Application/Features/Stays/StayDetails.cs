using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.Stays
{
    /// <summary>A kind of bed</summary>
    /// <param name="Plural">"queen beds", for "2 queen beds"</param>
    public sealed record StayBedKind(string Key, string Name, string Plural);

    /// <param name="Kind">One of <see cref="StayRoomKinds.Beds"/></param>
    public sealed record StayBed(string Kind, int Count);

    /// <param name="Key">Made up once by the admin app, and never changed: photos are filed under it</param>
    /// <param name="Kind">"bedroom", or "other" for any other room somebody can sleep in</param>
    public sealed record StayRoom(string Key, string Kind, string Name, IReadOnlyList<StayBed> Beds);

    public sealed record StayRooms(IReadOnlyList<StayRoom> Rooms, int FullBaths, int HalfBaths)
    {
        [JsonIgnore]
        public int Bedrooms => Rooms.Count(r => r.Kind == StayRoomKinds.Bedroom);

        [JsonIgnore]
        public int Beds => Rooms.Sum(r => r.Beds.Sum(b => b.Count));

        [JsonIgnore]
        public decimal Bathrooms => FullBaths + HalfBaths * 0.5m;
    }

    /// <summary>A part of the place photos can be filed under that isn't one of its own rooms</summary>
    public sealed record StaySpace(string Key, string Name);

    public static class StayRoomKinds
    {
        public const string Bedroom = "bedroom";
        public const string Other = "other";
        public const int MaxRooms = 30;
        public const int MaxNameLength = 40;

        public static readonly IReadOnlyList<StayBedKind> Beds =
        [
            new("king", "king bed", "king beds"),
            new("queen", "queen bed", "queen beds"),
            new("full", "full bed", "full beds"),
            new("twin", "twin bed", "twin beds"),
            new("bunk", "bunk bed", "bunk beds"),
            new("sofa", "sofa bed", "sofa beds"),
            new("air", "air mattress", "air mattresses"),
        ];

        public static readonly IReadOnlyList<StaySpace> Spaces =
        [
            new("space-outside", "Outside"),
            new("space-living", "Living room"),
            new("space-kitchen", "Kitchen"),
            new("space-dining", "Dining area"),
            new("space-bath", "Bathrooms"),
            new("space-area", "Around the area"),
        ];

        public static StayBedKind? Bed(string? key) => Beds.FirstOrDefault(b => b.Key == key);

        /// <summary>"1 queen bed", "2 twin beds"</summary>
        public static string Words(StayBed bed) => Bed(bed.Kind) is { } kind ? $"{bed.Count} {(bed.Count == 1 ? kind.Name : kind.Plural)}" : string.Empty;
    }

    /// <summary>What an owner said about who and what is welcome. Null where they haven't said.</summary>
    /// <param name="Pets">"yes", "no" or "ask"</param>
    /// <param name="MaxPets">The most, where they are welcome; null for no number</param>
    /// <param name="Smoking">"no", "outside" or "yes"</param>
    /// <param name="Parties">"no", "ask" or "yes"</param>
    /// <param name="QuietFrom">"22:00", with <paramref name="QuietTo"/></param>
    public sealed record StayRules(string? Pets = null, int? MaxPets = null, bool? Children = null, string? Smoking = null, string? Parties = null,
        string? QuietFrom = null, string? QuietTo = null)
    {
        public const string Yes = "yes";
        public const string No = "no";
        public const string Ask = "ask";
        public const string Outside = "outside";
        public const int MostPets = 10;

        [JsonIgnore]
        public bool Empty => this == new StayRules();
    }

    /// <param name="Away">"10 minutes' walk"</param>
    public sealed record StayNearby(string Name, string? Away);

    /// <summary>Money off the nights, each a whole per cent from 1 to 90. Null for none.</summary>
    /// <param name="LastMinuteDays">Check-in is this many days away or fewer</param>
    /// <param name="EarlyMonths">Check-in is this many months away or more</param>
    public sealed record StayDiscounts(int? WeekPercent = null, int? MonthPercent = null, int? LastMinuteDays = null, int? LastMinutePercent = null,
        int? EarlyMonths = null, int? EarlyPercent = null)
    {
        public const int WeekNights = 7;
        public const int MonthNights = 28;

        [JsonIgnore]
        public bool Empty => this == new StayDiscounts();
    }

    public sealed record StayGuidePage(string Title, string Text);

    /// <summary>What a guest reads about the place while they are there</summary>
    /// <param name="Safety">Alarms, the way out, the nearest hospital</param>
    public sealed record StayGuide(IReadOnlyList<StayGuidePage> Pages, string? ContactName = null, string? ContactPhone = null, string? Safety = null)
    {
        public const int MaxPages = 20;
        public const int MaxTitleLength = 60;
        public const int MaxTextLength = 4000;

        [JsonIgnore]
        public bool Empty => Pages.Count == 0 && ContactName == null && ContactPhone == null && Safety == null;
    }

    /// <summary>How guests get in</summary>
    public sealed record StayEntryMethod(string Key, string Name);

    /// <summary>
    /// The parts of a property kept as JSON, read and written in one place. Words that can't be read count as
    /// none, so one bad row never stops a page or a price; saving that part again puts it right.
    /// </summary>
    public static class StayDetails
    {
        public const int MaxListed = 20;
        public const int MaxLineLength = 200;
        public const int MaxFeatured = 8;
        public const int MostGapNights = 7;

        private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");
        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        public static readonly IReadOnlyList<StayEntryMethod> EntryMethods =
        [
            new("keypad", "A keypad on the door"),
            new("smart-lock", "A smart lock"),
            new("lockbox", "A lockbox with a key"),
            new("met", "Somebody meets them"),
            new("desk", "A front desk or building staff"),
            new("other", "Another way"),
        ];

        public static T? Read<T>(string? json) where T : class
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }
            try
            {
                return JsonSerializer.Deserialize<T>(json, Json);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public static string Write<T>(T value) => JsonSerializer.Serialize(value, Json);

        public static string? WriteList<T>(IReadOnlyCollection<T>? items) => items is { Count: > 0 } ? Write(items) : null;

        public static StayRooms? Rooms(this StayProperty property) => Read<StayRooms>(property.RoomsJson);
        public static StayRules Rules(this StayProperty property) => Read<StayRules>(property.RulesJson) ?? new();
        public static StayDiscounts Discounts(this StayProperty property) => Read<StayDiscounts>(property.DiscountsJson) ?? new();
        public static StayGuide Guide(this StayProperty property) => Read<StayGuide>(property.GuideJson) is { Pages: not null } guide ? guide : new([]);
        public static IReadOnlyList<StayNearby> Nearby(this StayProperty property) => Read<List<StayNearby>>(property.NearbyJson) ?? [];
        public static IReadOnlyList<string> Featured(this StayProperty property) => Read<List<string>>(property.FeaturedJson) ?? [];
        public static IReadOnlyList<string> CheckoutTasks(this StayProperty property) => Read<List<string>>(property.CheckoutJson) ?? [];
        public static IReadOnlyList<string> CleaningTasks(this StayProperty property) => Read<List<string>>(property.CleaningJson) ?? [];
        public static IReadOnlyList<int> CheckOutDays(this StayProperty property) => Read<List<int>>(property.CheckOutDaysJson) ?? [];

        /// <summary>"3 PM", "10:30 PM"</summary>
        public static string Hour(TimeOnly time) => time.ToString(time.Minute == 0 ? "h tt" : "h:mm tt", English);

        /// <summary>"$60", "$12.50"</summary>
        public static string Money(long cents) => (cents / 100m).ToString(cents % 100 == 0 ? "$#,0" : "$#,0.00", English);

        /// <summary>
        /// The rules in sentences, as the property's page, the booking form and a guest's own page all show
        /// them. A service animal isn't a pet, and that is said wherever pets are limited.
        /// </summary>
        public static IReadOnlyList<string> RuleLines(this StayProperty property)
        {
            var rules = property.Rules();
            var lines = new List<string>();
            var fee = property.PetFeeCents > 0 ? $", {Money(property.PetFeeCents)} {PerWords(property.PetFeePer)}" : string.Empty;
            switch (rules.Pets)
            {
                case StayRules.Yes:
                    lines.Add(rules.MaxPets is { } most ? $"Up to {(most == 1 ? "1 pet" : $"{most} pets")} welcome{fee}" : $"Pets welcome{fee}");
                    break;
                case StayRules.No:
                    lines.Add("No pets. Service animals are always welcome.");
                    break;
                case StayRules.Ask:
                    lines.Add($"Ask before bringing a pet{fee}. Service animals are always welcome.");
                    break;
            }
            if (rules.Children is { } children)
            {
                lines.Add(children ? "Children welcome" : "Not set up for young children");
            }
            if (rules.Smoking != null)
            {
                lines.Add(rules.Smoking switch { StayRules.Yes => "Smoking allowed", StayRules.Outside => "Smoking outside only", _ => "No smoking" });
            }
            if (rules.Parties != null)
            {
                lines.Add(rules.Parties switch { StayRules.Yes => "Small gatherings are fine", StayRules.Ask => "Ask before a party or an event", _ => "No parties or events" });
            }
            if (StayProperties.Clock(rules.QuietFrom) is { } from && StayProperties.Clock(rules.QuietTo) is { } to)
            {
                lines.Add($"Quiet from {Hour(from)} to {Hour(to)}");
            }
            return lines;
        }

        /// <summary>What a guest can save, in sentences: "10% off stays of a week or more"</summary>
        public static IReadOnlyList<string> DiscountLines(this StayProperty property)
        {
            var discounts = property.Discounts();
            var lines = new List<string>();
            if (discounts.WeekPercent is { } week)
            {
                lines.Add($"{week}% off a week or more");
            }
            if (discounts.MonthPercent is { } month)
            {
                lines.Add($"{month}% off four weeks or more");
            }
            if (discounts is { LastMinutePercent: { } late, LastMinuteDays: { } days })
            {
                lines.Add($"{late}% off when you arrive within {(days == 1 ? "a day" : $"{days} days")}");
            }
            if (discounts is { EarlyPercent: { } early, EarlyMonths: { } months })
            {
                lines.Add($"{early}% off when you book {(months == 1 ? "a month" : $"{months} months")} ahead or more");
            }
            return lines;
        }

        /// <summary>"a stay", "a night", "each"</summary>
        public static string PerWords(string? per) => per switch
        {
            StayPer.Night => "a night",
            StayPer.Pet => "for each pet",
            StayPer.Guest => "for each guest",
            _ => "a stay",
        };
    }
}
