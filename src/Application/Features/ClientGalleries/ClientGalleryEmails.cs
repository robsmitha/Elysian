using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Elysian.Application.Features.RichText;
using Elysian.Domain.Constants;

namespace Elysian.Application.Features.ClientGalleries
{
    /// <param name="Tag">The name between the braces, e.g. "gallery_title" for {{gallery_title}}</param>
    /// <param name="Meaning">What it is replaced with, in a photographer's words</param>
    /// <param name="Kinds">The kinds of email that may use it</param>
    public sealed record ClientGalleryEmailTag(string Tag, string Meaning, IReadOnlyList<string> Kinds);

    /// <summary>
    /// A subject and a message as written: tags not yet filled. The message is as it is stored: a document's
    /// canonical JSON, or plain words from before there was an editor (<see cref="ClientGalleryEmails.Document"/> reads both).
    /// </summary>
    public sealed record ClientGalleryEmailWording(string Subject, string Message);

    public sealed record ClientGalleryEmailButton(string Label, string Url);

    /// <param name="Url">An address that needs no signature</param>
    /// <param name="Color">The photo's average color as "#rrggbb", shown behind it while it loads, and when images are off</param>
    public sealed record ClientGalleryEmailCover(string Url, string? Color, int Width, int Height);

    /// <summary>
    /// Everything the one layout is drawn from, and nothing else
    /// </summary>
    /// <param name="LogoUrl">The site's logo, or null to write the site's name instead</param>
    /// <param name="LogoWidth">How wide to show the logo, in pixels</param>
    /// <param name="Accent">"#rrggbb", for the button</param>
    /// <param name="Heading">The gallery's title</param>
    /// <param name="Text">The message with its tags filled, as plain text; blank lines part its paragraphs</param>
    /// <param name="Note">A last, smaller line under the button, as plain text; null for none</param>
    /// <param name="Message">The message as a document, drawn with its formatting; null to draw <paramref name="Text"/> as paragraphs</param>
    /// <param name="Values">What each tag of <paramref name="Message"/> becomes for this person</param>
    public sealed record ClientGalleryEmailParts(string SiteName, string? LogoUrl, int LogoWidth, int LogoHeight, string Accent, ClientGalleryEmailCover? Cover,
        string Heading, string Subject, string Text, ClientGalleryEmailButton? Button, string? Note = null, RichDoc? Message = null,
        IReadOnlyDictionary<string, string>? Values = null);

    /// <summary>
    /// The wording and the look of client-gallery email. One fixed layout for every kind; per kind a subject
    /// and a message a photographer may change, with tags that are filled in when the email is sent.
    ///
    /// Nothing typed by anyone is ever markup. The message is a checked document; its words and the values
    /// its tags are filled with are HTML-encoded one by one as they are written, so neither the wording nor
    /// a value (a gallery called &lt;script&gt;) can add a tag, and a subject is one line whatever its values
    /// hold. No I/O.
    /// </summary>
    public static partial class ClientGalleryEmails
    {
        public const int MaxSubject = 200;
        public const int MaxMessage = 4000;

        public const string DefaultAccent = "#2b2b2b";

        /// <summary>The kinds a photographer can word, in the order the admin app shows them</summary>
        public static readonly IReadOnlyList<string> Kinds =
            [ClientGalleryEmailKinds.Invitation, ClientGalleryEmailKinds.Verification, ClientGalleryEmailKinds.DownloadReady, ClientGalleryEmailKinds.Reminder];

        private static readonly string[] All = [.. Kinds];
        private static readonly string[] WithLink = [ClientGalleryEmailKinds.Invitation, ClientGalleryEmailKinds.DownloadReady, ClientGalleryEmailKinds.Reminder];

        // A reminder goes to the same people as an invitation and opens the gallery the same way, so it has its tags
        private static readonly string[] InvitationOnly = [ClientGalleryEmailKinds.Invitation, ClientGalleryEmailKinds.Reminder];
        private static readonly string[] VerificationOnly = [ClientGalleryEmailKinds.Verification];
        private static readonly string[] ReadyOnly = [ClientGalleryEmailKinds.DownloadReady];

