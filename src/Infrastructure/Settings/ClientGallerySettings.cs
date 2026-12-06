namespace Elysian.Infrastructure.Settings
{
    /// <summary>
    /// Bound from the "ClientGalleries" configuration section: where client galleries keep their files and how
    /// visitors are let in. Read from the host only, never from a tenant's own settings. A missing value
    /// fails the request that needs it, not the host's start.
    /// </summary>
    public class ClientGallerySettings
    {
        public const string SectionName = "ClientGalleries";

        /// <summary>
        /// Private container holding the files photographers upload, byte for byte
        /// </summary>
        public string OriginalsContainer { get; set; } = "gallery-originals";

        /// <summary>
        /// Private container holding the display sizes and covers. The only one the images Worker can read.
        /// </summary>
        public string MediaContainer { get; set; } = "gallery-media";

        /// <summary>
        /// Where browsers load gallery images, e.g. https://images.example.com/galleries
        /// </summary>
        public string? MediaBaseUrl { get; set; }

        /// <summary>
        /// The secret image addresses are signed with: at least 32 random bytes, standard base64. The images
        /// Worker holds the same value. Keep it in a secret store, never in committed config.
        /// </summary>
        public string? MediaUrlSigningKey { get; set; }

        /// <summary>
        /// The secret visitors' tokens are signed with: at least 32 random bytes, base64. Changing it signs
        /// every visitor of every gallery out. Keep it in a secret store, never in committed config.
        /// </summary>
        public string? VisitorTokenKey { get; set; }

        /// <summary>
        /// WebP display sizes, by width. A photo narrower than a width gets its own width instead.
        /// </summary>
        public int[] VariantWidths { get; set; } = [400, 800, 1280, 2048];

        /// <summary>
        /// One JPEG, at most this wide, for a "web size" download
        /// </summary>
        public int WebJpegWidth { get; set; } = 2048;

        public int WebJpegQuality { get; set; } = 90;

        /// <summary>
        /// The display sizes a cover is copied at
        /// </summary>
        public int[] CoverWidths { get; set; } = [800, 1280, 2048];

        /// <summary>
        /// The largest file accepted, checked against the file in storage, not what the browser said
        /// </summary>
        public long MaxUploadBytes { get; set; } = 100L * 1024 * 1024;

        public int UploadUrlLifetimeMinutes { get; set; } = 60;

        /// <summary>
        /// How long a new gallery stays open unless the photographer says otherwise. 0 or less: no expiry.
        /// </summary>
        public int DefaultExpiryDays { get; set; } = 90;

        /// <summary>
        /// How long a visitor who got in is remembered
        /// </summary>
        public int VisitorDays { get; set; } = 30;

        /// <summary>
        /// Wrong access codes one gallery accepts in an hour before it refuses every try, right or wrong
        /// </summary>
        public int WrongCodesPerHour { get; set; } = 30;

        /// <summary>
        /// Wrong download PINs one gallery accepts in an hour before it refuses every try, right or wrong
        /// </summary>
        public int WrongPinsPerHour { get; set; } = 30;

        /// <summary>
        /// Wrong access codes and PINs in a row one visitor may type before they wait <see cref="VisitorLockMinutes"/>
        /// </summary>
        public int WrongTriesPerVisitor { get; set; } = 5;

        public int VisitorLockMinutes { get; set; } = 15;

        /// <summary>
        /// Visitor rows one gallery may hold. A bound on abuse, not a product limit.
        /// </summary>
        public int MaxVisitorsPerGallery { get; set; } = 5000;

        /// <summary>
        /// How long the link to download one photo works
        /// </summary>
        public int DownloadUrlLifetimeMinutes { get; set; } = 5;

        /// <summary>
        /// How long the six-digit code emailed to a contact works
        /// </summary>
        public int ContactCodeMinutes { get; set; } = 15;

        /// <summary>
        /// Codes one address may be sent for one gallery in a UTC day
        /// </summary>
        public int ContactCodesPerEmailPerDay { get; set; } = 5;

        /// <summary>
        /// Client-gallery emails one site may send in a UTC day, so one photographer's invitations can't use
        /// up what every site's booking mail shares
        /// </summary>
        public int DailyEmailShare { get; set; } = 30;

        /// <summary>
        /// Of the share, kept back from invitations for codes and "your download is ready"
        /// </summary>
        public int DailyEmailReserve { get; set; } = 5;

        /// <summary>
        /// The most people one send of invitations may go to
        /// </summary>
        public int MaxInvitationRecipients { get; set; } = 25;

        /// <summary>
        /// Private container holding ZIPs while they can be downloaded
        /// </summary>
        public string ArchivesContainer { get; set; } = "gallery-archives";

        /// <summary>
        /// How long the link to one part of a ZIP works
        /// </summary>
        public int ArchiveLinkLifetimeHours { get; set; } = 24;

        /// <summary>
        /// How long a link to preview a gallery's page inside the admin app works. The admin app asks for a
        /// new one before it runs out. Never more than two hours, whatever is set.
        /// </summary>
        public int PreviewMinutes { get; set; } = 30;

        /// <summary>
        /// How long a ZIP is kept, and how long its emailed link works
        /// </summary>
        public int ArchiveDays { get; set; } = 7;

        /// <summary>
        /// The most file bytes in one part of a ZIP: 3 GB. Never 4 GB or more, or a part would need ZIP64,
        /// which not every unzip tool opens.
        /// </summary>
        public long ArchivePartMaxBytes { get; set; } = 3L * 1024 * 1024 * 1024;

        public int ArchivePartMaxFiles { get; set; } = 900;

        /// <summary>
        /// ZIPs one gallery may have being built at once
        /// </summary>
        public int MaxArchivesBuilding { get; set; } = 2;

        /// <summary>
        /// The ceiling for how many lists of favorites a gallery may allow one person
        /// </summary>
        public int MaxListsPerVisitor { get; set; } = 10;

        /// <summary>
        /// The ceiling for how many photos a gallery may allow in one list, and the maximum when a gallery sets none
        /// </summary>
        public int MaxFavoritesPerList { get; set; } = 2000;

        /// <summary>
        /// Photo ids in one change to a list, added and removed together
        /// </summary>
        public int MaxFavoriteBatch { get; set; } = 100;

        /// <summary>
        /// Comments one visitor may write in one gallery in an hour before they are asked to wait
        /// </summary>
        public int CommentsPerVisitorPerHour { get; set; } = 20;

        /// <summary>
        /// Comments one visitor may write in one gallery, ever. A bound on abuse, not a product limit.
        /// </summary>
        public int MaxCommentsPerVisitor { get; set; } = 500;

        /// <summary>
        /// How long a visitor can edit or delete their own comment
        /// </summary>
        public int CommentEditMinutes { get; set; } = 15;

        /// <summary>
        /// How far back one daily summary to the photographer reaches
        /// </summary>
        public int DigestMaxDays { get; set; } = 7;

        /// <summary>
        /// Lines of detail in one daily summary; the rest is "and {n} more"
        /// </summary>
        public int DigestMaxLines { get; set; } = 40;

        /// <summary>
        /// Presets one site may keep
        /// </summary>
        public int MaxPresets { get; set; } = 20;

        /// <summary>
        /// The most days before a gallery closes that its reminder may go. It can lower the standard ceiling of
        /// 30 (ClientGalleryReminder.MaxDaysBefore), never raise it.
        /// </summary>
        public int ReminderDaysMax { get; set; } = 30;

        /// <summary>
        /// How long a replaced photo's files are kept after the new one takes its place, so a viewer open on it
        /// and a ZIP being made from it can finish
        /// </summary>
        public int ReplacedFilesDelayMinutes { get; set; } = 10;

        /// <summary>
        /// Folders one site may keep
        /// </summary>
        public int MaxFolders { get; set; } = 200;

        /// <summary>
        /// The most galleries one folder's shared page lists, newest event first
        /// </summary>
        public int FolderPageMaxGalleries { get; set; } = 200;

        /// <summary>
        /// Galleries one bulk action may name
        /// </summary>
        public int MaxBulkGalleries { get; set; } = 100;

        /// <summary>
        /// Galleries one bulk create may make
        /// </summary>
        public int MaxBulkCreate { get; set; } = 50;

        /// <summary>
        /// Photos one copy to the portfolio may take
        /// </summary>
        public int MaxPortfolioCopy { get; set; } = 20;

        /// <summary>
        /// Rows in one CSV export, the newest first
        /// </summary>
        public int CsvMaxRows { get; set; } = 50000;

        /// <summary>
        /// Photos one run of the watermark job draws before it queues itself again, so an upload or a ZIP
        /// queued meanwhile is not stuck behind a whole gallery
        /// </summary>
        public int WatermarkBatchSize { get; set; } = 10;

        /// <summary>
        /// How long a gallery's old watermarked files are kept after it stops showing them, so pages open in a
        /// browser and ZIPs being made keep working, and turning the watermark back on the same day is instant
        /// </summary>
        public int OldWatermarkFilesHours { get; set; } = 24;
    }

    /// <summary>
    /// What one site chooses about the client-gallery emails sent to its photographer. Bound from the
    /// "ClientGalleryNotices" section and read per site (ITenantSettings), the site's own value saved as its
    /// TenantSetting row for that section. Its own section on purpose: "ClientGalleries" holds keys and is
    /// read host-wide, and a site's own settings must never be able to reach those.
    /// </summary>
    public class ClientGalleryNoticeSettings
    {
        public const string SectionName = "ClientGalleryNotices";

        /// <summary>
        /// One email a day to the photographer when a client sends a list, writes a comment or downloads a
        /// gallery. The site's opt-out.
        /// </summary>
        public bool DailyDigest { get; set; } = true;
    }
}
