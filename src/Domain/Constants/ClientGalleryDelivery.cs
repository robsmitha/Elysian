namespace Elysian.Domain.Constants
{
    /// <summary>
    /// What a download is of: one photo, or a ZIP of a set, of the whole gallery or of a visitor's list of favorites
    /// </summary>
    public static class ClientGalleryDownloadKinds
    {
        public const string Photo = "photo";
        public const string Set = "set";
        public const string Gallery = "gallery";

        /// <summary>The photos of one list of favorites. Follows the gallery's settings, as a set does.</summary>
        public const string List = "list";

        public static readonly IReadOnlyList<string> All = [Photo, Set, Gallery, List];

        /// <summary>A set, a gallery or a list: built in the background and emailed</summary>
        public static bool IsZip(string kind) => kind is Set or Gallery or List;
    }

    public static class ClientGalleryDownloadSizes
    {
        /// <summary>The file as uploaded</summary>
        public const string Original = "original";

        /// <summary>The web-size JPEG made from it</summary>
        public const string Web = "web";

        public static readonly IReadOnlyList<string> All = [Original, Web];
    }

    /// <summary>
    /// Why a download was refused, as the page is told. Checked in this order; the first that applies is the answer.
    /// </summary>
    public static class ClientGalleryDownloadReasons
    {
        public const string Off = "off";
        public const string SetOff = "set-off";
        public const string Contact = "contact";
        public const string Email = "email";
        public const string Pin = "pin";
        public const string Limit = "limit";
    }

    /// <summary>
    /// A label only: it decides nothing yet
    /// </summary>
    public static class ClientGalleryContactRoles
    {
        public const string Client = "client";
        public const string Guest = "guest";
        public const string Vendor = "vendor";

        public static readonly IReadOnlyList<string> All = [Client, Guest, Vendor];
    }

    public static class ClientGalleryGrantSources
    {
        public const string Gift = "gift";
    }

    public static class ClientGalleryArchiveScopes
    {
        public const string Gallery = "gallery";
        public const string Set = "set";

        /// <summary>The photos of one list of favorites</summary>
        public const string List = "list";
    }

    public static class ClientGalleryArchiveStatuses
    {
        public const string Building = "building";
        public const string Ready = "ready";
        public const string Failed = "failed";
    }

    public static class ClientGalleryEmailKinds
    {
        public const string Invitation = "invitation";
        public const string Verification = "verification";
        public const string DownloadReady = "download-ready";

        /// <summary>To each contact, some days before the gallery closes</summary>
        public const string Reminder = "reminder";

        /// <summary>The day's summary to the photographer. About the whole site: its row names no gallery.</summary>
        public const string Digest = "digest";
    }

    public static class ClientGalleryEmailStatuses
    {
        public const string Scheduled = "scheduled";

        /// <summary>A "your download is ready" email whose ZIP is not finished</summary>
        public const string Waiting = "waiting";
        public const string Sent = "sent";

        /// <summary>The day's share was used up, or the provider said no</summary>
        public const string Refused = "refused";
        public const string Failed = "failed";
        public const string Cancelled = "cancelled";
    }

    public static class ClientGalleryActivityKinds
    {
        public const string Registered = "registered";
        public const string Verified = "verified";
        public const string Downloaded = "downloaded";
        public const string ZipRequested = "zip-requested";
        public const string WrongCode = "wrong-code";
        public const string WrongPin = "wrong-pin";
        public const string Invited = "invited";

        /// <summary>Reminders went to contacts before the gallery closes: one row per gallery per run, with how many</summary>
        public const string Reminded = "reminded";
        public const string Gift = "gift";

        /// <summary>A list of favorites got its first photo. Once per list, not once per photo.</summary>
        public const string Favorited = "favorited";

        /// <summary>A visitor sent a list to the photographer</summary>
        public const string Submitted = "submitted";

        /// <summary>A visitor wrote a comment or a reply</summary>
        public const string Commented = "commented";
    }

    /// <summary>
    /// What a visitor does with favorites and comments, as <c>ClientGalleryAccess.Proofing</c> is asked
    /// </summary>
    public static class ClientGalleryProofingActions
    {
        /// <summary>Read one's own lists</summary>
        public const string Read = "read";
        public const string Add = "add";
        public const string Remove = "remove";
        public const string Note = "note";
        public const string ListCreate = "list-create";

        /// <summary>Rename or delete a list</summary>
        public const string ListChange = "list-change";
        public const string Submit = "submit";
        public const string CommentsRead = "comments-read";
        public const string Comment = "comment";

        /// <summary>Edit or delete one's own comment</summary>
        public const string CommentChange = "comment-change";

        public static readonly IReadOnlyList<string> All = [Read, Add, Remove, Note, ListCreate, ListChange, Submit, CommentsRead, Comment, CommentChange];

        /// <summary>The actions that are about comments; the rest are about favorites</summary>
        public static bool IsComments(string action) => action is CommentsRead or Comment or CommentChange;
    }

    /// <summary>
    /// Why favoriting or commenting was refused, as the page is told. Checked in this order; the first that
    /// applies is the answer.
    /// </summary>
    public static class ClientGalleryProofingReasons
    {
        /// <summary>Favorites, comments or notes are switched off for the gallery</summary>
        public const string Off = "off";

        /// <summary>Only people on the contact list may, and this visitor has not proven they are one</summary>
        public const string Contact = "contact";

        /// <summary>An email address is needed first</summary>
        public const string Email = "email";

        /// <summary>The list has been sent and can no longer be changed</summary>
        public const string Locked = "locked";

        /// <summary>The list would hold more photos than it may</summary>
        public const string Full = "full";

        /// <summary>The list holds as many photos of one set as that set allows</summary>
        public const string SetFull = "set";

        /// <summary>The visitor has as many lists as one person may</summary>
        public const string Lists = "lists";

        /// <summary>A list with no photos can't be sent</summary>
        public const string Empty = "empty";

        /// <summary>Too many comments for now; the host answers 429</summary>
        public const string Wait = "wait";

        // The two below are not decided by ClientGalleryAccess.Proofing: they are about one comment's own state

        /// <summary>A comment can only be changed for a few minutes after it was written</summary>
        public const string Late = "late";

        /// <summary>A comment that has been answered can't be deleted; the host answers 409</summary>
        public const string Replied = "replied";
    }
}
