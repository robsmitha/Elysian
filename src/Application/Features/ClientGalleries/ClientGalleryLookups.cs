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
        public const string NoPhoto = "Some of these photos are not in this gallery. They may have been deleted. Nothing was changed.";

        /// <exception cref="NotFoundException">The current site has no such gallery</exception>
        public static async Task<ClientGallery> RequireGalleryAsync(this ElysianContext context, Guid galleryId, CancellationToken cancellationToken) =>
            await context.ClientGalleries.FirstOrDefaultAsync(g => g.GalleryId == galleryId, cancellationToken)
                ?? throw new NotFoundException(NoGallery);

        /// <exception cref="NotFoundException">The gallery has no such set</exception>
        public static async Task<ClientGallerySet> RequireSetAsync(this ElysianContext context, Guid galleryId, Guid setId, CancellationToken cancellationToken) =>
            await context.ClientGallerySets.FirstOrDefaultAsync(s => s.SetId == setId && s.GalleryId == galleryId, cancellationToken)
                ?? throw new NotFoundException(NoSet);

        // ---- Who is listed what
        //
        // The two queries below, and the few lines after them, are the only place anything that answers a
        // visitor names a set's Visibility or a photo's IsClientPrivate and IsHidden. Every public handler
        // asks here with the audience of the request in front of it, so "listed" means one thing everywhere:
        // the photo list, a download, a ZIP, a favorite, a note, a comment and every count. A test reads the
        // source and fails when another file that serves a visitor names one of the three.

        /// <summary>
        /// The sets of a gallery that an audience is listed: the public ones, and for a contact those that
        /// are for contacts only. A hidden set is listed to no visitor. Assign it to a local before using it
        /// inside another query.
        /// </summary>
        public static IQueryable<ClientGallerySet> ListedSets(this ElysianContext context, Guid galleryId, ClientGalleryAudience audience) =>
            audience == ClientGalleryAudience.Contact
                ? context.ClientGallerySets.Where(s => s.GalleryId == galleryId
                    && (s.Visibility == ClientGallerySetVisibility.Public || s.Visibility == ClientGallerySetVisibility.ClientOnly))
                : context.ClientGallerySets.Where(s => s.GalleryId == galleryId && s.Visibility == ClientGallerySetVisibility.Public);

        /// <summary>
        /// The photos of a gallery that an audience is listed: ready, not hidden, in a set that audience is
        /// listed, and for a guest not for contacts only. The same photos the photo list holds for that
        /// audience, so what can be downloaded, favorited or commented on is exactly what can be seen;
        /// anything else is not found, whatever its id. Assign it to a local before using it inside another query.
        /// </summary>
        public static IQueryable<ClientGalleryMedia> ListedMedia(this ElysianContext context, Guid galleryId, ClientGalleryAudience audience)
        {
            var sets = context.ListedSets(galleryId, audience);
            var media = context.ClientGalleryMedia.Where(m => m.GalleryId == galleryId && m.Status == ClientGalleryMediaStatus.Ready && !m.IsHidden
                && sets.Any(s => s.SetId == m.SetId));
            return audience == ClientGalleryAudience.Contact ? media : media.Where(m => !m.IsClientPrivate);
        }

        /// <summary>
        /// One listed photo as the photo list writes it. <see cref="ContactsOnly"/> is the photo's own choice;
        /// whether its set is for contacts only is the set's.
        /// </summary>
        public sealed record ListedPhoto(Guid MediaId, Guid SetId, int SortOrder, int? Width, int? Height, string? Color, int Version, string OriginalFileName,
            DateTimeOffset CreatedAt, bool ContactsOnly);

        /// <summary>What the photo list needs of each photo, and nothing else of the row</summary>
        public static IQueryable<ListedPhoto> ForList(this IQueryable<ClientGalleryMedia> media) => media.Select(m => new ListedPhoto(
            m.MediaId, m.SetId, m.SortOrder, m.Width, m.Height, m.Color, m.Version, m.OriginalFileName, m.CreatedAt, m.IsClientPrivate));

        /// <summary>
        /// The same answer as <see cref="ListedMedia"/>, for a photo and its set that are already in memory:
        /// for the photographer's own views, which show every photo and say which a visitor is listed.
        /// A test holds the two to the same answer for every combination.
        /// </summary>
        /// <param name="set">The photo's set, or null when it has gone</param>
        public static bool IsListedTo(this ClientGalleryMedia media, ClientGallerySet? set, ClientGalleryAudience audience)
        {
            if (set == null || media.Status != ClientGalleryMediaStatus.Ready || media.IsHidden)
            {
                return false;
            }
            return audience == ClientGalleryAudience.Contact
                ? set.Visibility is ClientGallerySetVisibility.Public or ClientGallerySetVisibility.ClientOnly
                : set.Visibility == ClientGallerySetVisibility.Public && !media.IsClientPrivate;
        }

        /// <summary>A set only contacts are listed</summary>
        public static bool IsContactsOnly(this ClientGallerySet set) => set.Visibility == ClientGallerySetVisibility.ClientOnly;

        /// <summary>
        /// Who a photo itself is shown to, as the admin app reads it: hidden wins over contacts only
        /// </summary>
        public static string VisibilityName(this ClientGalleryMedia media) => VisibilityName(media.IsHidden, media.IsClientPrivate);

        public static string VisibilityName(bool isHidden, bool isClientPrivate) =>
            isHidden ? ClientGalleryMediaVisibilities.Hidden
            : isClientPrivate ? ClientGalleryMediaVisibilities.Contacts
            : ClientGalleryMediaVisibilities.Everyone;

        /// <summary>
        /// Sets who a photo is shown to. One of the two flags at most is ever set by this.
        /// </summary>
        /// <returns>True when the photo was shown to someone else before</returns>
        public static bool SetVisibility(this ClientGalleryMedia media, string visibility)
        {
            var changed = media.VisibilityName() != visibility;
            media.IsHidden = visibility == ClientGalleryMediaVisibilities.Hidden;
            media.IsClientPrivate = visibility == ClientGalleryMediaVisibilities.Contacts;
            return changed;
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
            media.Width, media.Height, media.Color, media.Version, media.Status.Name(), media.ProcessingError, media.CapturedAt, media.VisibilityName());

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
                gallery.StoredBytes = Math.Max(0, gallery.StoredBytes - photo.OriginalSize - photo.DerivedSize - photo.MarkedSize);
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
