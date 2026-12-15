namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// The market data provider. One key for the whole platform, read from the host's settings (a Key Vault
    /// reference in Azure), never from a tenant.
    /// </summary>
    public class FinnhubSettings
    {
        public string BaseUrl { get; set; } = "https://finnhub.io/api/v1/";

        /// <summary>Sent in the X-Finnhub-Token header. Never in a URL, a log or a response.</summary>
        public string? ApiKey { get; set; }
    }
}
