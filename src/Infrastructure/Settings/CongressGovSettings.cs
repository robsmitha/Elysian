namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// Congress.gov's API for House votes and bills (robsmitha.com docs/congress-trades-plan.md). Its key is the one
    /// the public bill tracker already uses (CongressApiSettings:ApiKey, from Key Vault): no new secret.
    /// </summary>
    public class CongressGovSettings
    {
        /// <summary>Only api.congress.gov over https ever gets the key: CongressGovKeyHandler refuses any other address</summary>
        public string BaseUrl { get; set; } = "https://api.congress.gov/v3/";

        /// <summary>Sent as the X-Api-Key header; never in a URL, a log or a response</summary>
        public string? ApiKey { get; set; }
    }

    /// <summary>LDA.gov, the Senate and House lobbying disclosures (robsmitha.com docs/congress-trades-plan.md, Phase 5)</summary>
    public class LdaSettings
    {
        /// <summary>Only lda.gov over https ever gets the key: LdaKeyHandler refuses any other address</summary>
        public string BaseUrl { get; set; } = "https://lda.gov/api/v1/";

        /// <summary>Sent as "Authorization: Token …". Reading works without one, at a lower rate limit.</summary>
        public string? ApiKey { get; set; }
    }
}
