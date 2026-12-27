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
        /// A second key, of the platform's Stripe sandbox, for test payments on sites whose payments are in
        /// sandbox. Secret: never log it. Used only when it is plainly a sandbox key
        /// (<see cref="SandboxKeyIsSafe"/>). Empty means no site can make a test payment; nothing else changes.
        /// </summary>
        [PlatformOnly]
        public string SandboxSecretKey { get; set; } = string.Empty;

        /// <summary>
        /// The signing secret of the endpoint the sandbox posts to ("whsec_..."). Secret: never log it. Empty
        /// means its events are refused, and a test payment is settled by the page and the sweep alone.
        /// </summary>
        [PlatformOnly]
        public string SandboxWebhookSecret { get; set; } = string.Empty;

        /// <summary>
        /// The one practice account in the sandbox that every site's test payments are made on
        /// ("acct_..."). It belongs to the platform, never to a site, and holds no real money.
        /// </summary>
        [PlatformOnly]
        public string SandboxAccountId { get; set; } = string.Empty;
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

        /// <summary>
        /// A sandbox or test key: accounts and payments made with it are not real. Stripe marks such keys
        /// in their name ("sk_test_...", "rk_test_...").
        /// </summary>
        public bool IsTestMode => SecretKey.Contains("_test_", StringComparison.Ordinal);

        /// <summary>
        /// Whether <see cref="SandboxSecretKey"/> is one Stripe itself marks as a sandbox key. A live key, or
        /// anything that isn't a key at all, is not: it is then never used.
        /// </summary>
        public bool SandboxKeyIsSafe
        {
            get
            {
                var key = (SandboxSecretKey ?? string.Empty).Trim();
                return key.StartsWith("sk_test_", StringComparison.Ordinal) || key.StartsWith("rk_test_", StringComparison.Ordinal);
            }
        }

        /// <summary>The practice account's id, when it looks like one; null otherwise</summary>
        public string? PracticeAccountId
        {
            get
            {
                var id = (SandboxAccountId ?? string.Empty).Trim();
                return id.StartsWith("acct_", StringComparison.Ordinal) && id.Length > 5 ? id : null;
            }
        }

        public bool IsConfigured => !string.IsNullOrWhiteSpace(SecretKey) && Uri.TryCreate(AdminAppUrl, UriKind.Absolute, out var url)
            && (url.Scheme == Uri.UriSchemeHttps || url.IsLoopback);

        public bool Allows(string? tenantIdentifier) => Lists(Tenants, tenantIdentifier);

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
