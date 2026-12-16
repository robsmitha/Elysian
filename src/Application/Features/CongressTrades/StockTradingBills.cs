namespace Elysian.Application.Features.CongressTrades
{
    /// <summary>
    /// Bills about members of Congress trading stocks (robsmitha.com docs/congress-trades-plan.md, answer 5): a list
    /// kept by hand and approved by the site's owner, shown with each member's votes on them. Every entry was checked
    /// against Congress.gov's own record (number, title, sponsor) on 2026-12-15. Adding one is an Elysian release.
    /// The order is the page's: most recent action first is up to the page, this is only the set.
    /// </summary>
    public static class StockTradingBills
    {
        public static readonly IReadOnlyList<(int Congress, string Type, int Number)> All =
        [
            (119, "hr", 11236), // Banning Congressional, Presidential and Judicial Stock Trading Act
            (119, "hr", 7008),  // Stop Insider Trading Act
            (119, "hr", 5106),  // Restore Trust in Congress Act
            (119, "hr", 1908),  // End Congressional Stock Trading Act
            (119, "hr", 396),   // TRUST in Congress Act
            (119, "s", 1879),   // Ban Congressional Stock Trading Act
            (119, "s", 1498),   // Halting Ownership and Non-Ethical Stock Transactions (HONEST) Act
        ];

        public static bool Contains(int congress, string? type, int? number) =>
            type != null && number is int n && All.Contains((congress, type, n));
    }
}
