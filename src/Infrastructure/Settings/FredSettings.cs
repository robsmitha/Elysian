namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// FRED, the St. Louis Fed's economic data. One key for the whole platform, read from the host's settings (a
    /// Key Vault reference in Azure), never from a tenant.
    /// </summary>
    public class FredSettings
    {
        /// <summary>Only api.stlouisfed.org over https ever gets the key: FredKeyHandler refuses any other address</summary>
        public string BaseUrl { get; set; } = "https://api.stlouisfed.org/fred/";

        /// <summary>
        /// FRED's version 1 takes the key only as api_key= in the URL. FredKeyHandler adds it as the request leaves;
        /// it is never logged, thrown or returned.
        /// </summary>
        public string? ApiKey { get; set; }
    }
}
