using System.Text.Json;
using System.Text.Json.Serialization;
using Elysian.Domain.Data;

namespace Elysian.Application.Features.ClientGalleries.Models
{
    /// <summary>
    /// A gallery's cover as a page needs it: an address is "{Base}-{width}.webp" for each of <see cref="Widths"/>
    /// </summary>
    /// <param name="Width">Pixel width of the photo the cover was copied from</param>
    /// <param name="FocusX">Where the subject is, 0..1 from the left</param>
    public sealed record ClientGalleryCoverModel(string Base, IReadOnlyList<int> Widths, int Width, int Height, double FocusX, double FocusY, string? Color);

    /// <summary>
    /// What the edge draws a gallery's cover screen from. The same document is kept in the edge store under
    /// "gallery:{tenant}:{slug}" and answered by the public head route, so the Worker reads one shape.
    /// </summary>
    /// <param name="Version">Goes up whenever anything here changes</param>
    /// <param name="Status">"published" or "archived"; a draft has no head</param>
    /// <param name="ExpiresAt">UTC, or null for never. The edge decides "expired" from this.</param>
    public sealed record ClientGalleryHeadModel(string Tenant, string Slug, Guid GalleryId, int Version, string Status, string Title,
        DateOnly? EventDate, DateTime? ExpiresAt, string Language, bool RequiresCode, ClientGalleryCoverModel? Cover, ClientGalleryDesign Design,
        bool RequiresEmail = false);

    public sealed record ClientGalleryListItemModel(Guid Id, string Title, string Slug, string Status, DateOnly? EventDate, DateTimeOffset? ExpiresAt,
        ClientGalleryCoverModel? Cover, int Photos, long StoredBytes, DateTimeOffset CreatedAt);

    /// <param name="Photos">Photos in the set, whatever state they are in</param>
    public sealed record ClientGallerySetModel(Guid Id, string Name, string? Description, int SortOrder, string Visibility, bool CanDownload, int Photos);

    /// <param name="UsedBytes">Measured bytes of every gallery, plus what is still being uploaded</param>
    /// <param name="LimitBytes">The most the site's galleries may hold, or null when there is no limit</param>
    public sealed record ClientGalleryStorageModel(long UsedBytes, long? LimitBytes, int Galleries);

    /// <param name="AccessCode">What a visitor types to get in, shown so it can be copied; null when the link alone is enough</param>
    /// <param name="PublicUrl">Where the gallery is on the site, or null while the site has no address</param>
    /// <param name="Storage">The whole site's use of its client-gallery allowance</param>
    public sealed record ClientGalleryDetailModel(Guid Id, string Title, string Slug, string Status, DateOnly? EventDate, DateTimeOffset? ExpiresAt,
        string? AccessCode, string Language, Guid? CoverMediaId, double CoverFocusX, double CoverFocusY, ClientGalleryCoverModel? Cover,
        ClientGalleryDesign Design, IReadOnlyList<ClientGallerySetModel> Sets, string? PublicUrl, int Photos, long StoredBytes,
        ClientGalleryStorageModel Storage, DateTimeOffset CreatedAt, DateTimeOffset? PublishedAt,
        ClientGalleryDownloadsModel Downloads, ClientGalleryPrivacy Privacy);

    /// <param name="Size">The file's measured size, or what the browser said while it is still arriving</param>
    /// <param name="Status">"uploading", "processing", "ready" or "failed"</param>
    public sealed record ClientGalleryMediaItemModel(Guid Id, Guid SetId, string FileName, long Size, int? Width, int? Height, string? Color,
        int Version, string Status, string? Error, DateTimeOffset? CapturedAt);

    /// <summary>
    /// A gallery's photos for the admin app. A photo's address is "{Base}/{id}/v{version}/{w}.webp?{Sign}",
    /// where w is each of <see cref="Widths"/> or the photo's own width when it is narrower.
    /// </summary>
    public sealed record ClientGalleryAdminMediaModel(string Base, string Sign, IReadOnlyList<int> Widths, IReadOnlyList<ClientGalleryMediaItemModel> Media);

    public sealed record ClientGalleryUploadModel(Guid MediaId, string UploadUrl);

    /// <param name="Uploads">One per file asked for, in the same order</param>
    public sealed record ClientGalleryUploadsModel(IReadOnlyList<ClientGalleryUploadModel> Uploads);

    public sealed record ClientGalleryPublicSetModel(Guid Id, string Name, string? Description);

