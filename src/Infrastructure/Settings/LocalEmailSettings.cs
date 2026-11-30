namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// For a developer's machine only: send every email to a mail catcher (Mailpit) on this machine instead
    /// of through Resend. Leave the section out everywhere else.
    /// </summary>
    public class LocalEmailSettings
    {
        public const string SectionName = "LocalEmail";

        /// <summary>
        /// The catcher's SMTP host. It must be this machine (localhost, 127.0.0.1 or ::1): anything else is
        /// refused when the host starts, so this setting can never send a site's email to a server somewhere.
        /// </summary>
        public string? SmtpHost { get; set; }

        /// <summary>Mailpit's default</summary>
        public int SmtpPort { get; set; } = 1025;

        public bool IsConfigured => !string.IsNullOrWhiteSpace(SmtpHost);

        /// <summary>The host names that mean this machine and nothing else</summary>
        public static bool IsLoopback(string? host) =>
            host?.Trim().ToLowerInvariant() is "localhost" or "127.0.0.1" or "::1" or "[::1]";
    }
}
