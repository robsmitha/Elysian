using Elysian.Domain.Data;

namespace Elysian.Domain.Platforms
{
    /// <summary>
    /// A site's sandbox: a second tenant that belongs to the first and is a pretend copy of it, with its own
    /// address, stock, orders and emails. It is an ordinary tenant in every other way, which is what keeps its
    /// data apart. What makes it a sandbox is <see cref="ElysianTenantInfo.SandboxOf"/>, and nothing else:
    /// never its name.
    /// </summary>
    public static class SiteSandboxes
    {
        /// <summary>How every sandbox's identifier ends. No site can be given a name that ends this way (TenantIdentifiers.IsReserved).</summary>
        public const string Suffix = "-sandbox";

        /// <summary>An identifier is a DNS label, so it can be no longer than this</summary>
        private const int MaxLabel = 63;

        /// <summary>The identifier of a site's sandbox: its own and the ending, with its own shortened when the two don't fit</summary>
        public static string IdentifierFor(string identifier)
        {
            var most = MaxLabel - Suffix.Length;
            var start = identifier.Length <= most ? identifier : identifier[..most].TrimEnd('-');
            return start + Suffix;
        }

        public static bool IsSandbox(ElysianTenantInfo? tenant) => !string.IsNullOrEmpty(tenant?.SandboxOf);

        /// <summary>What a site must be to have one: drawn with a shared template, of a kind a sandbox can copy, and not a sandbox itself</summary>
        public static bool CanHaveOne(ElysianTenantInfo tenant) =>
            !IsSandbox(tenant)
            && string.Equals(tenant.Runtime, RuntimeNames.Cloud, StringComparison.OrdinalIgnoreCase)
            && (PlatformCatalog.Of(tenant.Platform).Key is PlatformNames.Shop or PlatformNames.Stays or PlatformNames.Photography);
    }

    /// <summary>How far a sandbox's copy has got: ElysianTenantInfo.SandboxState</summary>
    public static class SandboxStates
    {
        public const string Copying = "copying";
        public const string Ready = "ready";
        public const string Failed = "failed";
    }
}
