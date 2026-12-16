namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// Bargo's free congressional trades API (robsmitha.com docs/congress-trades-plan.md). Its key is licensed to
    /// one person, so the job only runs for the sites in <see cref="CongressTradesSettings.Tenants"/>. Read from the
    /// host's settings (a Key Vault reference in Azure), never from a tenant.
    /// </summary>
    public class BargoSettings
    {
        /// <summary>Only www.bargo.ai over https ever gets the key: BargoKeyHandler refuses any other address</summary>
        public string BaseUrl { get; set; } = "https://www.bargo.ai/free-apis/congress/v1/";

        /// <summary>Sent as Authorization: Bearer. Never in a URL (Bargo also takes ?token=, which this never uses), a log or a response.</summary>
        public string? ApiKey { get; set; }
    }

    /// <summary>Congress trades: which sites the trade data provider's licence covers</summary>
    public class CongressTradesSettings
    {
        public const string SectionName = "CongressTrades";

        /// <summary>
        /// Tenant identifiers the trade job runs for. The investments module alone isn't enough: the provider's key
        /// is one person's licence, so a site that gets the module without being listed here gets no trades.
        /// </summary>
        public List<string> Tenants { get; set; } = [];
    }
}
