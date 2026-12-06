using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using MediatR;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    /// <summary>
    /// Stars a gallery, or takes its star off. The star is the site's: everyone who manages its galleries sees
    /// the same one. It changes nothing a visitor sees, so no version moves and nothing is published. It is not
    /// part of saving a gallery's details, so a settings save can never undo it.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record StarClientGalleryCommand(Guid GalleryId, bool Starred) : IRequest<ClientGalleryStarModel>;

    public class StarClientGalleryCommandHandler(ElysianContext context) : IRequestHandler<StarClientGalleryCommand, ClientGalleryStarModel>
    {
        public async Task<ClientGalleryStarModel> Handle(StarClientGalleryCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            if (gallery.IsStarred != request.Starred)
            {
                // Only this column is written, so a save of the gallery's details at the same moment loses nothing
                gallery.IsStarred = request.Starred;
                await context.SaveChangesAsync(cancellationToken);
            }
            return new ClientGalleryStarModel(gallery.IsStarred);
        }
    }
}
