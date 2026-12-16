using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// One web search for the drawer (robsmitha.com docs/markets-assistant-review.md, Part 2 §3): the checked query, what it's
    /// about, today and how long it may take. Nothing else of the question or the person goes with it.
    /// </summary>
    public record WebSearchRequest(string Query, string About, DateOnly Today, TimeSpan Limit);

    /// <summary>Text a page said, as the search cited it, with the page's title, link and date (as the search gave it)</summary>
    public record WebFound(string Text, string Title, string Url, string? PageAge);

    public static class WebSearchStates
    {
        /// <summary>Passages came back</summary>
        public const string Found = "found";
        /// <summary>The search ran and cited nothing</summary>
        public const string Nothing = "nothing";
        /// <summary>Its time ran out first</summary>
        public const string TimedOut = "timed-out";
        /// <summary>Claude or the search failed (an error, a refusal, rate limits)</summary>
        public const string Failed = "failed";
    }

    /// <param name="Searches">Searches billed ($10 a thousand)</param>
    public record WebSearchOutcome(string State, IReadOnlyList<WebFound> Found, ModelUsage Usage, int Searches = 0);

    /// <summary>The sealed search: Claude with web search, or the offline fake</summary>
    public interface IWebSearch
    {
        /// <summary>Assistant__WebSearch: whether the drawer offers search_web at all</summary>
        bool On { get; }

        Task<WebSearchOutcome> SearchAsync(WebSearchRequest request, CancellationToken cancellationToken);
    }

    /// <summary>Offline (Assistant__Provider=fake): never calls out, and finds nothing</summary>
    public class FakeWebSearch(IOptionsMonitor<AssistantSettings> options) : IWebSearch
    {
        public bool On => options.CurrentValue.WebSearch;

        public Task<WebSearchOutcome> SearchAsync(WebSearchRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new WebSearchOutcome(WebSearchStates.Nothing, [], ModelUsage.None));
    }
}
