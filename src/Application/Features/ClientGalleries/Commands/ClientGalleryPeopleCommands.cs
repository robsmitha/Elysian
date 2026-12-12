using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries.Models;
using Elysian.Application.Features.ClientGalleries.Queries;
using Elysian.Application.Features.Studio;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.ClientGalleries.Commands
{
    internal static class ClientGalleryContactRules
    {
        public const string Duplicate = "That email address is already on this gallery's contact list.";
        public const string TooMany = "A gallery can have up to 200 contacts. Remove one before adding another.";

        public static void Name<T>(IRuleBuilder<T, string> rule) => rule
            .Must(n => !string.IsNullOrWhiteSpace(n)).WithMessage("Give the contact a name.")
            .MaximumLength(160).WithMessage("The contact's name can be up to 160 characters.");

        public static void Phone<T>(IRuleBuilder<T, string?> rule) => rule
            .MaximumLength(40).WithMessage("The phone number can be up to 40 characters.");

        public static void Role<T>(IRuleBuilder<T, string?> rule) => rule
            .Must(role => role == null || ClientGalleryContactRoles.All.Contains(role.Trim().ToLowerInvariant()))
            .WithMessage("Choose client, guest or vendor.");

        public static string RoleOf(string? role) => string.IsNullOrWhiteSpace(role) ? ClientGalleryContactRoles.Client : role.Trim().ToLowerInvariant();

        public static string? PhoneOf(string? phone) => string.IsNullOrWhiteSpace(phone) ? null : phone.Trim();
    }

    /// <summary>
    /// Adds someone to a gallery's contact list: who its invitations go to, and who may download when
    /// downloads are for contacts only
    /// </summary>
    /// <param name="Role">"client" (the default), "guest" or "vendor"</param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record CreateClientGalleryContactCommand(Guid GalleryId, string Name, string Email, string? Phone = null, string? Role = null)
        : IRequest<ClientGalleryContactModel>;

    public class CreateClientGalleryContactCommandValidator : AbstractValidator<CreateClientGalleryContactCommand>
    {
        public CreateClientGalleryContactCommandValidator()
        {
            ClientGalleryContactRules.Name(RuleFor(v => v.Name));
            ClientGalleryPublic.Email(RuleFor(v => v.Email));
            ClientGalleryContactRules.Phone(RuleFor(v => v.Phone));
            ClientGalleryContactRules.Role(RuleFor(v => v.Role));
        }
    }

    public class CreateClientGalleryContactCommandHandler(ElysianContext context, TimeProvider? timeProvider = null,
        ILogger<CreateClientGalleryContactCommandHandler>? logger = null) : IRequestHandler<CreateClientGalleryContactCommand, ClientGalleryContactModel>
    {
        public async Task<ClientGalleryContactModel> Handle(CreateClientGalleryContactCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var email = ClientGalleryEmailAddresses.Normalize(request.Email);

            var existing = await context.ClientGalleryContacts.Where(c => c.GalleryId == gallery.GalleryId).Select(c => c.Email).ToListAsync(cancellationToken);
            if (existing.Contains(email))
            {
                throw new ConflictException(ClientGalleryContactRules.Duplicate);
            }
            if (existing.Count >= ClientGalleryContact.MaxPerGallery)
            {
                throw new ConflictException(ClientGalleryContactRules.TooMany);
            }

            var contact = new ClientGalleryContact
            {
                ContactId = Guid.NewGuid(),
                GalleryId = gallery.GalleryId,
                Name = request.Name.Trim(),
                Email = email,
                Phone = ClientGalleryContactRules.PhoneOf(request.Phone),
                Role = ClientGalleryContactRules.RoleOf(request.Role),
            };
            context.ClientGalleryContacts.Add(contact);
            await context.SaveChangesAsync(cancellationToken);

            // Someone given a gallery is someone the photographer deals with. Never fails adding them.
            await context.TrySeeContactAsync(new Studio.SeenContact(contact.Name, contact.Email, contact.Phone,
                StudioContactSources.Gallery, IsClient: true, (timeProvider ?? TimeProvider.System).GetUtcNow()),
                logger ?? (ILogger)Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance, cancellationToken);

            return await context.ToContactModelAsync(contact, cancellationToken);
        }
    }

    /// <summary>
    /// Saves a contact, whole. Changing the address changes who may download as this contact from then on:
    /// a visitor who proved the old address is no longer on the list.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record UpdateClientGalleryContactCommand(Guid GalleryId, Guid ContactId, string Name, string Email, string? Phone = null, string? Role = null)
        : IRequest<ClientGalleryContactModel>;

    public class UpdateClientGalleryContactCommandValidator : AbstractValidator<UpdateClientGalleryContactCommand>
    {
        public UpdateClientGalleryContactCommandValidator()
        {
            ClientGalleryContactRules.Name(RuleFor(v => v.Name));
            ClientGalleryPublic.Email(RuleFor(v => v.Email));
            ClientGalleryContactRules.Phone(RuleFor(v => v.Phone));
            ClientGalleryContactRules.Role(RuleFor(v => v.Role));
        }
    }

    public class UpdateClientGalleryContactCommandHandler(ElysianContext context) : IRequestHandler<UpdateClientGalleryContactCommand, ClientGalleryContactModel>
    {
        public async Task<ClientGalleryContactModel> Handle(UpdateClientGalleryContactCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var contact = await context.RequireContactAsync(gallery.GalleryId, request.ContactId, cancellationToken);
            var email = ClientGalleryEmailAddresses.Normalize(request.Email);

            if (email != contact.Email && await context.ClientGalleryContacts.AnyAsync(c => c.GalleryId == gallery.GalleryId && c.Email == email
                && c.ContactId != contact.ContactId, cancellationToken))
            {
                throw new ConflictException(ClientGalleryContactRules.Duplicate);
            }

            contact.Name = request.Name.Trim();
            contact.Email = email;
            contact.Phone = ClientGalleryContactRules.PhoneOf(request.Phone);
            contact.Role = ClientGalleryContactRules.RoleOf(request.Role);
            await context.SaveChangesAsync(cancellationToken);

            return await context.ToContactModelAsync(contact, cancellationToken);
        }
    }

    /// <summary>
    /// Takes someone off a gallery's contact list. What they could do as a contact stops at once, and emails
    /// waiting to be sent to them are cancelled.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryDelete)]
    public record DeleteClientGalleryContactCommand(Guid GalleryId, Guid ContactId) : IRequest<bool>;

    public class DeleteClientGalleryContactCommandHandler(ElysianContext context) : IRequestHandler<DeleteClientGalleryContactCommand, bool>
    {
        public async Task<bool> Handle(DeleteClientGalleryContactCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var contact = await context.RequireContactAsync(gallery.GalleryId, request.ContactId, cancellationToken);

            var scheduled = await context.ClientGalleryEmails
                .Where(e => e.GalleryId == gallery.GalleryId && e.ContactId == contact.ContactId && e.Status == ClientGalleryEmailStatuses.Scheduled)
                .ToListAsync(cancellationToken);
            scheduled.ForEach(e => e.Status = ClientGalleryEmailStatuses.Cancelled);

            contact.IsDeleted = true;
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
    }

    /// <summary>
    /// Gives an email address extra downloads in one gallery, on top of the gallery's limit. Counted by the
    /// address, like the limit itself.
    /// </summary>
    /// <param name="Count">1 to 10000</param>
    /// <param name="Note">The photographer's own note, e.g. why</param>
    [Authorize(Policy = PolicyNames.DeliveryWrite)]
    public record CreateClientGalleryGrantCommand(Guid GalleryId, string Email, int Count, string? Note = null) : IRequest<ClientGalleryGrantModel>;

    public class CreateClientGalleryGrantCommandValidator : AbstractValidator<CreateClientGalleryGrantCommand>
    {
        public CreateClientGalleryGrantCommandValidator()
        {
            ClientGalleryPublic.Email(RuleFor(v => v.Email));
            RuleFor(v => v.Count).InclusiveBetween(1, ClientGalleryDownloadGrant.MaxCount).WithMessage("Give between 1 and 10,000 downloads.");
            RuleFor(v => v.Note).MaximumLength(200).WithMessage("The note can be up to 200 characters.");
        }
    }

    public class CreateClientGalleryGrantCommandHandler(ElysianContext context, ClientGalleryVisitors visitors, TimeProvider timeProvider)
        : IRequestHandler<CreateClientGalleryGrantCommand, ClientGalleryGrantModel>
    {
        public async Task<ClientGalleryGrantModel> Handle(CreateClientGalleryGrantCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var email = ClientGalleryEmailAddresses.Normalize(request.Email);

            var grant = new ClientGalleryDownloadGrant
            {
                GrantId = Guid.NewGuid(),
                GalleryId = gallery.GalleryId,
                Email = email,
                Count = request.Count,
                Source = ClientGalleryGrantSources.Gift,
                Reference = string.IsNullOrWhiteSpace(request.Note) ? null : request.Note.Trim(),
            };
            context.ClientGalleryDownloadGrants.Add(grant);
            visitors.AddActivity(gallery.GalleryId, ClientGalleryActivityKinds.Gift, null, email, new { count = request.Count }, timeProvider.GetUtcNow());
            await context.SaveChangesAsync(cancellationToken);

            var allowance = await visitors.AllowanceAsync(gallery.GalleryId, email, cancellationToken);
            return grant.ToModel(ClientGalleryAccess.Left(gallery.Downloads, allowance.Used, allowance.Gifted));
        }
    }

    /// <summary>
    /// Takes back extra downloads that were given. What the address already downloaded stays downloaded.
    /// </summary>
    [Authorize(Policy = PolicyNames.DeliveryDelete)]
    public record DeleteClientGalleryGrantCommand(Guid GalleryId, Guid GrantId) : IRequest<bool>;

    public class DeleteClientGalleryGrantCommandHandler(ElysianContext context) : IRequestHandler<DeleteClientGalleryGrantCommand, bool>
    {
        public async Task<bool> Handle(DeleteClientGalleryGrantCommand request, CancellationToken cancellationToken)
        {
            var gallery = await context.RequireGalleryAsync(request.GalleryId, cancellationToken);
            var grant = await context.RequireGrantAsync(gallery.GalleryId, request.GrantId, cancellationToken);

            grant.IsDeleted = true;
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
    }
}
