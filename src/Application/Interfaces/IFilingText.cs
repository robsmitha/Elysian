namespace Elysian.Application.Interfaces
{
    /// <summary>A paragraph of a filing as text, under the heading it sits in</summary>
    /// <param name="Section">"Item 7. Management's Discussion and Analysis…", "Exhibit 99.1", or "" before the first heading</param>
    public sealed record FilingParagraph(string Section, string Text);

    /// <summary>One document of a filing, read into text</summary>
    /// <param name="Form">"10-K", "10-Q" or "8-K", with "/A" for an amendment</param>
    /// <param name="Period">The date the report is about (a 10-Q's quarter end); null when EDGAR gives none</param>
    /// <param name="Items">An 8-K's item codes ("2.02")</param>
    /// <param name="Part">"report", or "exhibit 99.1" for an 8-K's results release</param>
    /// <param name="Url">The document on sec.gov</param>
    /// <param name="Cut">The document was larger than is read, and only its first part was</param>
    public sealed record FilingDocument(string Form, DateOnly FiledOn, DateOnly? Period, IReadOnlyList<string> Items, string Part, string Url,
        IReadOnlyList<FilingParagraph> Paragraphs, bool Cut);

    /// <summary>A document that couldn't be read this time</summary>
    public sealed record FilingNotRead(string Form, DateOnly FiledOn, string Part, string Url);

    /// <param name="Listed">False when the SEC doesn't list the symbol: a fund, or a company that doesn't file US reports</param>
    /// <param name="Read">The documents read, newest filing first</param>
    /// <param name="NotRead">Documents chosen that couldn't be read this time (the SEC's limit, a slow answer, or the question's share of time)</param>
    /// <param name="Missing">Forms asked for with nothing filed since the date asked</param>
    public sealed record FilingTexts(bool Listed, string? Company, IReadOnlyList<FilingDocument> Read, IReadOnlyList<FilingNotRead> NotRead,
        IReadOnlyList<string> Missing, TimeSpan? RetryAfter, bool ProviderFailed);

    /// <summary>
    /// The text of a company's recent 10-K, 10-Qs and 8-Ks (with an earnings 8-K's results release), from SEC EDGAR
    /// (robsmitha.com docs/markets-assistant-review.md, Phase 5). A document read once is kept by its accession
    /// number and shared by every site: filings are public and never change.
    /// </summary>
    public interface IFilingText
    {
        /// <param name="forms">Any of "10-K", "10-Q", "8-K"</param>
        /// <param name="since">The oldest filing date wanted</param>
        Task<FilingTexts> GetAsync(string symbol, IReadOnlyCollection<string> forms, DateOnly since, CancellationToken cancellationToken);
    }
}
