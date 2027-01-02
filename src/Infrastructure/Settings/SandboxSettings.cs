namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// Which sites are offered a sandbox of their own. The platform's setting: a site can't change it.
    /// </summary>
    public class SandboxSettings
    {
        public const string SectionName = "Sandbox";

        /// <summary>The sites' identifiers, separated by commas, or "*" for every site that can have one. Empty offers it to none.</summary>
        public string Tenants { get; set; } = string.Empty;

        public bool Allows(string? identifier) =>
            !string.IsNullOrWhiteSpace(identifier) && (Tenants ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Any(t => t == "*" || string.Equals(t, identifier, StringComparison.OrdinalIgnoreCase));
    }
}
