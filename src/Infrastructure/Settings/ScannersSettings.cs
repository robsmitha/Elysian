namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// Market scanners (robsmitha.com docs/market-scanners-plan.md). <see cref="Tenants"/> is the host's own setting
    /// (Scanners__Tenants__0 and on), read only from the host.
    /// </summary>
    public class ScannersSettings
    {
        public const string SectionName = "Scanners";

        /// <summary>The sites scanners run for. A site with the investments module that isn't listed gets none.</summary>
        [PlatformOnly]
        public List<string> Tenants { get; set; } = [];

        /// <summary>
        /// The most stocks and funds one person's scanners run over, across what they hold, watch and list. Each needs
        /// two years of bars from Massive's free plan (5 calls a minute), which is why there is a limit.
        /// </summary>
        [PlatformOnly]
        public int MaxSymbols { get; set; } = 200;

        // ---- The scanners' AI (Part 2): the host's own settings, never a site's

        /// <summary>
        /// Off: no scanner request goes to the model for any site, whatever each person has chosen. Scanners, signals
        /// and the record carry on, and every page says "Written by code". Answers already paid for are still saved.
        /// </summary>
        [PlatformOnly]
        public bool Reading { get; set; }

        /// <summary>The model that labels headlines and filing passages overnight. Haiku 5.5 matched Opus 5.5 on the labelled set (2026-12-21).</summary>
        [PlatformOnly]
        public string ReadingModel { get; set; } = "claude-haiku-5-5";

        [PlatformOnly]
        public string ReadingEffort { get; set; } = "low";

        /// <summary>The model that writes the night's summary and the week's review, which <c>BriefingChecks</c> then checks</summary>
        [PlatformOnly]
        public string WritingModel { get; set; } = "claude-opus-5-5";

        [PlatformOnly]
        public string WritingEffort { get; set; } = "low";

        /// <summary>The model that turns a person's words into a rule, one call when they ask</summary>
        [PlatformOnly]
        public string BuildModel { get; set; } = "claude-opus-5-5";

        [PlatformOnly]
        public string BuildEffort { get; set; } = "low";

        /// <summary>Rules a person may ask the model to draft in a day</summary>
        [PlatformOnly]
        public int BuildsPerDay { get; set; } = 20;
    }
}
