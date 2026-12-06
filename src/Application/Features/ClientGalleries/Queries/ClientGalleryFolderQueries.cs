using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.ClientGalleries.Queries
{
    /// <summary>
    /// The site's folders, by name, each with how many galleries it holds and its link while it is shared
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryRead)]
    public record GetClientGalleryFoldersQuery : IRequest<ClientGalleryFoldersModel>;

    public class GetClientGalleryFoldersQueryHandler(ElysianContext context) : IRequestHandler<GetClientGalleryFoldersQuery, ClientGalleryFoldersModel>
    {
        public async Task<ClientGalleryFoldersModel> Handle(GetClientGalleryFoldersQuery request, CancellationToken cancellationToken)
        {
            var folders = await context.ClientGalleryFolders.AsNoTracking().OrderBy(f => f.Name).ThenBy(f => f.CreatedAt).ToListAsync(cancellationToken);
            var counts = await context.ClientGalleries
                .Where(g => g.FolderId != null)
                .GroupBy(g => g.FolderId!.Value)
                .Select(g => new { FolderId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.FolderId, g => g.Count, cancellationToken);
            var host = await context.SiteHostAsync(cancellationToken);

            return new ClientGalleryFoldersModel([.. folders.Select(f => new ClientGalleryFolderModel(f.FolderId, f.Name, f.IsShared,
                ClientGalleryFolderLookups.Link(f, host), counts.GetValueOrDefault(f.FolderId)))]);
        }
    }

    /// <summary>
    /// A shared folder's document, for the Worker when the edge store has no copy: the same document the edge
    /// holds. Public: no folder id, only the slug inside the tenant the edge resolved. A folder that does not
    /// exist and one that is not shared are the same answer, not found.
    /// </summary>
    public record GetClientGalleryFolderQuery(string Slug) : IRequest<ClientGalleryFolderDocumentModel>
    {
        // As every public request: nothing a visitor sent is written to the log
        public override string ToString() => nameof(GetClientGalleryFolderQuery);
    }

    public class GetClientGalleryFolderQueryValidator : AbstractValidator<GetClientGalleryFolderQuery>
    {
        public const string NotAFolder = "That is not a folder's address.";

        // The slug's shape only: validation runs before anything else, and never asks the database
        public GetClientGalleryFolderQueryValidator() => RuleFor(v => v.Slug)
            .Must(slug => ClientGallerySlugs.IsValid(ClientGallerySlugs.Normalize(slug)))
            .WithMessage(NotAFolder);
    }

    public class GetClientGalleryFolderQueryHandler(ElysianContext context, ClientGalleryFolderDocuments documents)
        : IRequestHandler<GetClientGalleryFolderQuery, ClientGalleryFolderDocumentModel>
    {
        public const string NotFound = "There is no folder at this address.";

        public async Task<ClientGalleryFolderDocumentModel> Handle(GetClientGalleryFolderQuery request, CancellationToken cancellationToken)
        {
            var slug = ClientGallerySlugs.Normalize(request.Slug);
            var folder = await context.ClientGalleryFolders.AsNoTracking().FirstOrDefaultAsync(f => f.Slug == slug && f.IsShared, cancellationToken)
                ?? throw new NotFoundException(NotFound);
            return await documents.BuildAsync(folder, cancellationToken);
        }
    }
}
