namespace Elysian.Application.Interfaces
{
    /// <summary>
    /// What a reporting person is to the company, as their Form 4 says: the boxes they checked and the officer title
    /// they wrote
    /// </summary>
    public record InsiderRoles(bool Director, bool Officer, string? OfficerTitle, bool TenPercentOwner, string? Other)
    {
        /// <summary>"Director, Chief Financial Officer": the boxes and title as filed, for the line; null when none is checked</summary>
        public string? Words()
        {
            var parts = new List<string>();
            if (Director) parts.Add("Director");
            if (Officer) parts.Add(OfficerTitle is { Length: > 0 } title ? title : "Officer");
            if (TenPercentOwner) parts.Add("10% owner");
            if (Other is { Length: > 0 } other && !Officer) parts.Add(other);
            return parts.Count == 0 ? null : string.Join(", ", parts);
        }
    }

    /// <summary>One person filing, by the name as filed ("Example Jordan")</summary>
    public record InsiderOwner(string Name, InsiderRoles Roles);

    /// <summary>One row of a Form 4's tables</summary>
    /// <param name="Code">The transaction code: P an open-market purchase, S a sale, A an award, F tax withheld, M an exercise, G a gift</param>
    /// <param name="Disposed">D: shares went out. False for A: shares came in</param>
    /// <param name="SharesAfter">What the owner held of it after, as filed</param>
    /// <param name="Direct">Held directly (D), not through a trust or fund (I)</param>
    public record InsiderFormTrade(DateOnly Date, string Code, decimal Shares, decimal? Price, bool Disposed, decimal? SharesAfter, bool Direct,
        bool Derivative);

    /// <summary>A Form 4 or 4/A as filed with the SEC, read from its XML (robsmitha.com docs/market-briefings-review.md, Phase 6)</summary>
    /// <param name="PrePlanned">
    /// The form's Rule 10b5-1 box (<c>aff10b5One</c>): the trades were made under a plan meant to meet the rule's
    /// conditions. One box for the whole filing. Forms filed before April 2023 have none, and read false.
    /// </param>
    /// <param name="Url">The filing's document on sec.gov</param>
    public record InsiderForm(string Accession, string Form, DateOnly FiledOn, IReadOnlyList<InsiderOwner> Owners, bool PrePlanned,
        IReadOnlyList<InsiderFormTrade> Trades, string Url)
    {
        public bool Amended => Form.EndsWith("/A", StringComparison.Ordinal);
    }

    /// <param name="Listed">Companies whose list of Form 4s was asked for</param>
    /// <param name="Read">Forms read from their XML</param>
    /// <param name="Left">Companies or forms the time or the SEC's limit left for the next run</param>
    public record InsiderFormsRefresh(int Listed, int Read, int Left, bool Failed);

    /// <summary>
    /// Each company's Form 4s from SEC EDGAR, saved and shared by every instance. Only the market-watch job calls the
    /// SEC for them; a briefing reads what is saved.
    /// </summary>
    public interface IInsiderForms
    {
        /// <summary>
        /// Lists each company's Form 4s, and reads those filed in the last <see cref="DaysRead"/> days that aren't saved yet:
        /// one call a company and one a form, within the SEC's limit and a minute's time
        /// </summary>
        Task<InsiderFormsRefresh> RefreshAsync(IReadOnlyCollection<string> stocks, CancellationToken cancellationToken);

        /// <summary>What is saved for each stock, filed on or after <paramref name="since"/>, newest first. Never calls the SEC.</summary>
        Task<IReadOnlyDictionary<string, IReadOnlyList<InsiderForm>>> GetAsync(IReadOnlyCollection<string> stocks, DateOnly since,
            CancellationToken cancellationToken);

        /// <summary>How far back forms are read</summary>
        public const int DaysRead = 14;
    }
}
