using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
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
    // The photographer's own ZIP of a list of favorites, asked for and fetched in the admin app. It is made
    // by the same machinery as a visitor's ZIP and differs in what it holds and who may have it: every photo
    // of the list that is ready, whatever the gallery's download settings say (the photographer owns the
    // files); no email when it is ready and no line in the download log, which are about visitors; and it is
    // found only here, with the gallery of the current site, never by a public request.

    public static class ClientGalleryListArchives
    {
        public const string NoArchive = "No matching download found in this gallery. The ID may be incorrect, or the download has been deleted.";
        public const string Changed = "This download has expired, or the list or the gallery has changed since it was made. Ask for it again.";

        /// <summary>
        /// A ZIP made for the photographer in this gallery of the current site, or "not found". A visitor's
        /// ZIP is not found here: it may hold fewer photos than the list, and it is theirs.
        /// </summary>
        /// <exception cref="NotFoundException">No such ZIP of the photographer's in this gallery, or it is past its time</exception>
        internal static async Task<ClientGalleryArchive> RequireOwnerArchiveAsync(this ElysianContext context, Guid galleryId, Guid archiveId, DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            var archive = await context.FindArchiveAsync(galleryId, archiveId, cancellationToken);
            return archive is { ForOwner: true } && archive.ExpiresAt > now ? archive : throw new NotFoundException(NoArchive);
        }
    }

    /// <summary>
    /// The photographer asks for the ZIP of a list: every photo of it that still exists and is ready, in the
    /// gallery's display order, with no folders. Made in the background like any ZIP; the admin app shows how
    /// far it has got. One that is already made, or being made, for the same list as it is now is the answer
    /// rather than a second one.
    /// </summary>
    /// <param name="Size">"original" or "web"</param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record RequestClientGalleryListArchiveCommand(Guid GalleryId, Guid ListId, string? Size) : IRequest<ClientGalleryArchiveResult>;

    public class RequestClientGalleryListArchiveCommandValidator : AbstractValidator<RequestClientGalleryListArchiveCommand>
    {
        public RequestClientGalleryListArchiveCommandValidator() => ClientGalleryArchiveRules.Size(RuleFor(v => v.Size));
    }

    public class RequestClientGalleryListArchiveCommandHandler(ElysianContext context, IClientGalleryStorage storage, IClientGalleryQueue queue,
        IOptions<ClientGallerySettings> settings, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider,
        ILogger<RequestClientGalleryListArchiveCommandHandler> logger) : IRequestHandler<RequestClientGalleryListArchiveCommand, ClientGalleryArchiveResult>
    {
        public async Task<ClientGalleryArchiveResult> Handle(RequestClientGalleryListArchiveCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var list = await context.RequireListAsync(gallery.GalleryId, request.ListId, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
            var now = timeProvider.GetUtcNow();
            var (galleryId, listId, size) = (gallery.GalleryId, list.ListId, request.Size!);

            // Every photo of the list that is ready: hidden ones, and ones in sets visitors can't see or
            // can't download, are the photographer's to have
            var sets = await context.ClientGallerySets.AsNoTracking().Where(s => s.GalleryId == galleryId)
                .OrderBy(s => s.SortOrder).ThenBy(s => s.CreatedAt).Select(s => s.SetId).ToListAsync(cancellationToken);
            var order = sets.Select((id, i) => (id, i)).ToDictionary(x => x.id, x => x.i);
            var favorites = context.ClientGalleryFavorites.Where(f => f.ListId == listId && f.GalleryId == galleryId);
            var photos = (await context.ClientGalleryMedia.AsNoTracking()
                    .Where(m => m.GalleryId == galleryId && m.Status == ClientGalleryMediaStatus.Ready && favorites.Any(f => f.MediaId == m.MediaId))
                    .ForArchive()
                    .ToListAsync(cancellationToken))
                .OrderBy(m => order.GetValueOrDefault(m.SetId, int.MaxValue)).ThenBy(m => m.SetId).ThenBy(m => m.SortOrder).ThenBy(m => m.CreatedAt)
                .ToList();
            if (photos.Count == 0)
            {
                return new ClientGalleryArchiveResult(null, ClientGalleryProofingReasons.Empty);
            }

            // Only ever one of the photographer's own: a visitor's ZIP of the same list may hold fewer photos
            var archive = await ClientGalleryArchiveMaking.FindMadeAsync(context, gallery, ClientGalleryArchiveScopes.List, null, list, size, forOwner: true,
                ClientGalleryAudience.Guest, now, cancellationToken);
            if (archive != null)
            {
                return new ClientGalleryArchiveResult(ClientGalleryArchiveJobs.ToModel(archive));
            }
            if (await ClientGalleryArchiveMaking.IsBusyAsync(context, galleryId, settings.Value, now, cancellationToken))
            {
                return new ClientGalleryArchiveResult(null, ClientGalleryArchiveRules.Busy, RetryAt: now + RequestClientGalleryArchiveCommandHandler.BusyFor);
            }

            archive = await ClientGalleryArchiveMaking.CreateAsync(context, storage, queue, settings.Value, logger, tenant, gallery, ClientGalleryArchiveScopes.List, size,
                photos, folders: null, set: null, list, forOwner: true, ClientGalleryAudience.Guest, visitorId: null, now, beforeSave: null, cancellationToken);
            return new ClientGalleryArchiveResult(ClientGalleryArchiveJobs.ToModel(archive));
        }
    }

    /// <summary>
    /// How the photographer's ZIP of a list is coming along
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryListArchiveQuery(Guid GalleryId, Guid ArchiveId) : IRequest<ClientGalleryArchiveModel>;

    public class GetClientGalleryListArchiveQueryHandler(ElysianContext context, TimeProvider timeProvider)
        : IRequestHandler<GetClientGalleryListArchiveQuery, ClientGalleryArchiveModel>
    {
        public async Task<ClientGalleryArchiveModel> Handle(GetClientGalleryListArchiveQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var archive = await context.RequireOwnerArchiveAsync(gallery.GalleryId, request.ArchiveId, timeProvider.GetUtcNow(), cancellationToken);
            return ClientGalleryArchiveJobs.ToModel(archive);
        }
    }

    /// <summary>
    /// The links to the photographer's finished ZIP of a list: one per part, each reading that one file for a
    /// day and answering as an attachment. Nothing is written: the download log is of visitors.
    ///
    /// A ZIP made before the list's photos changed, or before the gallery's did, is no longer handed out
    /// (<see cref="GoneException"/>); asking for the list's ZIP again makes a new one.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryListArchiveLinksQuery(Guid GalleryId, Guid ArchiveId) : IRequest<ClientGalleryArchiveLinksResult>;

    public class GetClientGalleryListArchiveLinksQueryHandler(ElysianContext context, IClientGalleryStorage storage, IOptions<ClientGallerySettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider)
        : IRequestHandler<GetClientGalleryListArchiveLinksQuery, ClientGalleryArchiveLinksResult>
    {
        public async Task<ClientGalleryArchiveLinksResult> Handle(GetClientGalleryListArchiveLinksQuery request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var now = timeProvider.GetUtcNow();
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;
            var galleryId = gallery.GalleryId;
            var archive = await context.RequireOwnerArchiveAsync(galleryId, request.ArchiveId, now, cancellationToken);

            var list = archive.ListId is Guid listId
                ? await context.ClientGalleryFavoriteLists.AsNoTracking().FirstOrDefaultAsync(l => l.ListId == listId && l.GalleryId == galleryId, cancellationToken)
                : null;
            if (list == null || list.Version != archive.ListVersion || archive.ContentVersion != gallery.ContentVersion)
            {
                throw new GoneException(ClientGalleryListArchives.Changed);
            }
            if (archive.Status != ClientGalleryArchiveStatuses.Ready)
            {
                return new ClientGalleryArchiveLinksResult(null, Status: archive.Status);
            }

            return new ClientGalleryArchiveLinksResult(await ClientGalleryArchiveMaking.LinksAsync(storage, settings.Value, tenant, archive, now, cancellationToken));
        }
    }
}
