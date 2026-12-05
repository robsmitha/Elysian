using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    /// <summary>
    /// Makes a set from a list of favorites by moving the list's photos into it. A photo belongs to exactly
    /// one set, so the photos leave the sets they were in; those sets are kept, even if empty.
    ///
    /// The new set is last in the gallery, shown to visitors and downloadable. Every photo of the list that
    /// still exists moves, keeping the gallery's display order. The gallery's content version goes up once:
    /// every visitor's photo list is fetched afresh, and every ZIP made before is no longer handed out. The
    /// lists themselves are untouched (they hold photos, not sets), and so is the cover. One save.
    ///
    /// Asked twice, the second call moves the same photos into a second set and leaves the first empty; two
    /// sets may share a name, as they may anywhere else.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record CreateClientGallerySetFromListCommand(Guid GalleryId, Guid ListId, string Name) : IRequest<ClientGallerySetFromListModel>;

    public class CreateClientGallerySetFromListCommandValidator : AbstractValidator<CreateClientGallerySetFromListCommand>
    {
        public CreateClientGallerySetFromListCommandValidator() => ClientGallerySetRules.Name(RuleFor(v => v.Name));
    }

    public class CreateClientGallerySetFromListCommandHandler(ElysianContext context)
        : IRequestHandler<CreateClientGallerySetFromListCommand, ClientGallerySetFromListModel>
    {
        public const string NothingToMove = "This list has no photos to move.";

        public async Task<ClientGallerySetFromListModel> Handle(CreateClientGallerySetFromListCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var list = await context.RequireListAsync(gallery.GalleryId, request.ListId, cancellationToken);
            var (galleryId, listId) = (gallery.GalleryId, list.ListId);

            // Every photo of the list that still exists, whether or not visitors can see it now
            var favorites = context.ClientGalleryFavorites.Where(f => f.ListId == listId && f.GalleryId == galleryId);
            var photos = await context.ClientGalleryMedia
                .Where(m => m.GalleryId == galleryId && favorites.Any(f => f.MediaId == m.MediaId))
                .ToListAsync(cancellationToken);
            if (photos.Count == 0)
            {
                throw new ConflictException(NothingToMove);
            }

            var sets = await context.ClientGallerySets.AsNoTracking().Where(s => s.GalleryId == galleryId)
                .Select(s => new { s.SetId, s.SortOrder, s.CreatedAt }).ToListAsync(cancellationToken);
            var from = sets.ToDictionary(s => s.SetId);

            var set = new ClientGallerySet
            {
                SetId = Guid.NewGuid(),
                GalleryId = galleryId,
                Name = request.Name.Trim(),
                SortOrder = sets.Count == 0 ? 0 : sets.Max(s => s.SortOrder) + 1,
                Visibility = ClientGallerySetVisibility.Public,
                CanDownload = true,
            };
            context.ClientGallerySets.Add(set);

            // In the order the gallery shows them now: by set, then inside each set
            var position = 0;
            foreach (var photo in photos
                .OrderBy(m => from.GetValueOrDefault(m.SetId)?.SortOrder ?? int.MaxValue).ThenBy(m => from.GetValueOrDefault(m.SetId)?.CreatedAt)
                .ThenBy(m => m.SetId).ThenBy(m => m.SortOrder).ThenBy(m => m.CreatedAt))
            {
                photo.SetId = set.SetId;
                photo.SortOrder = position++;
            }

            gallery.ContentVersion++;
            await context.SaveChangesAsync(cancellationToken);

            return new ClientGallerySetFromListModel(set.ToModel(photos.Count), photos.Count);
        }
    }
}
