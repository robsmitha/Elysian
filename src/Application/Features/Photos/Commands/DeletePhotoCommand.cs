using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Photos.Commands
{
    /// <summary>
    /// Soft-deletes the record, clears the spots it filled, and removes the original and every variant from storage
    /// </summary>
    [Authorize(Policy = PolicyNames.PhotoDelete)]
    public record DeletePhotoCommand(Guid PhotoId) : IRequest<bool>;

    public class DeletePhotoCommandValidator : AbstractValidator<DeletePhotoCommand>
    {
        private readonly ElysianContext _context;
        public DeletePhotoCommandValidator(ElysianContext context)
        {
            _context = context;

            RuleFor(v => v.PhotoId)
                .NotEmpty()
                .MustAsync(BeExistingPhoto)
                    .WithMessage("No matching record found. The ID may be incorrect, or the record has been deleted.");
        }

        public async Task<bool> BeExistingPhoto(Guid photoId, CancellationToken cancellationToken)
        {
            return await _context.Photos.AnyAsync(p => p.PhotoId == photoId, cancellationToken);
        }
    }

    public class DeletePhotoCommandHandler(ElysianContext context, IPhotoStorage photoStorage,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        Elysian.Application.Features.Testimonials.SiteExtrasPublisher? publisher = null) : IRequestHandler<DeletePhotoCommand, bool>
    {
        public async Task<bool> Handle(DeletePhotoCommand request, CancellationToken cancellationToken)
        {
            var photo = await context.Photos.SingleAsync(p => p.PhotoId == request.PhotoId, cancellationToken);
            var onListedStay = await context.OnListedStayAsync([photo.PhotoId], cancellationToken);
            await context.SoftDeletePhotosAsync([photo], cancellationToken);
            await context.SaveChangesAsync(cancellationToken);

            // Before its files go: a property's page on the live site stops asking for them first
            if (onListedStay && publisher != null)
            {
                await publisher.PublishAsync(cancellationToken);
            }

            var tenantIdentifier = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
            await photoStorage.DeletePhotoFilesAsync([photo], tenantIdentifier, cancellationToken);

            return true;
        }
    }

    public static class PhotoDeletion
    {
        /// <summary>
        /// Marks photos deleted and clears the site spots and story heroes they filled. Tracked, not saved.
        /// </summary>
        public static async Task SoftDeletePhotosAsync(this ElysianContext context, IReadOnlyCollection<Photo> photos,
            CancellationToken cancellationToken)
        {
            foreach (var photo in photos)
            {
                photo.IsDeleted = true;
                await context.ClearSpotsForPhotoAsync(photo.PhotoId, cancellationToken);
            }

            var ids = photos.Select(p => p.PhotoId).ToList();
            var heroOf = await context.Stories.Where(s => s.HeroPhotoId != null && ids.Contains(s.HeroPhotoId.Value))
                .ToListAsync(cancellationToken);
            heroOf.ForEach(s => s.HeroPhotoId = null);

            // A property that showed one of them shows one photo fewer
            context.StayPropertyPhotos.RemoveRange(await context.StayPropertyPhotos.Where(l => ids.Contains(l.PhotoId)).ToListAsync(cancellationToken));
            // And a shop's item, the same
            context.ShopItemPhotos.RemoveRange(await context.ShopItemPhotos.Where(l => ids.Contains(l.PhotoId)).ToListAsync(cancellationToken));
        }

        /// <summary>Whether any of these photos is on a property that is on the site, whose page would otherwise go on asking for a file that is gone</summary>
        public static async Task<bool> OnListedStayAsync(this ElysianContext context, IReadOnlyCollection<Guid> photoIds, CancellationToken cancellationToken) =>
            await context.StayPropertyPhotos.AnyAsync(l => photoIds.Contains(l.PhotoId) && l.Property.Status == StayPropertyStatuses.Listed, cancellationToken)
            // Or on an item a shop has on its site, whose page is published with its photos the same way
            || await context.ShopItemPhotos.AnyAsync(l => photoIds.Contains(l.PhotoId) && l.Item.Status == ShopItemStatuses.Active, cancellationToken);

        /// <summary>
        /// Removes each photo's original and variants from storage; call after the delete is saved
        /// </summary>
        public static async Task DeletePhotoFilesAsync(this IPhotoStorage photoStorage, IEnumerable<Photo> photos,
            string tenantIdentifier, CancellationToken cancellationToken)
        {
            foreach (var photo in photos)
            {
                await photoStorage.DeleteOriginalAsync(photo.OriginalBlobName, cancellationToken);
                await photoStorage.DeleteVariantsAsync(PhotoPaths.PhotoFolder(tenantIdentifier, photo.PhotoId), cancellationToken);
            }
        }
    }
}
