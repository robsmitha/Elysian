using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.Photos;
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
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    /// <param name="MediaId">The photo the file takes the place of</param>
    /// <param name="FileSize">What the browser says the file's size is. Held against the allowance until the real file is measured.</param>
    public record ClientGalleryReplaceFile(Guid MediaId, string FileName, long FileSize);

    /// <summary>
    /// Asks for somewhere to upload new files that take the place of photos already in the gallery. Each file
    /// gets a row of its own, with a new id, and a link to write it to; the browser then reports it finished as
    /// for any upload. When its display sizes are made, it takes the old photo's set, place, visibility,
    /// favorites, comments and download records, and the old photo goes (see
    /// <see cref="ProcessClientGalleryMediaCommand"/>). Until then visitors see the old photo.
    ///
    /// All or nothing: every photo named is one of this gallery's that has finished processing, and every
    /// file follows the upload rules and fits in the allowance. A photo that already has a replacement on its
    /// way has that one dropped, and this one starts.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record ReplaceClientGalleryMediaCommand(Guid GalleryId, List<ClientGalleryReplaceFile> Files) : IRequest<ClientGalleryReplaceUploadsModel>;

    public class ReplaceClientGalleryMediaCommandValidator : AbstractValidator<ReplaceClientGalleryMediaCommand>
    {
        public ReplaceClientGalleryMediaCommandValidator(IOptions<ClientGallerySettings> settings)
        {
            RuleFor(v => v.Files)
                .NotEmpty().WithMessage("Choose at least one photo to replace.")
                .Must(files => files == null || files.Count <= CreateClientGalleryUploadsCommandValidator.MaxFiles)
                .WithMessage($"Up to {CreateClientGalleryUploadsCommandValidator.MaxFiles} photos can be replaced at a time.")
                .Must(files => files == null || files.Select(f => f.MediaId).Distinct().Count() == files.Count)
                .WithMessage(ReplaceClientGalleryMediaCommandHandler.OnceEach);

            RuleForEach(v => v.Files).ChildRules(file =>
                CreateClientGalleryUploadsCommandValidator.FileRules(file, f => f.FileName, f => f.FileSize, settings.Value));
        }
    }

    public class ReplaceClientGalleryMediaCommandHandler(ElysianContext context, IClientGalleryStorage storage, IClientGalleryQueue queue,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, StorageQuota? quota = null)
        : IRequestHandler<ReplaceClientGalleryMediaCommand, ClientGalleryReplaceUploadsModel>
    {
        public const string NotReady = "Only a photo that has finished processing can be replaced.";
        public const string OnceEach = "Each photo can only be replaced by one file at a time.";

        public async Task<ClientGalleryReplaceUploadsModel> Handle(ReplaceClientGalleryMediaCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            // Photos of this gallery only, and never a replacement that is itself on its way
            var ids = request.Files.Select(f => f.MediaId).Distinct().ToList();
            var photos = await context.ClientGalleryMedia
                .Where(m => m.GalleryId == gallery.GalleryId && ids.Contains(m.MediaId) && m.ReplacesMediaId == null)
                .ToDictionaryAsync(m => m.MediaId, cancellationToken);
            if (ids.Count != request.Files.Count)
            {
                // The validator says so first; this is for a caller that skipped it
                throw new CustomValidationException([new FluentValidation.Results.ValidationFailure(nameof(request.Files), OnceEach)]);
            }
            if (photos.Count != ids.Count)
            {
                throw new NotFoundException(ClientGalleryLookups.NoPhoto);
            }
            if (photos.Values.Any(m => m.Status != ClientGalleryMediaStatus.Ready))
            {
                throw new ConflictException(NotReady);
            }

            var earlier = await ClientGalleryReplacements.OnTheirWayAsync(context, gallery.GalleryId, ids, cancellationToken);

            // The new files have to fit; the old photos count until the swap, and a replacement dropped here gives back what it held
            if (quota != null)
            {
                await quota.EnsureDeliveryRoomAsync(request.Files.Sum(f => f.FileSize) - ClientGalleryReplacements.Arriving(earlier), cancellationToken);
            }

            var rows = request.Files.Select(file =>
            {
                var old = photos[file.MediaId];
                var mediaId = Guid.NewGuid();
                return new ClientGalleryMedia
                {
                    MediaId = mediaId,
                    GalleryId = gallery.GalleryId,
                    ReplacesMediaId = old.MediaId,
                    // Where it will go; taken again from the old photo when the swap is made
                    SetId = old.SetId,
                    SortOrder = old.SortOrder,
                    IsClientPrivate = old.IsClientPrivate,
                    IsHidden = old.IsHidden,
                    OriginalFileName = Path.GetFileName(file.FileName),
                    OriginalBlobName = ClientGalleryPaths.Original(tenant, gallery.GalleryId, mediaId, file.FileName),
                    DeclaredSize = file.FileSize,
                    Status = ClientGalleryMediaStatus.Uploading,
                };
            }).ToList();

            await ClientGalleryReplacements.DropAsync(context, queue, tenant, gallery.GalleryId, earlier, cancellationToken);
            context.ClientGalleryMedia.AddRange(rows);
            await context.SaveChangesAsync(cancellationToken);

            var uploads = new List<ClientGalleryReplaceUploadModel>(rows.Count);
            foreach (var row in rows)
            {
                uploads.Add(new ClientGalleryReplaceUploadModel(row.MediaId, row.ReplacesMediaId!.Value,
                    (await storage.CreateUploadUriAsync(row.OriginalBlobName, cancellationToken)).ToString()));
            }
            return new ClientGalleryReplaceUploadsModel(uploads);
        }
    }

    /// <summary>
    /// Drops the replacements on their way to the photos named: the photos stay as they are. All or nothing:
    /// every photo named is one of this gallery's.
    /// </summary>
    /// <param name="MediaIds">The photos being replaced, not the replacements</param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record CancelClientGalleryMediaReplaceCommand(Guid GalleryId, List<Guid> MediaIds) : IRequest<ClientGalleryReplaceCancelModel>;

    public class CancelClientGalleryMediaReplaceCommandValidator : ClientGalleryMediaIdsValidator<CancelClientGalleryMediaReplaceCommand>
    {
        public CancelClientGalleryMediaReplaceCommandValidator() => Ids(v => v.MediaIds);
    }

    public class CancelClientGalleryMediaReplaceCommandHandler(ElysianContext context, IClientGalleryQueue queue,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor)
        : IRequestHandler<CancelClientGalleryMediaReplaceCommand, ClientGalleryReplaceCancelModel>
    {
        public async Task<ClientGalleryReplaceCancelModel> Handle(CancelClientGalleryMediaReplaceCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            var ids = request.MediaIds.Distinct().ToList();
            var found = await context.ClientGalleryMedia
                .CountAsync(m => m.GalleryId == gallery.GalleryId && ids.Contains(m.MediaId) && m.ReplacesMediaId == null, cancellationToken);
            if (found != ids.Count)
            {
                throw new NotFoundException(ClientGalleryLookups.NoPhoto);
            }

            var earlier = await ClientGalleryReplacements.OnTheirWayAsync(context, gallery.GalleryId, ids, cancellationToken);
            var dropped = await ClientGalleryReplacements.DropAsync(context, queue, tenant, gallery.GalleryId, earlier, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            return new ClientGalleryReplaceCancelModel(dropped);
        }
    }

    /// <summary>Replacements on their way, and dropping them</summary>
    public static class ClientGalleryReplacements
    {
        public const string OldGone = "The photo was deleted while its replacement was being prepared.";

        /// <summary>The replacements, not yet swapped in, of these photos of a gallery. Tracked.</summary>
        public static Task<List<ClientGalleryMedia>> OnTheirWayAsync(ElysianContext context, Guid galleryId, IReadOnlyCollection<Guid> photoIds,
            CancellationToken cancellationToken) =>
            context.ClientGalleryMedia
                .Where(m => m.GalleryId == galleryId && m.ReplacesMediaId != null && photoIds.Contains(m.ReplacesMediaId.Value))
                .ToListAsync(cancellationToken);

        /// <summary>What these rows hold against the allowance while they arrive, as the allowance counts it</summary>
        public static long Arriving(IEnumerable<ClientGalleryMedia> rows) =>
            rows.Where(m => m.Status is ClientGalleryMediaStatus.Uploading or ClientGalleryMediaStatus.Processing).Sum(m => m.DeclaredSize);

        /// <summary>
        /// Marks replacements deleted, their files' removal queued first (see
        /// <see cref="DeleteClientGalleryCommandHandler.RemovalDelay"/>; it refuses while a row is there). A
        /// replacement holds nothing in the gallery's total until it is swapped in. On SQL Server this is
        /// written at once, and only to rows that are still replacements: one swapped in meanwhile is a photo
        /// now and stays. Elsewhere it is tracked, not saved.
        /// </summary>
        /// <returns>How many were dropped</returns>
        public static async Task<int> DropAsync(ElysianContext context, IClientGalleryQueue queue, string tenant, Guid galleryId,
            IReadOnlyCollection<ClientGalleryMedia> rows, CancellationToken cancellationToken)
        {
            if (rows.Count == 0)
            {
                return 0;
            }
            await queue.EnqueueManyAsync(rows.Select(m => new ClientGalleryJobMessage(tenant, ClientGalleryJobNames.DeleteMedia, galleryId, m.MediaId)),
                DeleteClientGalleryCommandHandler.RemovalDelay, cancellationToken);
            if (context.Database.IsRelational())
            {
                var ids = rows.Select(m => m.MediaId).ToList();
                var dropped = await context.ClientGalleryMedia
                    .Where(m => m.GalleryId == galleryId && ids.Contains(m.MediaId) && m.ReplacesMediaId != null && m.Status != ClientGalleryMediaStatus.Ready)
                    .ExecuteUpdateAsync(set => set.SetProperty(m => m.IsDeleted, true), cancellationToken);
                foreach (var row in rows)
                {
                    context.Entry(row).State = EntityState.Detached;
                }
                return dropped;
            }
            foreach (var row in rows)
            {
                row.IsDeleted = true;
            }
            return rows.Count;
        }
    }
}
