namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// Massive (formerly Polygon.io): two years of daily closes, splits and dividends, on its free plan. One key
    /// for the whole platform, read from the host's settings (a Key Vault reference in Azure), never from a tenant.
    /// </summary>
    public class MassiveSettings
    {
        public string BaseUrl { get; set; } = "https://api.massive.com/";

        /// <summary>Sent as Authorization: Bearer. Never in a URL, a log or a response.</summary>
        public string? ApiKey { get; set; }
    }
}
