using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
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
    /// <summary>
    /// A new folder, not shared. A site keeps up to MaxFolders.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record CreateClientGalleryFolderCommand(string Name) : IRequest<ClientGalleryFolderModel>;

    public class CreateClientGalleryFolderCommandValidator : AbstractValidator<CreateClientGalleryFolderCommand>
    {
        public CreateClientGalleryFolderCommandValidator() => ClientGalleryFolderRules.Name(RuleFor(v => v.Name));
    }

    public static class ClientGalleryFolderRules
    {
        public static void Name<T>(IRuleBuilder<T, string> rule) => rule
            .Must(name => !string.IsNullOrWhiteSpace(name)).WithMessage(ClientGalleryFolderLookups.NameRequired)
            .Must(name => name == null || name.Trim().Length <= ClientGalleryFolder.MaxName).WithMessage(ClientGalleryFolderLookups.NameTooLong);
    }

    public class CreateClientGalleryFolderCommandHandler(ElysianContext context, IOptions<ClientGallerySettings> settings)
        : IRequestHandler<CreateClientGalleryFolderCommand, ClientGalleryFolderModel>
    {
        public async Task<ClientGalleryFolderModel> Handle(CreateClientGalleryFolderCommand request, CancellationToken cancellationToken)
        {
            // A soft ceiling: two made at the very same moment can go one over, which costs nothing
            var max = settings.Value.MaxFolders;
            if (await context.ClientGalleryFolders.CountAsync(cancellationToken) >= max)
            {
                throw new ConflictException(ClientGalleryFolderLookups.TooMany(max));
            }

            var folder = new ClientGalleryFolder
            {
                FolderId = Guid.NewGuid(),
                Name = request.Name.Trim(),
                Slug = await context.NewSlugAsync(cancellationToken),
            };
            context.ClientGalleryFolders.Add(folder);
            await context.SaveChangesAsync(cancellationToken);
            return await context.ToModelAsync(folder, cancellationToken);
        }
    }

    /// <summary>
    /// Renames a folder, and shares or stops sharing it. Sharing it puts its page at its link; stopping takes
    /// the page down before anything is saved, so if the edge can't be told nothing changes.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record UpdateClientGalleryFolderCommand(Guid FolderId, string Name, bool Shared) : IRequest<ClientGalleryFolderModel>;

    public class UpdateClientGalleryFolderCommandValidator : AbstractValidator<UpdateClientGalleryFolderCommand>
    {
        public UpdateClientGalleryFolderCommandValidator() => ClientGalleryFolderRules.Name(RuleFor(v => v.Name));
    }

    public class UpdateClientGalleryFolderCommandHandler(ElysianContext context, ClientGalleryHeads heads,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, IClientGalleryFolderPublisher? publisher = null)
        : IRequestHandler<UpdateClientGalleryFolderCommand, ClientGalleryFolderModel>
    {
        public async Task<ClientGalleryFolderModel> Handle(UpdateClientGalleryFolderCommand request, CancellationToken cancellationToken)
        {
            var folder = await context.RequireFolderAsync(request.FolderId, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            // Off the edge first: a page that stops being shared is never left answering after the database says so
            if (folder.IsShared && !request.Shared && publisher != null)
            {
                await publisher.RemoveAsync(tenant, folder.Slug, cancellationToken);
            }

            folder.Name = request.Name.Trim();
            folder.IsShared = request.Shared;
            await context.SaveChangesAsync(cancellationToken);

            // Always, so pressing again after a write that never reached the edge puts it right
            await heads.QueueFolderAsync(folder.FolderId, cancellationToken);
            return await context.ToModelAsync(folder, cancellationToken);
        }
    }

    /// <summary>
    /// Gives a folder a new link. The old link stops answering at once: its page is taken down before the new
    /// slug is saved. A folder that is not shared gets the new slug for when it is.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record NewClientGalleryFolderLinkCommand(Guid FolderId) : IRequest<ClientGalleryFolderModel>;

    public class NewClientGalleryFolderLinkCommandHandler(ElysianContext context, ClientGalleryHeads heads,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, IClientGalleryFolderPublisher? publisher = null)
        : IRequestHandler<NewClientGalleryFolderLinkCommand, ClientGalleryFolderModel>
    {
        public async Task<ClientGalleryFolderModel> Handle(NewClientGalleryFolderLinkCommand request, CancellationToken cancellationToken)
        {
            var folder = await context.RequireFolderAsync(request.FolderId, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            if (publisher != null)
            {
                await publisher.RemoveAsync(tenant, folder.Slug, cancellationToken);
            }
            folder.Slug = await context.NewSlugAsync(cancellationToken);
            await context.SaveChangesAsync(cancellationToken);

            await heads.QueueFolderAsync(folder.FolderId, cancellationToken);
            return await context.ToModelAsync(folder, cancellationToken);
        }
    }

    /// <summary>
    /// Deletes a folder. Its galleries stay where they are, in no folder, in the same save; its page is taken
    /// down first.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryDelete)]
    public record DeleteClientGalleryFolderCommand(Guid FolderId) : IRequest<bool>;

    public class DeleteClientGalleryFolderCommandHandler(ElysianContext context,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, IClientGalleryFolderPublisher? publisher = null)
        : IRequestHandler<DeleteClientGalleryFolderCommand, bool>
    {
        public async Task<bool> Handle(DeleteClientGalleryFolderCommand request, CancellationToken cancellationToken)
        {
            var folder = await context.RequireFolderAsync(request.FolderId, cancellationToken);
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

            if (publisher != null)
            {
                await publisher.RemoveAsync(tenant, folder.Slug, cancellationToken);
            }

            var galleries = await context.ClientGalleries.Where(g => g.FolderId == folder.FolderId).ToListAsync(cancellationToken);
            galleries.ForEach(g => g.FolderId = null);
            folder.IsDeleted = true;
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
    }
}
