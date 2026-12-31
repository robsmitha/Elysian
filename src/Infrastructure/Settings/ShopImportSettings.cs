namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// Bound from the "ShopImport" configuration section: Claude's part in bringing a shop's items in from a file.
    /// The key is Anthropic:ApiKey; without one, or switched off, columns are matched by their names.
    /// </summary>
    public class ShopImportSettings
    {
        public const string SectionName = "ShopImport";

        public bool UseAssistant { get; set; } = true;

        /// <summary>Choosing from a list by a few examples: the small, fast model is enough</summary>
        public string Model { get; set; } = "claude-haiku-5-5";

        /// <summary>How many files a shop may have matched in a day</summary>
        public int FilesPerDay { get; set; } = 20;

        /// <summary>How long its owner waits before the names decide</summary>
        public int TimeoutSeconds { get; set; } = 15;
    }
}
