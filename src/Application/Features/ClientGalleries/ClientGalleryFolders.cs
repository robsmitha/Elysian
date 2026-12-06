using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries
{
    /// <summary>
    /// Finding a folder for the admin requests, and what the admin app is told of one. Every lookup goes
    /// through the tenant's own context, so another site's folder is simply not found.
    /// </summary>
    public static class ClientGalleryFolderLookups
    {
        public const string NoFolder = "No matching folder found. The ID may be incorrect, or the folder has been deleted.";
        public const string NameRequired = "Give the folder a name.";
        public static readonly string NameTooLong = $"A folder's name can be up to {ClientGalleryFolder.MaxName} characters.";

        public static string TooMany(int max) => $"A site can keep up to {max} folders. Delete one you no longer use to make another.";

        /// <exception cref="NotFoundException">The current site has no such folder</exception>
        public static async Task<ClientGalleryFolder> RequireFolderAsync(this ElysianContext context, Guid folderId, CancellationToken cancellationToken) =>
            await context.ClientGalleryFolders.FirstOrDefaultAsync(f => f.FolderId == folderId, cancellationToken)
                ?? throw new NotFoundException(NoFolder);

        /// <summary>A slug no other folder of the site has: ten random characters, made as a gallery's are</summary>
        public static async Task<string> NewSlugAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            string slug;
            do
            {
                slug = ClientGallerySlugs.Generate();
            }
            while (await context.ClientGalleryFolders.AnyAsync(f => f.Slug == slug, cancellationToken));
            return slug;
        }

        /// <summary>The address the platform itself uses for the site, or null while it has none</summary>
        public static Task<string?> SiteHostAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            context.TenantDomains.AsNoTracking()
                .OrderByDescending(d => d.IsPrimary).ThenBy(d => d.Host)
                .Select(d => d.Host)
                .FirstOrDefaultAsync(cancellationToken);

        public static string? Link(ClientGalleryFolder folder, string? host) =>
            folder.IsShared && host != null ? $"{TenantHosts.Url(host)}/g/f/{folder.Slug}" : null;

        public static async Task<ClientGalleryFolderModel> ToModelAsync(this ElysianContext context, ClientGalleryFolder folder, CancellationToken cancellationToken)
        {
            var galleries = await context.ClientGalleries.CountAsync(g => g.FolderId == folder.FolderId, cancellationToken);
            return new ClientGalleryFolderModel(folder.FolderId, folder.Name, folder.IsShared, Link(folder, await context.SiteHostAsync(cancellationToken)), galleries);
        }
    }

    /// <summary>
    /// Builds a shared folder's document: what the edge draws its page from. Each gallery on it is described
    /// as its own head describes it, and only galleries that are published and not closed are listed, so the
    /// page shows nothing that each gallery's own link does not already show before its code.
    /// </summary>
    public class ClientGalleryFolderDocuments(ElysianContext context, ClientGalleryHeadBuilder heads, IOptions<ClientGallerySettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider)
    {
        public async Task<ClientGalleryFolderDocumentModel> BuildAsync(ClientGalleryFolder folder, CancellationToken cancellationToken)
        {
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
            var now = timeProvider.GetUtcNow();
            var most = Math.Max(0, settings.Value.FolderPageMaxGalleries);

            // Newest event first; a gallery with no date after those that have one; then the newest made
            var galleries = await context.ClientGalleries.AsNoTracking()
                .Where(g => g.FolderId == folder.FolderId && g.Status == ClientGalleryStatus.Published && (g.ExpiresAt == null || g.ExpiresAt > now))
                .OrderBy(g => g.EventDate == null)
                .ThenByDescending(g => g.EventDate)
                .ThenByDescending(g => g.CreatedAt)
                .Take(most)
                .ToListAsync(cancellationToken);
            var covers = await heads.CoversAsync(galleries, cancellationToken);

            return new ClientGalleryFolderDocumentModel(tenant, folder.Slug, folder.FolderId, folder.HeadVersion, folder.Name,
                [.. galleries.Select(g => new ClientGalleryFolderEntryModel(g.Slug, g.Title, g.EventDate, g.ExpiresAt?.UtcDateTime, covers.GetValueOrDefault(g.GalleryId)))]);
        }
    }
}