    /// <summary>
    /// One photo in a visitor's list. Written as an array, not an object, to keep a 2,000-photo list small:
    /// [id, index of its set in sets, width, height, color, version, file name].
    /// </summary>
    [JsonConverter(typeof(ClientGalleryMediaEntryConverter))]
    public sealed record ClientGalleryMediaEntry(Guid Id, int Set, int Width, int Height, string? Color, int Version, string FileName);

    /// <summary>
    /// A gallery's photos for a visitor, in display order. A photo's address is
    /// "{Base}/{id}/v{version}/{w}.webp?{Sign}".
    /// </summary>
    /// <param name="Version">The gallery's content version</param>
    public sealed record ClientGalleryMediaListModel(int Version, string Base, string Sign, IReadOnlyList<int> Widths,
        IReadOnlyList<ClientGalleryPublicSetModel> Sets, IReadOnlyList<ClientGalleryMediaEntry> Media);

    /// <summary>
    /// The answer to a visitor asking for a gallery's photos: the list, or the gates still to pass.
    /// </summary>
    /// <param name="List">Null when a gate remains, or when the visitor's copy is still current</param>
    /// <param name="ETag">Names this version of the list; send it back as the ETag header</param>
    /// <param name="Requires">The gates still to pass, e.g. ["code"]; the host answers 401 with these. Null when there are none.</param>
    /// <param name="NotModified">The visitor already has this version (their If-None-Match matched); the host answers 304</param>
    public sealed record ClientGalleryMediaResult(ClientGalleryMediaListModel? List, string? ETag, IReadOnlyList<string>? Requires, bool NotModified = false);

    /// <summary>
    /// The answer to a visitor entering a gallery
    /// </summary>
    /// <param name="Granted">False when the code was wrong; the host answers 403</param>
    /// <param name="Token">The visitor's token, for the host to set as the gallery's cookie</param>
    /// <param name="ExpiresAt">When the token stops working</param>
    /// <param name="Requires">What is still to pass after the code, e.g. ["email"]; empty or null when nothing is</param>
    public sealed record ClientGalleryEntryResult(bool Granted, string? Token = null, DateTimeOffset? ExpiresAt = null, IReadOnlyList<string>? Requires = null);

    // ---- Delivery: what a visitor is told

    /// <param name="Email">Null until they give one</param>
    /// <param name="Contact">True only when they have proven an address that is on the contact list now</param>
    public sealed record ClientGalleryVisitorModel(string? Email, string? Name, bool Contact);

    /// <summary>
    /// What this visitor can download, for the page to draw its buttons from
    /// </summary>
    /// <param name="Photo">The sizes on offer for one photo; empty when single photos are off</param>
    /// <param name="Gallery">The sizes on offer for a ZIP; empty when ZIPs are off, and while a limit is set</param>
    /// <param name="SetsOff">Sets that can't be downloaded</param>
    /// <param name="Needs">What is still to do before a download can work, in order, from "contact", "email", "pin"</param>
    /// <param name="Limit">Photos each person may download, or null for no limit</param>
    /// <param name="Used">Null until an email address is known</param>
    public sealed record ClientGalleryMyDownloadsModel(IReadOnlyList<string> Photo, IReadOnlyList<string> Gallery, IReadOnlyList<Guid> SetsOff,
        IReadOnlyList<string> Needs, int? Limit, int? Used, int? Left);

    public sealed record ClientGalleryMeModel(ClientGalleryVisitorModel Visitor, ClientGalleryMyDownloadsModel Downloads);

    /// <summary>
    /// The answer to a page load asking who the visitor is and what they may download
    /// </summary>
    /// <param name="Me">Null when a gate remains</param>
    /// <param name="Requires">The gates still to pass; the host answers 401 with these. Null when there are none.</param>
    /// <param name="Token">A new token for the host to set as the gallery's cookie, when the visitor had none</param>
    public sealed record ClientGalleryMeResult(ClientGalleryMeModel? Me, IReadOnlyList<string>? Requires = null, string? Token = null, DateTimeOffset? ExpiresAt = null);

    /// <summary>
    /// The answer to a visitor giving their email address
    /// </summary>
    /// <param name="Visitor">Null when the access code is still to pass; the host answers 401 with <paramref name="Requires"/></param>
    /// <param name="Requires">The gates still to pass: none once an address is given, or ["code"]</param>
    /// <param name="Token">The visitor's token, for the host to set as the gallery's cookie</param>
    public sealed record ClientGalleryRegisterResult(ClientGalleryVisitorModel? Visitor, IReadOnlyList<string> Requires, string? Token = null, DateTimeOffset? ExpiresAt = null);

