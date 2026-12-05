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
    }
}