        public const string ClientName = "client_name";
        public const string GalleryTitle = "gallery_title";
        public const string SiteName = "site_name";
        public const string EventDate = "event_date";
        public const string ExpiryDate = "expiry_date";
        public const string GalleryLink = "gallery_link";
        public const string AccessCode = "access_code";
        public const string DownloadPin = "download_pin";
        public const string Code = "code";
        public const string Minutes = "minutes";
        public const string DownloadExpiry = "download_expiry";

        public static readonly IReadOnlyList<ClientGalleryEmailTag> Tags =
        [
            new(ClientName, "The person's name", All),
            new(GalleryTitle, "The gallery's title", All),
            new(SiteName, "Your site's name", All),
            new(EventDate, "The date of the event, when the gallery has one", All),
            new(ExpiryDate, "The day the gallery closes, when it has one", All),
            new(GalleryLink, "The gallery's address", WithLink),
            new(AccessCode, "The gallery's access code, when it has one", InvitationOnly),
            new(DownloadPin, "The download PIN, when downloads ask for one", InvitationOnly),
            new(Code, "The six-digit code", VerificationOnly),
            new(Minutes, "How many minutes the code works for", VerificationOnly),
            new(DownloadExpiry, "The day the download is deleted", ReadyOnly),
        ];

        [GeneratedRegex(@"\{\{([^{}\r\n]*)\}\}")]
        private static partial Regex TagPattern();

        [GeneratedRegex("^#[0-9a-fA-F]{6}$")]
        private static partial Regex ColorPattern();

        public static bool IsKind(string? kind) => kind != null && Kinds.Contains(kind);

        public static IReadOnlyList<string> TagsFor(string kind) => [.. Tags.Where(t => t.Kinds.Contains(kind)).Select(t => t.Tag)];