    /// <summary>
    /// The answer to a visitor asking for a code to prove they are a contact. <paramref name="Sent"/> is true
    /// whether or not the address is on the list, so asking tells nobody who is.
    /// </summary>
    /// <param name="Reason">"wait" (asked under a minute ago) or "mail" (today's emails are used up); the host answers 429 with it</param>
    /// <param name="RetryAt">When it is worth asking again, for a Retry-After header</param>
    /// <param name="Requires">The gates still to pass; the host answers 401 with these. Null when there are none.</param>
    public sealed record ClientGalleryContactCodeResult(bool Sent, string? Reason = null, DateTimeOffset? RetryAt = null, IReadOnlyList<string>? Requires = null);

    /// <param name="Verified">False when the code was wrong, had expired or was never sent (one answer for all three); the host answers 403</param>
    /// <param name="Token">The visitor's token, now with the email and contact proofs, for the host to set as the gallery's cookie</param>
    public sealed record ClientGalleryContactVerifyResult(bool Verified, ClientGalleryVisitorModel? Visitor = null, string? Token = null,
        DateTimeOffset? ExpiresAt = null, IReadOnlyList<string>? Requires = null);

    /// <param name="Granted">False when the PIN was wrong; the host answers 403</param>
    /// <param name="Token">The visitor's token, now with the PIN proof, for the host to set as the gallery's cookie</param>
    public sealed record ClientGalleryPinResult(bool Granted, string? Token = null, DateTimeOffset? ExpiresAt = null, IReadOnlyList<string>? Requires = null);

    /// <param name="Url">A read-only link to that one file, which answers as an attachment. The page navigates to it.</param>
    /// <param name="Left">Downloads left after this one; null when the gallery has no limit</param>
    public sealed record ClientGalleryDownloadLinkModel(string Url, string FileName, DateTimeOffset ExpiresAt, int? Left);

    /// <summary>
    /// The answer to a visitor asking to download one photo
    /// </summary>
    /// <param name="Link">Null when refused</param>
    /// <param name="Reason">One of "off", "set-off", "contact", "email", "pin", "limit"; the host answers 403 with it</param>
    /// <param name="Requires">The gates still to pass; the host answers 401 with these. Null when there are none.</param>
    public sealed record ClientGalleryDownloadResult(ClientGalleryDownloadLinkModel? Link, string? Reason = null, IReadOnlyList<string>? Requires = null);

    // ---- Delivery: what the photographer sees

    /// <summary>
    /// A gallery's download settings as the admin app reads and saves them: the stored group, with the PIN
    /// (kept in its own column) and the sets that are switched off (kept on the sets)
    /// </summary>
    /// <param name="Pin">4 to 8 digits; needed when <paramref name="RequirePin"/> is on. Null with it off clears the PIN.</param>
    /// <param name="Limit">Photos each person may download one at a time, 1 to 10000, or null for no limit</param>
    /// <param name="SetsOff">Sets of this gallery that can't be downloaded. Null when saving leaves the sets as they are.</param>
    public sealed record ClientGalleryDownloadsModel(bool Enabled, ClientGalleryDownloadKind Photo, ClientGalleryDownloadKind Gallery, bool RequirePin,
        string? Pin, bool ContactsOnly, int? Limit, IReadOnlyList<Guid>? SetsOff);

    /// <param name="InvitedAt">When the newest invitation to them was sent</param>
    /// <param name="VerifiedAt">When a visitor last proved this address with an emailed code</param>
    /// <param name="LastSeenAt">When the visitor with this address was last seen</param>
    public sealed record ClientGalleryContactModel(Guid Id, string Name, string Email, string? Phone, string Role, DateTimeOffset? InvitedAt,
        DateTimeOffset? VerifiedAt, DateTimeOffset? LastSeenAt);

    public sealed record ClientGalleryContactsModel(IReadOnlyList<ClientGalleryContactModel> Contacts);

    /// <param name="Contact">Has proven an address that is on the contact list now</param>
    /// <param name="Downloaded">Distinct photos downloaded one at a time</param>
    /// <param name="Limit">The gallery's limit, or null when it has none</param>
    /// <param name="Gifted">Extra downloads this address has been given</param>
    /// <param name="Left">Null when the gallery has no limit</param>
    public sealed record ClientGalleryVisitorItemModel(Guid Id, string Email, string? Name, bool Contact, DateTimeOffset? RegisteredAt,
        DateTimeOffset FirstSeenAt, DateTimeOffset LastSeenAt, int Downloaded, int? Limit, int Gifted, int? Left);

