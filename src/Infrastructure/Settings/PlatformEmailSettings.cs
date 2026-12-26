namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// Bound from the "PlatformEmail" configuration section: how email is sent for sites that have no sending
    /// domain of their own, and how much any one site may send.
    /// </summary>
    public class PlatformEmailSettings
    {
        public const string SectionName = "PlatformEmail";

        /// <summary>
        /// A domain verified with the email provider, e.g. "send.example.com". A site drawn with a shared
        /// template sends as "{site name}" &lt;{identifier}@{this}&gt;. Empty, such a site falls back to the
        /// host's own sender.
        /// </summary>
        public string? SendingDomain { get; set; }

        /// <summary>
        /// A sending domain of its own for one platform's sites, by platform key: "PlatformEmail:SendingDomains:stays"
        /// = "send.example-stays.com". Each is verified with the email provider like the one above. A platform
        /// left out, or left empty, sends from <see cref="SendingDomain"/>.
        /// </summary>
        public Dictionary<string, string> SendingDomains { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// The domain a platform's shared-template sites send from: the platform's own where it has one, and
        /// the shared one otherwise. Null when neither is configured.
        /// </summary>
        public string? SendingDomainFor(string? platformKey)
        {
            var own = string.IsNullOrWhiteSpace(platformKey)
                ? null
                : SendingDomains.FirstOrDefault(d => string.Equals(d.Key, platformKey.Trim(), StringComparison.OrdinalIgnoreCase)).Value?.Trim();
            var domain = string.IsNullOrEmpty(own) ? SendingDomain?.Trim() : own;
            return string.IsNullOrEmpty(domain) ? null : domain;
        }

        /// <summary>
        /// The most emails one site may send in a day (UTC). 0 means no limit.
        /// </summary>
        public int DailyLimitPerTenant { get; set; } = 200;

        /// <summary>
        /// The most emails to its mailing list one site may send in a day (UTC). Kept well under
        /// <see cref="DailyLimitPerTenant"/>, so a newsletter can never use up the day's allowance and stop
        /// a booking confirmation or a receipt. A longer list goes out over several days. 0 sends none.
        /// </summary>
        public int DailyListEmailsPerTenant { get; set; } = 100;

        /// <summary>
        /// How long a contact email code works, in minutes
        /// </summary>
        public int CodeLifetimeMinutes { get; set; } = 30;
    }
}
