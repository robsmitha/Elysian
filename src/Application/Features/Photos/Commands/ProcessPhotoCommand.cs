using Elysian.Application.Exceptions;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.Photos.Commands
{
    /// <summary>
    /// Generates the WebP variants and placeholder for an uploaded original. Invoked by the
    /// storage blob-created trigger (no user principal), so it carries no [Authorize]; the caller
    /// must have set the tenant context from the blob name first.
    /// </summary>
    /// <param name="Again">Somebody asked for it to be made ready again. Otherwise it is an original that has just landed.</param>
    public record ProcessPhotoCommand(string OriginalBlobName, bool Again = false) : IRequest<PhotoStatus?>;

    public class ProcessPhotoCommandHandler(ElysianContext context, IPhotoStorage photoStorage, IPhotoProcessor photoProcessor,
        IOptions<PhotoStorageSettings> photoStorageSettings, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        ILogger<ProcessPhotoCommandHandler> logger,
        Elysian.Application.Features.Testimonials.SiteExtrasPublisher? publisher = null)
        : IRequestHandler<ProcessPhotoCommand, PhotoStatus?>
    {
        public async Task<PhotoStatus?> Handle(ProcessPhotoCommand request, CancellationToken cancellationToken)
        {
            var photo = await context.Photos.SingleOrDefaultAsync(p => p.OriginalBlobName == request.OriginalBlobName, cancellationToken);
            if (photo == null)
            {
                // Deleted before processing, or written without going through CreatePhotoUploadCommand
                logger.LogWarning("No photo record for original {BlobName}; skipping", request.OriginalBlobName);
                return null;
            }

            // Copied into a sandbox with its variants beside it: there is nothing to make
            if (!request.Again && photo.Status == PhotoStatus.Ready && photo.Version > 0
                && Elysian.Domain.Platforms.SiteSandboxes.IsSandbox(multiTenantContextAccessor.MultiTenantContext.TenantInfo))
            {
                return photo.Status;
            }

            photo.Status = PhotoStatus.Processing;
            photo.ProcessingError = null;
            await context.SaveChangesAsync(cancellationToken);

            try
            {
                ProcessedPhoto processed;
                await using (var original = await photoStorage.OpenOriginalAsync(photo.OriginalBlobName, cancellationToken))
                {
                    processed = await photoProcessor.ProcessAsync(original, photoStorageSettings.Value.VariantWidths, cancellationToken);
                }

                // New version folder every run so no cached immutable URL is ever overwritten
                var tenantIdentifier = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
                var version = photo.Version + 1;
                foreach (var variant in processed.Variants)
                {
                    await photoStorage.UploadVariantAsync(PhotoPaths.Variant(tenantIdentifier, photo.PhotoId, version, variant.Width),
                        variant.Content, variant.ContentType, cancellationToken);
                }

                photo.Width = processed.Width;
                photo.Height = processed.Height;
                photo.Placeholder = processed.Placeholder;
                photo.VariantWidths = processed.Variants.Select(v => v.Width).OrderBy(w => w).ToList();
                photo.Version = version;
                photo.Status = PhotoStatus.Ready;
                await context.SaveChangesAsync(cancellationToken);

                // A property on the site was published without this photo while it was being made: put it on its page now
                if (publisher != null && await context.OnListedStayAsync([photo.PhotoId], cancellationToken))
                {
                    try
                    {
                        await publisher.PublishAsync(cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        // The photo is ready whatever the edge says; the next change to the property publishes it
                        logger.LogWarning(ex, "Photo {PhotoId} is ready but the site could not be updated with it", photo.PhotoId);
                    }
                }

                return photo.Status;
            }
            catch (PhotoProcessingException ex)
            {
                // Bad input: record it for the admin UI and don't let the trigger retry
                logger.LogWarning(ex, "Photo {PhotoId} could not be processed", photo.PhotoId);
                await MarkFailedAsync(photo, ex.Message);
                return photo.Status;
            }
            catch (Exception ex)
            {
                // Transient (storage/network): record it, then rethrow so the trigger retries
                await MarkFailedAsync(photo, "Processing failed unexpectedly. It will be retried automatically; use Reprocess if it stays failed.");
                logger.LogError(ex, "Photo {PhotoId} processing failed", photo.PhotoId);
                throw;
            }
        }

        private async Task MarkFailedAsync(Photo photo, string error)
        {
            photo.Status = PhotoStatus.Failed;
            photo.ProcessingError = error;
            await context.SaveChangesAsync(CancellationToken.None);
        }
    }
}
