namespace Elysian.Domain.Constants
{
    /// <summary>
    /// What a download is of: one photo, or a ZIP of a set or of the whole gallery
    /// </summary>
    public static class ClientGalleryDownloadKinds
    {
        public const string Photo = "photo";
        public const string Set = "set";
        public const string Gallery = "gallery";

        public static readonly IReadOnlyList<string> All = [Photo, Set, Gallery];

        /// <summary>A set or a gallery: built in the background and emailed</summary>
        public static bool IsZip(string kind) => kind is Set or Gallery;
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

        /// <summary>Reserved: not sent yet</summary>
        public const string Reminder = "reminder";

        /// <summary>Reserved: not sent yet</summary>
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
        public const string Gift = "gift";
    }
}
