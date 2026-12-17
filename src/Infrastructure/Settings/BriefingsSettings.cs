namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// Market briefings (robsmitha.com docs/market-briefings-review.md). <see cref="Tenants"/> is the host's own setting
    /// (Briefings__Tenants__0 and on), read only from the host. <see cref="FromEmailAddress"/> and <see cref="SiteUrl"/> are
    /// the site's, in its "Briefings" tenant setting, like Booking's sender.
    /// </summary>
    public class BriefingsSettings
    {
        public const string SectionName = "Briefings";

        /// <summary>The sites briefings are made for. A site with the investments module that isn't listed gets none.</summary>
        [PlatformOnly]
        public List<string> Tenants { get; set; } = [];

        /// <summary>
        /// The site's own sender, on a domain verified in Resend: "Example &lt;briefings@send.example.com&gt;". With
        /// none, nothing is emailed (briefings stay on the page): the host's sender belongs to another site.
        /// </summary>
        public string? FromEmailAddress { get; set; }

        /// <summary>"https://robsmitha.com": where an email's links go. Without it, the site's primary address, if it has one.</summary>
        public string? SiteUrl { get; set; }

        // ---- The assistant writes the digest (Phase 3): the host's own settings, never a site's

        /// <summary>Off: every digest is written by code, for every site, whatever each person has chosen</summary>
        [PlatformOnly]
        public bool Writing { get; set; } = true;

        /// <summary>The model that writes a digest's short text, through the drawer's client</summary>
        [PlatformOnly]
        public string Model { get; set; } = "claude-opus-5-5";

        [PlatformOnly]
        public string Effort { get; set; } = "low";

        /// <summary>The most one writing call may take</summary>
        [PlatformOnly]
        public int CallSeconds { get; set; } = 60;

        /// <summary>
        /// The most a digest's writing may take, a retry included. A build also stops it in time to finish inside its own
        /// limit (3 minutes in the sweep, 85 seconds for a preview); then the code version goes.
        /// </summary>
        [PlatformOnly]
        public int TotalSeconds { get; set; } = 100;

        /// <summary>What writing may cost a whole site in a month, New York time. Kept above the highest personal limit.</summary>
        [PlatformOnly]
        public decimal TenantMonthlyDollars { get; set; } = 50;
    }
}
