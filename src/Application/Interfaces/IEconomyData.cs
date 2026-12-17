namespace Elysian.Application.Interfaces
{
    public enum FredOutcome
    {
        Ok,

        /// <summary>429: over 120 a minute</summary>
        RateLimited,

        /// <summary>400 or 403 for the key, or no key set</summary>
        Refused,

        /// <summary>A timeout, a 5xx, a redirect, or an answer that couldn't be read</summary>
        Failed
    }

    /// <summary>Only an outcome and a value: FRED's own error message is never kept, because it can echo the request</summary>
    public record FredResult<T>(FredOutcome Outcome, T? Value = null) where T : class
    {
        public static FredResult<T> Ok(T value) => new(FredOutcome.Ok, value);
    }

    /// <param name="Value">Null for FRED's blank (".")</param>
    public record FredObservation(DateOnly Date, decimal? Value);

    public record FredReleaseDate(int ReleaseId, DateOnly Date);

    /// <summary>
    /// FRED's API (St. Louis Fed), version 1. The key goes in the URL, the one exception to the rule (docs/
    /// investments-data-plan.md, Phase 6): implementations build every URL without it and a handler adds it as the
    /// request leaves, so no URL that is logged, thrown or returned carries it.
    /// </summary>
    public interface IFredClient
    {
        /// <summary>A series' observations, newest first</summary>
        /// <param name="units">"pc1" for the change from a year before; null for the values as they are</param>
        Task<FredResult<IReadOnlyList<FredObservation>>> GetObservationsAsync(string seriesId, string? units, int limit, CancellationToken cancellationToken);

        /// <summary>Every release's dates from <paramref name="from"/> to <paramref name="to"/>, oldest first, a page of up to 1,000</summary>
        /// <param name="next">The offset of the next page, or null when this was the last</param>
        Task<FredResult<Page<FredReleaseDate>>> GetReleaseDatesAsync(DateOnly from, DateOnly to, bool withNoData, int offset, CancellationToken cancellationToken);
    }

    /// <param name="Key">The series id, with ":units" when asked in other units ("CPIAUCSL:pc1")</param>
    /// <param name="Observations">Newest first</param>
    /// <param name="FetchedAt">When FRED gave them</param>
    public record EconomySeries(string Key, IReadOnlyList<FredObservation> Observations, DateTimeOffset FetchedAt);

    /// <param name="Dates">Each release's dates, past and to come, oldest first</param>
    public record ReleaseCalendar(IReadOnlyDictionary<int, IReadOnlyList<DateOnly>> Dates, DateTimeOffset FetchedAt);

    /// <param name="Series">Every series known, fresh or the last saved</param>
    /// <param name="Stale">Some of them are the last saved, because FRED couldn't be asked or didn't answer</param>
    /// <param name="Missing">Nothing at all is saved for some of them</param>
    /// <param name="RetryAfter">When asking again should get what the limit held back</param>
    public record EconomyData(IReadOnlyDictionary<string, EconomySeries> Series, ReleaseCalendar? Calendar, bool Stale, bool Missing, TimeSpan? RetryAfter);

    /// <summary>The economy panel's series and report dates from FRED, saved and shared, asked for at most every few hours</summary>
    public interface IEconomyData
    {
        /// <param name="extras">
        /// Also the series only the market briefings use (payrolls, PCE, GDP, GDPNow and the rest). The panel never asks
        /// for them, so its calls stay within FRED's per-second share.
        /// </param>
        Task<EconomyData> GetAsync(MarketCaller caller, CancellationToken cancellationToken, bool extras = false);
    }
}
