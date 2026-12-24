namespace Elysian.Application.Features.Stays
{
    /// <summary>Something a property has, as its page lists it under a heading</summary>
    /// <param name="Key">What a property keeps: never changed once a property may hold it</param>
    public sealed record StayAmenity(string Key, string Name, string Group);

    /// <summary>
    /// The amenities a property can say it has. A fixed list, so every site words them the same way and a
    /// template can give each its place; an owner ticks the ones that apply. Add to it freely. Never rename
    /// or remove a key: properties hold them.
    /// </summary>
    public static class StayAmenities
    {
        public const string Essentials = "Essentials";
        public const string Kitchen = "Kitchen and dining";
        public const string Outdoors = "Outdoors";
        public const string Comfort = "Comfort";
        public const string Family = "Family";
        public const string Parking = "Parking and access";
        public const string Safety = "Safety";

        public static readonly IReadOnlyList<StayAmenity> All =
        [
            new("wifi", "Wifi", Essentials),
            new("air-conditioning", "Air conditioning", Essentials),
            new("heating", "Heating", Essentials),
            new("washer", "Washer", Essentials),
            new("dryer", "Dryer", Essentials),
            new("linens", "Bed linens and towels", Essentials),
            new("tv", "TV", Essentials),
            new("workspace", "A desk to work at", Essentials),
            new("iron", "Iron", Essentials),
            new("hair-dryer", "Hair dryer", Essentials),

            new("kitchen", "Full kitchen", Kitchen),
            new("refrigerator", "Refrigerator", Kitchen),
            new("stove", "Stove", Kitchen),
            new("oven", "Oven", Kitchen),
            new("microwave", "Microwave", Kitchen),
            new("dishwasher", "Dishwasher", Kitchen),
            new("coffee-maker", "Coffee maker", Kitchen),
            new("cookware", "Pots, pans and dishes", Kitchen),
            new("dining-table", "Dining table", Kitchen),

            new("pool", "Pool", Outdoors),
            new("hot-tub", "Hot tub", Outdoors),
            new("patio", "Patio or balcony", Outdoors),
            new("yard", "Yard", Outdoors),
            new("grill", "Grill", Outdoors),
            new("fire-pit", "Fire pit", Outdoors),
            new("outdoor-dining", "Outdoor dining", Outdoors),
            new("waterfront", "On the water", Outdoors),
            new("beach-access", "Beach access", Outdoors),
            new("lake-access", "Lake access", Outdoors),
            new("mountain-view", "Mountain view", Outdoors),
            new("ski-access", "Ski access", Outdoors),

            new("fireplace", "Fireplace", Comfort),
            new("sauna", "Sauna", Comfort),
            new("gym", "Gym", Comfort),
            new("games", "Board games", Comfort),

            new("crib", "Crib", Family),
            new("high-chair", "High chair", Family),

            new("free-parking", "Free parking", Parking),
            new("garage", "Garage", Parking),
            new("ev-charger", "EV charger", Parking),
            new("self-check-in", "Self check-in", Parking),
            new("step-free", "Step-free entrance", Parking),
            new("elevator", "Elevator", Parking),

            new("smoke-alarm", "Smoke alarm", Safety),
            new("carbon-monoxide-alarm", "Carbon monoxide alarm", Safety),
            new("fire-extinguisher", "Fire extinguisher", Safety),
            new("first-aid-kit", "First aid kit", Safety),
        ];

        private static readonly Dictionary<string, StayAmenity> byKey = All.ToDictionary(a => a.Key, StringComparer.Ordinal);

        public static StayAmenity? Find(string? key) => key != null && byKey.TryGetValue(key, out var amenity) ? amenity : null;

        /// <summary>The ones a property has, in the list's own order, whatever order they were kept in. One it no longer knows is left out.</summary>
        public static IReadOnlyList<StayAmenity> InOrder(IEnumerable<string> keys)
        {
            var has = keys.ToHashSet(StringComparer.Ordinal);
            return [.. All.Where(a => has.Contains(a.Key))];
        }
    }

    /// <summary>The kind of place a property is</summary>
    public sealed record StayPropertyType(string Key, string Name);

    public static class StayPropertyTypes
    {
        public static readonly IReadOnlyList<StayPropertyType> All =
        [
            new("house", "House"),
            new("apartment", "Apartment"),
            new("condo", "Condo"),
            new("cabin", "Cabin"),
            new("cottage", "Cottage"),
            new("villa", "Villa"),
            new("townhouse", "Townhouse"),
            new("loft", "Loft"),
            new("bungalow", "Bungalow"),
            new("chalet", "Chalet"),
            new("farmhouse", "Farmhouse"),
            new("guesthouse", "Guesthouse"),
            new("tiny-home", "Tiny home"),
        ];

        public static StayPropertyType? Find(string? key) => All.FirstOrDefault(t => t.Key == key);
    }
}
