namespace Elysian.Domain.Platforms
{
    public static class PlatformNames
    {
        public const string Photography = "photography";
        public const string Personal = "personal";

        /// <summary>Sites for owners who rent out short-term stays</summary>
        public const string Stays = "stays";

        /// <summary>
        /// Sites for local businesses: a website with its locations and hours, and, where the business wants
        /// them, online ordering and services booked for a time. What the product is called and the domain its
        /// sites are under are settings of the host, never written here.
        /// </summary>
        public const string Shop = "shop";
    }

    /// <summary>
    /// Which code renders a tenant's public site: the platform's shared template, or a site built for them
    /// </summary>
    public static class RuntimeNames
    {
        public const string Cloud = "cloud";
        public const string Custom = "custom";
    }

    public static class TenantStatusNames
    {
        public const string Trial = "trial";
        public const string Active = "active";
        public const string Suspended = "suspended";

        /// <summary>
        /// On its way out: it answers nowhere, and a queued job is removing its files and rows. Set only by
        /// deleting a site, and never set back.
        /// </summary>
        public const string Deleting = "deleting";
    }

    /// <summary>
    /// A product line that tenants belong to. Included modules are switched on when a tenant is created;
    /// add-on modules can be switched on later. A module in neither list can't be enabled for the platform's tenants.
    /// MerchantType names the kind of merchant record a new tenant gets. DefaultTemplate is the shared
    /// template a new cloud site is drawn with when none is asked for; null for a platform with no template.
    /// FallbackTemplate is used in its place by a host that doesn't have the default one.
    /// </summary>
    public record PlatformDefinition(
        string Key,
        string Name,
        bool HasCloudRuntime,
        IReadOnlyList<string> IncludedModules,
        IReadOnlyList<string> AddOnModules,
        string MerchantType,
        string? DefaultTemplate = null,
        string? FallbackTemplate = null)
    {
        public bool Offers(string module) =>
            IncludedModules.Contains(module, StringComparer.OrdinalIgnoreCase)
            || AddOnModules.Contains(module, StringComparer.OrdinalIgnoreCase);
    }

    public static class PlatformCatalog
    {
        public static readonly PlatformDefinition Photography = new(
            PlatformNames.Photography,
            "Photography",
            HasCloudRuntime: true,
            IncludedModules: [ModuleNames.Photos],
            // Delivery (client galleries) and Studio (contacts, the inbox) are given to a site by hand for now:
            // no plan includes them yet
            AddOnModules: [ModuleNames.Booking, ModuleNames.Instagram, ModuleNames.Delivery, ModuleNames.Studio],
            MerchantType: "Store",
            DefaultTemplate: "journal",
            FallbackTemplate: "classic");

        /// <summary>
        /// Sites built for one owner, with no shared template. Nothing is included; modules are switched on per tenant.
        /// </summary>
        public static readonly PlatformDefinition Personal = new(
            PlatformNames.Personal,
            "Personal",
            HasCloudRuntime: false,
            IncludedModules: [],
            AddOnModules: ModuleNames.All,
            MerchantType: "Portfolio");

        /// <summary>
        /// Sites for owners who rent out short-term stays: each property has its own page, calendar and prices.
        /// Photos are included because a property's pictures are kept and resized as any site's are. Sessions
        /// (the booking module) and client galleries belong to photographers and aren't offered.
        /// </summary>
        public static readonly PlatformDefinition Stays = new(
            PlatformNames.Stays,
            "Stays",
            HasCloudRuntime: true,
            IncludedModules: [ModuleNames.Photos, ModuleNames.Stays],
            AddOnModules: [ModuleNames.Instagram, ModuleNames.Studio],
            MerchantType: "Store",
            DefaultTemplate: "haven");

        /// <summary>
        /// Sites for local businesses (elysian-platform docs/plans/local-shops.md). Every one has its locations
        /// and hours; ordering and services are add-ons, so a business that wants only a website has only that.
        /// Photos are included because an item's pictures are kept and resized as any site's are. Sessions and
        /// client galleries belong to photographers, and nights to stays: none of them is offered.
        /// </summary>
        public static readonly PlatformDefinition Shop = new(
            PlatformNames.Shop,
            "Shop",
            HasCloudRuntime: true,
            IncludedModules: [ModuleNames.Photos, ModuleNames.Business],
            AddOnModules: [ModuleNames.Shop, ModuleNames.Services, ModuleNames.Instagram, ModuleNames.Studio],
            MerchantType: "Store",
            DefaultTemplate: "counter");

        public static readonly IReadOnlyList<PlatformDefinition> All = [Photography, Personal, Stays, Shop];

        public static PlatformDefinition? Find(string? key) =>
            All.FirstOrDefault(p => string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase));
    }
}
