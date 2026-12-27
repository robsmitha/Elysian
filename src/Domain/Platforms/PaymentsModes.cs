namespace Elysian.Domain.Platforms
{
    /// <summary>
    /// Whether a site's visitors can pay by card. It is about payments only: the site is public either way.
    /// </summary>
    public static class PaymentsModes
    {
        /// <summary>
        /// Where every site starts. Its visitors are never asked for a card. Its owner can set payments up
        /// and try them through the site's test link, in Stripe's sandbox, where no money moves.
        /// </summary>
        public const string Sandbox = "sandbox";

        /// <summary>The site's visitors pay by card, into the owner's own Stripe account</summary>
        public const string Live = "live";

        /// <summary>Anything that isn't plainly "live" is sandbox: a site is never live by accident</summary>
        public static string Normalize(string? mode) =>
            string.Equals(mode?.Trim(), Live, StringComparison.OrdinalIgnoreCase) ? Live : Sandbox;

        public static bool IsLive(string? mode) => Normalize(mode) == Live;
    }
}
