using System.Text.Json;
using System.Text.Json.Serialization;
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

        /// <summary>
        /// Web-size downloads carry the watermark too, while the gallery shows it; originals never do. Null is
        /// "not said", as <see cref="ClientGalleryPrivacy.Sharing"/> is: stored it means off, sent it leaves
        /// the gallery's choice as it is. Not written when null, so JSON stored before watermarks reads and
        /// writes byte for byte as it did.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public bool? Watermark { get; init; }

        /// <summary>Whether a visitor's web-size downloads are the marked ones, while the gallery shows a watermark</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool Marks => Watermark == true;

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
    /// What a visitor is asked for before they see a client gallery, beyond its access code, and whether
    /// they are offered a button to pass the gallery's link on. "{}" is what every gallery made before
    /// sharing existed holds, and reads as no button.
    /// </summary>
    /// <param name="Sharing">
    /// Visitors are offered "Share gallery": the gallery's address and title, never its access code. Null
    /// is "not said": stored, it means off; sent by the admin app, it leaves the gallery's choice as it is,
    /// so a save from an admin app that has never heard of sharing can't switch it off.
    /// </param>
    /// <param name="Watermark">
    /// "Show my watermark" on the photos clients see. Null is "not said", in the same way as
    /// <paramref name="Sharing"/>.
    /// </param>
    public sealed record ClientGalleryPrivacy(bool RequireEmail = false,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Sharing = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] bool? Watermark = null)
    {
        /// <summary>Whether the gallery wants its photos marked</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool Marks => Watermark == true;

        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        public static readonly ClientGalleryPrivacy Default = new();

        /// <summary>What a gallery made now starts with: no email asked for, and the Share button on</summary>
        public static readonly ClientGalleryPrivacy ForNewGallery = new(Sharing: true);

        /// <summary>Whether the page draws the Share button</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public bool Shares => Sharing == true;

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        public static ClientGalleryPrivacy FromJson(string? json) =>
            string.IsNullOrWhiteSpace(json) ? Default : JsonSerializer.Deserialize<ClientGalleryPrivacy>(json, JsonOptions) ?? Default;
    }

    /// <summary>
    /// Favorites and comments in a client gallery: whether visitors may mark photos and send their list, and
    /// whether they may write to the photographer about a photo. Kept as one JSON value so a preset can copy
    /// it whole. A value missing from what was stored takes its default here, so "{}" is a gallery with both
    /// switched off: that is what every gallery made before favorites existed holds.
    ///
    /// There is no "ask for an email address" switch: one is always needed, because a list belongs to it.
    /// </summary>
    public sealed record ClientGalleryFavorites
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        /// <summary>The most photos a gallery may allow in one list</summary>
        public const int MaxPerListCeiling = 2000;

        /// <summary>The most lists a gallery may allow one person</summary>
        public const int MaxListsCeiling = 10;

        /// <summary>Favorites and comments off: what "{}" reads as</summary>
        public static readonly ClientGalleryFavorites Off = new();

        /// <summary>
        /// What a gallery made now starts with: favorites on for anyone who can open it, comments off, no
        /// maximum, up to five lists each, notes on, and a list that has been sent locked
        /// </summary>
        public static readonly ClientGalleryFavorites ForNewGallery = new() { Enabled = true };

        /// <summary>Visitors can mark photos as favorites</summary>
        public bool Enabled { get; init; }

        /// <summary>Visitors can write to the photographer about a photo. Separate from <see cref="Enabled"/>.</summary>
        public bool Comments { get; init; }

        /// <summary>
        /// Only people who have proven an address on the gallery's contact list can favorite or comment
        /// </summary>
        public bool ContactsOnly { get; init; }

        /// <summary>The most photos one list may hold, 1 to <see cref="MaxPerListCeiling"/>, or null for no maximum of the gallery's own</summary>
        public int? MaxPerList { get; init; }

        /// <summary>
        /// How many photos the client's session includes, 1 to <see cref="MaxPerListCeiling"/>, or null when the
        /// gallery doesn't count. The gallery page shows each list against it ("18 of 25 chosen").
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int? Included { get; init; }

        /// <summary>
        /// A list may hold more than <see cref="Included"/>. Off, the number included is the most a list
        /// holds. Means nothing while <see cref="Included"/> is null.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public bool ExtrasAllowed { get; init; }

        /// <summary>The most an extra photo can cost, in cents</summary>
        public const int MaxExtraPriceCents = 100_000;

        /// <summary>
        /// What each photo past <see cref="Included"/> costs, in cents, or null when no price is shown. Shown to
        /// the client beside their list; nothing is charged by it. Means nothing unless extras are allowed.
        /// </summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public int? ExtraPriceCents { get; init; }

        /// <summary>The price of an extra photo where it means something: a gallery that counts and lets a list go past the number</summary>
        [JsonIgnore]
        public int? ExtraPriceShown => Included != null && ExtrasAllowed ? ExtraPriceCents : null;

        /// <summary>The day the photographer asks for choices by. Shown to the client; nothing closes on it.</summary>
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
        public DateOnly? ChooseBy { get; init; }

        /// <summary>How many lists one person may have, 1 to <see cref="MaxListsCeiling"/></summary>
        public int MaxLists { get; init; } = 5;

        /// <summary>A visitor can write a note on a favorite</summary>
        public bool Notes { get; init; } = true;

        /// <summary>A list that has been sent can no longer be changed by the visitor</summary>
        public bool LockOnSubmit { get; init; } = true;

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        public static ClientGalleryFavorites FromJson(string? json) =>
            string.IsNullOrWhiteSpace(json) ? Off : JsonSerializer.Deserialize<ClientGalleryFavorites>(json, JsonOptions) ?? Off;
    }

    /// <summary>
    /// Whether a client gallery's contacts are emailed before it closes, and how many days before. Kept as one
    /// JSON value so a preset can copy it whole. A value missing from what was stored takes its default here,
    /// so "{}" is a gallery with no reminder: that is what every gallery made before reminders existed holds.
    /// </summary>
    public sealed record ClientGalleryReminder
    {
        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        /// <summary>The fewest days before closing a reminder may go</summary>
        public const int MinDaysBefore = 1;

        /// <summary>The most days before closing a reminder may go. The host's ReminderDaysMax can only lower it.</summary>
        public const int MaxDaysBefore = 30;

        /// <summary>No reminder: what "{}" reads as</summary>
        public static readonly ClientGalleryReminder Off = new();

        /// <summary>What a gallery made now starts with, unless its preset says otherwise: a reminder a week before it closes</summary>
        public static readonly ClientGalleryReminder ForNewGallery = new() { Enabled = true };

        public bool Enabled { get; init; }

        /// <summary>How many days before the gallery closes the reminder goes, <see cref="MinDaysBefore"/> to <see cref="MaxDaysBefore"/></summary>
        public int DaysBefore { get; init; } = 7;

        /// <summary>
        /// When the reminder's window opens for a gallery that closes at <paramref name="expiresAt"/>: from then
        /// until it closes, its contacts are due a reminder
        /// </summary>
        public DateTimeOffset OpensAt(DateTimeOffset expiresAt) => expiresAt.AddDays(-DaysBefore);

        public string ToJson() => JsonSerializer.Serialize(this, JsonOptions);

        public static ClientGalleryReminder FromJson(string? json) =>
            string.IsNullOrWhiteSpace(json) ? Off : JsonSerializer.Deserialize<ClientGalleryReminder>(json, JsonOptions) ?? Off;
    }
}