        /// <summary>The standard wording of a kind: what is used while the site has none of its own</summary>
        public static ClientGalleryEmailWording Default(string kind) => kind switch
        {
            ClientGalleryEmailKinds.Invitation => new(
                "Your photos are ready: {{gallery_title}}",
                "Hi {{client_name}},\n\nYour gallery \"{{gallery_title}}\" is ready to view.\n\nAccess code: {{access_code}}\nDownload PIN: {{download_pin}}\n"
                + "The gallery is open until {{expiry_date}}.\n\n{{site_name}}"),
            ClientGalleryEmailKinds.Verification => new(
                "{{code}} is your code for {{gallery_title}}",
                "Enter this code to confirm it is you: {{code}}\n\nIt works for {{minutes}} minutes. If you did not ask for it, you can ignore this email."),
            ClientGalleryEmailKinds.DownloadReady => new(
                "Your download is ready: {{gallery_title}}",
                "Hi {{client_name}},\n\nThe photos you asked for from \"{{gallery_title}}\" are ready to download.\n\n"
                + "The link works until {{download_expiry}}.\n\n{{site_name}}"),
            ClientGalleryEmailKinds.Reminder => new(
                "{{gallery_title}} closes on {{expiry_date}}",
                "Hi {{client_name}},\n\nA reminder that your gallery \"{{gallery_title}}\" closes on {{expiry_date}}. After that it can no longer be opened, "
                + "so please take a last look before then.\n\nAccess code: {{access_code}}\nDownload PIN: {{download_pin}}\n\n{{site_name}}"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Not a kind of client-gallery email that has wording."),
        };

        /// <summary>The words on a kind's button, which are fixed; null when it has none</summary>
        public static string? ButtonLabel(string kind) => kind switch
        {
            ClientGalleryEmailKinds.Invitation or ClientGalleryEmailKinds.Reminder => "View gallery",
            ClientGalleryEmailKinds.DownloadReady => "Download photos",
            _ => null,
        };

        /// <summary>The tags written in some wording, in the order they appear, each once</summary>
        public static IReadOnlyList<string> TagsIn(string? wording) =>
            [.. TagPattern().Matches(wording ?? string.Empty).Select(m => m.Groups[1].Value.Trim()).Distinct()];

        /// <summary>
        /// What is wrong with wording for a kind, by field ("subject", "message"), in plain words; empty when
        /// nothing is. A tag must be one the kind has, and a sign-in code email must show the code.
        /// </summary>
        /// <param name="message">A document, or words as a string (read as paragraphs, their tags as tags)</param>
        /// <param name="messageGiven">False when the message was left out for the site's own to be used: only the subject is checked</param>
        public static IReadOnlyList<(string Field, string Message)> Problems(string kind, string? subject, JsonElement? message, bool messageGiven = true)
        {
            var problems = new List<(string, string)>();
            var allowed = TagsFor(kind);

            Check("subject", subject, MaxSubject, "Write a subject.", $"The subject can be up to {MaxSubject} characters.");
            if (!messageGiven)
            {
                return problems;
            }

            var words = RichText.RichText.ParseTagged(message, RichTextPreset.Email, MessageOptions(kind));
            problems.AddRange(words.Problems.Select(problem => ("message", problem)));
            if (words.Ok && words.Doc == null)
            {
                problems.Add(("message", "Write a message."));
            }
            else if (words.Ok && kind == ClientGalleryEmailKinds.Verification && !RichText.RichText.Tags(words.Doc).Contains(Code))
            {
                problems.Add(("message", "The message must include {{code}}, or nobody can read their code."));
            }
            return problems;

            void Check(string field, string? value, int max, string empty, string tooLong)
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    problems.Add((field, empty));
                    return;
                }
                if (value.Length > max)
                {
                    problems.Add((field, tooLong));
                }
                var unknown = TagsIn(value).Where(t => !allowed.Contains(t)).ToList();
                if (unknown.Count > 0)
                {
                    var names = string.Join(", ", unknown.Select(t => "{{" + (t.Length > 40 ? t[..40] : t) + "}}"));
                    problems.Add((field, unknown.Count == 1
                        ? $"{names} isn't a tag this email can use. Pick from the ones listed, or take it out."
                        : $"{names} aren't tags this email can use. Pick from the ones listed, or take them out."));
                }
            }
        }

        /// <summary>What a kind's message may hold: an email's formatting and that kind's tags</summary>
        public static RichTextOptions MessageOptions(string kind) => new(TagsFor(kind), MaxMessage);

        /// <summary>
        /// A stored message as a document: canonical JSON, or words from before there was an editor read as
        /// paragraphs with the kind's tags as tags. Null when there is nothing to say.
        /// </summary>
        public static RichDoc? Document(string kind, string? stored) => RichText.RichText.Read(stored, RichTextPreset.Email, TagsFor(kind));

        /// <summary>A message for one send, as the request gave it: a document or words. Null when it is wrong or empty; <see cref="Problems"/> says why.</summary>
        public static RichDoc? Document(string kind, JsonElement? message) => RichText.RichText.ParseTagged(message, RichTextPreset.Email, MessageOptions(kind)).Doc;

        /// <summary>
        /// A document's message filled for one person, as plain text: the text part of the email, and what
        /// the row keeps once it is sent. A line whose tags are all empty for this person is left out, so
        /// "Access code: {{access_code}}" vanishes for a gallery with no code.
        /// </summary>
        public static string FilledText(RichDoc? message, IReadOnlyDictionary<string, string> values) =>
            RichText.RichText.PlainText(message, values, dropEmptyTagLines: true);

        /// <summary>Wording as it is kept: line endings made one kind, nothing around it</summary>
        public static ClientGalleryEmailWording Clean(string subject, string message) =>
            new(subject.ReplaceLineEndings(" ").Trim(), message.ReplaceLineEndings("\n").Trim());

