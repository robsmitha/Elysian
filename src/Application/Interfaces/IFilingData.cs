namespace Elysian.Application.Interfaces
{
    /// <summary>How a call to SEC EDGAR went</summary>
    public enum EdgarOutcome
    {
        Ok,

        /// <summary>404: no such company</summary>
        NotFound,

        /// <summary>429: too many calls</summary>
        RateLimited,

        /// <summary>403, or no User-Agent set: the SEC refuses (it also answers 403 for a while after too many calls)</summary>
        Refused,

        /// <summary>A timeout, a 5xx, a redirect, or an answer that couldn't be read</summary>
        Failed
    }

    public record EdgarResult<T>(EdgarOutcome Outcome, T? Value = null) where T : class
    {
        public static EdgarResult<T> Ok(T value) => new(EdgarOutcome.Ok, value);
    }

    /// <param name="Cik">The SEC's id for the company: shared by its share classes (GOOG and GOOGL)</param>
    public record EdgarCompany(long Cik, string Ticker);

    /// <param name="Items">An 8-K's item codes, as "5.02"</param>
    /// <param name="AcceptedAt">When EDGAR accepted it</param>
    /// <param name="ReportDate">The date a report is about (a 10-Q's quarter end); null when EDGAR gives none</param>
    public record EdgarFiling(string Form, DateOnly FiledOn, DateTimeOffset? AcceptedAt, IReadOnlyList<string> Items, string Accession,
        string PrimaryDocument, DateOnly? ReportDate = null);

    /// <param name="Company">The company's name as EDGAR has it</param>
    /// <param name="Filings">Newest first</param>
    public record EdgarFilingList(string? Company, IReadOnlyList<EdgarFiling> Filings);

    /// <param name="Html">The document as filed, up to <see cref="IEdgarClient.MaxDocumentBytes"/></param>
    /// <param name="Cut">It was larger, and only its first part was read</param>
    public record EdgarDocument(string Html, bool Cut);

    /// <summary>
    /// SEC EDGAR, one call per method. Implementations send the User-Agent the SEC requires (a name and a contact
    /// email, from settings, never logged), only to the SEC's own https hosts, and follow no redirect.
    /// </summary>
    public interface IEdgarClient
    {
        /// <summary>Every listed company's ticker and CIK (company_tickers.json, about 10,000 rows)</summary>
        Task<EdgarResult<IReadOnlyList<EdgarCompany>>> GetTickersAsync(CancellationToken cancellationToken);

        /// <summary>A company's recent 8-Ks and 8-K/As, newest first</summary>
        Task<EdgarResult<IReadOnlyList<EdgarFiling>>> GetCurrentReportsAsync(long cik, CancellationToken cancellationToken);

        /// <summary>
        /// One figure as the company reported it in its 10-Ks and 10-Qs (the SEC's company concept answer). NotFound
        /// when the company doesn't report that tag.
        /// </summary>
        /// <param name="taxonomy">"us-gaap" or "dei"</param>
        Task<EdgarResult<EdgarConcept>> GetConceptAsync(long cik, string taxonomy, string tag, CancellationToken cancellationToken);

        /// <summary>The most of a document read: a large company's 10-K is 5 to 15 MB of HTML with its inline XBRL</summary>
        public const int MaxDocumentBytes = 16 * 1024 * 1024;

        /// <summary>A company's recent filings of these forms, newest first, with its name</summary>
        Task<EdgarResult<EdgarFilingList>> GetFilingsAsync(long cik, IReadOnlySet<string> forms, CancellationToken cancellationToken);

        /// <summary>The files in one filing's folder (its documents and exhibits), by name</summary>
        Task<EdgarResult<IReadOnlyList<string>>> GetFilingIndexAsync(long cik, string accession, CancellationToken cancellationToken);

        /// <summary>One document of a filing as filed. NotFound when its name or accession isn't one EDGAR uses.</summary>
        Task<EdgarResult<EdgarDocument>> GetDocumentAsync(long cik, string accession, string document, CancellationToken cancellationToken);
    }

    /// <summary>One value of a company's figure, as one 10-K or 10-Q reported it</summary>
    /// <param name="Unit">"USD", "shares" or "USD/shares"</param>
    /// <param name="Start">The period's first day; null for a balance on a date (cash, debt, shares)</param>
    public record ConceptFact(string Unit, DateOnly? Start, DateOnly End, decimal Value, string Accession, string Form, DateOnly Filed);

    /// <param name="Facts">Every value from 10-Ks and 10-Qs (and their amendments); empty when the company doesn't report it</param>
    public record EdgarConcept(string? EntityName, IReadOnlyList<ConceptFact> Facts);

    /// <summary>An 8-K, as saved and shown</summary>
    /// <param name="Url">The filing's document on sec.gov</param>
    /// <param name="AcceptedAt">When EDGAR accepted it; null for one saved before this was kept</param>
    public record CompanyFiling(string Form, DateOnly FiledOn, IReadOnlyList<string> Items, string Url, DateTimeOffset? AcceptedAt = null)
    {
        public bool Amended => Form.EndsWith("/A", StringComparison.Ordinal);
    }

    /// <summary>
    /// Each stock's 8-Ks from the last 100 days, from SEC EDGAR, saved and shared by every instance: kept 30
    /// minutes on weekdays from 6 AM to 10 PM ET, when companies file, and 6 hours otherwise.
    /// </summary>
    public interface IFilingData
    {
        /// <param name="refreshWithin">A job's head start: also refresh what goes stale within this time</param>
        Task<DataBatch<IReadOnlyList<CompanyFiling>>> GetAsync(IReadOnlyCollection<string> stocks, MarketCaller caller,
            CancellationToken cancellationToken, TimeSpan? refreshWithin = null);
    }
}
