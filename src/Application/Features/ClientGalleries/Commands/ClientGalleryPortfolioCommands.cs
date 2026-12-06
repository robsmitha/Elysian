using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.Photos;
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
    /// <summary>What the photographer reads about adding gallery photos to the portfolio</summary>
    public static class ClientGalleryPortfolio
    {
        public const string Copied = "copied";
        public const string Skipped = "skipped";
        public const string Failed = "failed";

        public const string NotReady = "Only photos that have finished processing can be added to your portfolio.";
        public const string Gif = "GIF files can't go in your portfolio.";
        public const string WrongType = "Only JPG, PNG, TIFF and WebP files can go in your portfolio.";
        public const string CopyFailed = "The photo couldn't be copied. Try again.";
        public const string NoPhotos = "Choose at least one photo.";
        public const string CategoryRequired = "Choose a portfolio gallery.";

        public static string TooMany(int most) => $"Choose up to {most} photos at a time.";

        public static string TooLarge(long maxBytes) => $"Files must be {maxBytes / 1024 / 1024} MB or smaller to go in your portfolio.";
    }

    /// <summary>
    /// Copies gallery photos into the site's portfolio, at the end of a portfolio gallery: for each photo a
    /// portfolio row is saved first, then the original is copied inside storage, and the portfolio's own
    /// processing takes it from there, as for a browser upload. Counts against the website's storage, not
    /// the galleries'. Nothing in the gallery changes. Needs both the galleries' read and the photos' write.
    /// </summary>
    /// <param name="Category">The portfolio gallery, as <see cref="PhotoValidation.CategoryPattern"/></param>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    [Authorize(Policy = PolicyNames.PhotoWrite)]
    public record CopyClientGalleryMediaToPortfolioCommand(Guid GalleryId, List<Guid> MediaIds, string Category) : IRequest<ClientGalleryPortfolioCopyModel>;

    public class CopyClientGalleryMediaToPortfolioCommandValidator : AbstractValidator<CopyClientGalleryMediaToPortfolioCommand>
    {
        public CopyClientGalleryMediaToPortfolioCommandValidator(IOptions<ClientGallerySettings> settings)
        {
            var most = Math.Max(1, settings.Value.MaxPortfolioCopy);
            RuleFor(v => v.MediaIds)
                .NotEmpty().WithMessage(ClientGalleryPortfolio.NoPhotos)
                .Must(ids => ids == null || ids.Distinct().Count() <= most).WithMessage(ClientGalleryPortfolio.TooMany(most));
            RuleFor(v => v.Category)
                .NotEmpty().WithMessage(ClientGalleryPortfolio.CategoryRequired)
                .Matches(PhotoValidation.CategoryPattern).WithMessage(ClientGalleryPortfolio.CategoryRequired);
        }
    }

    public class CopyClientGalleryMediaToPortfolioCommandHandler(ElysianContext context, IClientGalleryStorage storage, IOptions<ClientGallerySettings> settings,
        IOptions<PhotoStorageSettings> photoSettings, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        ILogger<CopyClientGalleryMediaToPortfolioCommandHandler> logger, StorageQuota? quota = null)
        : IRequestHandler<CopyClientGalleryMediaToPortfolioCommand, ClientGalleryPortfolioCopyModel>
    {
        public async Task<ClientGalleryPortfolioCopyModel> Handle(CopyClientGalleryMediaToPortfolioCommand request, CancellationToken cancellationToken)
        {
            var ids = request.MediaIds.Distinct().ToList();
            var most = Math.Max(1, settings.Value.MaxPortfolioCopy);
            if (ids.Count == 0 || ids.Count > most)
            {
                throw new CustomValidationException([new FluentValidation.Results.ValidationFailure(nameof(request.MediaIds),
                    ids.Count == 0 ? ClientGalleryPortfolio.NoPhotos : ClientGalleryPortfolio.TooMany(most))]);
            }
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);

            // Photos of this gallery, and photos: not a replacement or a copy still on its way
            var photos = (await context.ClientGalleryMedia.AsNoTracking()
                    .Where(m => m.GalleryId == gallery.GalleryId && ids.Contains(m.MediaId) && m.ReplacesMediaId == null && m.CopyOfMediaId == null)
                    .ToListAsync(cancellationToken))
                .ToDictionary(m => m.MediaId);
            if (photos.Count != ids.Count)
            {
                throw new NotFoundException(ClientGalleryLookups.NoPhoto);
            }
            if (photos.Values.Any(p => p.Status != ClientGalleryMediaStatus.Ready))
            {
                throw new ConflictException(ClientGalleryPortfolio.NotReady);
            }

            // In the order named; what the portfolio can't take is said and left
            var maxBytes = photoSettings.Value.MaxUploadBytes;
            var results = new Dictionary<Guid, ClientGalleryPortfolioCopyItemModel>();
            var copying = new List<ClientGalleryMedia>();
            foreach (var photo in ids.Select(id => photos[id]))
            {
                var extension = Path.GetExtension(photo.OriginalFileName).ToLowerInvariant();
                var reason = extension == ".gif" || photo.MimeType == "image/gif" ? ClientGalleryPortfolio.Gif
                    : !PhotoPaths.AllowedExtensions.Contains(extension) ? ClientGalleryPortfolio.WrongType
                    : photo.OriginalSize > maxBytes ? ClientGalleryPortfolio.TooLarge(maxBytes)
                    : null;
                if (reason != null)
                {
                    results[photo.MediaId] = new ClientGalleryPortfolioCopyItemModel(photo.MediaId, null, ClientGalleryPortfolio.Skipped, reason);
                }
                else
                {
                    copying.Add(photo);
                }
            }

            // The website's storage, all of them or none
            if (copying.Count > 0 && quota != null)
            {
                await quota.EnsureRoomAsync(copying.Sum(p => p.OriginalSize), cancellationToken);
            }

            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
            var next = (await context.Photos.Where(p => p.StoryId == null && p.Category == request.Category)
                .MaxAsync(p => (int?)p.SortOrder, cancellationToken) ?? -1) + 1;
            foreach (var photo in copying)
            {
                // The row first: the storage event that processes a portfolio photo gives up when it finds none
                var row = new Photo
                {
                    PhotoId = Guid.NewGuid(),
                    Category = request.Category,
                    StoryId = null,
                    SortOrder = next++,
                    OriginalFileName = Path.GetFileName(photo.OriginalFileName),
                    OriginalFileSize = photo.OriginalSize,
                    Status = PhotoStatus.Uploaded,
                };
                row.OriginalBlobName = PhotoPaths.Original(tenant, row.PhotoId, photo.OriginalFileName);
                context.Photos.Add(row);
                await context.SaveChangesAsync(cancellationToken);

                try
                {
                    await storage.CopyOriginalToPortfolioAsync(photo.OriginalBlobName, row.OriginalBlobName, cancellationToken);
                    results[photo.MediaId] = new ClientGalleryPortfolioCopyItemModel(photo.MediaId, row.PhotoId, ClientGalleryPortfolio.Copied, null);
                }
                catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(ex, "Copying gallery photo {MediaId} to the portfolio as {PhotoId} failed; its row is removed", photo.MediaId, row.PhotoId);
                    context.Photos.Remove(row);
                    await context.SaveChangesAsync(CancellationToken.None);
                    results[photo.MediaId] = new ClientGalleryPortfolioCopyItemModel(photo.MediaId, null, ClientGalleryPortfolio.Failed, ClientGalleryPortfolio.CopyFailed);
                }
            }

            return new ClientGalleryPortfolioCopyModel([.. ids.Select(id => results[id])]);
        }
    }
}
