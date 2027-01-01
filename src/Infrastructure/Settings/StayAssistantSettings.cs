namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// Bound from the "StayAssistant" configuration section: Claude reading a pasted listing, and saying which
    /// room each photo shows. The key is Anthropic:ApiKey; without one, neither is offered.
    /// </summary>
    public class StayAssistantSettings
    {
        public const string SectionName = "StayAssistant";

        public bool UseAssistant { get; set; } = true;

        /// <summary>Filling in a form from words, and choosing a room from a list: the small, fast model is enough</summary>
        public string Model { get; set; } = "claude-haiku-5-5";

        /// <summary>How many times a site may ask for each in a day</summary>
        public int PerDay { get; set; } = 20;

        /// <summary>How long its owner waits</summary>
        public int TimeoutSeconds { get; set; } = 45;
    }
}
