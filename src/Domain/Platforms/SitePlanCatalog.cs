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

        public static readonly SitePlanDefinition Pro = new(
            "pro",
            "Pro",
            PlatformNames.Photography,
            Modules: [ModuleNames.Photos, ModuleNames.Booking, ModuleNames.Instagram],
            SetupCents: 400_00,
            MonthlyCents: 20_00,
            YearlyCents: 200_00);

        /// <summary>In the order they are shown</summary>
        public static readonly IReadOnlyList<SitePlanDefinition> All = [Basic, Pro];

        public static SitePlanDefinition? Find(string? key) =>
            All.FirstOrDefault(p => string.Equals(p.Key, key?.Trim(), StringComparison.OrdinalIgnoreCase));
    }
}
