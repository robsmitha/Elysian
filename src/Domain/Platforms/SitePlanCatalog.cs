namespace Elysian.Domain.Platforms
{
    /// <summary>
    /// A plan a site can be bought on: what it is called, what it switches on, and what it costs until the
    /// platform's owner sets other amounts. The amounts here are the ones the plans page was written with.
    /// </summary>
    /// <param name="Modules">Every module a site on the plan has, the platform's included ones among them</param>
    public record SitePlanDefinition(
        string Key,
        string Name,
        string Platform,
        IReadOnlyList<string> Modules,
        int SetupCents,
        int MonthlyCents,
        int YearlyCents);

    public static class SitePlanCatalog
    {
        public static readonly SitePlanDefinition Basic = new(
            "basic",
            "Basic",
            PlatformNames.Photography,
            Modules: [ModuleNames.Photos],
            SetupCents: 200_00,
            MonthlyCents: 20_00,
            YearlyCents: 200_00);

        /// <summary>
        /// The site with everything for running the client side: sessions booked online, Instagram, private client
        /// galleries (Delivery), and contacts, contracts and invoices (Studio).
        /// </summary>
        public static readonly SitePlanDefinition Pro = new(
            "pro",
            "Pro",
            PlatformNames.Photography,
            Modules: [ModuleNames.Photos, ModuleNames.Booking, ModuleNames.Instagram, ModuleNames.Delivery, ModuleNames.Studio],
            SetupCents: 400_00,
            MonthlyCents: 20_00,
            YearlyCents: 200_00);

        /// <summary>
        /// A site for short-term stays: properties, their calendars and prices, and booking with payment. One
        /// plan, at Pro's amounts until the platform's owner sets others on Plans and pricing. It can't be
        /// bought until they have saved it there, which is what gives it prices at the payment provider.
        /// </summary>
        public static readonly SitePlanDefinition Stays = new(
            "stays",
            "Stays",
            PlatformNames.Stays,
            Modules: [ModuleNames.Photos, ModuleNames.Stays],
            SetupCents: 400_00,
            MonthlyCents: 20_00,
            YearlyCents: 200_00);

        /// <summary>
        /// A local business's website and nothing else: its pages, photos, locations and hours. At Basic's
        /// amounts until the platform's owner sets others on Plans and pricing; like the stays plan it can't be
        /// bought until they have saved it there.
        /// </summary>
        public static readonly SitePlanDefinition ShopWebsite = new(
            "website",
            "Website",
            PlatformNames.Shop,
            Modules: [ModuleNames.Photos, ModuleNames.Business],
            SetupCents: 200_00,
            MonthlyCents: 20_00,
            YearlyCents: 200_00);

        /// <summary>
        /// The website with online ordering: a catalogue, a cart, checkout and orders, collected, delivered or
        /// shipped as the business chooses, and services booked for a time. A business turns on the ways it
        /// wants; none is on until it does. At Pro's amounts until others are set.
        /// </summary>
        public static readonly SitePlanDefinition ShopOrdering = new(
            "ordering",
            "Ordering",
            PlatformNames.Shop,
            Modules: [ModuleNames.Photos, ModuleNames.Business, ModuleNames.Shop, ModuleNames.Services],
            SetupCents: 400_00,
            MonthlyCents: 20_00,
            YearlyCents: 200_00);

        /// <summary>In the order they are shown, a platform's plans together and from the least to the most</summary>
        public static readonly IReadOnlyList<SitePlanDefinition> All = [Basic, Pro, Stays, ShopWebsite, ShopOrdering];

        public static SitePlanDefinition? Find(string? key) =>
            All.FirstOrDefault(p => string.Equals(p.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase));

        /// <summary>The platform meant when none is named: photography, the only one there was</summary>
        public static string PlatformOf(string? platform) =>
            string.IsNullOrWhiteSpace(platform) ? PlatformNames.Photography : platform.Trim().ToLowerInvariant();

        /// <summary>The plans a site of one platform can be bought on</summary>
        public static IReadOnlyList<SitePlanDefinition> For(string? platform) =>
            [.. All.Where(p => string.Equals(p.Platform, PlatformOf(platform), StringComparison.OrdinalIgnoreCase))];

        /// <summary>
        /// Whether a site of a platform may be put on a plan. A plan suits its own platform's sites. A site
        /// built by hand (the personal platform, which sells no plans) may be put on a photography plan, as it
        /// always could; nothing else crosses over, so a photographer's site is never moved to the stays plan,
        /// nor a stays site to a photographer's. It is said by name, not by "has no plans of its own": a new
        /// kind of site with no plan yet must not be offered a photographer's.
        /// </summary>
        public static bool Suits(SitePlanDefinition plan, string? platform) =>
            string.Equals(plan.Platform, PlatformOf(platform), StringComparison.OrdinalIgnoreCase)
            || (PlatformOf(platform) == PlatformNames.Personal && plan.Platform == PlatformNames.Photography);
    }
}