    public sealed record ClientGalleryVisitorsModel(IReadOnlyList<ClientGalleryVisitorItemModel> Visitors);

    /// <summary>
    /// A file for the host to write out as it is, as an attachment
    /// </summary>
    /// <param name="Content">The file's bytes, starting with a byte-order mark so a spreadsheet reads it as UTF-8</param>
    public sealed record ClientGalleryFileModel(string FileName, string ContentType, byte[] Content);

    /// <param name="Note">The photographer's own note</param>
    /// <param name="Left">What that address has left now; only on the answer to giving, and null when the gallery has no limit</param>
    public sealed record ClientGalleryGrantModel(Guid Id, string Email, int Count, string Source, string? Note, DateTimeOffset CreatedAt, int? Left = null);

    public sealed record ClientGalleryGrantsModel(IReadOnlyList<ClientGalleryGrantModel> Grants);

    /// <param name="Id">A long number, sent as text so a browser doesn't round it</param>
    public sealed record ClientGalleryDownloadItemModel(string Id, DateTimeOffset At, string? Email, string Kind, string Size, string? FileName, int Photos, long Bytes);

    /// <param name="Next">The cursor for the next page (pass it as "before"), or null when this is the last</param>
    public sealed record ClientGalleryDownloadsPageModel(IReadOnlyList<ClientGalleryDownloadItemModel> Downloads, string? Next);

    /// <param name="Detail">The small object written with the event, or null</param>
    public sealed record ClientGalleryActivityItemModel(string Id, DateTimeOffset At, string Kind, string? Email, JsonElement? Detail);

    public sealed record ClientGalleryActivityPageModel(IReadOnlyList<ClientGalleryActivityItemModel> Items, string? Next);

    /// <param name="Downloads">Photos downloaded that day, in ZIPs and one at a time</param>
    public sealed record ClientGalleryStatsDayModel(DateOnly Day, int Views, int Visitors, int Downloads);

    /// <param name="Registered">People who gave their email address in the range</param>
    public sealed record ClientGalleryStatsTotalsModel(int Views, int Visitors, int Downloads, int Registered);

    /// <param name="Days">Every UTC day in the range, oldest first, zeros included</param>
    public sealed record ClientGalleryStatsModel(IReadOnlyList<ClientGalleryStatsDayModel> Days, ClientGalleryStatsTotalsModel Totals);

    // ---- Delivery: email

    /// <param name="IsDefault">True while the site has no wording of its own for this kind</param>
    /// <param name="Button">The words on the email's button, which are fixed; null when it has none</param>
    public sealed record ClientGalleryMailTemplateModel(string Kind, string Subject, string Message, bool IsDefault, string DefaultSubject, string DefaultMessage,
        string? Button);

    /// <param name="Tags">Every tag, with the kinds of email that may use it</param>
    /// <param name="Templates">One per kind, in the order the admin app shows them</param>
    public sealed record ClientGalleryMailTemplatesModel(IReadOnlyList<Features.ClientGalleries.ClientGalleryEmailTag> Tags,
        IReadOnlyList<ClientGalleryMailTemplateModel> Templates);

    public sealed record ClientGalleryMailButtonModel(string Label, string Url);

    /// <summary>
    /// An email as it would arrive, in parts: the admin app draws the layout from these itself, as text
    /// </summary>
    /// <param name="Text">The message with its tags filled; blank lines part its paragraphs</param>
    /// <param name="Accent">"#rrggbb", for the button</param>
    /// <param name="Logo">The address of the site's logo, or null when the email writes the site's name</param>
    /// <param name="Cover">The address of the cover image, or null when the email has none</param>
    /// <param name="CoverColor">The color shown behind the cover, "#rrggbb", or null</param>
    public sealed record ClientGalleryMailPreviewModel(string Subject, string Text, ClientGalleryMailButtonModel? Button, string SiteName, string Accent,
        string? Logo, string? Cover, string? CoverColor = null);

    /// <param name="Status">"sent", "refused", "failed" or "scheduled"</param>
    public sealed record ClientGalleryInvitationModel(Guid Id, Guid ContactId, string To, string Status);

