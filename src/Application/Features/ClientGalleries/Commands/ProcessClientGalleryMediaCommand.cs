using Elysian.Application.Exceptions;
using Elysian.Application.Features.Photos;
using Elysian.Application.Features.Platform;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    /// <summary>
    /// Makes an uploaded photo's display sizes. Sent from the queue (no signed-in person), so it carries no
    /// [Authorize]; the host has set the tenant from the message first, and it must never be reachable from a route.
    ///
    /// The file is judged by what is really in storage, never by what the browser said: its measured size,
    /// and whether its bytes are an image. Bad input marks the photo failed, removes the file, and is not
    /// retried. Anything else is recorded and thrown, so the queue tries again.
    ///
    /// Safe to run twice: the display sizes go to the folder of the photo's next version, and only when all
    /// are written does the row move on to it. A photo that is already ready is left alone, so a message
    /// delivered twice adds nothing to the gallery's total a second time.
    ///
    /// A replacement (a row with ReplacesMediaId) ends with the swap instead of only becoming ready: in one
    /// save it takes the old photo's set, place and visibility as they are then, the old photo is deleted,
    /// what visitors wrote and downloaded of the old photo is pointed at it, and a cover follows it. The old
    /// photo's files go ReplacedFilesDelayMinutes later, so a viewer open on it keeps working meanwhile. If the
    /// old photo was deleted, or replaced again, the replacement is dropped instead.
    /// </summary>
    [RequiresModule(null)]
    public record ProcessClientGalleryMediaCommand(Guid GalleryId, Guid MediaId) : IRequest<string>;

    public class ProcessClientGalleryMediaCommandHandler(ElysianContext context, IClientGalleryStorage storage, IPhotoRenditionProcessor processor,
        IOptions<ClientGallerySettings> settings, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        ILogger<ProcessClientGalleryMediaCommandHandler> logger, StorageQuota? quota = null, IClientGalleryQueue? queue = null,
        ClientGalleryHeads? heads = null, ClientGalleryMarks? marks = null)
        : IRequestHandler<ProcessClientGalleryMediaCommand, string>
    {
        public const string Gone = "Skipped: the photo is no longer in the gallery";
        public const string AlreadyDone = "Skipped: the photo is already processed";
        public const string Swapped = "Ready, in place of the photo it replaces";
        public const string NotAnUpload = "Skipped: the photo is a copy, made by copy-media";

        public async Task<string> Handle(ProcessClientGalleryMediaCommand request, CancellationToken cancellationToken)
        {
            var media = await context.ClientGalleryMedia
                .FirstOrDefaultAsync(m => m.MediaId == request.MediaId && m.GalleryId == request.GalleryId, cancellationToken);
            var gallery = await context.ClientGalleries.FirstOrDefaultAsync(g => g.GalleryId == request.GalleryId, cancellationToken);
            if (media == null || gallery == null)
            {
                // Deleted while it waited in the queue; its files have their own job
                return Gone;
            }
            if (media.Status == ClientGalleryMediaStatus.Ready)
            {
                return AlreadyDone;
            }
            if (media.CopyOfMediaId != null)
            {
                // A copy is made from the photo it copies, by copy-media; there is no upload here to process
                return NotAnUpload;
            }

            var limits = settings.Value;
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            // A replacement for a photo that has gone since is not worth making
            if (media.ReplacesMediaId is Guid replaces
                && !await context.ClientGalleryMedia.AnyAsync(m => m.MediaId == replaces && m.GalleryId == gallery.GalleryId, cancellationToken))
            {
                return await DropAsync(media, tenant, cancellationToken);
            }

            try
            {
                var original = await storage.GetOriginalPropertiesAsync(media.OriginalBlobName, cancellationToken);
                if (original == null)
                {
                    return await RefuseAsync(gallery, media, "The file never arrived. Upload it again.", deleteOriginal: false);
                }
                if (original.Size > limits.MaxUploadBytes)
                {
                    return await RefuseAsync(gallery, media, $"The file is larger than {limits.MaxUploadBytes / 1024 / 1024} MB.", deleteOriginal: true);
                }
                // A browser that understated a file's size doesn't get the difference for free
                if (quota != null && media.OriginalSize == 0 && original.Size > media.DeclaredSize)
                {
                    try
                    {
                        await quota.EnsureDeliveryRoomAsync(original.Size - media.DeclaredSize, cancellationToken);
                    }
                    catch (ConflictException ex)
                    {
                        return await RefuseAsync(gallery, media, ex.Message, deleteOriginal: true);
                    }
                }

                if (!await MarkAsync(media, ClientGalleryMediaStatus.Processing, null, cancellationToken))
                {
                    // A replacement another run swapped in since it was read
                    return AlreadyDone;
                }

                // Read once: the same bytes give the checksum and feed the image pipeline
                using var bytes = new MemoryStream(original.Size <= int.MaxValue ? (int)original.Size : 0);
                await using (var stream = await storage.OpenOriginalAsync(media.OriginalBlobName, cancellationToken))
                {
                    await stream.CopyToAsync(bytes, cancellationToken);
                }
                var crc = Crc32.Compute(bytes.GetBuffer().AsSpan(0, (int)bytes.Length));
                bytes.Position = 0;

                // The watermarked sets the gallery shows and wants are drawn from the same decode
                IReadOnlyList<PhotoMark> wanted = [];
                if (marks != null)
                {
                    var target = ClientGalleryMarks.TargetOf(gallery, await marks.CurrentAsync(cancellationToken));
                    wanted = await marks.LoadAsync(ClientGalleryMarks.InUse(gallery.MarkVersion, target), gallery.MarkVersion, cancellationToken);
                }

                var rendered = await processor.RenderAsync(bytes,
                    new PhotoRenditionRequest(limits.VariantWidths, limits.WebJpegWidth > 0 ? limits.WebJpegWidth : null, limits.WebJpegQuality) { Marks = wanted },
                    cancellationToken);

                // A new version folder every run, so nothing a browser or the edge has cached is overwritten
                var version = media.Version + 1;
                long derived = 0;
                foreach (var variant in rendered.Variants)
                {
                    await storage.UploadMediaAsync(ClientGalleryPaths.Variant(tenant, gallery.GalleryId, media.MediaId, version, variant.Width),
                        variant.Content, variant.ContentType, cancellationToken);
                    derived += variant.Content.LongLength;
                }
                if (rendered.Jpeg != null)
                {
                    await storage.UploadMediaAsync(ClientGalleryPaths.WebJpeg(tenant, gallery.GalleryId, media.MediaId, version),
                        rendered.Jpeg.Content, rendered.Jpeg.ContentType, cancellationToken);
                    derived += rendered.Jpeg.Content.LongLength;
                }

                var (markedVersion, markedSize) = marks == null
                    ? (null, 0)
                    : await marks.UploadAsync(gallery.GalleryId, media.MediaId, version, rendered.Marked, cancellationToken);
                var drawn = rendered.Marked.Select(m => m.Version).ToList();

                // What the photo holds replaces what it held before, so the total is right however often this runs
                var change = bytes.Length + derived + markedSize - media.OriginalSize - media.DerivedSize - media.MarkedSize;

                media.MarkedVersion = markedVersion;
                media.MarkedSize = markedSize;
                media.OriginalSize = bytes.Length;
                media.DerivedSize = derived;
                media.OriginalCrc32 = crc;
                media.MimeType = rendered.MimeType;
                media.Width = rendered.Width;
                media.Height = rendered.Height;
                media.CapturedAt = rendered.CapturedAt;
                media.Color = rendered.Color;
                media.Version = version;
                media.ProcessingError = null;
                if (media.ReplacesMediaId is Guid oldId)
                {
                    // A replacement holds nothing in the gallery's total until it is swapped in
                    return await SwapAsync(gallery, media, oldId, tenant, drawn, bytes, cancellationToken);
                }
                media.Status = ClientGalleryMediaStatus.Ready;
                if (marks == null)
                {
                    await context.SaveWithGalleryTotalsAsync(gallery, change, contentChanged: true, cancellationToken);
                    return "Ready";
                }

                // Ready only with the set the gallery shows, which may have changed while this was drawn
                for (var attempt = 1; ; attempt++)
                {
                    if (await marks.SaveReadyAsync(gallery, change, drawn, cancellationToken) is not int missing)
                    {
                        return "Ready";
                    }
                    change += await DrawMissingAsync(media, gallery.GalleryId, version, missing, drawn, bytes, attempt, cancellationToken);
                }
            }
            catch (PhotoProcessingException ex)
            {
                // Bad input: say so to the photographer, and don't let the queue try again
                logger.LogWarning(ex, "Photo {MediaId} of {Tenant} could not be processed", media.MediaId, tenant);
                return await RefuseAsync(gallery, media, ex.Message, deleteOriginal: true);
            }
            catch (Exception ex)
            {
                // Storage or the network: record it, then throw so the queue retries
                logger.LogError(ex, "Processing photo {MediaId} of {Tenant} failed", media.MediaId, tenant);
                await MarkAsync(media, ClientGalleryMediaStatus.Failed,
                    "Processing failed unexpectedly. It will be tried again automatically; use Retry if it stays failed.", CancellationToken.None);
                throw;
            }
        }

        /// <summary>
        /// Draws the set a gallery switched over to while the photo was being made, and makes it the photo's
        /// newest set. A gallery that keeps changing under it is left to the queue's next try.
        /// </summary>
        /// <returns>What the photo's total changes by</returns>
        private async Task<long> DrawMissingAsync(ClientGalleryMedia media, Guid galleryId, int version, int missing, List<int> drawn, MemoryStream original,
            int attempt, CancellationToken cancellationToken)
        {
            if (attempt > 3 || drawn.Contains(missing))
            {
                throw new InvalidOperationException($"The watermark of gallery {galleryId} kept changing while photo {media.MediaId} was made ready.");
            }
            original.Position = 0;
            var sets = await marks!.DrawAsync(original, await marks.LoadAsync([missing], missing, cancellationToken), cancellationToken);
            var (newest, size) = await marks.UploadAsync(galleryId, media.MediaId, version, sets, cancellationToken);
            drawn.Add(missing);
            if (newest is int added && (media.MarkedVersion == null || added > media.MarkedVersion))
            {
                var change = size - media.MarkedSize;
                media.MarkedVersion = added;
                media.MarkedSize = size;
                return change;
            }
            return 0;
        }

        /// <summary>
        /// Puts a replacement whose display sizes are written in the old photo's place, in this order: the
        /// cover's files when the old photo is the cover (not served until the save), the old photo's removal
        /// (queued before the save, and refused while the old row exists, so a save that fails costs nothing),
        /// then one save. A second run, or a second instance, finds the replacement already taken and does nothing.
        /// </summary>
        private async Task<string> SwapAsync(ClientGallery gallery, ClientGalleryMedia media, Guid oldId, string tenant, List<int> drawn, MemoryStream original,
            CancellationToken cancellationToken)
        {
            if (queue == null)
            {
                throw new InvalidOperationException("Replacing a photo needs the gallery queue, to remove the old photo's files.");
            }
            var old = await context.ClientGalleryMedia.AsNoTracking()
                .FirstOrDefaultAsync(m => m.MediaId == oldId && m.GalleryId == gallery.GalleryId, cancellationToken);
            if (old == null)
            {
                return await DropAsync(media, tenant, cancellationToken);
            }

            // 1. The cover's next address, when the old photo is the cover, as choosing a cover does
            var coverVersion = gallery.CoverVersion;
            var wasCover = gallery.CoverMediaId == oldId;
            if (wasCover)
            {
                foreach (var width in ClientGalleryHeads.CoverWidths(settings.Value, media.Width!.Value))
                {
                    await storage.CopyMediaAsync(ClientGalleryPaths.Variant(tenant, gallery.GalleryId, media.MediaId, media.Version, width),
                        ClientGalleryPaths.Cover(tenant, gallery.GalleryId, coverVersion + 1, width), cancellationToken);
                }
            }

            // 2. The old photo's files, kept a while for anyone looking at it now
            await queue.EnqueueAsync(new ClientGalleryJobMessage(tenant, ClientGalleryJobNames.DeleteMedia, gallery.GalleryId, oldId),
                TimeSpan.FromMinutes(Math.Max(0, settings.Value.ReplacedFilesDelayMinutes)), cancellationToken);

            // 3. One save, with the set the gallery shows drawn
            bool? coverMoved;
            for (var attempt = 1; ; attempt++)
            {
                var (moved, missing) = context.Database.IsRelational()
                    ? await SwapOnServerAsync(gallery, media, oldId, coverVersion, drawn, cancellationToken)
                    : await SwapInMemoryAsync(gallery, media, oldId, coverVersion, drawn, cancellationToken);
                if (missing is not int version)
                {
                    coverMoved = moved;
                    break;
                }
                await DrawMissingAsync(media, gallery.GalleryId, media.Version, version, drawn, original, attempt, cancellationToken);
            }
            if (coverMoved == null)
            {
                // Nothing was swapped: what was read before is behind the database now
                context.ChangeTracker.Clear();
                if (wasCover && heads != null)
                {
                    await heads.QueueCoverCleanupAsync(gallery.GalleryId, cancellationToken);
                }
                var row = await context.ClientGalleryMedia.FirstOrDefaultAsync(m => m.MediaId == media.MediaId, cancellationToken);
                if (row == null)
                {
                    // Dropped by a newer replacement while this one was made: the files written since go too
                    await queue.EnqueueAsync(new ClientGalleryJobMessage(tenant, ClientGalleryJobNames.DeleteMedia, gallery.GalleryId, media.MediaId),
                        DeleteClientGalleryCommandHandler.RemovalDelay, cancellationToken);
                    return Gone;
                }
                if (row.ReplacesMediaId == oldId && !await context.ClientGalleryMedia.AnyAsync(m => m.MediaId == oldId, cancellationToken))
                {
                    // The old photo was deleted at the last moment
                    return await DropAsync(row, tenant, cancellationToken);
                }
                // Another run swapped it
                return AlreadyDone;
            }

            // 4. After the save, for a cover: the head says so, and the old cover's files go
            if (wasCover && heads != null)
            {
                if (coverMoved == true && gallery.Status != ClientGalleryStatus.Draft)
                {
                    await heads.SyncAsync(gallery, cancellationToken);
                }
                await heads.QueueCoverCleanupAsync(gallery.GalleryId, cancellationToken);
            }
            logger.LogInformation("Photo {OldId} of {Tenant} was replaced by {MediaId}", oldId, tenant, media.MediaId);
            return Swapped;
        }

        /// <returns>
        /// Whether the cover moved to the new photo, or null when nothing was swapped; and the watermark version
        /// the gallery switched to that the photo has no set for, when nothing was saved for that reason
        /// </returns>
        private async Task<(bool? CoverMoved, int? Missing)> SwapOnServerAsync(ClientGallery gallery, ClientGalleryMedia media, Guid oldId, int coverVersion,
            IReadOnlyCollection<int> drawn, CancellationToken cancellationToken)
        {
            var tenantId = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Id!;
            var (galleryId, newId) = (gallery.GalleryId, media.MediaId);
            bool? coverMoved = null;
            int? missing = null;

            var strategy = context.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                coverMoved = null;
                missing = null;
                await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

                // The gallery's lock first, as every save that makes a photo ready takes it
                if (marks != null && await marks.LockAsync(galleryId, cancellationToken) is int shown && !drawn.Contains(shown))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    missing = shown;
                    return;
                }

                // The replacement is taken: it is still waiting, and still for this photo. Its row stays locked
                // until the end, so a second run waits here and then finds it done.
                var taken = await context.ClientGalleryMedia
                    .Where(m => m.MediaId == newId && m.ReplacesMediaId == oldId && m.Status != ClientGalleryMediaStatus.Ready)
                    .ExecuteUpdateAsync(set => set.SetProperty(m => m.Status, ClientGalleryMediaStatus.Processing), cancellationToken);
                if (taken == 0)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return;
                }

                // The old photo goes, unless a delete got there first
                var deleted = await context.ClientGalleryMedia
                    .Where(m => m.MediaId == oldId && m.GalleryId == galleryId)
                    .ExecuteUpdateAsync(set => set.SetProperty(m => m.IsDeleted, true), cancellationToken);
                if (deleted == 0)
                {
                    await transaction.RollbackAsync(cancellationToken);
                    return;
                }

                // Its place as it is now, not when the replace began
                var old = await context.ClientGalleryMedia.IgnoreQueryFilters().AsNoTracking()
                    .Where(m => EF.Property<string>(m, "TenantId") == tenantId && m.MediaId == oldId)
                    .Select(m => new { m.SetId, m.SortOrder, m.IsClientPrivate, m.IsHidden, Bytes = m.OriginalSize + m.DerivedSize + m.MarkedSize })
                    .SingleAsync(cancellationToken);
                media.SetId = old.SetId;
                media.SortOrder = old.SortOrder;
                media.IsClientPrivate = old.IsClientPrivate;
                media.IsHidden = old.IsHidden;
                media.ReplacesMediaId = null;
                media.Status = ClientGalleryMediaStatus.Ready;
                await context.SaveChangesAsync(cancellationToken);

                // What visitors chose, wrote and downloaded of the old photo is of the new one, within this gallery only
                await context.ClientGalleryFavorites.IgnoreQueryFilters()
                    .Where(f => EF.Property<string>(f, "TenantId") == tenantId && f.GalleryId == galleryId && f.MediaId == oldId)
                    .ExecuteUpdateAsync(set => set.SetProperty(f => f.MediaId, newId), cancellationToken);
                await context.ClientGalleryComments.IgnoreQueryFilters()
                    .Where(c => EF.Property<string>(c, "TenantId") == tenantId && c.GalleryId == galleryId && c.MediaId == oldId)
                    .ExecuteUpdateAsync(set => set.SetProperty(c => c.MediaId, newId), cancellationToken);
                await context.ClientGalleryDownloads.IgnoreQueryFilters()
                    .Where(d => EF.Property<string>(d, "TenantId") == tenantId && d.GalleryId == galleryId && d.MediaId == oldId)
                    .ExecuteUpdateAsync(set => set.SetProperty(d => d.MediaId, newId), cancellationToken);

                // The total gains the new photo and loses the old; the content changes once
                var bytes = media.OriginalSize + media.DerivedSize + media.MarkedSize - old.Bytes;
                await context.ClientGalleries.Where(g => g.GalleryId == galleryId).ExecuteUpdateAsync(set => set
                    .SetProperty(g => g.StoredBytes, g => g.StoredBytes + bytes < 0 ? 0 : g.StoredBytes + bytes)
                    .SetProperty(g => g.ContentVersion, g => g.ContentVersion + 1), cancellationToken);

                // The cover follows, unless it was changed meanwhile; its focal point is kept
                coverMoved = await context.ClientGalleries
                    .Where(g => g.GalleryId == galleryId && g.CoverMediaId == oldId && g.CoverVersion == coverVersion)
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(g => g.CoverMediaId, newId)
                        .SetProperty(g => g.CoverVersion, coverVersion + 1)
                        .SetProperty(g => g.HeadVersion, g => g.HeadVersion + 1), cancellationToken) > 0;

                await transaction.CommitAsync(cancellationToken);
            });

            if (coverMoved != null)
            {
                await context.Entry(gallery).ReloadAsync(cancellationToken);
            }
            return (coverMoved, missing);
        }

        /// <summary>The same save on the in-memory database tests run on, which has no set-based update; nothing is concurrent there</summary>
        private async Task<(bool? CoverMoved, int? Missing)> SwapInMemoryAsync(ClientGallery gallery, ClientGalleryMedia media, Guid oldId, int coverVersion,
            IReadOnlyCollection<int> drawn, CancellationToken cancellationToken)
        {
            var tenantId = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Id!;
            var old = await context.ClientGalleryMedia.FirstOrDefaultAsync(m => m.MediaId == oldId && m.GalleryId == gallery.GalleryId, cancellationToken);
            if (old == null || media.ReplacesMediaId != oldId)
            {
                return (null, null);
            }
            if (marks != null && await marks.LockAsync(gallery.GalleryId, cancellationToken) is int shown && !drawn.Contains(shown))
            {
                return (null, shown);
            }

            media.SetId = old.SetId;
            media.SortOrder = old.SortOrder;
            media.IsClientPrivate = old.IsClientPrivate;
            media.IsHidden = old.IsHidden;
            media.ReplacesMediaId = null;
            media.Status = ClientGalleryMediaStatus.Ready;
            old.IsDeleted = true;

            foreach (var favorite in await context.ClientGalleryFavorites.IgnoreQueryFilters()
                .Where(f => EF.Property<string>(f, "TenantId") == tenantId && f.GalleryId == gallery.GalleryId && f.MediaId == oldId).ToListAsync(cancellationToken))
            {
                favorite.MediaId = media.MediaId;
            }
            foreach (var comment in await context.ClientGalleryComments.IgnoreQueryFilters()
                .Where(c => EF.Property<string>(c, "TenantId") == tenantId && c.GalleryId == gallery.GalleryId && c.MediaId == oldId).ToListAsync(cancellationToken))
            {
                comment.MediaId = media.MediaId;
            }
            foreach (var download in await context.ClientGalleryDownloads.IgnoreQueryFilters()
                .Where(d => EF.Property<string>(d, "TenantId") == tenantId && d.GalleryId == gallery.GalleryId && d.MediaId == oldId).ToListAsync(cancellationToken))
            {
                download.MediaId = media.MediaId;
            }

            gallery.StoredBytes = Math.Max(0, gallery.StoredBytes + media.OriginalSize + media.DerivedSize + media.MarkedSize
                - old.OriginalSize - old.DerivedSize - old.MarkedSize);
            gallery.ContentVersion++;
            var coverMoved = gallery.CoverMediaId == oldId && gallery.CoverVersion == coverVersion;
            if (coverMoved)
            {
                gallery.CoverMediaId = media.MediaId;
                gallery.CoverVersion = coverVersion + 1;
                gallery.HeadVersion++;
            }
            await context.SaveChangesAsync(cancellationToken);
            return (coverMoved, null);
        }

        /// <summary>
        /// Drops a replacement whose photo has gone: its row is deleted and its files' removal queued first
        /// </summary>
        private async Task<string> DropAsync(ClientGalleryMedia media, string tenant, CancellationToken cancellationToken)
        {
            // Queued first: the removal refuses while the row is there, so a drop refused below costs nothing
            if (queue != null)
            {
                await queue.EnqueueAsync(new ClientGalleryJobMessage(tenant, ClientGalleryJobNames.DeleteMedia, media.GalleryId, media.MediaId),
                    DeleteClientGalleryCommandHandler.RemovalDelay, cancellationToken);
            }
            if (context.Database.IsRelational())
            {
                // Only while it is still a replacement: one another run has swapped in is a photo now, and stays
                var dropped = await context.ClientGalleryMedia
                    .Where(m => m.MediaId == media.MediaId && m.ReplacesMediaId != null && m.Status != ClientGalleryMediaStatus.Ready)
                    .ExecuteUpdateAsync(set => set
                        .SetProperty(m => m.Status, ClientGalleryMediaStatus.Failed)
                        .SetProperty(m => m.ProcessingError, ClientGalleryReplacements.OldGone)
                        .SetProperty(m => m.IsDeleted, true), cancellationToken);
                context.ChangeTracker.Clear();
                return dropped == 0 ? AlreadyDone : $"Dropped: {ClientGalleryReplacements.OldGone}";
            }
            media.Status = ClientGalleryMediaStatus.Failed;
            media.ProcessingError = ClientGalleryReplacements.OldGone;
            media.IsDeleted = true;
            await context.SaveChangesAsync(cancellationToken);
            return $"Dropped: {ClientGalleryReplacements.OldGone}";
        }

        /// <summary>
        /// Records a photo's status. A replacement's is written only while it is still a replacement that isn't
        /// ready, so a run that read it before another run swapped it in can't undo the swap.
        /// </summary>
        /// <returns>Whether it was written</returns>
        private async Task<bool> MarkAsync(ClientGalleryMedia media, ClientGalleryMediaStatus status, string? error, CancellationToken cancellationToken)
        {
            if (media.ReplacesMediaId == null || !context.Database.IsRelational())
            {
                media.Status = status;
                media.ProcessingError = error;
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }
            var marked = await context.ClientGalleryMedia
                .Where(m => m.MediaId == media.MediaId && m.ReplacesMediaId != null && m.Status != ClientGalleryMediaStatus.Ready)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(m => m.Status, status)
                    .SetProperty(m => m.ProcessingError, error), cancellationToken);
            // What the database now holds, so a later save writes only what changes after this
            await context.Entry(media).ReloadAsync(cancellationToken);
            return marked > 0 && media.ReplacesMediaId != null;
        }

        /// <summary>
        /// The file can never become a photo. A refused file is removed so it stops taking up storage that
        /// nothing counts.
        /// </summary>
        private async Task<string> RefuseAsync(ClientGallery gallery, ClientGalleryMedia media, string reason, bool deleteOriginal)
        {
            if (deleteOriginal)
            {
                await storage.DeleteOriginalAsync(media.OriginalBlobName, CancellationToken.None);
            }
            var change = deleteOriginal ? -media.OriginalSize : 0;
            if (deleteOriginal)
            {
                media.OriginalSize = 0;
            }
            media.Status = ClientGalleryMediaStatus.Failed;
            media.ProcessingError = reason;
            await context.SaveWithGalleryTotalsAsync(gallery, change, contentChanged: false, CancellationToken.None);
            return $"Failed: {reason}";
        }
    }

    /// <summary>
    /// Finishes or clears uploads whose browser went away: a photo still "uploading" after an hour is queued
    /// for processing when its file did arrive, and removed when it didn't. Run for each site with the
    /// module by the tenant-jobs timer (<see cref="TenantJobCatalog.DeliverySweep"/>).
    /// </summary>
    public record SweepClientGalleryUploadsCommand : IRequest<string>;

    public class SweepClientGalleryUploadsCommandHandler(ElysianContext context, IClientGalleryStorage storage, IClientGalleryQueue queue,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider, ClientGalleryMarks? marks = null)
        : IRequestHandler<SweepClientGalleryUploadsCommand, string>
    {
        /// <summary>The life of an upload link: after this, nothing more can arrive</summary>
        public static readonly TimeSpan LeftBehindAfter = TimeSpan.FromHours(1);

        /// <summary>The most looked at in one run; the rest wait for the next, a quarter of an hour on</summary>
        public const int BatchSize = 500;

        public async Task<string> Handle(SweepClientGalleryUploadsCommand request, CancellationToken cancellationToken)
        {
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
            var before = timeProvider.GetUtcNow() - LeftBehindAfter;

            var leftBehind = await context.ClientGalleryMedia
                .Where(m => m.Status == ClientGalleryMediaStatus.Uploading && m.CreatedAt < before)
                .OrderBy(m => m.CreatedAt)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);

            var queued = 0;
            var removed = 0;
            foreach (var media in leftBehind)
            {
                if (await storage.GetOriginalPropertiesAsync(media.OriginalBlobName, cancellationToken) != null)
                {
                    await queue.EnqueueAsync(new ClientGalleryJobMessage(tenant, ClientGalleryJobNames.Process, media.GalleryId, media.MediaId), null, cancellationToken);
                    queued++;
                }
                else
                {
                    media.IsDeleted = true;
                    removed++;
                }
            }
            // A copy still processing after an hour: its message was lost, or never sent
            var stuck = await context.ClientGalleryMedia
                .Where(m => m.CopyOfMediaId != null && m.Status == ClientGalleryMediaStatus.Processing && m.ModifiedAt < before)
                .OrderBy(m => m.ModifiedAt)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);
            foreach (var copy in stuck)
            {
                await queue.EnqueueAsync(new ClientGalleryJobMessage(tenant, ClientGalleryJobNames.CopyMedia, copy.GalleryId, copy.MediaId), null, cancellationToken);
                // Touched, so it waits another hour before it is queued again
                context.Entry(copy).Property(m => m.Status).IsModified = true;
                copy.ModifiedAt = timeProvider.GetUtcNow();
            }

            await context.SaveChangesAsync(cancellationToken);

            var corrected = await ReconcileTotalsAsync(cancellationToken);

            // A watermark drawing that was lost or stalled carries on from the photos left
            var marking = marks == null ? 0 : await marks.RequeueStalledAsync(await context.ClientGalleries.AsNoTracking().ToListAsync(cancellationToken), cancellationToken);

            var copies = stuck.Count > 0 ? $"copies queued again {stuck.Count}, " : string.Empty;
            var drawing = marking > 0 ? $", watermarks queued again {marking}" : string.Empty;
            return $"Queued {queued}, removed {removed}, {copies}corrected {corrected}{drawing}";
        }

        /// <summary>
        /// Sets each gallery's total back to what its photos really hold. The total is kept as photos come
        /// and go, but a delete saved while other photos were still being processed can leave it a little
        /// off; this puts it right within a quarter of an hour.
        /// </summary>
        private async Task<int> ReconcileTotalsAsync(CancellationToken cancellationToken)
        {
            var held = (await context.ClientGalleryMedia
                    .GroupBy(m => m.GalleryId)
                    .Select(g => new { GalleryId = g.Key, Bytes = g.Sum(m => m.OriginalSize + m.DerivedSize + m.MarkedSize) })
                    .ToListAsync(cancellationToken))
                .ToDictionary(x => x.GalleryId, x => x.Bytes);

            var corrected = 0;
            foreach (var gallery in await context.ClientGalleries.ToListAsync(cancellationToken))
            {
                var bytes = held.GetValueOrDefault(gallery.GalleryId);
                if (gallery.StoredBytes != bytes)
                {
                    await context.SaveWithGalleryTotalsAsync(gallery, bytes - gallery.StoredBytes, contentChanged: false, cancellationToken);
                    corrected++;
                }
            }
            return corrected;
        }
    }
}
