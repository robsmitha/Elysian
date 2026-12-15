namespace Elysian.Infrastructure.Settings
{
    /// <summary>SEC EDGAR (Investments, company filings). No key; the SEC asks every automated caller to say who it is.</summary>
    public class EdgarSettings
    {
        /// <summary>Where the ticker list is</summary>
        public string FilesUrl { get; set; } = "https://www.sec.gov/";

        /// <summary>Where each company's filings are</summary>
        public string DataUrl { get; set; } = "https://data.sec.gov/";

        /// <summary>
        /// A name and a contact email, as the SEC requires ("Sample Company Name AdminContact@example.com"). Kept in
        /// Key Vault (edgar-user-agent) because it holds a person's email; never logged.
        /// </summary>
        public string? UserAgent { get; set; }
    }
}