    /// <summary>
    /// The answer to sending invitations
    /// </summary>
    /// <param name="Emails">One per person, each with what became of it; null when nothing was sent</param>
    /// <param name="LeftToday">What the site may still send today, after these</param>
    /// <param name="LeftForInvitations">
    /// Set only when there were more people than today's share has room for, so nothing was sent: how many
    /// invitations could still go today. The host answers 429 with it, and Retry-After from <paramref name="RetryAt"/>.
    /// </param>
    /// <param name="RetryAt">The next UTC midnight, when the share starts again</param>
    public sealed record ClientGalleryInvitationsResult(IReadOnlyList<ClientGalleryInvitationModel>? Emails, int LeftToday, int? LeftForInvitations = null,
        DateTimeOffset? RetryAt = null);

    public sealed record ClientGalleryEmailItemModel(Guid Id, string Kind, string To, string? ToName, string Subject, string Status, DateTimeOffset? DueAt,
        DateTimeOffset? SentAt, string? Error);

    /// <param name="Next">The cursor for the next page (pass it as "before"), or null when this is the last</param>
    public sealed record ClientGalleryEmailsPageModel(IReadOnlyList<ClientGalleryEmailItemModel> Emails, string? Next);

    // ---- Delivery: ZIPs

    /// <param name="Status">"building", "ready" or "failed"</param>
    /// <param name="Bytes">Of the parts written so far</param>
    /// <param name="EmailTo">The visitor's own address, where the link will also be sent; only on the answer to asking for the ZIP</param>
    /// <param name="ExpiresAt">When the ZIP is deleted</param>
    public sealed record ClientGalleryArchiveModel(Guid ArchiveId, string Status, int Parts, int PartsDone, int Photos, long Bytes,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? EmailTo, DateTimeOffset ExpiresAt);

    /// <summary>
    /// The answer to a visitor asking for a ZIP, or how one is coming along
    /// </summary>
    /// <param name="Archive">Null when refused. The host answers 200 when its status is "ready", else 202 (asking) or 200 (reading)</param>
    /// <param name="Reason">
    /// "busy" (the gallery has as many ZIPs being made as it may; the host answers 429 with it), or one of "off",
    /// "set-off", "contact", "email", "pin", "limit" (the host answers 403 with it)
    /// </param>
    /// <param name="Requires">The gates still to pass; the host answers 401 with these. Null when there are none.</param>
    /// <param name="RetryAt">With "busy": when it is worth asking again, for a Retry-After header</param>
    public sealed record ClientGalleryArchiveResult(ClientGalleryArchiveModel? Archive, string? Reason = null, IReadOnlyList<string>? Requires = null,
        DateTimeOffset? RetryAt = null);

    /// <param name="N">From 1</param>
    /// <param name="Url">A read-only link to that one part, which answers as an attachment. A plain link the visitor presses.</param>
    public sealed record ClientGalleryArchivePartModel(int N, string Url, string FileName, long Bytes);

    /// <param name="ExpiresAt">When the links stop working</param>
    public sealed record ClientGalleryArchiveLinksModel(IReadOnlyList<ClientGalleryArchivePartModel> Parts, DateTimeOffset ExpiresAt);

    /// <summary>
    /// The answer to a visitor asking for a finished ZIP's links
    /// </summary>
    /// <param name="Links">Null when refused or not ready</param>
    /// <param name="Reason">One of "off", "set-off", "contact", "email", "pin", "limit"; the host answers 403 with it</param>
    /// <param name="Status">"building" or "failed" when the ZIP is not ready; the host answers 409 with it</param>
    /// <param name="Requires">The gates still to pass; the host answers 401 with these. Null when there are none.</param>
    public sealed record ClientGalleryArchiveLinksResult(ClientGalleryArchiveLinksModel? Links, string? Reason = null, string? Status = null,
        IReadOnlyList<string>? Requires = null);

    public sealed class ClientGalleryMediaEntryConverter : JsonConverter<ClientGalleryMediaEntry>
    {
        public override ClientGalleryMediaEntry Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var values = document.RootElement;
            if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() != 7)
            {
                throw new JsonException("A gallery photo is an array of seven values.");
            }
            return new ClientGalleryMediaEntry(values[0].GetGuid(), values[1].GetInt32(), values[2].GetInt32(), values[3].GetInt32(),
                values[4].GetString(), values[5].GetInt32(), values[6].GetString() ?? string.Empty);
        }

        public override void Write(Utf8JsonWriter writer, ClientGalleryMediaEntry value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            writer.WriteStringValue(value.Id);
            writer.WriteNumberValue(value.Set);
            writer.WriteNumberValue(value.Width);
            writer.WriteNumberValue(value.Height);
            writer.WriteStringValue(value.Color);
            writer.WriteNumberValue(value.Version);
            writer.WriteStringValue(value.FileName);
            writer.WriteEndArray();
        }
    }
}
