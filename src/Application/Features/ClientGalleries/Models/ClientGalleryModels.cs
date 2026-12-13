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
    /// <param name="Sharing">The page offers "Share gallery". Written only when true: a head without it means no button.</param>
    public sealed record ClientGalleryHeadModel(string Tenant, string Slug, Guid GalleryId, int Version, string Status, string Title,
        DateOnly? EventDate, DateTime? ExpiresAt, string Language, bool RequiresCode, ClientGalleryCoverModel? Cover, ClientGalleryHeadDesignModel Design,
        bool RequiresEmail = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Sharing = false);

    /// <summary>
    /// A gallery's look as its head carries it. The first four keys are always written. The three added
    /// later are written only when they are not the default, so the head of a gallery nobody has restyled
    /// is the same bytes it was before they existed; a head without one means "regular", "regular", "bar".
    /// </summary>
    public sealed record ClientGalleryHeadDesignModel(string Cover, string Palette, string Font, string Grid,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Size = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Spacing = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Nav = null)
    {
        public static ClientGalleryHeadDesignModel From(ClientGalleryDesign design) => new(design.Cover, design.Palette, design.Font, design.Grid,
            design.Size is null or Domain.Constants.ClientGalleryDesigns.Size ? null : design.Size,
            design.Spacing is null or Domain.Constants.ClientGalleryDesigns.Spacing ? null : design.Spacing,
            design.Nav is null or Domain.Constants.ClientGalleryDesigns.Nav ? null : design.Nav);

        /// <summary>The look with every key filled in</summary>
        public ClientGalleryDesign ToDesign() => new(Cover, Palette, Font, Grid, Size ?? Domain.Constants.ClientGalleryDesigns.Size,
            Spacing ?? Domain.Constants.ClientGalleryDesigns.Spacing, Nav ?? Domain.Constants.ClientGalleryDesigns.Nav);
    }

    /// <param name="Starred">The site's own mark, shared by everyone who manages its galleries</param>
    /// <param name="FolderId">The folder the gallery is in, or null for none</param>
    public sealed record ClientGalleryListItemModel(Guid Id, string Title, string Slug, string Status, DateOnly? EventDate, DateTimeOffset? ExpiresAt,
        ClientGalleryCoverModel? Cover, int Photos, long StoredBytes, DateTimeOffset CreatedAt, bool Starred = false, Guid? FolderId = null);

    // ---- Bulk

    /// <param name="Changed">How many galleries the action changed; after a bulk that stopped part way, how many it did</param>
    public sealed record ClientGalleryBulkResultModel(int Changed);

    public sealed record ClientGalleryBulkCreatedItemModel(Guid Id, string Title, string Slug);

    public sealed record ClientGalleryBulkCreatedModel(IReadOnlyList<ClientGalleryBulkCreatedItemModel> Galleries);

    // ---- Folders

    /// <summary>A folder as the admin app shows it</summary>
    /// <param name="Shared">The folder's page answers at its link</param>
    /// <param name="Link">The page's address while it is shared and the site has an address; otherwise null</param>
    /// <param name="Galleries">How many galleries are in it, whatever their state</param>
    public sealed record ClientGalleryFolderModel(Guid Id, string Name, bool Shared, string? Link, int Galleries);

    public sealed record ClientGalleryFoldersModel(IReadOnlyList<ClientGalleryFolderModel> Folders);

    /// <summary>
    /// One gallery on a folder's shared page: what its own link shows before its code, and nothing more
    /// </summary>
    /// <param name="ExpiresAt">UTC, or null for never. The edge drops a gallery from the page once this has passed.</param>
    /// <param name="Cover">The gallery head's cover, or null</param>
    public sealed record ClientGalleryFolderEntryModel(string Slug, string Title, DateOnly? EventDate, DateTime? ExpiresAt, ClientGalleryCoverModel? Cover);

    /// <summary>
    /// What the edge draws a shared folder's page from. Kept in the edge store under
    /// "gallery-folder:{tenant}:{slug}" and answered by the public folder route, so the Worker reads one shape.
    /// It lists only published galleries that had not closed when it was written, newest event first, and
    /// holds no code, no PIN and no gallery id.
    /// </summary>
    /// <param name="Version">The folder's version, raised every time the document is written</param>
    public sealed record ClientGalleryFolderDocumentModel(string Tenant, string Slug, Guid FolderId, int Version, string Name,
        IReadOnlyList<ClientGalleryFolderEntryModel> Galleries);

    /// <summary>The answer to starring a gallery or taking its star off</summary>
    public sealed record ClientGalleryStarModel(bool Starred);

    /// <param name="Photos">Photos in the set, whatever state they are in</param>
    /// <param name="FavoriteLimit">The most photos of this set one favorites list may hold; null for no limit of the set's own</param>
    public sealed record ClientGallerySetModel(Guid Id, string Name, string? Description, int SortOrder, string Visibility, bool CanDownload, int Photos,
        int? FavoriteLimit = null);

    /// <param name="UsedBytes">Measured bytes of every gallery, plus what is still being uploaded</param>
    /// <param name="LimitBytes">The most the site's galleries may hold, or null when there is no limit</param>
    public sealed record ClientGalleryStorageModel(long UsedBytes, long? LimitBytes, int Galleries);

    /// <param name="AccessCode">What a visitor types to get in, shown so it can be copied; null when the link alone is enough</param>
    /// <param name="PublicUrl">Where the gallery is on the site, or null while the site has no address</param>
    /// <param name="Storage">The whole site's use of its client-gallery allowance</param>
    /// <param name="Starred">The site's own mark, shared by everyone who manages its galleries</param>
    /// <param name="Reminder">The email to the contacts before the gallery closes</param>
    /// <param name="Replaced">
    /// Only in the answer to copying settings onto the gallery: what the source named that is no longer offered,
    /// and so took the standard choice, as "design.font". Left out of every other answer.
    /// </param>
    /// <param name="FolderId">The folder the gallery is in, or null for none</param>
    /// <param name="Watermark">Whether visitors see the site's watermark on this gallery's photos, and how far its drawing has got</param>
    public sealed record ClientGalleryDetailModel(Guid Id, string Title, string Slug, string Status, DateOnly? EventDate, DateTimeOffset? ExpiresAt,
        string? AccessCode, string Language, Guid? CoverMediaId, double CoverFocusX, double CoverFocusY, ClientGalleryCoverModel? Cover,
        ClientGalleryDesign Design, IReadOnlyList<ClientGallerySetModel> Sets, string? PublicUrl, int Photos, long StoredBytes,
        ClientGalleryStorageModel Storage, DateTimeOffset CreatedAt, DateTimeOffset? PublishedAt,
        ClientGalleryDownloadsModel Downloads, ClientGalleryPrivacy Privacy, ClientGalleryFavorites Favorites,
        bool Starred = false, ClientGalleryReminder? Reminder = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? Replaced = null,
        Guid? FolderId = null, ClientGalleryWatermarkStateModel? Watermark = null);

    /// <summary>A gallery's watermark as the admin app shows it</summary>
    /// <param name="State">One of <see cref="ClientGalleryWatermarkStates"/></param>
    /// <param name="Done">Its ready photos that have the watermark it should show</param>
    /// <param name="Total">All its ready photos</param>
    public sealed record ClientGalleryWatermarkStateModel(string State, int Done, int Total);

    public static class ClientGalleryWatermarkStates
    {
        /// <summary>"Show my watermark" is off</summary>
        public const string Off = "off";

        /// <summary>On, but the site has no watermark</summary>
        public const string Waiting = "waiting";

        /// <summary>The first watermarked set is being drawn; visitors see the photos clean meanwhile</summary>
        public const string Adding = "adding";

        /// <summary>A newer watermark is being drawn; visitors see the previous one meanwhile</summary>
        public const string Updating = "updating";

        public const string On = "on";

        /// <summary>Archived or expired, and not up to date: drawn again when it is reopened</summary>
        public const string Paused = "paused";
    }

    /// <summary>The Watermark page: the site's watermark, and every gallery with "Show my watermark" on</summary>
    /// <param name="Watermark">The current version, "none" included once one has been made; null when none ever was</param>
    public sealed record ClientGalleryWatermarkPageModel(ClientGalleryWatermarkModel? Watermark, IReadOnlyList<ClientGalleryWatermarkGalleryModel> Galleries);

    /// <param name="Size">The mark's longer side as a share of the photo's shorter side, 5 to 80</param>
    /// <param name="Opacity">10 to 100</param>
    /// <param name="Image">Of the stored image; null for "none"</param>
    /// <param name="Problem">Set when a job could not read the image</param>
    public sealed record ClientGalleryWatermarkModel(int Version, string Kind, string? Text, string? TextColor, string Position, int Size, int Opacity,
        ClientGalleryWatermarkImageModel? Image, string? Problem);

    /// <param name="Opaque">No pixel is transparent, so the mark is drawn as a box</param>
    public sealed record ClientGalleryWatermarkImageModel(int Width, int Height, bool Opaque);

    public sealed record ClientGalleryWatermarkGalleryModel(Guid Id, string Title, string Status, string State, int Done, int Total);

    /// <summary>
    /// A preset as it can be used today: values no longer offered already replaced with the standard choice
    /// </summary>
    /// <param name="Downloads">Without a PIN and without per-set switches: each gallery has its own</param>
    /// <param name="ExpiryDays">A new gallery closes this many days after it is made, or never when null</param>
    /// <param name="AccessCode">A new gallery is given an access code of its own</param>
    /// <param name="SetNames">The sets a new gallery starts with, in order</param>
    /// <param name="NeedsUpdating">It names something no longer offered, which is used as the standard choice</param>
    public sealed record ClientGalleryPresetModel(Guid Id, string Name, bool IsDefault, ClientGalleryDesign Design, ClientGalleryPrivacy Privacy,
        ClientGalleryDownloads Downloads, ClientGalleryFavorites Favorites, ClientGalleryReminder Reminder, string Language, int? ExpiryDays,
        bool AccessCode, IReadOnlyList<string> SetNames, bool NeedsUpdating);

    /// <param name="Max">The most presets the site may keep</param>
    public sealed record ClientGalleryPresetsModel(IReadOnlyList<ClientGalleryPresetModel> Presets, int Max);

    /// <param name="Size">The file's measured size, or what the browser said while it is still arriving</param>
    /// <param name="Status">"uploading", "processing", "ready" or "failed"</param>
    /// <param name="Visibility">
    /// Who the photo itself is shown to: "everyone", "contacts" or "hidden". Its set has a visibility of its
    /// own, and a visitor is listed the photo only when both say yes.
    /// </param>
    /// <param name="Replacing">The new file on its way to take this photo's place, or null when there is none</param>
    /// <param name="Copying">A copy of a photo of this site on its way into this gallery (its status is "processing", or "failed"); left out otherwise</param>
    /// <param name="Moving">The title of the gallery this photo is being moved to, until it leaves; left out otherwise</param>
    public sealed record ClientGalleryMediaItemModel(Guid Id, Guid SetId, string FileName, long Size, int? Width, int? Height, string? Color,
        int Version, string Status, string? Error, DateTimeOffset? CapturedAt, string Visibility = Domain.Constants.ClientGalleryMediaVisibilities.Everyone,
        ClientGalleryReplacingModel? Replacing = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Copying = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Moving = null);

    /// <param name="Moved">How many photos changed set</param>
    public sealed record ClientGalleryMovedModel(int Moved);

    /// <param name="Queued">How many copies were started</param>
    public sealed record ClientGalleryCopyQueuedModel(int Queued);

    /// <summary>A replacement on its way, as the photo it replaces shows it</summary>
    /// <param name="Status">"uploading", "processing" or "failed"</param>
    /// <param name="FileName">The new file's name, which the photo takes when the replacement is done</param>
    /// <param name="Error">Why the new file couldn't be used, when it failed</param>
    public sealed record ClientGalleryReplacingModel(string Status, string FileName, string? Error);

    /// <param name="Replaces">The photo it replaces</param>
    /// <param name="UploadUrl">Where the browser writes the file, then reports it finished as for any upload</param>
    public sealed record ClientGalleryReplaceUploadModel(Guid MediaId, Guid Replaces, string UploadUrl);

    public sealed record ClientGalleryReplaceUploadsModel(IReadOnlyList<ClientGalleryReplaceUploadModel> Uploads);

    /// <param name="Cancelled">How many replacements on their way were dropped</param>
    public sealed record ClientGalleryReplaceCancelModel(int Cancelled);

    /// <summary>
    /// The answer to changing who some photos are shown to
    /// </summary>
    /// <param name="Changed">How many photos now have a different visibility</param>
    /// <param name="CoverAffected">
    /// The gallery's cover is one of the photos sent and is not shown to everyone. The cover itself stays:
    /// it is a copy, shown before the access code. The admin app warns and offers another.
    /// </param>
    public sealed record ClientGalleryMediaVisibilityResult(int Changed, bool CoverAffected);

    /// <summary>
    /// A link that shows a gallery's page inside the admin app, whatever its status
    /// </summary>
    /// <param name="Token">Goes in the page's address as "gallery-preview"; names this gallery of this site and nothing else</param>
    public sealed record ClientGalleryPreviewLinkModel(string Token, DateTimeOffset ExpiresAt)
    {
        // The token is a key, however short-lived: it never prints
        public override string ToString() => nameof(ClientGalleryPreviewLinkModel);
    }

    /// <summary>What the Worker draws a preview from</summary>
    public sealed record ClientGalleryPreviewModel(ClientGalleryHeadModel Head);

    /// <summary>
    /// A gallery's photos for the admin app. A photo's address is "{Base}/{id}/v{version}/{w}.webp?{Sign}",
    /// where w is each of <see cref="Widths"/> or the photo's own width when it is narrower.
    /// </summary>
    public sealed record ClientGalleryAdminMediaModel(string Base, string Sign, IReadOnlyList<int> Widths, IReadOnlyList<ClientGalleryMediaItemModel> Media);

    public sealed record ClientGalleryUploadModel(Guid MediaId, string UploadUrl);

    /// <param name="Uploads">One per file asked for, in the same order</param>
    public sealed record ClientGalleryUploadsModel(IReadOnlyList<ClientGalleryUploadModel> Uploads);

    /// <param name="Private">
    /// Only contacts are listed this set. Written, as "private": true, only then, and only ever to a contact:
    /// a guest is not listed such a set at all, so a guest's answer never has the key.
    /// </param>
    /// <param name="Limit">The most photos of this set a favorites list may hold. Left out when the set has no limit, so a gallery without one answers as it did.</param>
    public sealed record ClientGalleryPublicSetModel(Guid Id, string Name, string? Description,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Private = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Limit = null);

    /// <summary>
    /// One photo in a visitor's list. Written as an array, not an object, to keep a 2,000-photo list small:
    /// [id, index of its set in sets, width, height, color, version, file name]. A photo only contacts are
    /// listed (its own choice, or its set's) has an eighth value, 1, and is only ever sent to a contact.
    /// </summary>
    [JsonConverter(typeof(ClientGalleryMediaEntryConverter))]
    public sealed record ClientGalleryMediaEntry(Guid Id, int Set, int Width, int Height, string? Color, int Version, string FileName, bool Private = false);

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
    /// <param name="VaryByCookie">
    /// The answer depends on who asks, so the host adds "Vary: Cookie" beside "Cache-Control: private,
    /// no-cache", on the 200 and on the 304. True for every list and every 304; false for a preview.
    /// </param>
    /// <param name="Preview">Answered for a preview link: the host sends "Cache-Control: no-store", no ETag and no cookie</param>
    public sealed record ClientGalleryMediaResult(ClientGalleryMediaListModel? List, string? ETag, IReadOnlyList<string>? Requires, bool NotModified = false,
        bool VaryByCookie = false, bool Preview = false);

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

    /// <summary>
    /// Whether this visitor can favorite and comment, for the page to decide whether to load that part at all.
    /// No lists, no ids and no count: the page asks for those only when there can be any.
    /// </summary>
    /// <param name="Needs">What is still to do before either can work, in order, from "contact", "email"; empty when both are off</param>
    public sealed record ClientGalleryMyProofingModel(bool Favorites, bool Comments, IReadOnlyList<string> Needs);

    /// <param name="SignIn">
    /// The page offers "Client sign-in": the gallery has at least one contact, and this caller has not proven
    /// they are one now. It says nothing of whether anything is private.
    /// </param>
    public sealed record ClientGalleryMeModel(ClientGalleryVisitorModel Visitor, ClientGalleryMyDownloadsModel Downloads, ClientGalleryMyProofingModel Proofing,
        bool SignIn = false);

    /// <summary>
    /// The answer to a page load asking who the visitor is and what they may download
    /// </summary>
    /// <param name="Me">Null when a gate remains</param>
    /// <param name="Requires">The gates still to pass; the host answers 401 with these. Null when there are none.</param>
    /// <param name="Token">A new token for the host to set as the gallery's cookie, when the visitor had none</param>
    /// <param name="Preview">Answered for a preview link: the host sends "Cache-Control: no-store" and sets no cookie</param>
    public sealed record ClientGalleryMeResult(ClientGalleryMeModel? Me, IReadOnlyList<string>? Requires = null, string? Token = null, DateTimeOffset? ExpiresAt = null,
        bool Preview = false);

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
    /// <param name="Watermark">Web-size downloads carry the watermark while the gallery shows it. Null when saving leaves it as it is.</param>
    public sealed record ClientGalleryDownloadsModel(bool Enabled, ClientGalleryDownloadKind Photo, ClientGalleryDownloadKind Gallery, bool RequirePin,
        string? Pin, bool ContactsOnly, int? Limit, IReadOnlyList<Guid>? SetsOff,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Watermark = null);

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

    /// <summary>One event in the feed across the site's galleries, naming its gallery</summary>
    public sealed record ClientGallerySiteActivityItemModel(string Id, DateTimeOffset At, string Kind, string? Email, JsonElement? Detail,
        Guid GalleryId, string GalleryTitle);

    /// <param name="PhotoId">The new portfolio photo, when copied</param>
    /// <param name="Status">"copied", "skipped" or "failed"</param>
    /// <param name="Reason">Why it was skipped or failed, in the photographer's words; null when copied</param>
    public sealed record ClientGalleryPortfolioCopyItemModel(Guid MediaId, Guid? PhotoId, string Status, string? Reason);

    /// <param name="Photos">One for each photo named, in the order named</param>
    public sealed record ClientGalleryPortfolioCopyModel(IReadOnlyList<ClientGalleryPortfolioCopyItemModel> Photos);

    public sealed record ClientGallerySiteActivityPageModel(IReadOnlyList<ClientGallerySiteActivityItemModel> Items, string? Next);

    /// <param name="Downloads">Photos downloaded that day, in ZIPs and one at a time</param>
    public sealed record ClientGalleryStatsDayModel(DateOnly Day, int Views, int Visitors, int Downloads);

    /// <param name="Registered">People who gave their email address in the range</param>
    public sealed record ClientGalleryStatsTotalsModel(int Views, int Visitors, int Downloads, int Registered);

    /// <param name="Days">Every UTC day in the range, oldest first, zeros included</param>
    public sealed record ClientGalleryStatsModel(IReadOnlyList<ClientGalleryStatsDayModel> Days, ClientGalleryStatsTotalsModel Totals);

    // ---- Delivery: email

    /// <param name="IsDefault">True while the site has no wording of its own for this kind</param>
    /// <param name="Button">The words on the email's button, which are fixed; null when it has none</param>
    /// <param name="Message">The wording as a document (the "email" kind of formatted words)</param>
    /// <param name="DefaultMessage">The standard wording, as a document</param>
    public sealed record ClientGalleryMailTemplateModel(string Kind, string Subject, System.Text.Json.JsonElement? Message, bool IsDefault, string DefaultSubject,
        System.Text.Json.JsonElement? DefaultMessage,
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

    // ---- Proofing: what a visitor is told
    //
    // Every answer below is read the same way by the host. Requires set: 401 with it. Reason "wait": 429 with
    // it and Retry-After from RetryAt. Reason "replied": 409 with it. Any other Reason: 403 with it (and
    // "max" when Max is set). Otherwise 200. An unknown gallery, list, photo or comment is a
    // NotFoundException and a closed gallery a GoneException, as on every other public request.

    /// <summary>
    /// One list of favorites as its visitor sees it
    /// </summary>
    /// <param name="Version">Goes up when a photo is added or removed</param>
    /// <param name="Locked">Sent, in a gallery where a sent list can no longer be changed</param>
    /// <param name="Count">Photos in the list that this visitor is listed now</param>
    /// <param name="Photos">Those photos' ids, oldest favorite first. Only on the answer to reading the lists.</param>
    /// <param name="Notes">The note of each photo that has one, by photo id. Only on the answer to reading the lists.</param>
    public sealed record ClientGalleryFavoriteListModel(Guid Id, string Name, bool IsDefault, int Version, DateTimeOffset? SubmittedAt, bool Locked, int Count,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<Guid>? Photos = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyDictionary<Guid, string>? Notes = null);

    /// <param name="Lists">The visitor's lists in the order they were made</param>
    /// <param name="MaxPerList">The most photos one list may hold: the gallery's own maximum, or the host's</param>
    /// <param name="MaxLists">The most lists this visitor may have</param>
    /// <param name="Included">How many photos the session includes, when the gallery counts against one</param>
    /// <param name="ExtrasAllowed">A list may hold more than <paramref name="Included"/></param>
    /// <param name="ChooseBy">The day the photographer asks for choices by</param>
    public sealed record ClientGalleryFavoritesModel(IReadOnlyList<ClientGalleryFavoriteListModel> Lists, int MaxPerList, int MaxLists, bool Notes, bool LockOnSubmit,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Included = null,
        bool ExtrasAllowed = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] DateOnly? ChooseBy = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ExtraPriceCents = null);

    /// <summary>
    /// The answer to a visitor reading their lists
    /// </summary>
    /// <param name="Favorites">Null when refused; the host writes it as the body</param>
    /// <param name="Reason">One of "off", "contact", "email"; the host answers 403 with it</param>
    /// <param name="Requires">The gates still to pass; the host answers 401 with these. Null when there are none.</param>
    public sealed record ClientGalleryFavoritesResult(ClientGalleryFavoritesModel? Favorites, string? Reason = null, IReadOnlyList<string>? Requires = null);

    /// <summary>
    /// The answer to a visitor adding photos to a list or taking them out
    /// </summary>
    /// <param name="List">
    /// The list as it is now, without its photos. Null when refused, and when photos were only taken out
    /// and the visitor has no list to take them from (nothing was changed, and that is not an error).
    /// </param>
    /// <param name="Skipped">Ids that were not added because they are not photos this visitor is listed; null when refused</param>
    /// <param name="Reason">One of "off", "contact", "email", "locked", "full", "set", "lists"; the host answers 403 with it</param>
    /// <param name="Max">With "full": the most photos the list may hold. With "set": the most it may hold of that set.</param>
    /// <param name="Set">With "set": the set whose limit the list would pass</param>
    /// <param name="Requires">The gates still to pass; the host answers 401 with these. Null when there are none.</param>
    public sealed record ClientGalleryFavoriteChangeResult(ClientGalleryFavoriteListModel? List, IReadOnlyList<Guid>? Skipped = null, string? Reason = null,
        int? Max = null, IReadOnlyList<string>? Requires = null, Guid? Set = null);

    /// <summary>
    /// The answer to a visitor writing, changing or clearing the note on a favorite
    /// </summary>
    /// <param name="Saved">False when refused</param>
    /// <param name="Note">The note as kept, or null when it was cleared</param>
    /// <param name="Reason">One of "off", "contact", "email", "locked"; the host answers 403 with it</param>
    public sealed record ClientGalleryFavoriteNoteResult(bool Saved, string? Note = null, string? Reason = null, IReadOnlyList<string>? Requires = null);

    /// <summary>
    /// The answer to a visitor making, renaming or sending a list
    /// </summary>
    /// <param name="List">The list as it is now, without its photos; null when refused</param>
    /// <param name="Reason">One of "off", "contact", "email", "locked", "lists", "empty"; the host answers 403 with it</param>
    public sealed record ClientGalleryFavoriteListResult(ClientGalleryFavoriteListModel? List, string? Reason = null, IReadOnlyList<string>? Requires = null);

    /// <summary>
    /// The answer to a visitor deleting a list or one of their own comments
    /// </summary>
    /// <param name="Success">False when refused</param>
    /// <param name="Reason">
    /// "replied" (the comment has been answered; the host answers 409 with it), or one of "off", "contact",
    /// "email", "locked", "late" (the host answers 403 with it)
    /// </param>
    public sealed record ClientGalleryProofingDoneResult(bool Success, string? Reason = null, IReadOnlyList<string>? Requires = null);

    /// <summary>
    /// One comment as its visitor sees it. The photographer's name and address are never sent.
    /// </summary>
    /// <param name="ParentId">Null for the first comment of a thread; otherwise that comment's id</param>
    /// <param name="By">"you" or "site"</param>
    /// <param name="CanEdit">The visitor's own comment, still young enough to edit or delete</param>
    /// <param name="Resolved">The thread's, repeated on each of its comments</param>
    public sealed record ClientGalleryCommentModel(Guid Id, Guid MediaId, Guid? ParentId, string By, string Text, DateTimeOffset At, DateTimeOffset? EditedAt,
        bool CanEdit, bool Resolved);

    /// <summary>
    /// The answer to a visitor reading their comments
    /// </summary>
    /// <param name="Comments">Their own threads and the photographer's replies in them, oldest first; null when refused</param>
    /// <param name="Reason">One of "off", "contact", "email"; the host answers 403 with it</param>
    public sealed record ClientGalleryCommentsResult(IReadOnlyList<ClientGalleryCommentModel>? Comments, string? Reason = null, IReadOnlyList<string>? Requires = null);

    /// <summary>
    /// The answer to a visitor writing or editing a comment
    /// </summary>
    /// <param name="Comment">Null when refused</param>
    /// <param name="Reason">"wait" (the host answers 429 with it), or one of "off", "contact", "email", "late" (the host answers 403 with it)</param>
    /// <param name="RetryAt">With "wait": when it is worth trying again, for a Retry-After header</param>
    public sealed record ClientGalleryCommentResult(ClientGalleryCommentModel? Comment, string? Reason = null, DateTimeOffset? RetryAt = null,
        IReadOnlyList<string>? Requires = null);

    // ---- Proofing: what the photographer sees

    /// <summary>
    /// One photo's marks for the admin app's grid. Written as an array to keep a large gallery's answer
    /// small: [id, lists that hold the photo, open threads on it].
    /// </summary>
    [JsonConverter(typeof(ClientGalleryProofingMediaEntryConverter))]
    public sealed record ClientGalleryProofingMediaEntry(Guid Id, int Lists, int OpenThreads);

    /// <summary>
    /// How much there is to look at in a gallery, without loading any of it
    /// </summary>
    /// <param name="Lists">Lists of favorites, sent or not</param>
    /// <param name="Submitted">Of those, how many have been sent</param>
    /// <param name="People">Visitors who have a list</param>
    /// <param name="OpenComments">Threads not marked as done</param>
    /// <param name="Media">Only the photos that are in a list or have an open thread</param>
    public sealed record ClientGalleryProofingCountsModel(int Lists, int Submitted, int People, int OpenComments, IReadOnlyList<ClientGalleryProofingMediaEntry> Media);

    /// <param name="Contact">Has proven an address that is on the contact list now</param>
    public sealed record ClientGalleryListVisitorModel(Guid Id, string? Email, string? Name, bool Contact);

    /// <summary>
    /// One visitor's list of favorites as the photographer sees it
    /// </summary>
    /// <param name="Photos">Photos in the list that still exist, whether or not visitors can see them now</param>
    /// <param name="Notes">How many of them have a note</param>
    /// <param name="Message">What the visitor wrote when sending it</param>
    /// <param name="Locked">Sent, in a gallery where a sent list can no longer be changed by its visitor</param>
    /// <param name="UpdatedAt">When a photo was last added or removed, or the list renamed or sent</param>
    public sealed record ClientGalleryAdminListModel(Guid Id, string Name, ClientGalleryListVisitorModel Visitor, int Photos, int Notes,
        DateTimeOffset? SubmittedAt, string? Message, bool Locked, DateTimeOffset UpdatedAt);

    /// <param name="Lists">Sent lists first, newest first; then the rest by last change</param>
    public sealed record ClientGalleryAdminListsModel(IReadOnlyList<ClientGalleryAdminListModel> Lists);

    /// <param name="FileName">The photo's name as uploaded. The admin app builds its Lightroom and Capture One text from these.</param>
    /// <param name="Listed">False when visitors cannot see the photo now: it is hidden, or its set is not public</param>
    public sealed record ClientGalleryAdminListPhotoModel(Guid MediaId, string FileName, Guid SetId, string? SetName, string? Note, DateTimeOffset AddedAt, bool Listed,
        string Visibility = Domain.Constants.ClientGalleryMediaVisibilities.Everyone);

    /// <summary>
    /// One list with its photos, in the gallery's display order
    /// </summary>
    public sealed record ClientGalleryAdminListDetailModel(ClientGalleryAdminListModel List, IReadOnlyList<ClientGalleryAdminListPhotoModel> Photos);

    public sealed record ClientGalleryThreadVisitorModel(Guid Id, string? Email, string? Name);

    /// <param name="By">"visitor" or "owner"</param>
    public sealed record ClientGalleryThreadCommentModel(Guid Id, string By, string Text, DateTimeOffset At, DateTimeOffset? EditedAt);

    /// <summary>
    /// One visitor's conversation with the photographer about one photo
    /// </summary>
    /// <param name="Id">The id of its first comment: what a reply, "done" and delete name</param>
    /// <param name="Visitor">Who wrote it, with their name and address as they were when it was started</param>
    /// <param name="At">When it was started</param>
    /// <param name="Comments">Oldest first</param>
    public sealed record ClientGalleryCommentThreadModel(Guid Id, Guid MediaId, string? FileName, ClientGalleryThreadVisitorModel Visitor, bool Resolved,
        DateTimeOffset? ResolvedAt, DateTimeOffset At, IReadOnlyList<ClientGalleryThreadCommentModel> Comments);

    /// <param name="Threads">Newest thread first</param>
    /// <param name="Next">The cursor for the next page (pass it as "before"), or null when this is the last</param>
    public sealed record ClientGalleryCommentThreadsModel(IReadOnlyList<ClientGalleryCommentThreadModel> Threads, string? Next);

    /// <summary>
    /// The answer to making a set from a list of favorites
    /// </summary>
    /// <param name="Set">The new set, last in the gallery</param>
    /// <param name="Moved">How many photos moved into it, out of the sets they were in</param>
    public sealed record ClientGallerySetFromListModel(ClientGallerySetModel Set, int Moved);

    // ---- The day's summary to the photographer

    /// <summary>
    /// The site's switch for the daily summary of client-gallery activity, and what became of the last one
    /// </summary>
    /// <param name="Enabled">The site's own choice; on until it is switched off</param>
    /// <param name="To">Where it goes, or null when the site has no address to send it to: then none is sent</param>
    /// <param name="LastSentAt">When one was last sent</param>
    /// <param name="LastStatus">"sent", "refused" (the day's email limit was reached) or "failed", of the newest; null when none was ever tried</param>
    public sealed record ClientGalleryDigestSettingsModel(bool Enabled, string? To, DateTimeOffset? LastSentAt, string? LastStatus);

    public sealed class ClientGalleryProofingMediaEntryConverter : JsonConverter<ClientGalleryProofingMediaEntry>
    {
        public override ClientGalleryProofingMediaEntry Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var values = document.RootElement;
            if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() != 3)
            {
                throw new JsonException("A photo's marks are an array of three values.");
            }
            return new ClientGalleryProofingMediaEntry(values[0].GetGuid(), values[1].GetInt32(), values[2].GetInt32());
        }

        public override void Write(Utf8JsonWriter writer, ClientGalleryProofingMediaEntry value, JsonSerializerOptions options)
        {
            writer.WriteStartArray();
            writer.WriteStringValue(value.Id);
            writer.WriteNumberValue(value.Lists);
            writer.WriteNumberValue(value.OpenThreads);
            writer.WriteEndArray();
        }
    }

    public sealed class ClientGalleryMediaEntryConverter : JsonConverter<ClientGalleryMediaEntry>
    {
        public override ClientGalleryMediaEntry Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            var values = document.RootElement;
            if (values.ValueKind != JsonValueKind.Array || values.GetArrayLength() is not (7 or 8))
            {
                throw new JsonException("A gallery photo is an array of seven or eight values.");
            }
            return new ClientGalleryMediaEntry(values[0].GetGuid(), values[1].GetInt32(), values[2].GetInt32(), values[3].GetInt32(),
                values[4].GetString(), values[5].GetInt32(), values[6].GetString() ?? string.Empty,
                values.GetArrayLength() == 8 && values[7].GetInt32() == 1);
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
            if (value.Private)
            {
                writer.WriteNumberValue(1);
            }
            writer.WriteEndArray();
        }
    }
}
