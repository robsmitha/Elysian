using System.Text.Json;
using Elysian.Domain.Constants;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// One kind of download: whether it is offered, and at which sizes
    /// </summary>
    public sealed record ClientGalleryDownloadKind
    {
        public bool Enabled { get; init; } = true;

        /// <summary>
        /// From <see cref="ClientGalleryDownloadSizes"/>; at least one when the kind is on
        /// </summary>
        public IReadOnlyList<string> Sizes { get; init; } = ClientGalleryDownloadSizes.All;

        public bool Offers(string size) => Enabled && Sizes.Contains(size);
    }

    /// <summary>
    /// What visitors may download from a client gallery. Kept as one JSON value so a preset can copy it whole.
    /// A value missing from what was stored takes its default here, so "{}" is a gallery with downloads off:
    /// that is what every gallery made before downloads existed holds.
    /// </summary>
    public sealed record ClientGalleryDownloads
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        /// <summary>Everything off: what "{}" reads as</summary>
        public static readonly ClientGalleryDownloads Off = new();

        /// <summary>
        /// What a gallery made now starts with: both kinds at both sizes, behind a PIN the gallery is given
        /// </summary>
        public static readonly ClientGalleryDownloads ForNewGallery = new() { Enabled = true, RequirePin = true };

        public const int MaxLimit = 10000;

        /// <summary>The master switch</summary>
        public bool Enabled { get; init; }

        /// <summary>One photo at a time</summary>
        public ClientGalleryDownloadKind Photo { get; init; } = new();

        /// <summary>The ZIP of a set or of the whole gallery</summary>
        public ClientGalleryDownloadKind Gallery { get; init; } = new();

        public bool RequirePin { get; init; }

        /// <summary>Only people who have proven an address on the gallery's contact list</summary>
        public bool ContactsOnly { get; init; }

        /// <summary>
        /// Photos each person may download one at a time, or null for no limit. While one is set, ZIPs are off.
        /// </summary>
        public int? Limit { get; init; }

        /// <summary>The settings for a kind from <see cref="ClientGalleryDownloadKinds"/>: a set's ZIP follows the gallery's</summary>
        public ClientGalleryDownloadKind For(string kind) => kind == ClientGalleryDownloadKinds.Photo ? Photo : Gallery;

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        public static ClientGalleryDownloads FromJson(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return Off;
            }
            var read = JsonSerializer.Deserialize<ClientGalleryDownloads>(json, JsonOptions) ?? Off;

            // A null written where a group belongs reads as that group's defaults, like a missing one
            return read with
            {
                Photo = Whole(read.Photo),
                Gallery = Whole(read.Gallery),
            };
        }

        private static ClientGalleryDownloadKind Whole(ClientGalleryDownloadKind? kind) =>
            kind == null ? new() : kind.Sizes == null ? kind with { Sizes = ClientGalleryDownloadSizes.All } : kind;
    }

    /// <summary>
    /// What a visitor is asked for before they see a client gallery, beyond its access code
    /// </summary>
    public sealed record ClientGalleryPrivacy(bool RequireEmail = false)
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        public static readonly ClientGalleryPrivacy Default = new();

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        public static ClientGalleryPrivacy FromJson(string? json) =>
            string.IsNullOrWhiteSpace(json) ? Default : JsonSerializer.Deserialize<ClientGalleryPrivacy>(json, JsonOptions) ?? Default;
    }
}
