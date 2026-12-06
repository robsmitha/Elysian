using Elysian.Application.Features.ClientGalleries;
using Elysian.Domain.Constants;

namespace Elysian.Application.Interfaces
{
    /// <param name="Size">The file's real size in storage, in bytes</param>
    public sealed record ClientGalleryOriginal(long Size);

    /// <param name="Originals">How many uploaded files were removed</param>
    /// <param name="Media">The names of the display files that were removed, so their cached copies can be purged</param>
    /// <param name="Archives">How many files of ZIPs were removed</param>
    public sealed record ClientGalleryDeletedFiles(int Originals, IReadOnlyList<string> Media, int Archives = 0);

    /// <param name="Name">The file's whole name in the archives container</param>
    public sealed record ClientGalleryArchiveBlob(string Name, long Size);

    /// <summary>
    /// One file of a ZIP being written to the archives container. Nothing written to it can be read, listed
    /// or downloaded until <see cref="CommitAsync"/> has returned: a write that stops halfway, for any reason,
    /// leaves no file behind.
    /// </summary>
    public abstract class ClientGalleryArchiveUpload : Stream
    {
        /// <summary>Makes what was written the file. Call it once, last, and only when all of it was written.</summary>
        public abstract Task CommitAsync(CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The three private containers client galleries keep their files in: what was uploaded, the display
    /// sizes made from it, and ZIPs while they can be downloaded. Every blob name starts with the tenant (see <see cref="ClientGalleryPaths"/>).
    /// </summary>
    public interface IClientGalleryStorage
    {
        /// <summary>
        /// A short-lived link the browser can write one original to, and do nothing else with
        /// </summary>
        Task<Uri> CreateUploadUriAsync(string blobName, CancellationToken cancellationToken = default);

        /// <summary>
        /// The original as it really is in storage, or null when it isn't there
        /// </summary>
        Task<ClientGalleryOriginal?> GetOriginalPropertiesAsync(string blobName, CancellationToken cancellationToken = default);

        Task<Stream> OpenOriginalAsync(string blobName, CancellationToken cancellationToken = default);

        /// <summary>
        /// A read-only link to one original that stops working after <paramref name="lifetime"/> and answers
        /// as an attachment, so a browser saves it under <paramref name="fileName"/> rather than showing it
        /// </summary>
        /// <param name="fileName">The name the browser saves it as; made safe for a header here, whatever it holds</param>
        /// <param name="contentType">What the file is, e.g. "image/jpeg"</param>
        Task<Uri> CreateOriginalDownloadUriAsync(string blobName, TimeSpan lifetime, string fileName, string contentType, CancellationToken cancellationToken = default);

        /// <summary>
        /// The same for one display file: a photo's web-size JPEG
        /// </summary>
        Task<Uri> CreateMediaDownloadUriAsync(string blobName, TimeSpan lifetime, string fileName, string contentType, CancellationToken cancellationToken = default);

        Task DeleteOriginalAsync(string blobName, CancellationToken cancellationToken = default);

        /// <summary>
        /// Writes a display file, to be cached for a year by the browser that was allowed to load it
        /// </summary>
        Task UploadMediaAsync(string blobName, byte[] content, string contentType, CancellationToken cancellationToken = default);

        /// <summary>
        /// Copies one display file to another name in the same container, e.g. a photo's size to a cover's
        /// </summary>
        Task CopyMediaAsync(string sourceBlobName, string destinationBlobName, CancellationToken cancellationToken = default);

        /// <summary>
        /// Copies one file to another name in the same container, inside the storage account: no byte passes
        /// through this backend. Both names are inside a gallery ("{tenant}/{galleryId}/..."). Writing the
        /// same copy twice is harmless.
        /// </summary>
        /// <param name="container">"originals" or "media" (<see cref="ClientGalleryZip"/>), never a container's real name</param>
        Task CopyOnServerAsync(string container, string sourceBlobName, string destinationBlobName, CancellationToken cancellationToken = default);

        /// <summary>
        /// Copies a gallery original into the website's own originals, at <paramref name="photoBlobName"/>
        /// (<see cref="Features.Photos.PhotoPaths.Original"/>), inside the storage account. The storage event
        /// that follows processes it as any portfolio upload.
        /// </summary>
        Task CopyOriginalToPortfolioAsync(string sourceBlobName, string photoBlobName, CancellationToken cancellationToken = default);

        /// <summary>
        /// Names of the display files that start with <paramref name="prefix"/>, which must reach at least
        /// into one gallery ("{tenant}/{galleryId}/...")
        /// </summary>
        Task<IReadOnlyList<string>> ListMediaAsync(string prefix, CancellationToken cancellationToken = default);

        Task DeleteMediaAsync(IReadOnlyCollection<string> blobNames, CancellationToken cancellationToken = default);

        /// <summary>
        /// Deletes everything under a folder in all three containers: one photo, one gallery, or one tenant.
        /// The folder must name one and end with a slash.
        /// </summary>
        Task<ClientGalleryDeletedFiles> DeleteFolderAsync(string folder, CancellationToken cancellationToken = default);

        // ---- The site's watermark images, in the originals container under "{tenant}/watermarks/"

        /// <summary>Writes a watermark image the server made. Never over one that exists: each has a new name.</summary>
        Task WriteWatermarkImageAsync(string blobName, byte[] content, CancellationToken cancellationToken = default);

        /// <summary>A watermark image, or null when it isn't there</summary>
        Task<byte[]?> ReadWatermarkImageAsync(string blobName, CancellationToken cancellationToken = default);

        /// <summary>The names of a site's watermark images</summary>
        Task<IReadOnlyList<string>> ListWatermarkImagesAsync(string tenantIdentifier, CancellationToken cancellationToken = default);

        Task DeleteWatermarkImageAsync(string blobName, CancellationToken cancellationToken = default);

        // ---- ZIPs

        /// <summary>
        /// Opens a file a ZIP is made from, or null when it is no longer there
        /// </summary>
        /// <param name="container">"originals" or "media" (<see cref="ClientGalleryZip"/>), never a container's real name</param>
        Task<Stream?> OpenForArchiveAsync(string container, string blobName, CancellationToken cancellationToken = default);

        /// <summary>Writes a small file whole to the archives container: a ZIP's plan</summary>
        Task WriteArchiveFileAsync(string blobName, byte[] content, string contentType, CancellationToken cancellationToken = default);

        /// <summary>A small file from the archives container, or null when it isn't there</summary>
        Task<byte[]?> ReadArchiveFileAsync(string blobName, CancellationToken cancellationToken = default);

        /// <summary>
        /// Starts writing one part of a ZIP. The part exists only once the upload is committed.
        /// </summary>
        Task<ClientGalleryArchiveUpload> BeginArchiveUploadAsync(string blobName, CancellationToken cancellationToken = default);

        /// <summary>
        /// The finished files in one ZIP's folder, which must reach into one gallery ("{tenant}/{galleryId}/...") and end with a slash
        /// </summary>
        Task<IReadOnlyList<ClientGalleryArchiveBlob>> ListArchiveAsync(string folder, CancellationToken cancellationToken = default);

        /// <summary>
        /// A read-only link to one part of a ZIP that stops working after <paramref name="lifetime"/> and
        /// answers as an attachment named <paramref name="fileName"/>
        /// </summary>
        Task<Uri> CreateArchiveDownloadUriAsync(string blobName, TimeSpan lifetime, string fileName, CancellationToken cancellationToken = default);

        /// <summary>Deletes one ZIP's files. The folder must reach into one gallery and end with a slash.</summary>
        Task<int> DeleteArchiveFolderAsync(string folder, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Queues background work on a client gallery (a Storage queue the host drains, <see cref="ClientGalleryJobMessage.QueueName"/>)
    /// </summary>
    public interface IClientGalleryQueue
    {
        /// <param name="delay">How long the message stays hidden before it can be run</param>
        Task EnqueueAsync(ClientGalleryJobMessage message, TimeSpan? delay = null, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// What a visitor of a client gallery has proven. Stateless and signed: good for one gallery of one tenant,
    /// at the gallery's access version when it was issued, until it expires. Changing the gallery's access
    /// code raises that version, which is how everyone is signed out at once.
    /// </summary>
    public interface IClientGalleryVisitorTokens
    {
        (string Token, DateTimeOffset ExpiresAt) Issue(string tenantIdentifier, Guid galleryId, int accessVersion, Guid visitorId, ClientGalleryGrants grants);

        /// <summary>
        /// What a token says, or null when it is malformed, was issued for another tenant, has been altered,
        /// or has expired. Whether it is for this gallery and still current is <see cref="ClientGalleryAccess"/>'s call.
        /// </summary>
        ClientGalleryVisitorClaims? Read(string tenantIdentifier, string? token);
    }


    /// <param name="ExpiresAt">Whole seconds, UTC</param>
    public sealed record ClientGalleryArchiveLinkClaims(Guid ArchiveId, int AccessVersion, Guid VisitorId, DateTimeOffset ExpiresAt);

    /// <summary>
    /// What a preview token says, once its signature has been checked for a tenant
    /// </summary>
    /// <param name="Audience">Who the preview shows the gallery as</param>
    /// <param name="ExpiresAt">Whole seconds, UTC</param>
    public sealed record ClientGalleryPreviewClaims(Guid GalleryId, ClientGalleryAudience Audience, DateTimeOffset ExpiresAt);

    /// <summary>
    /// The token that lets the admin app show a gallery's page in a frame, whatever the gallery's status and
    /// without its access code. Stateless and signed with the visitor-token key under a first line of its
    /// own, so it is useless as a visitor's token and a visitor's token is useless as it. It names one
    /// gallery of one tenant and who to show it as, and stops working after a few minutes. It reads; it
    /// can't send, change or download anything.
    /// </summary>
    public interface IClientGalleryPreviewTokens
    {
        (string Token, DateTimeOffset ExpiresAt) Issue(string tenantIdentifier, Guid galleryId, ClientGalleryAudience audience);

        /// <summary>
        /// What a token says, or null when it is malformed, was issued for another tenant, has been altered,
        /// or has expired. Whether it is for the gallery asked about is the caller's to check.
        /// </summary>
        ClientGalleryPreviewClaims? Read(string tenantIdentifier, string? token);
    }

    /// <summary>
    /// Keyed hashes for what must be recognised again but never kept: a visitor's address and browser, and a
    /// code that was emailed. The key is the visitor-token key with a different first line for each purpose,
    /// so a value made for one is useless as another.
    /// </summary>
    public interface IClientGalleryHashes
    {
        /// <summary>
        /// Hex of a hash of the tenant, the gallery, the visitor's address and their browser, or null when
        /// the address isn't known. It finds the row of a visitor who has no token yet.
        /// </summary>
        string? VisitorKey(string tenantIdentifier, Guid galleryId, string? address, string? userAgent);

        /// <summary>
        /// Hex of a hash of the six-digit code emailed to <paramref name="email"/> for this gallery of this tenant
        /// </summary>
        string ContactCode(string tenantIdentifier, Guid galleryId, string email, string code);

        /// <summary>
        /// The token in an emailed "your download is ready" link: "{payload}.{signature}", both base64url.
        /// It names the ZIP, the gallery's access version, the visitor and when it stops working, and is signed
        /// for this gallery of this tenant, so it opens nothing else.
        /// </summary>
        string ArchiveLink(string tenantIdentifier, Guid galleryId, Guid archiveId, int accessVersion, Guid visitorId, DateTimeOffset expiresAt);

        /// <summary>
        /// What an emailed link's token says, or null when it is malformed, altered, or was made for another
        /// gallery or tenant. Whether it has expired, and whether the gallery's code or PIN has changed since,
        /// is the caller's to decide: those are "expired", not "never existed".
        /// </summary>
        ClientGalleryArchiveLinkClaims? ReadArchiveLink(string tenantIdentifier, Guid galleryId, string? token);
    }

    /// <summary>
    /// What a site may still send today of its daily share of client-gallery email
    /// </summary>
    /// <param name="Share">Client-gallery emails the site may send in a UTC day</param>
    /// <param name="LeftForInvitations">What is left less the part kept back for codes and "download ready"</param>
    /// <param name="ResetsAt">The next UTC midnight</param>
    public sealed record ClientGalleryMailQuota(int Share, int SentToday, int LeftToday, int LeftForInvitations, DateTimeOffset ResetsAt);

    /// <param name="EmailId">The row written for the send</param>
    /// <param name="Status">"sent", "refused" (the day's share, the site's own daily limit or the provider said no) or "failed"</param>
    public sealed record ClientGalleryMailResult(Guid EmailId, string Status)
    {
        public bool Sent => Status == Domain.Constants.ClientGalleryEmailStatuses.Sent;
    }

    /// <summary>
    /// Sends client-gallery email as the current site and keeps the record of it: one row per person per
    /// send, written before the send is tried and then marked sent, refused or failed. The site's daily share
    /// is counted from those rows.
    /// </summary>
    public interface IClientGalleryMailer
    {
        Task<ClientGalleryMailQuota> QuotaAsync(CancellationToken cancellationToken = default);

        /// <summary>
        /// Emails the six-digit code that proves a visitor reads a contact's address. May use the whole of
        /// the day's share. The row it writes never holds the code. Never throws for a send that didn't
        /// work: the result says what happened.
        /// </summary>
        /// <param name="toEmail">Trimmed and lower case</param>
        Task<ClientGalleryMailResult> SendVerificationAsync(Domain.Data.ClientGallery gallery, Guid visitorId, string toEmail, string? toName, string code,
            CancellationToken cancellationToken = default);
    }
    /// <summary>
    /// The addresses of a gallery's images on the images host. Photos need the signature; covers don't.
    /// </summary>
    public interface IClientGalleryMediaUrls
    {
        /// <summary>
        /// False when the host has no address for gallery images, so none can be linked or purged
        /// </summary>
        bool HasBaseUrl { get; }

        /// <summary>"{MediaBaseUrl}/{tenant}/{galleryId}": a photo is at "{base}/{mediaId}/v{n}/{width}.webp?{sign}"</summary>
        string Base(string tenantIdentifier, Guid galleryId);

        /// <summary>
        /// "e={expiry}&amp;s={signature}": one signature for the whole gallery, the same for everyone until the
        /// end of the next UTC day, so browsers and the edge cache what they load
        /// </summary>
        string Sign(string tenantIdentifier, Guid galleryId, DateTimeOffset now);

        /// <summary>"{base}/cover-v{n}": a cover is at "{coverBase}-{width}.webp", with no signature</summary>
        string CoverBase(string tenantIdentifier, Guid galleryId, int coverVersion);

        /// <summary>
        /// The address a display file is served at, without any signature: what the edge caches it under
        /// </summary>
        string Address(string blobName);
    }

    /// <summary>
    /// Keeps the edge's copy of a gallery's head (title, cover, look, gates) level with the database, so the
    /// cover screen is drawn without waiting on this backend. On a host with no edge store it does nothing.
    /// </summary>
    public interface IClientGalleryHeadPublisher
    {
        /// <summary>
        /// Writes the head of a published or archived gallery; removes it for a draft. Safe to repeat.
        /// </summary>
        Task PublishAsync(Guid galleryId, CancellationToken cancellationToken = default);

        Task RemoveAsync(string tenantIdentifier, string slug, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// Keeps the edge's copy of a shared folder's page level with the database, so the page is drawn without
    /// waiting on this backend. On a host with no edge store it does nothing.
    /// </summary>
    public interface IClientGalleryFolderPublisher
    {
        /// <summary>
        /// Writes the document of a shared folder, raising its version; removes it for a folder that is not
        /// shared. A folder that has been deleted is left alone: its delete removed its document. Safe to repeat.
        /// </summary>
        Task PublishAsync(Guid folderId, CancellationToken cancellationToken = default);

        Task RemoveAsync(string tenantIdentifier, string slug, CancellationToken cancellationToken = default);
    }

    /// <param name="Widths">WebP widths wanted; each is capped at the image's own width and repeats are dropped</param>
    /// <param name="JpegWidth">The width of one JPEG to make as well, capped the same way, or null for none</param>
    public sealed record PhotoRenditionRequest(IReadOnlyCollection<int> Widths, int? JpegWidth = null, int JpegQuality = 90)
    {
        /// <summary>
        /// Watermarks to draw: for each, a copy of every size (and of the JPEG) with the mark on it, drawn at
        /// that size's own scale (<see cref="ClientGalleryWatermarkLayout"/>)
        /// </summary>
        public IReadOnlyList<PhotoMark> Marks { get; init; } = [];

        /// <summary>Whether the clean sizes and JPEG are made too. False for a redraw, which makes marked files only.</summary>
        public bool Clean { get; init; } = true;
    }

    /// <summary>A watermark version to draw on a photo</summary>
    /// <param name="Png">The site's watermark image, a PNG the server made itself</param>
    /// <param name="Position">One of <see cref="ClientGalleryWatermarkPositions"/></param>
    public sealed record PhotoMark(int Version, byte[] Png, string Position, int SizePercent, int OpacityPercent);

    /// <summary>The marked copies of one photo for one watermark version: the same widths as the clean ones</summary>
    public sealed record PhotoMarkedSet(int Version, IReadOnlyList<PhotoVariant> Variants, PhotoVariant? Jpeg)
    {
        public long Size => Variants.Sum(v => (long)v.Content.Length) + (Jpeg?.Content.Length ?? 0);
    }

    /// <param name="Width">Oriented pixel width of the original</param>
    /// <param name="MimeType">What the file really is, from its contents</param>
    /// <param name="CapturedAt">When the camera says it was taken, read before metadata is stripped; null when it doesn't say</param>
    /// <param name="Color">The image's average color as "#rrggbb"</param>
    public sealed record PhotoRenditions(int Width, int Height, string? MimeType, IReadOnlyList<PhotoVariant> Variants, PhotoVariant? Jpeg,
        DateTimeOffset? CapturedAt, string Color)
    {
        /// <summary>One set per mark asked for, in the order asked</summary>
        public IReadOnlyList<PhotoMarkedSet> Marked { get; init; } = [];
    }

    /// <summary>The PNG the server keeps for a site's watermark: made by it, never the upload itself</summary>
    /// <param name="Opaque">No pixel is transparent, so the mark is drawn as a box</param>
    public sealed record ClientGalleryWatermarkImage(byte[] Png, int Width, int Height, bool Opaque);

    /// <summary>
    /// Makes the watermark image the server keeps from what a photographer uploaded: a PNG or WebP of a sane
    /// size, decoded, its metadata dropped, scaled down (never up) and written again as PNG
    /// </summary>
    public interface IClientGalleryWatermarkImages
    {
        /// <summary>The image to keep, or the words that say why the upload can't be used</summary>
        Task<(ClientGalleryWatermarkImage? Image, string? Refusal)> PrepareAsync(byte[] upload, CancellationToken cancellationToken = default);
    }

    /// <summary>
    /// The wider call into the one image pipeline: display sizes in WebP, optionally a JPEG, and what the
    /// file says about itself. Everything made carries no EXIF, XMP or IPTC (the color profile is kept), and
    /// nothing is ever made wider than the original.
    /// </summary>
    public interface IPhotoRenditionProcessor
    {
        /// <exception cref="Exceptions.PhotoProcessingException">The stream is not a supported, sane image.</exception>
        Task<PhotoRenditions> RenderAsync(Stream original, PhotoRenditionRequest request, CancellationToken cancellationToken = default);
    }
}