        /// <summary>
        /// A subject with its tags filled. One line, whatever the wording or a value holds: a line break in a
        /// subject could start another header.
        /// </summary>
        public static string FillSubject(string subject, IReadOnlyDictionary<string, string> values)
        {
            var filled = TagPattern().Replace(subject, match => values.TryGetValue(match.Groups[1].Value.Trim(), out var value) ? value : match.Value);
            var line = new string(filled.ReplaceLineEndings(" ").Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
            if (line.Length > MaxSubject)
            {
                line = line[..(char.IsHighSurrogate(line[MaxSubject - 1]) ? MaxSubject - 1 : MaxSubject)].TrimEnd();
            }
            return line;
        }

        /// <summary>"3 October 2026"</summary>
        public static string Date(DateOnly? date) => date?.ToString("d MMMM yyyy", CultureInfo.InvariantCulture) ?? string.Empty;

        /// <summary>The UTC day of a moment, as "3 October 2026"</summary>
        public static string Date(DateTimeOffset? at) => at == null ? string.Empty : Date(DateOnly.FromDateTime(at.Value.UtcDateTime));

        /// <summary>A color as the layout may use it: "#rrggbb" and nothing else, or null</summary>
        public static string? Color(string? color) =>
            color != null && ColorPattern().IsMatch(color.Trim()) ? color.Trim().ToLowerInvariant() : null;

        /// <summary>White or near-black, whichever reads better on a color</summary>
        public static string On(string color)
        {
            var value = Color(color) ?? DefaultAccent;
            static double Channel(string hex)
            {
                var c = int.Parse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0;
                return c <= 0.03928 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }
            var luminance = 0.2126 * Channel(value[1..3]) + 0.7152 * Channel(value[3..5]) + 0.0722 * Channel(value[5..7]);
            return luminance > 0.4 ? "#111111" : "#ffffff";
        }

        /// <summary>An address as a link or an image may use it: http or https, absolute; anything else is not used</summary>
        public static string? Link(string? url) =>
            Uri.TryCreate(url, UriKind.Absolute, out var parsed) && (parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == Uri.UriSchemeHttp)
                ? parsed.AbsoluteUri
                : null;

        /// <summary>
        /// The plain-text twin: the heading, the message, and the button's address on a line of its own
        /// </summary>
        public static string Text(ClientGalleryEmailParts parts)
        {
            var text = new StringBuilder();
            text.Append(parts.Heading).Append("\n\n").Append(parts.Text);
            if (parts.Button is { } button && Link(button.Url) is { } url)
            {
                text.Append("\n\n").Append(button.Label).Append(": ").Append(url);
            }
            if (!string.IsNullOrWhiteSpace(parts.Note))
            {
                text.Append("\n\n").Append(parts.Note.ReplaceLineEndings(" ").Trim());
            }
            return text.ToString();
        }

        /// <summary>
        /// The one layout: logo (or the site's name), cover, heading, message, button. Tables and inline
        /// styles, because that is what mail programs draw; one column that narrows with the screen. It reads
        /// correctly with images off: the logo's and the cover's words are the site's name and the gallery's title.
        /// </summary>
        public static string Html(ClientGalleryEmailParts parts)
        {
            const string font = "font-family: -apple-system, 'Segoe UI', Helvetica, Arial, sans-serif;";
            var accent = Color(parts.Accent) ?? DefaultAccent;
            var siteName = Encode(parts.SiteName);
            var heading = Encode(parts.Heading);

            var html = new StringBuilder();
            html.Append("<!DOCTYPE html>\n<html lang=\"en\">\n<head>\n<meta charset=\"utf-8\">\n<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\">\n")
                .Append("<title>").Append(Encode(parts.Subject)).Append("</title>\n</head>\n")
                .Append("<body style=\"margin: 0; padding: 0; background-color: #f4f2ef;\">\n")
                .Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"background-color: #f4f2ef;\">\n<tr><td align=\"center\" style=\"padding: 24px 12px;\">\n")
                .Append("<table role=\"presentation\" width=\"100%\" cellpadding=\"0\" cellspacing=\"0\" border=\"0\" style=\"max-width: 600px; background-color: #ffffff;\">\n");

            // The logo, or the site's name as text
            html.Append("<tr><td align=\"center\" style=\"padding: 28px 24px 22px; ").Append(font).Append(" font-size: 18px; letter-spacing: 1px; color: #222222;\">");
            if (Link(parts.LogoUrl) is { } logo && parts is { LogoWidth: > 0, LogoHeight: > 0 })
            {
                html.Append("<img src=\"").Append(Encode(logo)).Append("\" alt=\"").Append(siteName).Append("\" width=\"").Append(parts.LogoWidth)
                    .Append("\" height=\"").Append(parts.LogoHeight).Append("\" style=\"display: inline-block; border: 0; max-width: 100%; height: auto;\">");
            }
            else
            {
                html.Append(siteName);
            }
            html.Append("</td></tr>\n");

            if (parts.Cover is { Width: > 0, Height: > 0 } cover && Link(cover.Url) is { } coverUrl)
            {
                var height = (int)Math.Round(600.0 * cover.Height / cover.Width);
                html.Append("<tr><td style=\"background-color: ").Append(Color(cover.Color) ?? "#e9e6e1").Append("; ").Append(font).Append(" font-size: 16px; color: #ffffff;\">")
                    .Append("<img src=\"").Append(Encode(coverUrl)).Append("\" alt=\"").Append(heading).Append("\" width=\"600\" height=\"").Append(height)
                    .Append("\" style=\"display: block; width: 100%; height: auto; border: 0;\"></td></tr>\n");
            }

            html.Append("<tr><td style=\"padding: 30px 32px 6px; ").Append(font).Append(" color: #222222;\">\n")
                .Append("<h1 style=\"margin: 0 0 18px; font-family: Georgia, 'Times New Roman', serif; font-weight: normal; font-size: 26px; line-height: 1.25;\">")
                .Append(heading).Append("</h1>\n");
            // The same paragraphs a plain message always had (margin 0 0 16px, 16px on 1.55), now with whatever
            // formatting the document holds. Text with no document (the day's summary) is read as paragraphs.
            html.Append(parts.Message != null
                ? RichTextEmail.Html(parts.Message, parts.Values, MessageStyle)
                : RichTextEmail.Html(RichText.RichText.FromText(parts.Text), null, MessageStyle));
            html.Append("</td></tr>\n");

            if (parts.Button is { } button && Link(button.Url) is { } url)
            {
                html.Append("<tr><td align=\"center\" style=\"padding: 8px 32px 34px;\">")
                    .Append("<a href=\"").Append(Encode(url)).Append("\" style=\"display: inline-block; padding: 14px 30px; background-color: ").Append(accent)
                    .Append("; color: ").Append(On(accent)).Append("; ").Append(font).Append(" font-size: 16px; text-decoration: none; border-radius: 4px;\">")
                    .Append(Encode(button.Label)).Append("</a></td></tr>\n");
            }
            else
            {
                html.Append("<tr><td style=\"padding: 0 0 18px; font-size: 0; line-height: 0;\">&nbsp;</td></tr>\n");
            }

            if (!string.IsNullOrWhiteSpace(parts.Note))
            {
                html.Append("<tr><td style=\"padding: 0 32px 28px; ").Append(font).Append(" font-size: 13px; line-height: 1.5; color: #8a8580;\">")
                    .Append(Encode(parts.Note.ReplaceLineEndings(" ").Trim())).Append("</td></tr>\n");
            }

            html.Append("</table>\n")
                .Append("<p style=\"margin: 16px 0 0; ").Append(font).Append(" font-size: 12px; color: #8a8580;\">").Append(siteName).Append("</p>\n")
                .Append("</td></tr>\n</table>\n</body>\n</html>\n");
            return html.ToString();
        }

        private static readonly RichTextEmailStyle MessageStyle = new(Text: "font-size: 16px; line-height: 1.55;", Link: "color: #222222; text-decoration: underline;");

        private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);
    }
}
