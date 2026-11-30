namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// Bound from the "Billing" configuration section: how a site is bought. The key and the prices are
    /// Stripe's (<see cref="StripeSettings"/>); this is who may buy and where they are sent.
    /// </summary>
    public class BillingSettings
    {
        public const string SectionName = "Billing";

        public const string Closed = "closed";
        public const string Preview = "preview";
        public const string Open = "open";

        /// <summary>
        /// Who may buy a site: nobody ("closed"), whoever holds the owner's private link ("preview"), or
        /// anyone ("open"). Anything else is closed. With a sandbox key "open" is treated as "preview": a
        /// sandbox takes Stripe's test card, so an open page would hand out free sites.
        /// </summary>
        public string Signup { get; set; } = Closed;

        /// <summary>
        /// The one tenant whose site sells sites, by identifier: its Worker forwards the sign-up form, and its
        /// own email settings send what a buyer is emailed. A sign-up arriving as any other tenant is refused.
        /// </summary>
        public string SignupTenant { get; set; } = string.Empty;

        /// <summary>Where that site lives, e.g. "https://smithadigital.com". A buyer is sent back to pages under it.</summary>
        public string SiteUrl { get; set; } = string.Empty;

        /// <summary>How long a site's name is held while its buyer is on the payment page. Stripe allows 30 minutes to a day.</summary>
        public int HoldMinutes { get; set; } = 60;

        /// <summary>How long a buyer has to claim their site before the links they were given stop working</summary>
        public int InviteLifetimeDays { get; set; } = 30;

        /// <summary>How long a bill sent for an existing site can be paid from its link</summary>
        public int BillLifetimeDays { get; set; } = 30;

        /// <summary>How long after a site is made its buyer is reminded, once, if they still haven't claimed it</summary>
        public int InviteReminderDays { get; set; } = 3;

        /// <summary>How many times making a paid site is tried before it is left for a person</summary>
        public int MaxAttempts { get; set; } = 6;

        public bool HasSite => Uri.TryCreate(SiteUrl, UriKind.Absolute, out var url) && (url.Scheme == Uri.UriSchemeHttps || url.IsLoopback);

        /// <param name="live">Whether the platform's payment key is a live one</param>
        public string Mode(bool live)
        {
            var asked = new[] { Preview, Open }.FirstOrDefault(m => string.Equals(m, Signup?.Trim(), StringComparison.OrdinalIgnoreCase)) ?? Closed;
            if (string.IsNullOrWhiteSpace(SignupTenant) || !HasSite)
            {
                return Closed;
            }

            return asked == Open && !live ? Preview : asked;
        }

        public bool IsSignupTenant(string? tenantIdentifier) =>
            !string.IsNullOrWhiteSpace(tenantIdentifier) && string.Equals(tenantIdentifier, SignupTenant?.Trim(), StringComparison.OrdinalIgnoreCase);

        /// <summary>A page of the site that sells sites, e.g. Page("/start/done/")</summary>
        public string Page(string path) => $"{SiteUrl.TrimEnd('/')}{path}";
    }
}
