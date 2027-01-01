namespace Elysian.Application.Interfaces
{
    /// <param name="Listed">False when the SEC doesn't list the symbol: a fund, or a company that doesn't file US reports</param>
    /// <param name="Company">The company's name as its filings give it</param>
    /// <param name="Facts">Each concept read ("us-gaap:Revenues"), with every value its 10-Ks and 10-Qs reported; empty when it doesn't report it</param>
    /// <param name="Waiting">Concepts that couldn't be read this time (the SEC's limit, or it didn't answer)</param>
    public sealed record CompanyConcepts(bool Listed, long? Cik, string? Company, IReadOnlyDictionary<string, IReadOnlyList<ConceptFact>> Facts,
        IReadOnlySet<string> Waiting, TimeSpan? RetryAfter, bool ProviderFailed);

    /// <summary>
    /// A company's reported figures from SEC EDGAR, one concept a call, saved a day and shared by every instance
    /// (robsmitha.com docs/markets-assistant-review.md, Phase 3)
    /// </summary>
    public interface ICompanyFigures
    {
        /// <param name="concepts">"us-gaap:Revenues" and the like</param>
        /// <param name="caller">A job never asks ahead of someone looking at a page</param>
        Task<CompanyConcepts> GetAsync(string symbol, IReadOnlyCollection<string> concepts, CancellationToken cancellationToken, MarketCaller caller = MarketCaller.Page);
    }
}
