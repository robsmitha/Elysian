using System.Net;

namespace Elysian.Application.Features.Contact
{
    /// <summary>
    /// The Instagram or Facebook a visitor may give on a contact or booking form, so the owner can see that a
    /// real person sent it. Optional everywhere, and most sites don't ask for it, so it is shown only when given:
    /// an email never gains an empty "Not provided" line for a field its site doesn't have.
    /// Kept as the visitor typed it (an @handle, a name or a link) and never made into a link, because what was
    /// typed is not proof of who sent it; the owner looks it up.
    /// </summary>
    public static class SocialHandles
    {
        public const int MaxLength = 100;

        public const string TooLongMessage = "Your Instagram or Facebook must be 100 characters or fewer.";

        /// <summary>What the owner's emails and calendar call it</summary>
        public const string Label = "Instagram or Facebook";

        /// <summary>Trimmed, or null when nothing was given</summary>
        public static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

        /// <summary>A line for a plain-text email, starting on a new line; empty when none was given</summary>
        public static string TextLine(string? handle) => handle == null ? "" : $"\n{Label}: {handle}";

        /// <summary>A row for the details table of an HTML email, HTML-encoded; empty when none was given</summary>
        public static string HtmlRow(string? handle) => handle == null
            ? ""
            : $"\n                    <tr><td><strong>{Label}</strong></td><td>{WebUtility.HtmlEncode(handle)}</td></tr>";
    }
}
