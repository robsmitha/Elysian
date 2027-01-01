namespace Elysian.Infrastructure.Settings
{
    /// <summary>Bound from the "Maps" configuration section. Without a key no map is offered or drawn, and nothing else changes.</summary>
    public class MapSettings
    {
        public const string SectionName = "Maps";

        /// <summary>A secret: a Key Vault reference in production</summary>
        public string? GeoapifyKey { get; set; }

        /// <summary>How long an owner waits for their save while a map is drawn</summary>
        public int TimeoutSeconds { get; set; } = 12;
    }
}
