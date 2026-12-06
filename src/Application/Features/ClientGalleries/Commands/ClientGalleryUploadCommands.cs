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
    /// <param name="FileSize">What the browser says the file's size is. Held against the allowance until the real file is measured.</param>
    public record ClientGalleryUploadFile(string FileName, long FileSize);

    /// <summary>
    /// Asks for somewhere to upload a batch of photos. Each file gets a row and a link the browser can write
    /// that one file to, straight into storage. A batch, not a file, per request: a 2,000-photo gallery is
    /// 40 requests instead of 2,000.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record CreateClientGalleryUploadsCommand(Guid GalleryId, Guid SetId, List<ClientGalleryUploadFile> Files) : IRequest<ClientGalleryUploadsModel>;

    public class CreateClientGalleryUploadsCommandValidator : AbstractValidator<CreateClientGalleryUploadsCommand>
    {
        public const int MaxFiles = 50;

        public CreateClientGalleryUploadsCommandValidator(IOptions<ClientGallerySettings> settings)
        {
            RuleFor(v => v.Files)
                .NotEmpty().WithMessage("Choose at least one photo to upload.")
                .Must(files => files == null || files.Count <= MaxFiles).WithMessage($"Up to {MaxFiles} photos can be started at a time.");

            RuleForEach(v => v.Files).ChildRules(file => FileRules(file, f => f.FileName, f => f.FileSize, settings.Value));
        }

        /// <summary>
        /// The rules for one file, with the messages the photographer reads: every way of sending a file into a
        /// gallery (an upload, a replacement) holds it to the same
        /// </summary>
        public static void FileRules<T>(AbstractValidator<T> file, System.Linq.Expressions.Expression<Func<T, string>> name,
            System.Linq.Expressions.Expression<Func<T, long>> size, ClientGallerySettings settings)
        {
            var megabytes = settings.MaxUploadBytes / 1024 / 1024;
            var nameOf = name.Compile();

            file.RuleFor(name)
                .NotEmpty().WithMessage("Every file needs a name.")
                .MaximumLength(256).WithMessage("A file's name can be up to 256 characters.")
                .Must(n => ClientGalleryPaths.AllowedExtensions.Contains(Path.GetExtension(n ?? string.Empty).ToLowerInvariant()))
                .WithMessage(f => $"{Path.GetFileName(nameOf(f))} can't be uploaded. Photos must be {string.Join(", ", ClientGalleryPaths.AllowedExtensions)} files.");

            file.RuleFor(size)
                .GreaterThan(0).WithMessage(f => $"{Path.GetFileName(nameOf(f))} is empty.")
                .LessThanOrEqualTo(settings.MaxUploadBytes).WithMessage(f => $"{Path.GetFileName(nameOf(f))} is larger than {megabytes} MB.");
        }
    }

    public class CreateClientGalleryUploadsCommandHandler(ElysianContext context, IClientGalleryStorage storage,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, StorageQuota? quota = null)
        : IRequestHandler<CreateClientGalleryUploadsCommand, ClientGalleryUploadsModel>
    {
        public async Task<ClientGalleryUploadsModel> Handle(CreateClientGalleryUploadsCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var set = await context.RequireSetAsync(gallery.GalleryId, request.SetId, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            // Before anything is recorded: the whole batch has to fit in what is left of the allowance
            if (quota != null)
            {
                await quota.EnsureDeliveryRoomAsync(request.Files.Sum(f => f.FileSize), cancellationToken);
            }

            var last = await context.ClientGalleryMedia
                .Where(m => m.GalleryId == gallery.GalleryId && m.SetId == set.SetId)
                .MaxAsync(m => (int?)m.SortOrder, cancellationToken) ?? -1;

            var rows = request.Files.Select(file =>
            {
                var mediaId = Guid.NewGuid();
                return new ClientGalleryMedia
                {
                    MediaId = mediaId,
                    GalleryId = gallery.GalleryId,
                    SetId = set.SetId,
                    SortOrder = ++last,
                    OriginalFileName = Path.GetFileName(file.FileName),
                    OriginalBlobName = ClientGalleryPaths.Original(tenant, gallery.GalleryId, mediaId, file.FileName),
                    DeclaredSize = file.FileSize,
                    Status = ClientGalleryMediaStatus.Uploading,
                };
            }).ToList();

            // One save for the batch, then the links: signing a link is local arithmetic, not a call to storage
            context.ClientGalleryMedia.AddRange(rows);
            await context.SaveChangesAsync(cancellationToken);

            var uploads = new List<ClientGalleryUploadModel>(rows.Count);
            foreach (var row in rows)
            {
                uploads.Add(new ClientGalleryUploadModel(row.MediaId, (await storage.CreateUploadUriAsync(row.OriginalBlobName, cancellationToken)).ToString()));
            }
            return new ClientGalleryUploadsModel(uploads);
        }
    }

    /// <summary>
    /// The browser says these files have finished uploading; each is queued to have its display sizes made.
    /// Only photos of this gallery that are waiting (or failed before) are queued; anything else is ignored.
    /// </summary>
    /// <returns>How many were queued</returns>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record FinishClientGalleryUploadsCommand(Guid GalleryId, List<Guid> MediaIds) : IRequest<int>;

    public abstract class ClientGalleryMediaIdsValidator<T> : AbstractValidator<T>
    {
        public const int MaxIds = 500;

        protected void Ids(System.Linq.Expressions.Expression<Func<T, List<Guid>>> ids) => RuleFor(ids)
            .NotEmpty().WithMessage("Choose at least one photo.")
            .Must(list => list == null || list.Count <= MaxIds).WithMessage($"Up to {MaxIds} photos can be changed at a time.");
    }

    public class FinishClientGalleryUploadsCommandValidator : ClientGalleryMediaIdsValidator<FinishClientGalleryUploadsCommand>
    {
        public FinishClientGalleryUploadsCommandValidator() => Ids(v => v.MediaIds);
    }

    public class FinishClientGalleryUploadsCommandHandler(ElysianContext context, IClientGalleryQueue queue,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor) : IRequestHandler<FinishClientGalleryUploadsCommand, int>
    {
        public async Task<int> Handle(FinishClientGalleryUploadsCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            var waiting = await context.ClientGalleryMedia.AsNoTracking()
                .Where(m => m.GalleryId == gallery.GalleryId && request.MediaIds.Contains(m.MediaId)
                    && (m.Status == ClientGalleryMediaStatus.Uploading || m.Status == ClientGalleryMediaStatus.Failed))
                .Select(m => m.MediaId)
                .ToListAsync(cancellationToken);

            await queue.EnqueueManyAsync(waiting.Select(id => new ClientGalleryJobMessage(tenant, ClientGalleryJobNames.Process, gallery.GalleryId, id)),
                null, cancellationToken);
            return waiting.Count;
        }
    }
}
