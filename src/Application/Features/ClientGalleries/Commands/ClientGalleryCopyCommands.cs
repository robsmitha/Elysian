using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.Photos;
using Elysian.Application.Features.Platform;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    /// <summary>What the photographer reads about a move or a copy</summary>
    public static class ClientGalleryCopies
    {
        public const string NotReady = "Only photos that have finished processing can be copied or moved.";
        public const string BeingMoved = "Some of these photos are already being moved.";
        public const string MoveInside = "To move photos within this gallery, choose their new set. Nothing needs copying.";
        public const string SourceGone = "The photo was deleted before it could be copied.";
        public const string Unexpected = "Copying failed unexpectedly. It will be tried again automatically; use Retry if it stays failed.";
    }

    // ---- Inside one gallery

    /// <summary>
    /// Moves photos to another set of the same gallery: each goes to the end of that set, in the order they
    /// were in. No file is touched; favorites, comments and the cover stay. All or nothing: every photo named
    /// is one of this gallery's.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record MoveClientGalleryMediaCommand(Guid GalleryId, List<Guid> MediaIds, Guid SetId) : IRequest<ClientGalleryMovedModel>;

    public class MoveClientGalleryMediaCommandValidator : ClientGalleryMediaIdsValidator<MoveClientGalleryMediaCommand>
    {
        public MoveClientGalleryMediaCommandValidator() => Ids(v => v.MediaIds);
    }

    public class MoveClientGalleryMediaCommandHandler(ElysianContext context) : IRequestHandler<MoveClientGalleryMediaCommand, ClientGalleryMovedModel>
    {
        public async Task<ClientGalleryMovedModel> Handle(MoveClientGalleryMediaCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var set = await context.RequireSetAsync(gallery.GalleryId, request.SetId, cancellationToken);

            // Photos of this gallery, never a replacement on its way: an id from anywhere else refuses the lot
            var ids = request.MediaIds.Distinct().ToList();
            var photos = await context.ClientGalleryMedia
                .Where(m => m.GalleryId == gallery.GalleryId && ids.Contains(m.MediaId) && m.ReplacesMediaId == null)
                .ToListAsync(cancellationToken);
            if (photos.Count != ids.Count)
            {
                throw new NotFoundException(ClientGalleryLookups.NoPhoto);
            }

            var setOrder = await context.ClientGallerySets.Where(s => s.GalleryId == gallery.GalleryId)
                .ToDictionaryAsync(s => s.SetId, s => s.SortOrder, cancellationToken);
            var moving = photos.Where(p => p.SetId != set.SetId)
                .OrderBy(p => setOrder.GetValueOrDefault(p.SetId)).ThenBy(p => p.SetId).ThenBy(p => p.SortOrder).ThenBy(p => p.CreatedAt)
                .ToList();
            if (moving.Count == 0)
            {
                return new ClientGalleryMovedModel(0);
            }

            var next = (await context.ClientGalleryMedia.Where(m => m.SetId == set.SetId).MaxAsync(m => (int?)m.SortOrder, cancellationToken) ?? -1) + 1;
            foreach (var photo in moving)
            {
                photo.SetId = set.SetId;
                photo.SortOrder = next++;
            }
            gallery.ContentVersion++;
            await context.SaveChangesAsync(cancellationToken);
            return new ClientGalleryMovedModel(moving.Count);
        }
    }

    // ---- To another gallery, or a copy

    /// <summary>
    /// Copies photos into a set of any gallery of this site, this one included; with <paramref name="Move"/>,
    /// into another gallery, and each leaves this one when its copy is made. One save writes a new row per
    /// photo in the destination (processing, at the end of the set in the order they were in, holding the
    /// photo's size against the allowance), then one copy-media job each does the copying.
    ///
    /// Every photo is one of this gallery's and ready, or nothing is done. A copy must fit in the allowance;
    /// a move frees what it takes, so it is not checked. A photo already being moved is refused.
    /// </summary>
    /// <param name="ToGalleryId">A gallery of this site; for a move, not this one</param>
    /// <param name="ToSetId">One of its sets</param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record CopyClientGalleryMediaCommand(Guid GalleryId, List<Guid> MediaIds, Guid ToGalleryId, Guid ToSetId, bool Move = false)
        : IRequest<ClientGalleryCopyQueuedModel>;

    public class CopyClientGalleryMediaCommandValidator : ClientGalleryMediaIdsValidator<CopyClientGalleryMediaCommand>
    {
        public CopyClientGalleryMediaCommandValidator()
        {
            Ids(v => v.MediaIds);
            RuleFor(v => v.Move).Must((v, move) => !move || v.ToGalleryId != v.GalleryId).WithMessage(ClientGalleryCopies.MoveInside);
        }
    }

    public class CopyClientGalleryMediaCommandHandler(ElysianContext context, IClientGalleryQueue queue,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, StorageQuota? quota = null)
        : IRequestHandler<CopyClientGalleryMediaCommand, ClientGalleryCopyQueuedModel>
    {
        public async Task<ClientGalleryCopyQueuedModel> Handle(CopyClientGalleryMediaCommand request, CancellationToken cancellationToken)
        {
            if (request.Move && request.ToGalleryId == request.GalleryId)
            {
                throw new CustomValidationException([new FluentValidation.Results.ValidationFailure(nameof(request.Move), ClientGalleryCopies.MoveInside)]);
            }
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            // Through this site's context: another site's gallery or set is not found
            var to = request.ToGalleryId == gallery.GalleryId ? gallery : await context.RequireGalleryAsync(request.ToGalleryId, cancellationToken);
            var toSet = await context.RequireSetAsync(to.GalleryId, request.ToSetId, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            // Photos of this gallery, and photos: not a replacement or a copy still on its way
            var ids = request.MediaIds.Distinct().ToList();
            var photos = await context.ClientGalleryMedia.AsNoTracking()
                .Where(m => m.GalleryId == gallery.GalleryId && ids.Contains(m.MediaId) && m.ReplacesMediaId == null && m.CopyOfMediaId == null)
                .ToListAsync(cancellationToken);
            if (photos.Count != ids.Count)
            {
                throw new NotFoundException(ClientGalleryLookups.NoPhoto);
            }
            if (photos.Any(p => p.Status != ClientGalleryMediaStatus.Ready))
            {
                throw new ConflictException(ClientGalleryCopies.NotReady);
            }
            if (await context.ClientGalleryMedia.AnyAsync(m => m.MovesSource && m.CopyOfMediaId != null && ids.Contains(m.CopyOfMediaId.Value), cancellationToken))
            {
                throw new ConflictException(ClientGalleryCopies.BeingMoved);
            }
            if (!request.Move && quota != null)
            {
                await quota.EnsureDeliveryRoomAsync(photos.Sum(p => p.OriginalSize + p.DerivedSize), cancellationToken);
            }

            var setOrder = await context.ClientGallerySets.Where(s => s.GalleryId == gallery.GalleryId)
                .ToDictionaryAsync(s => s.SetId, s => s.SortOrder, cancellationToken);
            var next = (await context.ClientGalleryMedia.Where(m => m.SetId == toSet.SetId).MaxAsync(m => (int?)m.SortOrder, cancellationToken) ?? -1) + 1;

            var rows = photos
                .OrderBy(p => setOrder.GetValueOrDefault(p.SetId)).ThenBy(p => p.SetId).ThenBy(p => p.SortOrder).ThenBy(p => p.CreatedAt)
                .Select(source =>
                {
                    var mediaId = Guid.NewGuid();
                    return new ClientGalleryMedia
                    {
                        MediaId = mediaId,
                        GalleryId = to.GalleryId,
                        SetId = toSet.SetId,
                        SortOrder = next++,
                        MediaType = source.MediaType,
                        Status = ClientGalleryMediaStatus.Processing,
                        CopyOfMediaId = source.MediaId,
                        MovesSource = request.Move,
                        OriginalFileName = source.OriginalFileName,
                        // Its extension is the source's own
                        OriginalBlobName = ClientGalleryPaths.Original(tenant, to.GalleryId, mediaId, source.OriginalBlobName),
                        IsClientPrivate = source.IsClientPrivate,
                        IsHidden = source.IsHidden,
                        // Held against the allowance while it is copied
                        DeclaredSize = source.OriginalSize + source.DerivedSize,
                    };
                }).ToList();
            context.ClientGalleryMedia.AddRange(rows);
            await context.SaveChangesAsync(cancellationToken);

            // After the save, so the job finds its row. One that can't be queued is queued again by the sweep within the hour.
            await queue.EnqueueManyAsync(rows.Select(r => new ClientGalleryJobMessage(tenant, ClientGalleryJobNames.CopyMedia, to.GalleryId, r.MediaId)),
                null, cancellationToken);
            return new ClientGalleryCopyQueuedModel(rows.Count);
        }
    }

    /// <summary>
    /// The copy-media job: copies a photo into its new row, and for a move deletes the one it came from.
    /// Sent from the queue (no signed-in person), so it carries no [Authorize]; the host has set the tenant
    /// from the message first, and it must never be reachable from a route.
    ///
    /// Copies the original and the source's current display files, inside the storage account, to the same
    /// names under the new photo, then one save: the new row takes the source's sizes and becomes ready, the
    /// destination's total grows, and for a move the source is deleted, only if it is still there. A run that
    /// finds the row ready, or loses the race to another run, does nothing more, so a message delivered twice
    /// copies once. Writing the files twice is harmless: nothing is served from the new photo's folder until
    /// its row is ready.
    /// </summary>
    [RequiresModule(null)]
    public record ProcessClientGalleryCopyCommand(Guid GalleryId, Guid MediaId) : IRequest<string>;

    public class ProcessClientGalleryCopyCommandHandler(ElysianContext context, IClientGalleryStorage storage, IOptions<ClientGallerySettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, ILogger<ProcessClientGalleryCopyCommandHandler> logger,
        IClientGalleryQueue? queue = null, ClientGalleryHeads? heads = null, ClientGalleryMarks? marks = null)
        : IRequestHandler<ProcessClientGalleryCopyCommand, string>
    {
        public const string Gone = "Skipped: the copy is no longer in the gallery";
        public const string AlreadyDone = "Skipped: the copy is already made";
        public const string NotACopy = "Skipped: the photo is not a copy";
        public const string Copied = "Copied";
        public const string Moved = "Moved";
        public const string SourceDeletedMeanwhile = "Copied: the photo it came from was deleted meanwhile";

        /// <param name="Missing">Nothing was saved because the gallery shows a watermark version the copy has no set for</param>
        private sealed record Outcome(bool Taken, Guid SourceGalleryId, bool SourceRemoved, bool LostCover, int? Missing = null);

        public async Task<string> Handle(ProcessClientGalleryCopyCommand request, CancellationToken cancellationToken)
        {
            var copy = await context.ClientGalleryMedia
                .FirstOrDefaultAsync(m => m.MediaId == request.MediaId && m.GalleryId == request.GalleryId, cancellationToken);
            var gallery = await context.ClientGalleries.FirstOrDefaultAsync(g => g.GalleryId == request.GalleryId, cancellationToken);
            if (copy == null || gallery == null)
            {
                // Deleted while it waited; its files, if any were written, have their own job
                return Gone;
            }
            if (copy.Status == ClientGalleryMediaStatus.Ready)
            {
                return AlreadyDone;
            }
            if (copy.CopyOfMediaId is not Guid sourceId)
            {
                return NotACopy;
            }
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            try
            {
                // Inside this site: the query filter and row-level security see to it
                var source = await context.ClientGalleryMedia.AsNoTracking().FirstOrDefaultAsync(m => m.MediaId == sourceId, cancellationToken);
                if (source is not { Status: ClientGalleryMediaStatus.Ready })
                {
                    // For a move, nothing else happens: there is nothing left to move
                    return await FailAsync(copy, ClientGalleryCopies.SourceGone, cancellationToken);
                }
                if (copy.MovesSource && queue == null)
                {
                    throw new InvalidOperationException("Moving a photo needs the gallery queue, to remove the files of the photo it came from.");
                }

                // 1. The files, inside the account, every one under this site's own folder
                await storage.CopyOnServerAsync(ClientGalleryZip.Originals, source.OriginalBlobName, copy.OriginalBlobName, cancellationToken);
                var from = $"{ClientGalleryPaths.MediaFolder(tenant, source.GalleryId, source.MediaId)}v{source.Version}/";
                var into = $"{ClientGalleryPaths.MediaFolder(tenant, gallery.GalleryId, copy.MediaId)}v{source.Version}/";
                foreach (var name in await storage.ListMediaAsync(from, cancellationToken))
                {
                    await storage.CopyOnServerAsync(ClientGalleryZip.Media, name, into + name[from.Length..], cancellationToken);
                }

                // 2. For a move, the source's files go a while after it does; refused while its row is there
                if (copy.MovesSource)
                {
                    await queue!.EnqueueAsync(new ClientGalleryJobMessage(tenant, ClientGalleryJobNames.DeleteMedia, source.GalleryId, source.MediaId),
                        TimeSpan.FromMinutes(Math.Max(0, settings.Value.ReplacedFilesDelayMinutes)), cancellationToken);
                }

                // 3. The watermarked sets this gallery shows and wants, drawn from the original: the source's
                // gallery may show another watermark, or none
                var drawn = new List<int>();
                (int? Version, long Size) marked = (null, 0);
                if (marks != null)
                {
                    var target = ClientGalleryMarks.TargetOf(gallery, await marks.CurrentAsync(cancellationToken));
                    marked = await DrawAsync(copy, gallery.GalleryId, source.Version, ClientGalleryMarks.InUse(gallery.MarkVersion, target), gallery.MarkVersion,
                        drawn, marked, cancellationToken);
                }

                // 4. One save, under the gallery's lock, with the set it shows drawn
                Outcome outcome;
                for (var attempt = 1; ; attempt++)
                {
                    outcome = context.Database.IsRelational()
                        ? await SaveOnServerAsync(gallery, copy, source, marked, drawn, cancellationToken)
                        : await SaveInMemoryAsync(gallery, copy, source, marked, drawn, cancellationToken);
                    if (outcome.Missing is not int missing)
                    {
                        break;
                    }
                    if (attempt > 3)
                    {
                        throw new InvalidOperationException($"The watermark of gallery {gallery.GalleryId} kept changing while photo {copy.MediaId} was copied into it.");
                    }
                    marked = await DrawAsync(copy, gallery.GalleryId, source.Version, [missing], missing, drawn, marked, cancellationToken);
                }
                if (!outcome.Taken)
                {
                    return AlreadyDone;
                }

                // 5. A source gallery whose cover went with the photo
                if (outcome.LostCover && heads != null)
                {
                    var fromGallery = await context.ClientGalleries.AsNoTracking().FirstOrDefaultAsync(g => g.GalleryId == outcome.SourceGalleryId, cancellationToken);
                    if (fromGallery is { Status: not ClientGalleryStatus.Draft })
                    {
                        await heads.SyncAsync(fromGallery, cancellationToken);
                    }
                    await heads.QueueCoverCleanupAsync(outcome.SourceGalleryId, cancellationToken);
                }

                return !copy.MovesSource ? Copied : outcome.SourceRemoved ? Moved : SourceDeletedMeanwhile;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Storage or the network: recorded, then thrown so the queue tries again. A copy whose last try
                // fails stays failed for Retry, as a photo that could not be processed does.
                logger.LogError(ex, "Copying photo {MediaId} of {Tenant} failed", copy.MediaId, tenant);
                await FailAsync(copy, ClientGalleryCopies.Unexpected, CancellationToken.None);
                throw;
            }
        }

        /// <summary>
        /// Draws the copy's watermarked sets for <paramref name="versions"/> from its original (already copied)
        /// and says which set is now its newest
        /// </summary>
        private async Task<(int? Version, long Size)> DrawAsync(ClientGalleryMedia copy, Guid galleryId, int version, IReadOnlyList<int> versions, int? required,
            List<int> drawn, (int? Version, long Size) marked, CancellationToken cancellationToken)
        {
            if (versions.Count == 0)
            {
                return marked;
            }
            var wanted = await marks!.LoadAsync(versions, required, cancellationToken);
            var written = await marks.DrawFromOriginalAsync(copy, galleryId, version, copy.OriginalBlobName, wanted, cancellationToken)
                ?? throw new InvalidOperationException($"The copy {copy.MediaId} has no original to draw its watermark on.");
            drawn.AddRange(wanted.Select(m => m.Version));
            return written.Version is int newest && (marked.Version == null || newest > marked.Version) ? written : marked;
        }

        private async Task<Outcome> SaveOnServerAsync(ClientGallery gallery, ClientGalleryMedia copy, ClientGalleryMedia source, (int? Version, long Size) marked,
            IReadOnlyCollection<int> drawn, CancellationToken cancellationToken)
        {
            var (copyId, galleryId, sourceId, sourceGalleryId, move) = (copy.MediaId, gallery.GalleryId, source.MediaId, source.GalleryId, copy.MovesSource);
            var bytes = source.OriginalSize + source.DerivedSize + marked.Size;
            var sourceBytes = source.OriginalSize + source.DerivedSize + source.MarkedSize;
            var outcome = new Outcome(false, sourceGalleryId, false, false);

            var strategy = context.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                outcome = new Outcome(false, sourceGalleryId, false, false);
                await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

                // Galleries before photos, as a save of tracked rows writes them (a delete of the source or of
                // this copy at the same moment), and the galleries in one order, so two moves each way at once
                // wait for each other instead of deadlocking. Rolled back with the rest when nothing is taken.
                foreach (var id in (move ? new[] { galleryId, sourceGalleryId } : [galleryId]).Distinct().Order())
                {
                    await context.ClientGalleries.Where(g => g.GalleryId == id)
                        .ExecuteUpdateAsync(set => set.SetProperty(g => g.ContentVersion, g => g.ContentVersion + 1), cancellationToken);
                }

                // Ready only with the set the gallery shows, read under its lock
                if (marks != null && await marks.LockAsync(galleryId, cancellationToken) is int shown && !drawn.Contains(shown))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    outcome = new Outcome(false, sourceGalleryId, false, false, shown);
                    return;
                }

                // The copy is taken: still a copy of this photo, not yet ready. Its row stays locked to the end,
                // so a second run waits here and then finds it done.
                var taken = await context.ClientGalleryMedia
                    .Where(m => m.MediaId == copyId && m.CopyOfMediaId == sourceId && m.Status != ClientGalleryMediaStatus.Ready)
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(m => m.Status, ClientGalleryMediaStatus.Ready)
                        .SetProperty(m => m.ProcessingError, (string?)null)
                        .SetProperty(m => m.CopyOfMediaId, (Guid?)null)
                        .SetProperty(m => m.MovesSource, false)
                        .SetProperty(m => m.OriginalSize, source.OriginalSize)
                        .SetProperty(m => m.DerivedSize, source.DerivedSize)
                        .SetProperty(m => m.OriginalCrc32, source.OriginalCrc32)
                        .SetProperty(m => m.MimeType, source.MimeType)
                        .SetProperty(m => m.Width, source.Width)
                        .SetProperty(m => m.Height, source.Height)
                        .SetProperty(m => m.CapturedAt, source.CapturedAt)
                        .SetProperty(m => m.Color, source.Color)
                        .SetProperty(m => m.Version, source.Version)
                        .SetProperty(m => m.MarkedVersion, marked.Version)
                        .SetProperty(m => m.MarkedSize, marked.Size), cancellationToken);
                if (taken == 0)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return;
                }
                await context.ClientGalleries.Where(g => g.GalleryId == galleryId).ExecuteUpdateAsync(set => set
                    .SetProperty(g => g.StoredBytes, g => g.StoredBytes + bytes), cancellationToken);

                var removed = false;
                var lostCover = false;
                if (move)
                {
                    // Only while it is still there: a source deleted meanwhile leaves the copy as a copy
                    removed = await context.ClientGalleryMedia
                        .Where(m => m.MediaId == sourceId && m.GalleryId == sourceGalleryId)
                        .ExecuteUpdateAsync(set => set.SetProperty(m => m.IsDeleted, true), cancellationToken) > 0;
                    if (removed)
                    {
                        await context.ClientGalleries.Where(g => g.GalleryId == sourceGalleryId).ExecuteUpdateAsync(set => set
                            .SetProperty(g => g.StoredBytes, g => g.StoredBytes - sourceBytes < 0 ? 0 : g.StoredBytes - sourceBytes), cancellationToken);
                        // As a delete clears a cover
                        lostCover = await context.ClientGalleries
                            .Where(g => g.GalleryId == sourceGalleryId && g.CoverMediaId == sourceId)
                            .ExecuteUpdateAsync(set => set
                                .SetProperty(g => g.CoverMediaId, (Guid?)null)
                                .SetProperty(g => g.HeadVersion, g => g.HeadVersion + 1), cancellationToken) > 0;
                    }
                }

                await transaction.CommitAsync(cancellationToken);
                outcome = new Outcome(true, sourceGalleryId, removed, lostCover);
            });

            // What was read before is behind the database now
            context.ChangeTracker.Clear();
            return outcome;
        }

        /// <summary>The same save on the in-memory database tests run on, which has no set-based update; nothing is concurrent there</summary>
        private async Task<Outcome> SaveInMemoryAsync(ClientGallery gallery, ClientGalleryMedia copy, ClientGalleryMedia source, (int? Version, long Size) marked,
            IReadOnlyCollection<int> drawn, CancellationToken cancellationToken)
        {
            if (copy.Status == ClientGalleryMediaStatus.Ready || copy.CopyOfMediaId != source.MediaId)
            {
                return new Outcome(false, source.GalleryId, false, false);
            }
            if (marks != null && await marks.LockAsync(gallery.GalleryId, cancellationToken) is int shown && !drawn.Contains(shown))
            {
                return new Outcome(false, source.GalleryId, false, false, shown);
            }
            copy.MarkedVersion = marked.Version;
            copy.MarkedSize = marked.Size;
            var move = copy.MovesSource;
            copy.Status = ClientGalleryMediaStatus.Ready;
            copy.ProcessingError = null;
            copy.CopyOfMediaId = null;
            copy.MovesSource = false;
            copy.OriginalSize = source.OriginalSize;
            copy.DerivedSize = source.DerivedSize;
            copy.OriginalCrc32 = source.OriginalCrc32;
            copy.MimeType = source.MimeType;
            copy.Width = source.Width;
            copy.Height = source.Height;
            copy.CapturedAt = source.CapturedAt;
            copy.Color = source.Color;
            copy.Version = source.Version;
            gallery.StoredBytes += source.OriginalSize + source.DerivedSize + marked.Size;
            gallery.ContentVersion++;

            var removed = false;
            var lostCover = false;
            if (move)
            {
                var live = await context.ClientGalleryMedia.FirstOrDefaultAsync(m => m.MediaId == source.MediaId, cancellationToken);
                var from = await context.ClientGalleries.FirstOrDefaultAsync(g => g.GalleryId == source.GalleryId, cancellationToken);
                if (live != null && from != null)
                {
                    lostCover = from.SoftDelete([live]);
                    removed = true;
                }
            }
            await context.SaveChangesAsync(cancellationToken);
            return new Outcome(true, source.GalleryId, removed, lostCover);
        }

        /// <summary>Marks the copy failed, only while it is not ready, so a run behind another can't undo it</summary>
        private async Task<string> FailAsync(ClientGalleryMedia copy, string reason, CancellationToken cancellationToken)
        {
            if (context.Database.IsRelational())
            {
                context.ChangeTracker.Clear();
                var marked = await context.ClientGalleryMedia
                    .Where(m => m.MediaId == copy.MediaId && m.Status != ClientGalleryMediaStatus.Ready)
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(m => m.Status, ClientGalleryMediaStatus.Failed)
                        .SetProperty(m => m.ProcessingError, reason), cancellationToken);
                // Another run finished it between this one's reading the copy and its source: for a move, the
                // source is gone because the move was made
                if (marked == 0)
                {
                    return await context.ClientGalleryMedia.AnyAsync(m => m.MediaId == copy.MediaId, cancellationToken) ? AlreadyDone : Gone;
                }
            }
            else if (copy.Status != ClientGalleryMediaStatus.Ready)
            {
                copy.Status = ClientGalleryMediaStatus.Failed;
                copy.ProcessingError = reason;
                await context.SaveChangesAsync(cancellationToken);
            }
            return $"Failed: {reason}";
        }
    }
}
