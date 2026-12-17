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
    }
}
