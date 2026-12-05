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
        DateOnly? EventDate, DateTime? ExpiresAt, string Language, bool RequiresCode, ClientGalleryCoverModel? Cover, ClientGalleryDesign Design);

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
        ClientGalleryStorageModel Storage, DateTimeOffset CreatedAt, DateTimeOffset? PublishedAt);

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
    public sealed record ClientGalleryEntryResult(bool Granted, string? Token = null, DateTimeOffset? ExpiresAt = null);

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
