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
    /// </summary>
    [RequiresModule(null)]
    public record ProcessClientGalleryMediaCommand(Guid GalleryId, Guid MediaId) : IRequest<string>;

    public class ProcessClientGalleryMediaCommandHandler(ElysianContext context, IClientGalleryStorage storage, IPhotoRenditionProcessor processor,
        IOptions<ClientGallerySettings> settings, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        ILogger<ProcessClientGalleryMediaCommandHandler> logger, StorageQuota? quota = null)
        : IRequestHandler<ProcessClientGalleryMediaCommand, string>
    {
        public const string Gone = "Skipped: the photo is no longer in the gallery";
        public const string AlreadyDone = "Skipped: the photo is already processed";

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

            var limits = settings.Value;
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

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

                media.Status = ClientGalleryMediaStatus.Processing;
                media.ProcessingError = null;
                await context.SaveChangesAsync(cancellationToken);

                // Read once: the same bytes give the checksum and feed the image pipeline
                using var bytes = new MemoryStream(original.Size <= int.MaxValue ? (int)original.Size : 0);
                await using (var stream = await storage.OpenOriginalAsync(media.OriginalBlobName, cancellationToken))
                {
                    await stream.CopyToAsync(bytes, cancellationToken);
                }
                var crc = Crc32.Compute(bytes.GetBuffer().AsSpan(0, (int)bytes.Length));
                bytes.Position = 0;

                var rendered = await processor.RenderAsync(bytes,
                    new PhotoRenditionRequest(limits.VariantWidths, limits.WebJpegWidth > 0 ? limits.WebJpegWidth : null, limits.WebJpegQuality), cancellationToken);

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

                // What the photo holds replaces what it held before, so the total is right however often this runs
                var change = bytes.Length + derived - media.OriginalSize - media.DerivedSize;

                media.OriginalSize = bytes.Length;
                media.DerivedSize = derived;
                media.OriginalCrc32 = crc;
                media.MimeType = rendered.MimeType;
                media.Width = rendered.Width;
                media.Height = rendered.Height;
                media.CapturedAt = rendered.CapturedAt;
                media.Color = rendered.Color;
                media.Version = version;
                media.Status = ClientGalleryMediaStatus.Ready;
                media.ProcessingError = null;
                await context.SaveWithGalleryTotalsAsync(gallery, change, contentChanged: true, cancellationToken);

                return "Ready";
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
                media.Status = ClientGalleryMediaStatus.Failed;
                media.ProcessingError = "Processing failed unexpectedly. It will be tried again automatically; use Retry if it stays failed.";
                await context.SaveChangesAsync(CancellationToken.None);
                throw;
            }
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
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider)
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
            await context.SaveChangesAsync(cancellationToken);

            var corrected = await ReconcileTotalsAsync(cancellationToken);

            return $"Queued {queued}, removed {removed}, corrected {corrected}";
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
                    .Select(g => new { GalleryId = g.Key, Bytes = g.Sum(m => m.OriginalSize + m.DerivedSize) })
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
