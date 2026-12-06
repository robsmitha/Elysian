using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    /// <summary>
    /// Puts photos in a set, in the order given. A photo named here that was in another set of the gallery
    /// moves to this one; a photo of the set left out keeps its place after the ones named.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record ReorderClientGalleryMediaCommand(Guid GalleryId, Guid SetId, List<Guid> MediaIds) : IRequest<bool>;

    public class ReorderClientGalleryMediaCommandValidator : AbstractValidator<ReorderClientGalleryMediaCommand>
    {
        /// <summary>A whole large set can be put in order at once</summary>
        public const int MaxIds = 5000;

        public ReorderClientGalleryMediaCommandValidator()
        {
            RuleFor(v => v.MediaIds)
                .NotEmpty().WithMessage("List the photos in the order you want them.")
                .Must(ids => ids == null || ids.Count <= MaxIds).WithMessage($"Up to {MaxIds} photos can be put in order at a time.")
                .Must(ids => ids == null || ids.Distinct().Count() == ids.Count).WithMessage("Each photo can only appear once.");
        }
    }

    public class ReorderClientGalleryMediaCommandHandler(ElysianContext context) : IRequestHandler<ReorderClientGalleryMediaCommand, bool>
    {
        public async Task<bool> Handle(ReorderClientGalleryMediaCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var set = await context.RequireSetAsync(gallery.GalleryId, request.SetId, cancellationToken);

            // Only this gallery's photos: an id from anywhere else matches nothing
            var media = await context.ClientGalleryMedia
                .Where(m => m.GalleryId == gallery.GalleryId && (m.SetId == set.SetId || request.MediaIds.Contains(m.MediaId)))
                .ToListAsync(cancellationToken);
            var byId = media.ToDictionary(m => m.MediaId);

            var named = request.MediaIds.Where(byId.ContainsKey).Select(id => byId[id]).ToList();
            var rest = media.Where(m => m.SetId == set.SetId).Except(named).OrderBy(m => m.SortOrder).ThenBy(m => m.CreatedAt);

            var order = 0;
            foreach (var photo in named.Concat(rest))
            {
                photo.SetId = set.SetId;
                photo.SortOrder = order++;
            }
            gallery.ContentVersion++;
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
    }

    /// <summary>
    /// Deletes photos from a gallery. They leave the gallery at once; their files are removed in the background.
    /// </summary>
    /// <returns>How many were deleted</returns>
    [Authorize(Policy = PolicyNames.DeliveryDelete)]
    public record DeleteClientGalleryMediaCommand(Guid GalleryId, List<Guid> MediaIds) : IRequest<int>;

    public class DeleteClientGalleryMediaCommandValidator : ClientGalleryMediaIdsValidator<DeleteClientGalleryMediaCommand>
    {
        public DeleteClientGalleryMediaCommandValidator() => Ids(v => v.MediaIds);
    }

    public class DeleteClientGalleryMediaCommandHandler(ElysianContext context, IClientGalleryQueue queue,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, ClientGalleryHeads heads)
        : IRequestHandler<DeleteClientGalleryMediaCommand, int>
    {
        public async Task<int> Handle(DeleteClientGalleryMediaCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            var media = await context.ClientGalleryMedia
                .Where(m => m.GalleryId == gallery.GalleryId && request.MediaIds.Contains(m.MediaId))
                .ToListAsync(cancellationToken);
            if (media.Count == 0)
            {
                return 0;
            }

            // Queued before the delete is saved; see DeleteClientGalleryCommandHandler.RemovalDelay
            await queue.EnqueueManyAsync(media.Select(m => new ClientGalleryJobMessage(tenant, ClientGalleryJobNames.DeleteMedia, gallery.GalleryId, m.MediaId)),
                DeleteClientGalleryCommandHandler.RemovalDelay, cancellationToken);

            var lostCover = gallery.SoftDelete(media);
            await context.SaveChangesAsync(cancellationToken);

            if (lostCover && gallery.Status != ClientGalleryStatus.Draft)
            {
                await heads.SyncAsync(gallery, cancellationToken);
            }
            if (lostCover)
            {
                await heads.QueueCoverCleanupAsync(gallery.GalleryId, cancellationToken);
            }
            return media.Count;
        }
    }

    /// <summary>
    /// Tries again to make the display sizes of photos that failed, or that have been stuck processing.
    /// Photos that are ready, or still uploading, are left alone.
    /// </summary>
    /// <returns>How many were queued</returns>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record ReprocessClientGalleryMediaCommand(Guid GalleryId, List<Guid> MediaIds) : IRequest<int>;

    public class ReprocessClientGalleryMediaCommandValidator : ClientGalleryMediaIdsValidator<ReprocessClientGalleryMediaCommand>
    {
        public ReprocessClientGalleryMediaCommandValidator() => Ids(v => v.MediaIds);
    }

    public class ReprocessClientGalleryMediaCommandHandler(ElysianContext context, IClientGalleryQueue queue,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor) : IRequestHandler<ReprocessClientGalleryMediaCommand, int>
    {
        public async Task<int> Handle(ReprocessClientGalleryMediaCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            var media = await context.ClientGalleryMedia
                .Where(m => m.GalleryId == gallery.GalleryId && request.MediaIds.Contains(m.MediaId)
                    && (m.Status == ClientGalleryMediaStatus.Failed || m.Status == ClientGalleryMediaStatus.Processing))
                .ToListAsync(cancellationToken);

            // Shown as working again straight away, so the photographer sees the retry was taken
            foreach (var photo in media)
            {
                photo.Status = ClientGalleryMediaStatus.Processing;
                photo.ProcessingError = null;
                // Stamped even when it was already processing, so the sweep gives a copy retried now its full hour
                context.Entry(photo).Property(m => m.Status).IsModified = true;
            }
            await context.SaveChangesAsync(cancellationToken);

            // A copy is made again from the photo it copies; anything else from its upload
            await queue.EnqueueManyAsync(media.Select(m => new ClientGalleryJobMessage(tenant,
                m.CopyOfMediaId != null ? ClientGalleryJobNames.CopyMedia : ClientGalleryJobNames.Process, gallery.GalleryId, m.MediaId)),
                null, cancellationToken);
            return media.Count;
        }
    }
}
