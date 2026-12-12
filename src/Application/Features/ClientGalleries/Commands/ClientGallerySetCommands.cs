using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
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
    internal static class ClientGallerySetRules
    {
        public static void Name<T>(IRuleBuilder<T, string> rule) => rule
            .Must(n => !string.IsNullOrWhiteSpace(n)).WithMessage("Give the set a name.")
            .MaximumLength(120).WithMessage("The set's name can be up to 120 characters.");

        public static ClientGallerySetModel ToModel(this ClientGallerySet set, int photos) =>
            new(set.SetId, set.Name, set.Description, set.SortOrder, set.Visibility.ToString().ToLowerInvariant(), set.CanDownload, photos, set.FavoriteLimit);

        public static ClientGallerySetVisibility? ParseVisibility(string? visibility) =>
            Enum.GetValues<ClientGallerySetVisibility>().Cast<ClientGallerySetVisibility?>()
                .FirstOrDefault(v => string.Equals(v.ToString(), visibility?.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A new, empty set at the end of the gallery
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record CreateClientGallerySetCommand(Guid GalleryId, string Name) : IRequest<ClientGallerySetModel>;

    public class CreateClientGallerySetCommandValidator : AbstractValidator<CreateClientGallerySetCommand>
    {
        public CreateClientGallerySetCommandValidator() => ClientGallerySetRules.Name(RuleFor(v => v.Name));
    }

    public class CreateClientGallerySetCommandHandler(ElysianContext context) : IRequestHandler<CreateClientGallerySetCommand, ClientGallerySetModel>
    {
        public async Task<ClientGallerySetModel> Handle(CreateClientGallerySetCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var last = await context.ClientGallerySets.Where(s => s.GalleryId == gallery.GalleryId).MaxAsync(s => (int?)s.SortOrder, cancellationToken);

            var set = new ClientGallerySet
            {
                SetId = Guid.NewGuid(),
                GalleryId = gallery.GalleryId,
                Name = request.Name.Trim(),
                SortOrder = (last ?? -1) + 1,
                Visibility = ClientGallerySetVisibility.Public,
            };
            context.ClientGallerySets.Add(set);
            gallery.ContentVersion++;
            await context.SaveChangesAsync(cancellationToken);

            return set.ToModel(0);
        }
    }

    /// <param name="Visibility">
    /// "public", "clientonly" or "hidden"; null leaves it as it is. A public set is listed to every visitor, a
    /// "clientonly" one only to a proven contact, and a hidden one to nobody
    /// </param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    /// <param name="FavoriteLimit">
    /// The most photos of the set one favorites list may hold, 1 to 2,000; 0 for no limit; null leaves it as it is
    /// </param>
    public record UpdateClientGallerySetCommand(Guid GalleryId, Guid SetId, string Name, string? Description = null, string? Visibility = null,
        int? FavoriteLimit = null) : IRequest<ClientGallerySetModel>;

    public class UpdateClientGallerySetCommandValidator : AbstractValidator<UpdateClientGallerySetCommand>
    {
        public UpdateClientGallerySetCommandValidator()
        {
            ClientGallerySetRules.Name(RuleFor(v => v.Name));
            RuleFor(v => v.Description).MaximumLength(1000).WithMessage("The set's description can be up to 1,000 characters.");
            RuleFor(v => v.Visibility)
                .Must(v => ClientGallerySetRules.ParseVisibility(v) != null)
                .When(v => v.Visibility != null)
                .WithMessage("Choose public, clientonly or hidden.");
            RuleFor(v => v.FavoriteLimit).InclusiveBetween(0, ClientGalleryFavorites.MaxPerListCeiling)
                .WithMessage("The most photos chosen from a set must be between 1 and 2,000, or empty.");
        }
    }

    public class UpdateClientGallerySetCommandHandler(ElysianContext context) : IRequestHandler<UpdateClientGallerySetCommand, ClientGallerySetModel>
    {
        public async Task<ClientGallerySetModel> Handle(UpdateClientGallerySetCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var set = await context.RequireSetAsync(gallery.GalleryId, request.SetId, cancellationToken);

            set.Name = request.Name.Trim();
            set.Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim();
            set.Visibility = ClientGallerySetRules.ParseVisibility(request.Visibility) ?? set.Visibility;
            if (request.FavoriteLimit is { } limit)
            {
                set.FavoriteLimit = limit == 0 ? null : limit;
            }
            gallery.ContentVersion++;
            await context.SaveChangesAsync(cancellationToken);

            var photos = await context.ClientGalleryMedia.CountAsync(m => m.SetId == set.SetId, cancellationToken);
            return set.ToModel(photos);
        }
    }

    /// <summary>
    /// Deletes a set and the photos in it. A gallery keeps at least one set, so its last can't be deleted.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryDelete)]
    public record DeleteClientGallerySetCommand(Guid GalleryId, Guid SetId) : IRequest<bool>;

    public class DeleteClientGallerySetCommandHandler(ElysianContext context, IClientGalleryQueue queue,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, ClientGalleryHeads heads)
        : IRequestHandler<DeleteClientGallerySetCommand, bool>
    {
        public async Task<bool> Handle(DeleteClientGallerySetCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var set = await context.RequireSetAsync(gallery.GalleryId, request.SetId, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            if (await context.ClientGallerySets.CountAsync(s => s.GalleryId == gallery.GalleryId, cancellationToken) <= 1)
            {
                throw new ConflictException("A gallery needs at least one set. Add another set before deleting this one.");
            }

            var media = await context.ClientGalleryMedia.Where(m => m.GalleryId == gallery.GalleryId && m.SetId == set.SetId).ToListAsync(cancellationToken);

            // Queued before the delete is saved; see DeleteClientGalleryCommandHandler.RemovalDelay
            await queue.EnqueueManyAsync(media.Select(m => new ClientGalleryJobMessage(tenant, ClientGalleryJobNames.DeleteMedia, gallery.GalleryId, m.MediaId)),
                DeleteClientGalleryCommandHandler.RemovalDelay, cancellationToken);

            var lostCover = gallery.SoftDelete(media);
            set.IsDeleted = true;
            gallery.ContentVersion++;
            await context.SaveChangesAsync(cancellationToken);

            if (lostCover && gallery.Status != ClientGalleryStatus.Draft)
            {
                await heads.SyncAsync(gallery, cancellationToken);
            }
            if (lostCover)
            {
                await heads.QueueCoverCleanupAsync(gallery.GalleryId, cancellationToken);
            }
            return true;
        }
    }

    /// <summary>
    /// Puts the gallery's sets in the order given. A set left out keeps its place after the ones named.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record ReorderClientGallerySetsCommand(Guid GalleryId, List<Guid> SetIds) : IRequest<bool>;

    public class ReorderClientGallerySetsCommandValidator : AbstractValidator<ReorderClientGallerySetsCommand>
    {
        public ReorderClientGallerySetsCommandValidator()
        {
            RuleFor(v => v.SetIds)
                .NotEmpty().WithMessage("List the sets in the order you want them.")
                .Must(ids => ids == null || ids.Distinct().Count() == ids.Count).WithMessage("Each set can only appear once.");
        }
    }

    public class ReorderClientGallerySetsCommandHandler(ElysianContext context) : IRequestHandler<ReorderClientGallerySetsCommand, bool>
    {
        public async Task<bool> Handle(ReorderClientGallerySetsCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var sets = await context.ClientGallerySets.Where(s => s.GalleryId == gallery.GalleryId)
                .OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedAt).ToListAsync(cancellationToken);

            var named = request.SetIds.Select(id => sets.FirstOrDefault(s => s.SetId == id)).Where(s => s != null).Select(s => s!).ToList();
            var order = 0;
            foreach (var set in named.Concat(sets.Except(named)))
            {
                set.SortOrder = order++;
            }
            gallery.ContentVersion++;
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
    }
}
