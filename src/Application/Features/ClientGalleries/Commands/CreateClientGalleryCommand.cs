using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Application.Features.Photos;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    /// <summary>
    /// A new gallery, as a draft nobody else can see yet. It starts safe without the photographer choosing
    /// anything: an address that can't be guessed, an access code, one set to upload into, an expiry, downloads
    /// switched on behind a PIN, favorites on with comments off, and a Share button.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record CreateClientGalleryCommand(string Title, DateOnly? EventDate = null) : IRequest<ClientGalleryDetailModel>;

    public class CreateClientGalleryCommandValidator : AbstractValidator<CreateClientGalleryCommand>
    {
        public CreateClientGalleryCommandValidator()
        {
            RuleFor(v => v.Title)
                .Must(t => !string.IsNullOrWhiteSpace(t)).WithMessage("Give the gallery a title.")
                .MaximumLength(160).WithMessage("The title can be up to 160 characters.");
        }
    }

    public class CreateClientGalleryCommandHandler(ElysianContext context, IOptions<ClientGallerySettings> settings, TimeProvider timeProvider,
        ClientGalleryHeads heads, StorageQuota? quota = null) : IRequestHandler<CreateClientGalleryCommand, ClientGalleryDetailModel>
    {
        public const string FirstSetName = "Highlights";

        public async Task<ClientGalleryDetailModel> Handle(CreateClientGalleryCommand request, CancellationToken cancellationToken)
        {
            // Ten random characters won't collide in practice; looking costs one small query and makes it certain
            string slug;
            do
            {
                slug = ClientGallerySlugs.Generate();
            }
            while (await context.ClientGalleries.AnyAsync(g => g.Slug == slug, cancellationToken));

            var days = settings.Value.DefaultExpiryDays;
            var gallery = new ClientGallery
            {
                GalleryId = Guid.NewGuid(),
                Title = request.Title.Trim(),
                Slug = slug,
                EventDate = request.EventDate,
                Status = ClientGalleryStatus.Draft,
                AccessCode = ClientGalleryCodes.Generate(),
                // Downloads on, behind a PIN of its own: a client can download as soon as they are told it
                Downloads = ClientGalleryDownloads.ForNewGallery,
                DownloadPin = ClientGalleryPins.Generate(),
                // Favorites cost the photographer nothing until a list arrives; comments ask for replies, so they wait
                Favorites = ClientGalleryFavorites.ForNewGallery,
                // A Share button that passes on the link and never the access code
                Privacy = ClientGalleryPrivacy.ForNewGallery,
                // A week before it closes, its contacts are reminded; a gallery that existed before keeps none
                Reminder = ClientGalleryReminder.ForNewGallery,
                ExpiresAt = days > 0 ? timeProvider.GetUtcNow().AddDays(days) : null,
                HeadVersion = 1,
                AccessVersion = 1,
            };
            context.ClientGalleries.Add(gallery);
            context.ClientGallerySets.Add(new ClientGallerySet
            {
                SetId = Guid.NewGuid(),
                GalleryId = gallery.GalleryId,
                Name = FirstSetName,
                Visibility = ClientGallerySetVisibility.Public,
            });
            await context.SaveChangesAsync(cancellationToken);

            return await context.ToDetailAsync(gallery, heads, quota, cancellationToken);
        }
    }
}
