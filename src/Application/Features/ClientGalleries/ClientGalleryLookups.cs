using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.ClientGalleries
{
    /// <summary>
    /// Finding a gallery and its parts for the admin requests. Every lookup goes through the tenant's own
    /// context, so another site's gallery is simply not found.
    /// </summary>
    public static class ClientGalleryLookups
    {
        public const string NoGallery = "No matching gallery found. The ID may be incorrect, or the gallery has been deleted.";
        public const string NoSet = "No matching set found in this gallery. The ID may be incorrect, or the set has been deleted.";

        /// <exception cref="NotFoundException">The current site has no such gallery</exception>
        public static async Task<ClientGallery> RequireGalleryAsync(this ElysianContext context, Guid galleryId, CancellationToken cancellationToken) =>
            await context.ClientGalleries.FirstOrDefaultAsync(g => g.GalleryId == galleryId, cancellationToken)
                ?? throw new NotFoundException(NoGallery);

        /// <exception cref="NotFoundException">The gallery has no such set</exception>
        public static async Task<ClientGallerySet> RequireSetAsync(this ElysianContext context, Guid galleryId, Guid setId, CancellationToken cancellationToken) =>
            await context.ClientGallerySets.FirstOrDefaultAsync(s => s.SetId == setId && s.GalleryId == galleryId, cancellationToken)
                ?? throw new NotFoundException(NoSet);

        /// <summary>
        /// The photos of a gallery that a visitor who may view it is listed: ready, not hidden, not private
        /// to the client, in a set that is public. The same photos the public photo list holds, so what can
        /// be favorited or commented on is exactly what can be seen; anything else is not found, whatever
        /// its id. Assign it to a local before using it inside another query.
        /// </summary>
        public static IQueryable<ClientGalleryMedia> ListedMedia(this ElysianContext context, Guid galleryId)
        {
            var sets = context.ClientGallerySets.Where(s => s.GalleryId == galleryId && s.Visibility == ClientGallerySetVisibility.Public);
            return context.ClientGalleryMedia.Where(m => m.GalleryId == galleryId && m.Status == ClientGalleryMediaStatus.Ready && !m.IsHidden
                && !m.IsClientPrivate && sets.Any(s => s.SetId == m.SetId));
        }

        /// <summary>
        /// Saves what is tracked and, with it, adds to a gallery's stored total (and marks its content changed).
        /// Many photos of one gallery are processed at the same moment, each in its own request, so the total
        /// is changed by the database in one statement ("add this much") and never written back from a
        /// number read earlier, which would lose the others' additions. Both happen or neither does.
        /// </summary>
        public static async Task SaveWithGalleryTotalsAsync(this ElysianContext context, ClientGallery gallery, long bytes, bool contentChanged,
            CancellationToken cancellationToken)
        {
            if (!context.Database.IsRelational())
            {
                // The in-memory database tests run on can't run a set-based update; nothing is concurrent there
                gallery.StoredBytes = Math.Max(0, gallery.StoredBytes + bytes);
                gallery.ContentVersion += contentChanged ? 1 : 0;
                await context.SaveChangesAsync(cancellationToken);
                return;
            }

            var step = contentChanged ? 1 : 0;
            var galleryId = gallery.GalleryId;
            var strategy = context.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                await context.SaveChangesAsync(cancellationToken);
                await context.ClientGalleries.Where(g => g.GalleryId == galleryId).ExecuteUpdateAsync(set => set
                    .SetProperty(g => g.StoredBytes, g => g.StoredBytes + bytes < 0 ? 0 : g.StoredBytes + bytes)
                    .SetProperty(g => g.ContentVersion, g => g.ContentVersion + step), cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            });

            // What this request holds in memory is now behind the row; bring it level without marking it changed
            await context.Entry(gallery).ReloadAsync(cancellationToken);
        }

        public static string Name(this ClientGalleryMediaStatus status) => status.ToString().ToLowerInvariant();

        public static ClientGalleryMediaItemModel ToModel(this ClientGalleryMedia media) => new(
            media.MediaId, media.SetId, media.OriginalFileName, media.OriginalSize > 0 ? media.OriginalSize : media.DeclaredSize,
            media.Width, media.Height, media.Color, media.Version, media.Status.Name(), media.ProcessingError, media.CapturedAt);

        /// <summary>
        /// Marks photos deleted and takes what they held off their gallery's total. Tracked, not saved.
        /// A photo that was the cover leaves the gallery without one.
        /// </summary>
        /// <returns>True when the gallery lost its cover, so its head has changed</returns>
        public static bool SoftDelete(this ClientGallery gallery, IReadOnlyCollection<ClientGalleryMedia> media)
        {
            var lostCover = false;
            foreach (var photo in media)
            {
                photo.IsDeleted = true;
                gallery.StoredBytes = Math.Max(0, gallery.StoredBytes - photo.OriginalSize - photo.DerivedSize);
                if (gallery.CoverMediaId == photo.MediaId)
                {
                    gallery.CoverMediaId = null;
                    gallery.HeadVersion++;
                    lostCover = true;
                }
            }
            if (media.Count > 0)
            {
                gallery.ContentVersion++;
            }
            return lostCover;
        }
    }
}
