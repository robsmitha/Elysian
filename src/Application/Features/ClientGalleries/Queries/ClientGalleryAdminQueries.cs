using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.Photos;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries.Queries
{
    /// <summary>
    /// Every client gallery of the site, newest first
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleriesQuery : IRequest<IReadOnlyList<ClientGalleryListItemModel>>;

    public class GetClientGalleriesQueryHandler(ElysianContext context, ClientGalleryHeads heads)
        : IRequestHandler<GetClientGalleriesQuery, IReadOnlyList<ClientGalleryListItemModel>>
    {
        public async Task<IReadOnlyList<ClientGalleryListItemModel>> Handle(GetClientGalleriesQuery request, CancellationToken cancellationToken)
        {
            var galleries = await context.ClientGalleries.AsNoTracking().OrderByDescending(g => g.CreatedAt).ToListAsync(cancellationToken);
            var covers = await heads.CoversAsync(galleries, cancellationToken);

            // One grouped count for the whole list, not a query per gallery. A replacement on its way is not a photo yet.
            var photos = await context.ClientGalleryMedia
                .Where(m => m.ReplacesMediaId == null)
                .GroupBy(m => m.GalleryId)
                .Select(g => new { GalleryId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.GalleryId, g => g.Count, cancellationToken);

            // A gallery moved into a folder at the moment the folder was deleted is in no folder
            var folders = (await context.ClientGalleryFolders.Select(f => f.FolderId).ToListAsync(cancellationToken)).ToHashSet();

            return [.. galleries.Select(g => new ClientGalleryListItemModel(g.GalleryId, g.Title, g.Slug, ClientGalleryHeads.StatusName(g.Status),
                g.EventDate, g.ExpiresAt, covers.GetValueOrDefault(g.GalleryId), photos.GetValueOrDefault(g.GalleryId), g.StoredBytes, g.CreatedAt, g.IsStarred,
                g.FolderId is Guid folderId && folders.Contains(folderId) ? folderId : null))];
        }
    }

    /// <summary>
    /// Everything about one gallery: its fields, its sets with how many photos each holds, its public link
    /// and the site's storage
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryQuery(Guid GalleryId) : IRequest<ClientGalleryDetailModel>;

    public class GetClientGalleryQueryHandler(ElysianContext context, ClientGalleryHeads heads, StorageQuota? quota = null, ClientGalleryMarks? marks = null)
        : IRequestHandler<GetClientGalleryQuery, ClientGalleryDetailModel>
    {
        public async Task<ClientGalleryDetailModel> Handle(GetClientGalleryQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            return await context.ToDetailAsync(gallery, heads, quota, cancellationToken, marks);
        }
    }

    /// <summary>
    /// How much of its client-gallery allowance the site has used
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryStorageQuery : IRequest<ClientGalleryStorageModel>;

    public class GetClientGalleryStorageQueryHandler(StorageQuota quota) : IRequestHandler<GetClientGalleryStorageQuery, ClientGalleryStorageModel>
    {
        public Task<ClientGalleryStorageModel> Handle(GetClientGalleryStorageQuery request, CancellationToken cancellationToken) =>
            quota.DeliveryUsageAsync(cancellationToken);
    }

    /// <summary>
    /// A gallery's photos for the admin app, in every state, set by set in their order. A replacement on its
    /// way is not listed as a photo: the photo it replaces carries it as "replacing".
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryAdminMediaQuery(Guid GalleryId) : IRequest<ClientGalleryAdminMediaModel>;

    public class GetClientGalleryAdminMediaQueryHandler(ElysianContext context, IClientGalleryMediaUrls urls, IOptions<ClientGallerySettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider)
        : IRequestHandler<GetClientGalleryAdminMediaQuery, ClientGalleryAdminMediaModel>
    {
        public async Task<ClientGalleryAdminMediaModel> Handle(GetClientGalleryAdminMediaQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            var setOrder = await context.ClientGallerySets.AsNoTracking()
                .Where(s => s.GalleryId == gallery.GalleryId)
                .ToDictionaryAsync(s => s.SetId, s => s.SortOrder, cancellationToken);
            var all = await context.ClientGalleryMedia.AsNoTracking()
                .Where(m => m.GalleryId == gallery.GalleryId)
                .ToListAsync(cancellationToken);
            var media = all.Where(m => m.ReplacesMediaId == null);
            // At most one on its way for each photo; should two ever be, the newest is the one that counts
            var replacing = all.Where(m => m.ReplacesMediaId != null)
                .GroupBy(m => m.ReplacesMediaId!.Value)
                .ToDictionary(g => g.Key, g => g.OrderByDescending(m => m.CreatedAt).First());

            // Photos of this gallery on their way to another: a move not yet made. Few at any time across the site.
            var moves = await context.ClientGalleryMedia.AsNoTracking()
                .Where(m => m.MovesSource && m.CopyOfMediaId != null)
                .Select(m => new { Source = m.CopyOfMediaId!.Value, m.GalleryId })
                .ToListAsync(cancellationToken);
            var ownIds = all.Select(m => m.MediaId).ToHashSet();
            moves = [.. moves.Where(m => ownIds.Contains(m.Source))];
            var targets = moves.Select(m => m.GalleryId).Distinct().ToList();
            var titles = targets.Count == 0 ? [] : await context.ClientGalleries.AsNoTracking()
                .Where(g => targets.Contains(g.GalleryId))
                .ToDictionaryAsync(g => g.GalleryId, g => g.Title, cancellationToken);
            var moving = moves.Where(m => titles.ContainsKey(m.GalleryId))
                .GroupBy(m => m.Source)
                .ToDictionary(g => g.Key, g => titles[g.First().GalleryId]);

            return new ClientGalleryAdminMediaModel(
                urls.Base(tenant, gallery.GalleryId),
                urls.Sign(tenant, gallery.GalleryId, timeProvider.GetUtcNow()),
                [.. settings.Value.VariantWidths.Order()],
                [.. media.OrderBy(m => setOrder.GetValueOrDefault(m.SetId)).ThenBy(m => m.SetId).ThenBy(m => m.SortOrder).ThenBy(m => m.CreatedAt)
                    .Select(m => m.ToModel() with
                    {
                        Replacing = replacing.GetValueOrDefault(m.MediaId) is { } next
                            ? new ClientGalleryReplacingModel(next.Status.Name(), next.OriginalFileName, next.ProcessingError)
                            : null,
                        Copying = m.CopyOfMediaId != null,
                        Moving = moving.GetValueOrDefault(m.MediaId),
                    })]);
        }
    }

    public static class ClientGalleryDetails
    {

        /// <summary>
        /// The download settings as the admin app reads them: the stored group, the PIN from its own column
        /// and the sets that are switched off
        /// </summary>
        public static ClientGalleryDownloadsModel ToDownloadsModel(this ClientGallery gallery, IEnumerable<ClientGallerySet> sets) =>
            new(gallery.Downloads.Enabled, gallery.Downloads.Photo, gallery.Downloads.Gallery, gallery.Downloads.RequirePin, gallery.DownloadPin,
                gallery.Downloads.ContactsOnly, gallery.Downloads.Limit, [.. sets.Where(s => !s.CanDownload).Select(s => s.SetId)],
                // Always said, true or false, whatever the row holds
                gallery.Downloads.Marks);

        public static async Task<ClientGalleryDetailModel> ToDetailAsync(this ElysianContext context, ClientGallery gallery, ClientGalleryHeads heads,
            StorageQuota? quota, CancellationToken cancellationToken, ClientGalleryMarks? marks = null)
        {
            var watermark = marks == null
                ? null
                : (await marks.StatesAsync([gallery], await marks.CurrentAsync(cancellationToken), cancellationToken))[gallery.GalleryId];

            var sets = await context.ClientGallerySets.AsNoTracking()
                .Where(s => s.GalleryId == gallery.GalleryId)
                .OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedAt)
                .ToListAsync(cancellationToken);
            var counts = await context.ClientGalleryMedia
                .Where(m => m.GalleryId == gallery.GalleryId && m.ReplacesMediaId == null)
                .GroupBy(m => m.SetId)
                .Select(g => new { SetId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.SetId, g => g.Count, cancellationToken);

            // The address the platform itself uses for the site; a site with none yet has no link to give
            var host = await context.TenantDomains.AsNoTracking()
                .OrderByDescending(d => d.IsPrimary).ThenBy(d => d.Host)
                .Select(d => d.Host)
                .FirstOrDefaultAsync(cancellationToken);

            // A folder deleted at the moment the gallery was put in it is no folder
            var folder = gallery.FolderId is Guid folderId && await context.ClientGalleryFolders.AnyAsync(f => f.FolderId == folderId, cancellationToken)
                ? gallery.FolderId : null;

            var cover = (await heads.CoversAsync([gallery], cancellationToken)).GetValueOrDefault(gallery.GalleryId);
            var storage = quota != null
                ? await quota.DeliveryUsageAsync(cancellationToken)
                : new ClientGalleryStorageModel(await context.ClientGalleries.SumAsync(g => (long?)g.StoredBytes, cancellationToken) ?? 0, null,
                    await context.ClientGalleries.CountAsync(cancellationToken));

            return new ClientGalleryDetailModel(gallery.GalleryId, gallery.Title, gallery.Slug, ClientGalleryHeads.StatusName(gallery.Status),
                gallery.EventDate, gallery.ExpiresAt, gallery.AccessCode, gallery.Language, gallery.CoverMediaId, gallery.CoverFocusX, gallery.CoverFocusY,
                cover, gallery.Design,
                [.. sets.Select(s => new ClientGallerySetModel(s.SetId, s.Name, s.Description, s.SortOrder, s.Visibility.ToString().ToLowerInvariant(),
                    s.CanDownload, counts.GetValueOrDefault(s.SetId), s.FavoriteLimit))],
                host == null ? null : $"{TenantHosts.Url(host)}/g/{gallery.Slug}",
                counts.Values.Sum(), gallery.StoredBytes, storage, gallery.CreatedAt, gallery.PublishedAt,
                // "sharing" and "watermark" are always said, true or false, whatever the row holds
                gallery.ToDownloadsModel(sets), gallery.Privacy with { Sharing = gallery.Privacy.Shares, Watermark = gallery.Privacy.Marks }, gallery.Favorites,
                gallery.IsStarred, gallery.Reminder, FolderId: folder, Watermark: watermark);
        }
    }
}
