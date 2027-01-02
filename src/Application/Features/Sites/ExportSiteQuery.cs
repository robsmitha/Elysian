using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Sites
{
    public sealed record SiteExportPhoto(Guid Id, string Category, Guid? StoryId, int SortOrder, string? AltText, string FileName,
        long FileSize, int? Width, int? Height, double FocusX, double FocusY, string? OriginalUrl);

    public sealed record SiteExportStory(Guid Id, string Slug, string Category, string Title, string? Description, DateOnly? EventDate,
        string? VenueName, string? City, string? State, string Status, DateTimeOffset? PublishedAt, Guid? HeroPhotoId, string? SeoTitle,
        string? SeoDescription);

    public sealed record SiteExportSession(string Name, string Description, decimal? Price, int DurationMinutes, string? Location,
        string Collection, IReadOnlyList<string> Features, string? PortfolioCategory, Guid? CoverPhotoId, int SortOrder, bool IsBookable);

    public sealed record SiteExportVersion(int Version, DateTimeOffset PublishedAt, string TemplateKey, int TemplateVersion, SiteContentDocument Content);

    /// <param name="Visibility">Who the photo itself is shown to: "everyone", "contacts" or "hidden". Its set has its own.</param>
    public sealed record SiteExportClientGalleryPhoto(Guid Id, string FileName, long FileSize, int? Width, int? Height, DateTimeOffset? CapturedAt,
        string? OriginalUrl, string Visibility = Domain.Constants.ClientGalleryMediaVisibilities.Everyone);

    public sealed record SiteExportClientGallerySet(Guid Id, string Name, string? Description, int SortOrder, string Visibility,
        IReadOnlyList<SiteExportClientGalleryPhoto> Photos);

    public sealed record SiteExportClientGalleryContact(string Name, string Email, string? Phone, string Role);

    public sealed record SiteExportClientGalleryVisitor(string Email, string? Name, DateTimeOffset? RegisteredAt, DateTimeOffset FirstSeenAt,
        DateTimeOffset LastSeenAt);

    public sealed record SiteExportClientGalleryGift(string Email, int Count, string? Note, DateTimeOffset GivenAt);

    public sealed record SiteExportClientGalleryFavorite(string FileName, string? Note);

    /// <param name="SentAt">When the visitor sent the list to the photographer, or null when they have not</param>
    /// <param name="Message">What they wrote when sending it</param>
    public sealed record SiteExportClientGalleryList(string? Email, string? Name, string List, DateTimeOffset? SentAt, string? Message,
        IReadOnlyList<SiteExportClientGalleryFavorite> Photos);

    /// <param name="By">The visitor's email address, or "owner" for a reply written in the admin app</param>
    public sealed record SiteExportClientGalleryComment(string FileName, string? By, DateTimeOffset At, string Text);

    public sealed record SiteExportClientGallery(Guid Id, string Title, string Slug, string Status, DateOnly? EventDate, DateTimeOffset? ExpiresAt,
        IReadOnlyList<SiteExportClientGallerySet> Sets, IReadOnlyList<SiteExportClientGalleryContact>? Contacts = null,
        IReadOnlyList<SiteExportClientGalleryVisitor>? Visitors = null, IReadOnlyList<SiteExportClientGalleryGift>? Gifts = null,
        IReadOnlyList<SiteExportClientGalleryList>? Lists = null, IReadOnlyList<SiteExportClientGalleryComment>? Comments = null,
        bool Starred = false, ClientGalleryReminder? Reminder = null, string? Folder = null);

    /// <summary>A folder of galleries: its name, whether its page is shared and at what address, and the titles of the galleries in it</summary>
    public sealed record SiteExportClientGalleryFolder(string Name, bool Shared, string? Link, IReadOnlyList<string> Galleries);

    /// <summary>
    /// The site's current watermark for its client galleries: its settings, not its image (the photographer has
    /// their own logo). Null when there is none, or it was removed.
    /// </summary>
    public sealed record SiteExportClientGalleryWatermark(int Version, string Kind, string? Text, string? TextColor, string Position, int Size, int Opacity);

    /// <summary>A preset: the settings it starts a gallery with, by name</summary>
    public sealed record SiteExportClientGalleryPreset(string Name, bool IsDefault, ClientGalleryDesign Design, ClientGalleryPrivacy Privacy,
        ClientGalleryDownloads Downloads, ClientGalleryFavorites Favorites, ClientGalleryReminder Reminder, string Language, int? ExpiryDays,
        bool AccessCode, IReadOnlyList<string> SetNames);

    /// <summary>
    /// Everything of a site that its owner made, in one document: its wording as drafted and as published, its
    /// stories and sessions, which photo fills each spot, and every photo with a link to the file that was
    /// uploaded. The links are signed and stop working at <paramref name="LinksExpireAt"/>.
    ///
    /// Client galleries come with their sets and every photo's file name and a link to the file as uploaded;
    /// with each gallery come its contact list, the visitors who gave an email address, the extra downloads
    /// that were given, visitors' lists of favorites with their notes, and the comments on its photos, its star,
    /// its reminder and its folder. The site's presets come with their settings, and its folders with their links
    /// and galleries. Access codes, download PINs, replacements and copies still on their way, and visitors who
    /// gave no address do not.
    ///
    /// Left out on purpose: bookings and messages from visitors (they are in the owner's calendar and inbox,
    /// not here), connected accounts' tokens, and who has access.
    /// </summary>
    public sealed record SiteExport(string Identifier, string? Name, string? Template, int? TemplateVersion, DateTimeOffset ExportedAt,
        DateTimeOffset? LinksExpireAt, IReadOnlyList<string> Addresses, SiteContentDocument? Draft, IReadOnlyList<SiteExportVersion> Published,
        IReadOnlyList<SiteExportStory> Stories, IReadOnlyList<SiteExportSession> Sessions, IReadOnlyDictionary<string, Guid> Placements,
        IReadOnlyList<SiteExportPhoto> Photos, IReadOnlyList<SiteExportClientGallery>? ClientGalleries = null,
        IReadOnlyList<SiteExportClientGalleryPreset>? ClientGalleryPresets = null, IReadOnlyList<SiteExportClientGalleryFolder>? ClientGalleryFolders = null,
        SiteExportClientGalleryWatermark? ClientGalleryWatermark = null);

    /// <summary>
    /// The current tenant's export. For an owner taking a copy, and for the platform before a site is deleted.
    /// </summary>
    [Authorize(Policy = PolicyNames.SitePublish)]
    [Elysian.Domain.Platforms.NotInSandbox("Your site can't be downloaded")]
    public record ExportSiteQuery : IRequest<SiteExport>;

    public class ExportSiteQueryHandler(ElysianContext context, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        TimeProvider timeProvider, IPhotoStorage? photoStorage = null, IClientGalleryStorage? galleryStorage = null)
        : IRequestHandler<ExportSiteQuery, SiteExport>
    {
        /// <summary>Long enough to download a library; short enough that a forgotten file is soon harmless</summary>
        public static readonly TimeSpan LinkLifetime = TimeSpan.FromHours(24);

        public async Task<SiteExport> Handle(ExportSiteQuery request, CancellationToken cancellationToken)
        {
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!;
            var now = timeProvider.GetUtcNow();

            var draft = await context.SiteContentDrafts.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
            var versions = await context.SiteContentVersions.AsNoTracking().OrderBy(v => v.Version).ToListAsync(cancellationToken);
            var stories = await context.Stories.AsNoTracking().OrderBy(s => s.Category).ThenBy(s => s.Slug).ToListAsync(cancellationToken);
            var sessions = await context.ProductSessions.AsNoTracking().Where(s => !s.IsSample).Include(s => s.Product).OrderBy(s => s.SortOrder).ToListAsync(cancellationToken);
            var placements = await context.Placements.AsNoTracking().ToListAsync(cancellationToken);
            var photos = await context.Photos.AsNoTracking().OrderBy(p => p.Category).ThenBy(p => p.SortOrder).ToListAsync(cancellationToken);
            var addresses = await context.TenantDomains.AsNoTracking().OrderByDescending(d => d.IsPrimary).ThenBy(d => d.Host).Select(d => d.Host).ToListAsync(cancellationToken);

            var exported = new List<SiteExportPhoto>(photos.Count);
            foreach (var photo in photos)
            {
                var link = photoStorage == null || string.IsNullOrEmpty(photo.OriginalBlobName)
                    ? null
                    : (await photoStorage.CreateOriginalDownloadUriAsync(photo.OriginalBlobName, LinkLifetime, cancellationToken)).ToString();
                exported.Add(new SiteExportPhoto(photo.PhotoId, photo.Category, photo.StoryId, photo.SortOrder, photo.AltText, photo.OriginalFileName,
                    photo.OriginalFileSize, photo.Width, photo.Height, photo.FocusX, photo.FocusY, link));
            }

            var galleries = await ExportGalleriesAsync(cancellationToken);
            var links = (photoStorage != null && exported.Count > 0)
                || galleries.Any(g => g.Sets.Any(s => s.Photos.Any(p => p.OriginalUrl != null)));

            return new SiteExport(
                tenant.Identifier!, tenant.Name, tenant.TemplateKey, tenant.TemplateVersion, now,
                links ? now.Add(LinkLifetime) : null,
                addresses,
                draft == null ? null : SiteContentDocument.FromJson(draft.Json),
                [.. versions.Select(v => new SiteExportVersion(v.Version, v.CreatedAt, v.TemplateKey, v.TemplateVersion, SiteContentDocument.FromJson(v.Json)))],
                [.. stories.Select(s => new SiteExportStory(s.StoryId, s.Slug, s.Category, s.Title, s.Description, s.EventDate, s.VenueName, s.City, s.State,
                    s.Status.ToString(), s.PublishedAt, s.HeroPhotoId, s.SeoTitle, s.SeoDescription))],
                [.. sessions.Select(s => new SiteExportSession(s.Product.Name, s.Product.Description, s.Product.Price, s.DurationMinutes, s.Location,
                    s.Collection, s.Features, s.PortfolioCategory, s.CoverPhotoId, s.SortOrder, s.IsBookable))],
                placements.GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.First().PhotoId),
                exported,
                galleries,
                await ExportPresetsAsync(cancellationToken),
                await ExportFoldersAsync(cancellationToken),
                await ExportWatermarkAsync(cancellationToken));
        }

        private async Task<SiteExportClientGalleryWatermark?> ExportWatermarkAsync(CancellationToken cancellationToken)
        {
            var current = await context.ClientGalleryWatermarks.AsNoTracking().OrderByDescending(w => w.Version).FirstOrDefaultAsync(cancellationToken);
            return current == null || current.Kind == ClientGalleryWatermarkKinds.None
                ? null
                : new SiteExportClientGalleryWatermark(current.Version, current.Kind, current.Text, current.TextColor, current.Position,
                    current.SizePercent, current.OpacityPercent);
        }

        private async Task<IReadOnlyList<SiteExportClientGalleryPreset>> ExportPresetsAsync(CancellationToken cancellationToken)
        {
            var presets = await context.ClientGalleryPresets.AsNoTracking()
                .OrderByDescending(p => p.IsDefault).ThenBy(p => p.Name)
                .ToListAsync(cancellationToken);
            return [.. presets.Select(p => new SiteExportClientGalleryPreset(p.Name, p.IsDefault, p.Design, p.Privacy, p.Downloads, p.Favorites, p.Reminder,
                p.Language, p.ExpiryDays, p.AccessCode, p.SetNames))];
        }

        private async Task<IReadOnlyList<SiteExportClientGallery>> ExportGalleriesAsync(CancellationToken cancellationToken)
        {
            var galleries = await context.ClientGalleries.AsNoTracking().OrderBy(g => g.CreatedAt).ToListAsync(cancellationToken);
            if (galleries.Count == 0)
            {
                return [];
            }
            var sets = await context.ClientGallerySets.AsNoTracking().OrderBy(s => s.SortOrder).ToListAsync(cancellationToken);
            // A replacement or a copy on its way is not a photo yet (a finished copy has no CopyOfMediaId)
            var media = await context.ClientGalleryMedia.AsNoTracking().Where(m => m.ReplacesMediaId == null && m.CopyOfMediaId == null)
                .OrderBy(m => m.SortOrder).ToListAsync(cancellationToken);
            var folders = await context.ClientGalleryFolders.AsNoTracking().ToDictionaryAsync(f => f.FolderId, f => f.Name, cancellationToken);

            var contacts = await context.ClientGalleryContacts.AsNoTracking().OrderBy(c => c.Name).ToListAsync(cancellationToken);
            var visitors = await context.ClientGalleryVisitors.AsNoTracking().Where(v => v.Email != null).OrderBy(v => v.FirstSeenAt).ToListAsync(cancellationToken);
            var gifts = await context.ClientGalleryDownloadGrants.AsNoTracking().OrderBy(g => g.CreatedAt).ToListAsync(cancellationToken);

            // Lists and comments, each about photos that still exist
            var visitorsById = await context.ClientGalleryVisitors.AsNoTracking().ToDictionaryAsync(v => v.VisitorId, cancellationToken);
            var fileNames = media.ToDictionary(m => m.MediaId, m => m.OriginalFileName);
            var lists = await context.ClientGalleryFavoriteLists.AsNoTracking().OrderBy(l => l.CreatedAt).ToListAsync(cancellationToken);
            var favorites = (await context.ClientGalleryFavorites.AsNoTracking().OrderBy(f => f.FavoriteId).ToListAsync(cancellationToken)).ToLookup(f => f.ListId);
            var comments = await context.ClientGalleryComments.AsNoTracking().OrderBy(c => c.CreatedAt).ToListAsync(cancellationToken);

            var photos = new Dictionary<Guid, List<SiteExportClientGalleryPhoto>>();
            foreach (var photo in media)
            {
                // Only a file that has been measured is known to be there to link to
                var link = galleryStorage == null || photo.OriginalSize == 0
                    ? null
                    : (await galleryStorage.CreateOriginalDownloadUriAsync(photo.OriginalBlobName, LinkLifetime, photo.OriginalFileName,
                        photo.MimeType ?? "application/octet-stream", cancellationToken)).ToString();
                if (!photos.TryGetValue(photo.SetId, out var list))
                {
                    photos[photo.SetId] = list = [];
                }
                list.Add(new SiteExportClientGalleryPhoto(photo.MediaId, photo.OriginalFileName, photo.OriginalSize, photo.Width, photo.Height, photo.CapturedAt, link,
                    photo.VisibilityName()));
            }

            return [.. galleries.Select(g => new SiteExportClientGallery(g.GalleryId, g.Title, g.Slug, g.Status.ToString(), g.EventDate, g.ExpiresAt,
                [.. sets.Where(s => s.GalleryId == g.GalleryId).Select(s => new SiteExportClientGallerySet(s.SetId, s.Name, s.Description, s.SortOrder,
                    s.Visibility.ToString(), photos.GetValueOrDefault(s.SetId) ?? [])) ],
                [.. contacts.Where(c => c.GalleryId == g.GalleryId).Select(c => new SiteExportClientGalleryContact(c.Name, c.Email, c.Phone, c.Role))],
                [.. visitors.Where(v => v.GalleryId == g.GalleryId).Select(v => new SiteExportClientGalleryVisitor(v.Email!, v.Name, v.RegisteredAt, v.FirstSeenAt, v.LastSeenAt))],
                [.. gifts.Where(x => x.GalleryId == g.GalleryId).Select(x => new SiteExportClientGalleryGift(x.Email, x.Count, x.Reference, x.CreatedAt))],
                [.. lists.Where(l => l.GalleryId == g.GalleryId).Select(l => new SiteExportClientGalleryList(
                    visitorsById.GetValueOrDefault(l.VisitorId)?.Email, visitorsById.GetValueOrDefault(l.VisitorId)?.Name, l.Name, l.SubmittedAt, l.SubmitMessage,
                    [.. favorites[l.ListId].Where(f => fileNames.ContainsKey(f.MediaId)).Select(f => new SiteExportClientGalleryFavorite(fileNames[f.MediaId], f.Note))]))],
                [.. comments.Where(c => c.GalleryId == g.GalleryId && fileNames.ContainsKey(c.MediaId)).Select(c => new SiteExportClientGalleryComment(
                    fileNames[c.MediaId], c.ByOwner ? "owner" : c.Email, c.CreatedAt, c.Text))],
                g.IsStarred, g.Reminder, g.FolderId is Guid folderId ? folders.GetValueOrDefault(folderId) : null))];
        }

        private async Task<IReadOnlyList<SiteExportClientGalleryFolder>> ExportFoldersAsync(CancellationToken cancellationToken)
        {
            var folders = await context.ClientGalleryFolders.AsNoTracking().OrderBy(f => f.Name).ToListAsync(cancellationToken);
            if (folders.Count == 0)
            {
                return [];
            }
            var host = await context.SiteHostAsync(cancellationToken);
            var titles = (await context.ClientGalleries.AsNoTracking().Where(g => g.FolderId != null)
                    .OrderBy(g => g.CreatedAt).Select(g => new { g.FolderId, g.Title }).ToListAsync(cancellationToken))
                .ToLookup(g => g.FolderId!.Value, g => g.Title);
            return [.. folders.Select(f => new SiteExportClientGalleryFolder(f.Name, f.IsShared, ClientGalleryFolderLookups.Link(f, host), [.. titles[f.FolderId]]))];
        }
    }
}
