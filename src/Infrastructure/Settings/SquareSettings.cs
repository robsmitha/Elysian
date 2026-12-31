namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// Bound from the "Square" configuration section: the platform's own app in Square's developer dashboard, which
    /// shops connect to so their items can be copied. Until both values are set nothing offers it.
    /// </summary>
    public class SquareSettings
    {
        public const string SectionName = "Square";

        /// <summary>"production", or "sandbox" for Square's test accounts. The two have different application ids and secrets.</summary>
        [PlatformOnly]
        public string Environment { get; set; } = "production";

        [PlatformOnly]
        public string ApplicationId { get; set; } = string.Empty;

        /// <summary>Secret: never log it</summary>
        [PlatformOnly]
        public string ApplicationSecret { get; set; } = string.Empty;
    }
}
