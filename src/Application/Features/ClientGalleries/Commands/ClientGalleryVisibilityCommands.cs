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
    /// <summary>
    /// The photographer chooses who some photos are shown to: everyone who can open the gallery, only their
    /// contacts once they have confirmed their address, or nobody. A photo is listed to a visitor only when
    /// its set says yes as well. One choice for every photo sent, all of them or none: an id that is not a
    /// photo of this gallery is "not found", and nothing changes.
    ///
    /// The gallery's content version goes up once when any photo changes, so a visitor's photo list is
    /// drawn afresh and no ZIP made before is handed out again. The head is not touched: the cover is a copy
    /// shown before the access code, and stays whatever its photo is set to; the answer says when it is one
    /// of these, so the admin app can say so.
    /// </summary>
    /// <param name="Visibility">"everyone", "contacts" or "hidden"</param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record SetClientGalleryMediaVisibilityCommand(Guid GalleryId, List<Guid> MediaIds, string Visibility) : IRequest<ClientGalleryMediaVisibilityResult>;

    public class SetClientGalleryMediaVisibilityCommandValidator : AbstractValidator<SetClientGalleryMediaVisibilityCommand>
    {
        /// <summary>A screenful of selected photos and then some; the admin app sends more in turns</summary>
        public const int MaxIds = 500;

        public SetClientGalleryMediaVisibilityCommandValidator()
        {
            RuleFor(v => v.MediaIds)
                .NotEmpty().WithMessage("Choose the photos to change.")
                .Must(ids => ids == null || ids.Count <= MaxIds).WithMessage($"Up to {MaxIds} photos can be changed at a time.")
                .Must(ids => ids == null || ids.Distinct().Count() == ids.Count).WithMessage("Each photo can only appear once.");
            RuleFor(v => v.Visibility)
                .Must(v => v != null && ClientGalleryMediaVisibilities.All.Contains(v, StringComparer.Ordinal))
                .WithMessage("Choose everyone, contacts or hidden.");
        }
    }

    public class SetClientGalleryMediaVisibilityCommandHandler(ElysianContext context)
        : IRequestHandler<SetClientGalleryMediaVisibilityCommand, ClientGalleryMediaVisibilityResult>
    {
        public async Task<ClientGalleryMediaVisibilityResult> Handle(SetClientGalleryMediaVisibilityCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);

            // Only this gallery's photos: an id from anywhere else, another site's included, matches nothing
            var ids = request.MediaIds;
            var media = await context.ClientGalleryMedia.Where(m => m.GalleryId == gallery.GalleryId && ids.Contains(m.MediaId)).ToListAsync(cancellationToken);
            if (media.Count != ids.Count)
            {
                throw new NotFoundException(ClientGalleryLookups.NoPhoto);
            }

            var changed = media.Count(m => m.SetVisibility(request.Visibility));
            if (changed > 0)
            {
                gallery.ContentVersion++;
                await context.SaveChangesAsync(cancellationToken);
            }

            var coverAffected = request.Visibility != ClientGalleryMediaVisibilities.Everyone
                && gallery.CoverMediaId is Guid cover && media.Any(m => m.MediaId == cover);
            return new ClientGalleryMediaVisibilityResult(changed, coverAffected);
        }
    }

    /// <summary>
    /// A short-lived link that shows the gallery's real page inside the admin app, whatever the gallery's
    /// status and without its access code: for the Design tab's preview, and "see the gallery as a
    /// contact". It names this gallery of this site and who to show it as, and nothing else. It reads: the
    /// page it opens can't send, change or download anything, counts no view and sets no cookie.
    ///
    /// Named as a query because it writes nothing; the admin app asks for it with a POST.
    /// </summary>
    /// <param name="As">"guest" (the default) or "contact"</param>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryPreviewLinkQuery(Guid GalleryId, string? As = null) : IRequest<ClientGalleryPreviewLinkModel>;

    public class GetClientGalleryPreviewLinkQueryValidator : AbstractValidator<GetClientGalleryPreviewLinkQuery>
    {
        public GetClientGalleryPreviewLinkQueryValidator() => RuleFor(v => v.As)
            .Must(a => a == null || ClientGalleryAudiences.All.Contains(a, StringComparer.Ordinal))
            .WithMessage("Choose to see the gallery as a guest or as a contact.");
    }

    public class GetClientGalleryPreviewLinkQueryHandler(ElysianContext context, IClientGalleryPreviewTokens previews,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor) : IRequestHandler<GetClientGalleryPreviewLinkQuery, ClientGalleryPreviewLinkModel>
    {
        public async Task<ClientGalleryPreviewLinkModel> Handle(GetClientGalleryPreviewLinkQuery request, CancellationToken cancellationToken)
        {
            // Found through the tenant's own context: another site's gallery is not found
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            var (token, expiresAt) = previews.Issue(tenant, gallery.GalleryId, ClientGalleryAudiences.Parse(request.As));
            return new ClientGalleryPreviewLinkModel(token, expiresAt);
        }
    }
}
