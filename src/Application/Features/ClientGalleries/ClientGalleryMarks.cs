using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries
{
    /// <summary>
    /// Watermarked sets of a site's galleries (docs/gallery-delivery/PLAN.md, "Phase 6 contract"): which
    /// version a gallery wants, drawing it, the switch-over once every photo has it, and removing old sets.
    ///
    /// A gallery shows one set: the clean one, or the one marked with <see cref="ClientGallery.MarkVersion"/>.
    /// Every photo made ready, and the switch-over, take the gallery's row lock first (<see cref="LockAsync"/>),
    /// so a photo is never listed at a marked address it has no file for.
    /// </summary>
    public class ClientGalleryMarks(ElysianContext context, IClientGalleryStorage storage, IOptions<ClientGallerySettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider, ILogger<ClientGalleryMarks> logger,
        IClientGalleryQueue? queue = null, IPhotoRenditionProcessor? processor = null, ClientGalleryCdn? cdn = null)
    {
        public const string ImageProblem = "Your watermark image can't be read. Upload it again.";
        public const string PhotoProblem = "Its watermarked copies couldn't be made. Upload the photo again.";

        public const string Gone = "Gone";
        public const string NotWanted = "Not wanted";
        public const string Paused = "Paused";
        public const string Stopped = "Stopped: " + ImageProblem;

        /// <summary>A drawing job queued or run longer ago than this, with the gallery still not up to date, has stalled</summary>
        public static readonly TimeSpan StalledAfter = TimeSpan.FromMinutes(30);

        private string Tenant => multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

        private ClientGallerySettings Limits => settings.Value;

        public DateTimeOffset Now => timeProvider.GetUtcNow();

        /// <summary>
        /// The web-size JPEG a visitor downloads: the watermarked one when the gallery shows a watermark and
        /// "Downloads carry it too" is on, else the clean one. Originals never carry it.
        /// </summary>
        public static string WebJpeg(string tenant, ClientGallery gallery, Guid mediaId, int version) =>
            gallery.MarkVersion is int shown && gallery.Downloads.Marks
                ? ClientGalleryPaths.MarkedWebJpeg(tenant, gallery.GalleryId, shown, mediaId, version)
                : ClientGalleryPaths.WebJpeg(tenant, gallery.GalleryId, mediaId, version);

        public static string NoRoom(long bytes) =>
            $"There isn't room in your client gallery storage for watermarked copies of these photos (about {Photos.StorageQuota.Shown(bytes)}). Free up some space first.";

        /// <summary>
        /// Before "Show my watermark" is switched on: room in the allowance for about one more set of the
        /// gallery's display sizes. Nothing is checked while the site has no watermark, since nothing is drawn.
        /// </summary>
        /// <exception cref="ConflictException">There isn't room</exception>
        public async Task EnsureRoomAsync(ClientGallery gallery, Photos.StorageQuota? quota, CancellationToken cancellationToken)
        {
            if (quota == null || TargetOf(true, await CurrentAsync(cancellationToken)) == null)
            {
                return;
            }
            var bytes = await context.ClientGalleryMedia
                .Where(m => m.GalleryId == gallery.GalleryId && m.Status == ClientGalleryMediaStatus.Ready)
                .SumAsync(m => (long?)m.DerivedSize, cancellationToken) ?? 0;
            if (bytes > 0 && !await quota.HasDeliveryRoomAsync(bytes, cancellationToken))
            {
                throw new ConflictException(NoRoom(bytes));
            }
        }

        /// <summary>How long old marked files are kept after nothing shows them</summary>
        public TimeSpan OldFilesAfter => TimeSpan.FromHours(Math.Max(0, Limits.OldWatermarkFilesHours));

        // ---- What a gallery wants

        /// <summary>The site's current watermark: its newest version, "none" included, or null when none was ever made</summary>
        public Task<ClientGalleryWatermark?> CurrentAsync(CancellationToken cancellationToken) =>
            context.ClientGalleryWatermarks.AsNoTracking().OrderByDescending(w => w.Version).FirstOrDefaultAsync(cancellationToken);

        /// <summary>
        /// The version the gallery should show: the current one, when "Show my watermark" is on and the site has
        /// a watermark; otherwise none
        /// </summary>
        public static int? TargetOf(ClientGallery gallery, ClientGalleryWatermark? current) => TargetOf(gallery.Privacy.Marks, current);

        public static int? TargetOf(bool switchedOn, ClientGalleryWatermark? current) =>
            switchedOn && current is { } mark && mark.Kind != ClientGalleryWatermarkKinds.None ? mark.Version : null;

        /// <summary>Nobody can see an archived or expired gallery's photos, so it is not drawn until it is reopened</summary>
        public static bool IsPaused(ClientGallery gallery, DateTimeOffset now) =>
            gallery.Status == ClientGalleryStatus.Archived || gallery.ExpiresAt <= now;

        /// <summary>The versions a photo of the gallery is drawn with: the one shown and the one wanted</summary>
        public static IReadOnlyList<int> InUse(int? shown, int? target) =>
            [.. new[] { shown, target }.OfType<int>().Distinct().Order()];

        public static string StateOf(ClientGallery gallery, int? target, DateTimeOffset now) =>
            !gallery.Privacy.Marks ? ClientGalleryWatermarkStates.Off
            : target == null ? ClientGalleryWatermarkStates.Waiting
            : gallery.MarkVersion == target ? ClientGalleryWatermarkStates.On
            : IsPaused(gallery, now) ? ClientGalleryWatermarkStates.Paused
            : gallery.MarkVersion == null ? ClientGalleryWatermarkStates.Adding
            : ClientGalleryWatermarkStates.Updating;

        /// <summary>
        /// Each gallery's state, with its ready photos that have the target and all its ready photos, in one
        /// grouped query
        /// </summary>
        public async Task<IReadOnlyDictionary<Guid, ClientGalleryWatermarkStateModel>> StatesAsync(IReadOnlyCollection<ClientGallery> galleries,
            ClientGalleryWatermark? current, CancellationToken cancellationToken)
        {
            var ids = galleries.Select(g => g.GalleryId).ToList();
            var version = current is { Kind: not ClientGalleryWatermarkKinds.None } ? current.Version : -1;
            var counts = ids.Count == 0
                ? []
                : await context.ClientGalleryMedia
                    .Where(m => ids.Contains(m.GalleryId) && m.Status == ClientGalleryMediaStatus.Ready)
                    .GroupBy(m => m.GalleryId)
                    .Select(g => new { GalleryId = g.Key, Total = g.Count(), Done = g.Count(m => m.MarkedVersion == version) })
                    .ToDictionaryAsync(g => g.GalleryId, cancellationToken);
            var now = timeProvider.GetUtcNow();
            return galleries.ToDictionary(g => g.GalleryId, g =>
            {
                var target = TargetOf(g, current);
                var count = counts.GetValueOrDefault(g.GalleryId);
                return new ClientGalleryWatermarkStateModel(StateOf(g, target, now), target == null ? 0 : count?.Done ?? 0, count?.Total ?? 0);
            });
        }

        // ---- Drawing

        /// <summary>The request every gallery photo is rendered with, with these marks</summary>
        public PhotoRenditionRequest Request(IReadOnlyList<PhotoMark> marks, bool clean = true) =>
            new(Limits.VariantWidths, Limits.WebJpegWidth > 0 ? Limits.WebJpegWidth : null, Limits.WebJpegQuality) { Marks = marks, Clean = clean };

        /// <summary>
        /// The marks for these versions, read from storage. A version whose image can't be read has its problem
        /// set; it is left out, unless it is <paramref name="required"/>, when this throws.
        /// </summary>
        /// <exception cref="WatermarkImageException">The required version's image can't be read</exception>
        public async Task<IReadOnlyList<PhotoMark>> LoadAsync(IReadOnlyCollection<int> versions, int? required, CancellationToken cancellationToken)
        {
            if (versions.Count == 0)
            {
                return [];
            }
            var rows = await context.ClientGalleryWatermarks.AsNoTracking().Where(w => versions.Contains(w.Version)).ToListAsync(cancellationToken);
            var marks = new List<PhotoMark>();
            foreach (var version in versions.Order())
            {
                var row = rows.FirstOrDefault(w => w.Version == version);
                var png = row?.ImageName == null ? null : await storage.ReadWatermarkImageAsync(row.ImageName, cancellationToken);
                if (row == null || png == null)
                {
                    if (row != null)
                    {
                        await ReportProblemAsync(row.WatermarkId, cancellationToken);
                    }
                    logger.LogError("The image of watermark version {Version} of {Tenant} can't be read", version, Tenant);
                    if (version == required)
                    {
                        throw new WatermarkImageException($"The image of watermark version {version} can't be read.");
                    }
                    continue;
                }
                marks.Add(new PhotoMark(version, png, row.Position, row.SizePercent, row.OpacityPercent));
            }
            return marks;
        }

        /// <summary>Says on the Watermark page that a version's image can't be read</summary>
        public async Task ReportProblemAsync(Guid watermarkId, CancellationToken cancellationToken)
        {
            var row = await context.ClientGalleryWatermarks.FirstOrDefaultAsync(w => w.WatermarkId == watermarkId, cancellationToken);
            if (row != null && row.Problem != ImageProblem)
            {
                row.Problem = ImageProblem;
                await context.SaveChangesAsync(cancellationToken);
            }
        }

        /// <summary>
        /// Writes a photo's marked sets under "m{k}/{mediaId}/v{n}/" and says which is newest and its size: what
        /// <see cref="ClientGalleryMedia.MarkedVersion"/> and <see cref="ClientGalleryMedia.MarkedSize"/> become
        /// </summary>
        public async Task<(int? Version, long Size)> UploadAsync(Guid galleryId, Guid mediaId, int version, IReadOnlyList<PhotoMarkedSet> sets,
            CancellationToken cancellationToken)
        {
            var tenant = Tenant;
            foreach (var set in sets)
            {
                foreach (var variant in set.Variants)
                {
                    await storage.UploadMediaAsync(ClientGalleryPaths.MarkedVariant(tenant, galleryId, set.Version, mediaId, version, variant.Width),
                        variant.Content, variant.ContentType, cancellationToken);
                }
                if (set.Jpeg != null)
                {
                    await storage.UploadMediaAsync(ClientGalleryPaths.MarkedWebJpeg(tenant, galleryId, set.Version, mediaId, version),
                        set.Jpeg.Content, set.Jpeg.ContentType, cancellationToken);
                }
            }
            var newest = sets.MaxBy(s => s.Version);
            return newest == null ? (null, 0) : (newest.Version, newest.Size);
        }

        /// <summary>Draws marked sets only, from a photo's original already in memory</summary>
        /// <exception cref="PhotoProcessingException">The original can't be decoded</exception>
        /// <exception cref="WatermarkImageException">A mark's image can't be decoded</exception>
        public async Task<IReadOnlyList<PhotoMarkedSet>> DrawAsync(Stream original, IReadOnlyList<PhotoMark> marks, CancellationToken cancellationToken)
        {
            if (marks.Count == 0)
            {
                return [];
            }
            if (processor == null)
            {
                throw new InvalidOperationException("Drawing watermarks needs the image processor.");
            }
            return (await processor.RenderAsync(original, Request(marks, clean: false), cancellationToken)).Marked;
        }

        /// <summary>
        /// Draws the marked sets one photo still needs for <paramref name="versions"/>, from its original in
        /// storage, and writes them. Returns null when the original is not there.
        /// </summary>
        public async Task<(int? Version, long Size)?> DrawFromOriginalAsync(ClientGalleryMedia photo, Guid galleryId, int version, string originalBlobName,
            IReadOnlyList<PhotoMark> marks, CancellationToken cancellationToken)
        {
            if (await storage.GetOriginalPropertiesAsync(originalBlobName, cancellationToken) == null)
            {
                return null;
            }
            using var bytes = new MemoryStream();
            await using (var stream = await storage.OpenOriginalAsync(originalBlobName, cancellationToken))
            {
                await stream.CopyToAsync(bytes, cancellationToken);
            }
            bytes.Position = 0;
            var sets = await DrawAsync(bytes, marks, cancellationToken);
            return await UploadAsync(galleryId, photo.MediaId, version, sets, cancellationToken);
        }

        // ---- The gallery's lock

        /// <summary>
        /// Inside a transaction: locks the gallery's row until the transaction ends, and reads what it shows.
        /// Every save that makes a photo ready, and the switch-over, take this lock first, gallery before photos.
        /// Null when the gallery shows the clean set, or is gone.
        /// </summary>
        public async Task<int?> LockAsync(Guid galleryId, CancellationToken cancellationToken)
        {
            if (context.Database.IsRelational())
            {
                await context.ClientGalleries.Where(g => g.GalleryId == galleryId)
                    .ExecuteUpdateAsync(set => set.SetProperty(g => g.StoredBytes, g => g.StoredBytes), cancellationToken);
            }
            return await context.ClientGalleries.AsNoTracking().Where(g => g.GalleryId == galleryId).Select(g => g.MarkVersion).FirstOrDefaultAsync(cancellationToken);
        }

        /// <summary>
        /// The save that makes a photo of <paramref name="gallery"/> ready, with what it adds to the gallery's
        /// total and one more content version: under the gallery's lock, and only when the set the gallery
        /// shows is one of <paramref name="drawn"/>. Otherwise nothing is saved and the version to draw is returned.
        /// </summary>
        public async Task<int?> SaveReadyAsync(ClientGallery gallery, long bytes, IReadOnlyCollection<int> drawn, CancellationToken cancellationToken)
        {
            var galleryId = gallery.GalleryId;
            if (!context.Database.IsRelational())
            {
                // The in-memory database tests run on: nothing is concurrent there
                var stored = await LockAsync(galleryId, cancellationToken);
                if (stored is int wanted && !drawn.Contains(wanted))
                {
                    return wanted;
                }
                gallery.StoredBytes = Math.Max(0, gallery.StoredBytes + bytes);
                gallery.ContentVersion++;
                await context.SaveChangesAsync(cancellationToken);
                return null;
            }

            int? missing = null;
            var strategy = context.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                missing = null;
                await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                var shown = await LockAsync(galleryId, cancellationToken);
                if (shown is int wanted && !drawn.Contains(wanted))
                {
                    await transaction.RollbackAsync(cancellationToken);
                    missing = wanted;
                    return;
                }
                await context.SaveChangesAsync(cancellationToken);
                await context.ClientGalleries.Where(g => g.GalleryId == galleryId).ExecuteUpdateAsync(set => set
                    .SetProperty(g => g.StoredBytes, g => g.StoredBytes + bytes < 0 ? 0 : g.StoredBytes + bytes)
                    .SetProperty(g => g.ContentVersion, g => g.ContentVersion + 1), cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            });
            if (missing == null)
            {
                await context.Entry(gallery).ReloadAsync(cancellationToken);
            }
            return missing;
        }

        // ---- Queueing

        /// <summary>Queues one batch of drawing for a gallery, and notes when</summary>
        public async Task QueueAsync(Guid galleryId, CancellationToken cancellationToken)
        {
            if (queue == null)
            {
                return;
            }
            await queue.EnqueueAsync(new ClientGalleryJobMessage(Tenant, ClientGalleryJobNames.MarkGallery, galleryId), null, cancellationToken);
            await StampAsync(galleryId, cancellationToken);
        }

        /// <summary>Queues the removal of a gallery's marked sets it no longer shows or draws, a day from now</summary>
        public async Task QueueCleanupAsync(Guid galleryId, CancellationToken cancellationToken)
        {
            if (queue == null)
            {
                return;
            }
            try
            {
                await queue.EnqueueAsync(new ClientGalleryJobMessage(Tenant, ClientGalleryJobNames.DeleteMarks, galleryId), OldFilesAfter, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Files left a while longer: they go with the photo or the gallery, and the next change queues this again
                logger.LogWarning(ex, "Could not queue the removal of old watermarked files of gallery {GalleryId} of {Tenant}", galleryId, Tenant);
            }
        }

        private async Task StampAsync(Guid galleryId, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            if (context.Database.IsRelational())
            {
                await context.ClientGalleries.Where(g => g.GalleryId == galleryId)
                    .ExecuteUpdateAsync(set => set.SetProperty(g => g.MarkQueuedAt, now), cancellationToken);
                return;
            }
            var gallery = await context.ClientGalleries.FirstOrDefaultAsync(g => g.GalleryId == galleryId, cancellationToken);
            if (gallery != null)
            {
                gallery.MarkQueuedAt = now;
                await context.SaveChangesAsync(cancellationToken);
            }
        }

        /// <summary>
        /// After a gallery is saved: queues drawing when it wants a set it doesn't show and can be seen. For a
        /// switch turned on, a reopening, or a closing date moved on; a drawing already under way carries on.
        /// </summary>
        public async Task QueueIfBehindAsync(ClientGallery gallery, CancellationToken cancellationToken)
        {
            var target = TargetOf(gallery, await CurrentAsync(cancellationToken));
            if (target != null && gallery.MarkVersion != target && !IsPaused(gallery, timeProvider.GetUtcNow()))
            {
                await QueueAsync(gallery.GalleryId, cancellationToken);
            }
        }

        /// <summary>
        /// For the 15-minute sweep: queues drawing again for every gallery that is behind, can be seen, and
        /// whose last drawing job was queued long enough ago to have stalled (or never was)
        /// </summary>
        public async Task<int> RequeueStalledAsync(IReadOnlyCollection<ClientGallery> galleries, CancellationToken cancellationToken)
        {
            var current = await CurrentAsync(cancellationToken);
            var now = timeProvider.GetUtcNow();
            var stalled = galleries.Where(g => TargetOf(g, current) is int target && g.MarkVersion != target && !IsPaused(g, now)
                && (g.MarkQueuedAt == null || g.MarkQueuedAt < now - StalledAfter)).ToList();
            foreach (var gallery in stalled)
            {
                await QueueAsync(gallery.GalleryId, cancellationToken);
            }
            return stalled.Count;
        }

        // ---- The jobs

        /// <summary>
        /// "mark-gallery": draws one batch of a gallery's ready photos that lack its target, queues itself
        /// again while some are left, and when none are, switches the gallery over under its lock
        /// </summary>
        public async Task<string> MarkGalleryAsync(Guid galleryId, CancellationToken cancellationToken)
        {
            var gallery = await context.ClientGalleries.AsNoTracking().FirstOrDefaultAsync(g => g.GalleryId == galleryId, cancellationToken);
            if (gallery == null)
            {
                return Gone;
            }
            var current = await CurrentAsync(cancellationToken);
            if (TargetOf(gallery, current) is not int target)
            {
                return NotWanted;
            }
            if (IsPaused(gallery, timeProvider.GetUtcNow()))
            {
                return Paused;
            }

            PhotoMark mark;
            try
            {
                mark = (await LoadAsync([target], target, cancellationToken)).Single();
            }
            catch (WatermarkImageException)
            {
                // Its problem is on the Watermark page; trying again won't bring the image back
                return Stopped;
            }

            var batch = await Behind(galleryId, target)
                .OrderBy(m => m.Set!.SortOrder).ThenBy(m => m.SortOrder).ThenBy(m => m.CreatedAt)
                .Take(Math.Max(1, Limits.WatermarkBatchSize))
                .AsNoTracking()
                .ToListAsync(cancellationToken);

            var drawn = 0;
            foreach (var photo in batch)
            {
                cancellationToken.ThrowIfCancellationRequested();
                (int? Version, long Size)? written;
                try
                {
                    written = await DrawFromOriginalAsync(photo, galleryId, photo.Version, photo.OriginalBlobName, [mark], cancellationToken);
                }
                catch (PhotoProcessingException ex)
                {
                    logger.LogWarning(ex, "Photo {MediaId} of {Tenant} could not be watermarked", photo.MediaId, Tenant);
                    written = null;
                }
                catch (WatermarkImageException ex)
                {
                    logger.LogError(ex, "Watermark version {Version} of {Tenant} could not be drawn", target, Tenant);
                    var row = await context.ClientGalleryWatermarks.AsNoTracking().FirstOrDefaultAsync(w => w.Version == target, cancellationToken);
                    if (row != null)
                    {
                        await ReportProblemAsync(row.WatermarkId, cancellationToken);
                    }
                    return Stopped;
                }

                if (written == null)
                {
                    // A photo that can't be marked is not shown, rather than shown clean
                    await FailPhotoAsync(galleryId, photo, cancellationToken);
                    continue;
                }
                if (await RecordAsync(galleryId, photo, target, written.Value.Size, cancellationToken))
                {
                    drawn++;
                }
            }

            await StampAsync(galleryId, cancellationToken);
            var left = await Behind(galleryId, target).CountAsync(cancellationToken);
            if (left > 0)
            {
                // One message per gallery at a time: an upload or a ZIP queued meanwhile goes before the next batch
                if (queue != null)
                {
                    await queue.EnqueueAsync(new ClientGalleryJobMessage(Tenant, ClientGalleryJobNames.MarkGallery, galleryId), null, cancellationToken);
                }
                return $"Drew {drawn}, {left} to go";
            }

            return await FlipAsync(galleryId, target, cancellationToken)
                ? $"Showing version {target}"
                : $"Drew {drawn}, not switched over: the gallery changed meanwhile";
        }

        /// <summary>The gallery's ready photos that lack the target</summary>
        private IQueryable<ClientGalleryMedia> Behind(Guid galleryId, int target) =>
            context.ClientGalleryMedia.Where(m => m.GalleryId == galleryId && m.Status == ClientGalleryMediaStatus.Ready
                && (m.MarkedVersion == null || m.MarkedVersion != target));

        /// <summary>
        /// Records a photo's newly drawn set, under the gallery's lock: only if it is still the version that was
        /// drawn and still ready. Its old marked size leaves the total and the new one joins it.
        /// </summary>
        private async Task<bool> RecordAsync(Guid galleryId, ClientGalleryMedia drawn, int target, long size, CancellationToken cancellationToken)
        {
            var recorded = false;
            await InLockAsync(galleryId, async () =>
            {
                var row = await context.ClientGalleryMedia.FirstOrDefaultAsync(m => m.MediaId == drawn.MediaId && m.GalleryId == galleryId
                    && m.Version == drawn.Version && m.Status == ClientGalleryMediaStatus.Ready, cancellationToken);
                if (row == null || row.MarkedVersion >= target)
                {
                    return false;
                }
                var change = size - row.MarkedSize;
                row.MarkedVersion = target;
                row.MarkedSize = size;
                await context.SaveChangesAsync(cancellationToken);
                await AddBytesAsync(galleryId, change, 0, cancellationToken);
                recorded = true;
                return true;
            }, cancellationToken);
            return recorded;
        }

        /// <summary>Marks a photo whose watermarked copies can't be made failed, while it is still the version that was tried</summary>
        private async Task FailPhotoAsync(Guid galleryId, ClientGalleryMedia photo, CancellationToken cancellationToken)
        {
            await InLockAsync(galleryId, async () =>
            {
                var row = await context.ClientGalleryMedia.FirstOrDefaultAsync(m => m.MediaId == photo.MediaId && m.GalleryId == galleryId
                    && m.Version == photo.Version && m.Status == ClientGalleryMediaStatus.Ready, cancellationToken);
                if (row == null)
                {
                    return false;
                }
                row.Status = ClientGalleryMediaStatus.Failed;
                row.ProcessingError = PhotoProblem;
                await context.SaveChangesAsync(cancellationToken);
                // It leaves the list visitors see
                await AddBytesAsync(galleryId, 0, 1, cancellationToken);
                return true;
            }, cancellationToken);
        }

        /// <summary>
        /// The switch-over: in one transaction under the gallery's lock, and only if no ready photo lacks the
        /// target, the target is still the site's current version and the switch is still on. The content
        /// version goes up once, and the sets it no longer shows are removed a day later.
        /// </summary>
        /// <returns>Whether the gallery now shows the target</returns>
        public async Task<bool> FlipAsync(Guid galleryId, int target, CancellationToken cancellationToken)
        {
            var flipped = false;
            var showing = false;
            await InLockAsync(galleryId, async () =>
            {
                flipped = false;
                showing = false;
                var gallery = await context.ClientGalleries.FirstOrDefaultAsync(g => g.GalleryId == galleryId, cancellationToken);
                if (gallery == null || TargetOf(gallery, await CurrentAsync(cancellationToken)) != target
                    || await Behind(galleryId, target).AnyAsync(cancellationToken))
                {
                    return false;
                }
                showing = true;
                if (gallery.MarkVersion == target)
                {
                    return false;
                }
                gallery.MarkVersion = target;
                gallery.ContentVersion++;
                await context.SaveChangesAsync(cancellationToken);
                flipped = true;
                return true;
            }, cancellationToken);

            if (flipped)
            {
                logger.LogInformation("Gallery {GalleryId} of {Tenant} now shows watermark version {Version}", galleryId, Tenant, target);
                await QueueCleanupAsync(galleryId, cancellationToken);
            }
            return showing;
        }

        /// <summary>
        /// "delete-marks": removes the gallery's marked files of every version it neither shows nor draws, purges
        /// their addresses, and takes the photos' sets of those versions off its total. Safe at any time and
        /// any number of times.
        /// </summary>
        public async Task<string> DeleteMarksAsync(Guid galleryId, CancellationToken cancellationToken)
        {
            var tenant = Tenant;
            var keep = await KeptAsync(galleryId, cancellationToken);
            if (keep == null)
            {
                return Gone;
            }

            // The rows first, under the lock, so nothing is listed at an address about to go
            var reset = 0;
            await InLockAsync(galleryId, async () =>
            {
                keep = await KeptAsync(galleryId, cancellationToken);
                if (keep == null)
                {
                    return false;
                }
                var kept = keep;
                var photos = await context.ClientGalleryMedia
                    .Where(m => m.GalleryId == galleryId && m.MarkedVersion != null && !kept.Contains(m.MarkedVersion.Value))
                    .ToListAsync(cancellationToken);
                if (photos.Count == 0)
                {
                    return false;
                }
                var bytes = photos.Sum(m => m.MarkedSize);
                foreach (var photo in photos)
                {
                    photo.MarkedVersion = null;
                    photo.MarkedSize = 0;
                }
                await context.SaveChangesAsync(cancellationToken);
                await AddBytesAsync(galleryId, -bytes, 0, cancellationToken);
                reset = photos.Count;
                return true;
            }, cancellationToken);
            if (keep == null)
            {
                return Gone;
            }

            // Then the files of every other version, as they are now
            var names = await storage.ListMediaAsync(ClientGalleryPaths.MarkPrefix(tenant, galleryId), cancellationToken);
            var fresh = await KeptAsync(galleryId, cancellationToken) ?? [];
            var drop = names.Where(n => ClientGalleryPaths.MarkVersionOf(tenant, galleryId, n) is int k && !keep.Contains(k) && !fresh.Contains(k)).ToList();
            if (drop.Count > 0)
            {
                await storage.DeleteMediaAsync(drop, cancellationToken);
                if (cdn != null)
                {
                    await cdn.PurgeAsync(drop, cancellationToken);
                }
            }

            // A version wanted again while its files were going (switched back on at that very moment): drawn again
            var dropped = drop.Select(n => ClientGalleryPaths.MarkVersionOf(tenant, galleryId, n)!.Value).ToHashSet();
            var after = await KeptAsync(galleryId, cancellationToken) ?? [];
            if (after.Any(dropped.Contains))
            {
                await UndoAsync(galleryId, dropped, cancellationToken);
            }

            logger.LogInformation("Removed {Count} old watermarked files of gallery {GalleryId} of {Tenant}", drop.Count, galleryId, tenant);
            return $"Removed {drop.Count} files, reset {reset} photos";
        }

        /// <summary>The versions a gallery shows or draws, or null when it is gone</summary>
        private async Task<IReadOnlyList<int>?> KeptAsync(Guid galleryId, CancellationToken cancellationToken)
        {
            var gallery = await context.ClientGalleries.AsNoTracking().FirstOrDefaultAsync(g => g.GalleryId == galleryId, cancellationToken);
            return gallery == null ? null : InUse(gallery.MarkVersion, TargetOf(gallery, await CurrentAsync(cancellationToken)));
        }

        /// <summary>Forgets sets whose files were removed after all: the gallery shows the clean set until they are drawn again</summary>
        private async Task UndoAsync(Guid galleryId, IReadOnlySet<int> versions, CancellationToken cancellationToken)
        {
            await InLockAsync(galleryId, async () =>
            {
                var gallery = await context.ClientGalleries.FirstAsync(g => g.GalleryId == galleryId, cancellationToken);
                var photos = await context.ClientGalleryMedia
                    .Where(m => m.GalleryId == galleryId && m.MarkedVersion != null && versions.Contains(m.MarkedVersion.Value))
                    .ToListAsync(cancellationToken);
                var bytes = photos.Sum(m => m.MarkedSize);
                photos.ForEach(m => { m.MarkedVersion = null; m.MarkedSize = 0; });
                if (gallery.MarkVersion is int shown && versions.Contains(shown))
                {
                    gallery.MarkVersion = null;
                    gallery.ContentVersion++;
                }
                await context.SaveChangesAsync(cancellationToken);
                await AddBytesAsync(galleryId, -bytes, 0, cancellationToken);
                return true;
            }, cancellationToken);
            await QueueAsync(galleryId, cancellationToken);
        }

        /// <summary>
        /// Switches a gallery to the clean set at once, as switching the watermark off does, and queues the
        /// removal of its marked sets. Tracked, not saved: the caller's save writes it.
        /// </summary>
        public static bool ShowClean(ClientGallery gallery)
        {
            if (gallery.MarkVersion == null)
            {
                return false;
            }
            gallery.MarkVersion = null;
            gallery.ContentVersion++;
            return true;
        }

        /// <summary>
        /// The site's watermark was removed: every gallery that shows one shows the clean set, in one
        /// statement, and its marked sets are removed a day later. The switches stay as they were.
        /// </summary>
        public async Task<int> ShowAllCleanAsync(CancellationToken cancellationToken)
        {
            var ids = await context.ClientGalleries.Where(g => g.MarkVersion != null).Select(g => g.GalleryId).ToListAsync(cancellationToken);
            if (ids.Count == 0)
            {
                return 0;
            }
            if (context.Database.IsRelational())
            {
                await context.ClientGalleries.Where(g => g.MarkVersion != null).ExecuteUpdateAsync(set => set
                    .SetProperty(g => g.MarkVersion, (int?)null)
                    .SetProperty(g => g.ContentVersion, g => g.ContentVersion + 1), cancellationToken);
            }
            else
            {
                foreach (var gallery in await context.ClientGalleries.Where(g => g.MarkVersion != null).ToListAsync(cancellationToken))
                {
                    ShowClean(gallery);
                }
                await context.SaveChangesAsync(cancellationToken);
            }
            foreach (var id in ids)
            {
                await QueueCleanupAsync(id, cancellationToken);
            }
            return ids.Count;
        }

        /// <summary>
        /// The site's watermark was saved: every gallery with the switch on that can be seen is drawn again
        /// </summary>
        public async Task<int> QueueAllAsync(CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var galleries = (await context.ClientGalleries.AsNoTracking().ToListAsync(cancellationToken))
                .Where(g => g.Privacy.Marks && !IsPaused(g, now)).ToList();
            foreach (var gallery in galleries)
            {
                await QueueAsync(gallery.GalleryId, cancellationToken);
            }
            return galleries.Count;
        }

        /// <summary>
        /// For the nightly job: removes watermark images that no version in use names (the current one, or one
        /// a gallery still shows or a photo still has)
        /// </summary>
        public async Task<int> RemoveUnusedImagesAsync(CancellationToken cancellationToken)
        {
            var current = await CurrentAsync(cancellationToken);
            var shown = await context.ClientGalleries.Where(g => g.MarkVersion != null).Select(g => g.MarkVersion!.Value).Distinct().ToListAsync(cancellationToken);
            var marked = await context.ClientGalleryMedia.Where(m => m.MarkedVersion != null).Select(m => m.MarkedVersion!.Value).Distinct().ToListAsync(cancellationToken);
            var inUse = shown.Concat(marked).Concat(current == null ? [] : [current.Version]).ToHashSet();
            var named = (await context.ClientGalleryWatermarks.AsNoTracking().Where(w => w.ImageName != null)
                    .Select(w => new { w.Version, w.ImageName }).ToListAsync(cancellationToken))
                .Where(w => inUse.Contains(w.Version)).Select(w => w.ImageName!).ToHashSet(StringComparer.Ordinal);

            var removed = 0;
            foreach (var name in await storage.ListWatermarkImagesAsync(Tenant, cancellationToken))
            {
                if (!named.Contains(name))
                {
                    await storage.DeleteWatermarkImageAsync(name, cancellationToken);
                    removed++;
                }
            }
            return removed;
        }

        // ---- Under the lock

        /// <summary>Runs <paramref name="work"/> in a transaction that holds the gallery's lock; it returns whether to commit</summary>
        private async Task InLockAsync(Guid galleryId, Func<Task<bool>> work, CancellationToken cancellationToken)
        {
            if (!context.Database.IsRelational())
            {
                await work();
                return;
            }
            var strategy = context.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(async () =>
            {
                context.ChangeTracker.Clear();
                await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
                await LockAsync(galleryId, cancellationToken);
                if (await work())
                {
                    await transaction.CommitAsync(cancellationToken);
                }
                else
                {
                    await transaction.RollbackAsync(cancellationToken);
                }
            });
            context.ChangeTracker.Clear();
        }

        /// <summary>Moves a gallery's total by the database's own arithmetic, and its content version</summary>
        private async Task AddBytesAsync(Guid galleryId, long bytes, int contentStep, CancellationToken cancellationToken)
        {
            if (bytes == 0 && contentStep == 0)
            {
                return;
            }
            if (context.Database.IsRelational())
            {
                await context.ClientGalleries.Where(g => g.GalleryId == galleryId).ExecuteUpdateAsync(set => set
                    .SetProperty(g => g.StoredBytes, g => g.StoredBytes + bytes < 0 ? 0 : g.StoredBytes + bytes)
                    .SetProperty(g => g.ContentVersion, g => g.ContentVersion + contentStep), cancellationToken);
                return;
            }
            var gallery = await context.ClientGalleries.FirstOrDefaultAsync(g => g.GalleryId == galleryId, cancellationToken);
            if (gallery != null)
            {
                gallery.StoredBytes = Math.Max(0, gallery.StoredBytes + bytes);
                gallery.ContentVersion += contentStep;
                await context.SaveChangesAsync(cancellationToken);
            }
        }
    }
}
