namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// Bound from the "Stripe" configuration section. One Stripe platform account for every tenant; each tenant
    /// that takes payments has its own connected account under it (the PaymentAccount table). Nothing here
    /// can be overridden for a tenant.
    /// </summary>
    public class StripeSettings
    {
        public const string SectionName = "Stripe";

        /// <summary>Lets every tenant with the module connect: the rollout is over</summary>
        public const string EveryTenant = "*";

        /// <summary>
        /// The platform's secret key, or a restricted key. Secret: never log it. Empty means payments aren't
        /// set up on this platform, and no tenant is offered them.
        /// </summary>
        [PlatformOnly]
        public string SecretKey { get; set; } = string.Empty;

        /// <summary>
        /// Where the admin app lives, e.g. "https://manage.smithadigital.com". Stripe sends a photographer
        /// back to pages under it when they finish, or leave, its onboarding.
        /// </summary>
        [PlatformOnly]
        public string AdminAppUrl { get; set; } = string.Empty;

        /// <summary>
        /// The tenants that may connect, by identifier, separated by commas; <see cref="EveryTenant"/> for all
        /// of them. Empty means none: payments are switched on for one site at a time until they are proven.
        /// </summary>
        [PlatformOnly]
        public string Tenants { get; set; } = string.Empty;

        /// <summary>
        /// The tenants, of those in <see cref="Tenants"/>, whose public site takes deposits; the same form.
        /// A tenant in <see cref="Tenants"/> alone can connect its account and set its deposits up, and its
        /// site goes on exactly as it was until it is listed here too.
        /// </summary>
        [PlatformOnly]
        public string LiveTenants { get; set; } = string.Empty;

        /// <summary>
        /// A sandbox or test key: accounts and payments made with it are not real. Stripe marks such keys
        /// in their name ("sk_test_...", "rk_test_...").
        /// </summary>
        /// <summary>
        /// The signing secret of the webhook endpoint Stripe posts to ("whsec_..."). Secret: never log it.
        /// Empty means events from Stripe are refused, and payments are settled by the client's own page
        /// and the sweep alone.
        /// </summary>
        [PlatformOnly]
        public string WebhookSecret { get; set; } = string.Empty;

        /// <summary>
        /// The signing secret of the second endpoint Stripe posts to, for events about the platform's own
        /// account: a site being bought and paid for. Secret: never log it. Stripe keeps one endpoint for
        /// connected accounts and another for the platform's own, each with its own secret. Empty means those
        /// events are refused, and an order is settled by its buyer's own page and the sweep alone.
        /// </summary>
        [PlatformOnly]
        public string BillingWebhookSecret { get; set; } = string.Empty;

        public bool IsTestMode => SecretKey.Contains("_test_", StringComparison.Ordinal);

        public bool IsConfigured => !string.IsNullOrWhiteSpace(SecretKey) && Uri.TryCreate(AdminAppUrl, UriKind.Absolute, out var url)
            && (url.Scheme == Uri.UriSchemeHttps || url.IsLoopback);

        public bool Allows(string? tenantIdentifier) => Lists(Tenants, tenantIdentifier);

        /// <summary>
        /// Whether the tenant's public site takes deposits: it has to be offered payments as well
        /// </summary>
        public bool AllowsLive(string? tenantIdentifier) => Allows(tenantIdentifier) && Lists(LiveTenants, tenantIdentifier);

        private static bool Lists(string? list, string? tenantIdentifier)
        {
            if (string.IsNullOrWhiteSpace(tenantIdentifier))
            {
                return false;
            }

            var listed = (list ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return listed.Any(t => t == EveryTenant || string.Equals(t, tenantIdentifier, StringComparison.OrdinalIgnoreCase));
        }
    }
}
