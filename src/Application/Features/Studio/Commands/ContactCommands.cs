using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.Studio.Models;
using Elysian.Application.Features.Studio.Queries;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Studio.Commands
{
    /// <summary>
    /// What the photographer can say about a person. Shared by adding one and changing one.
    /// </summary>
    public interface IStudioContactDetails
    {
        string? Name { get; }
        string? Email { get; }
        string? Phone { get; }
        string? Status { get; }
        string? Notes { get; }
        IReadOnlyList<string>? Tags { get; }
    }

    public static class StudioContactRules
    {
        public static void Apply<T>(AbstractValidator<T> validator) where T : IStudioContactDetails
        {
            validator.RuleFor(v => v.Name)
                .NotEmpty().WithMessage("Enter their name.")
                .MaximumLength(StudioContact.MaxNameLength).WithMessage($"A name must be {StudioContact.MaxNameLength} characters or fewer.");

            validator.RuleFor(v => v.Email)
                .NotEmpty().WithMessage("Enter their email.")
                .Must(email => ClientGalleryEmailAddresses.IsValid(StudioContacts.NormalizeEmail(email)))
                    .WithMessage(ClientGalleryEmailAddresses.Invalid)
                    .When(v => !string.IsNullOrWhiteSpace(v.Email), ApplyConditionTo.CurrentValidator);

            validator.RuleFor(v => v.Phone)
                .Matches(@"^[0-9+()\-.\s]{7,30}$").WithMessage("Enter a valid phone number, or leave it empty.")
                .When(v => !string.IsNullOrWhiteSpace(v.Phone));

            validator.RuleFor(v => v.Status)
                .Must(status => StudioContactStatuses.Find(status) != null).WithMessage("Choose Lead, Client or Archived.")
                .When(v => !string.IsNullOrWhiteSpace(v.Status));

            validator.RuleFor(v => v.Notes)
                .MaximumLength(StudioContact.MaxNotesLength).WithMessage($"Notes must be {StudioContact.MaxNotesLength} characters or fewer.");

            validator.RuleFor(v => v.Tags)
                .Must(tags => tags == null || tags.Count <= StudioContacts.MaxTags).WithMessage($"A contact can have up to {StudioContacts.MaxTags} tags.")
                .Must(tags => tags == null || tags.All(t => (t ?? string.Empty).Trim().Length <= StudioContacts.MaxTagLength))
                    .WithMessage($"A tag must be {StudioContacts.MaxTagLength} characters or fewer.");
        }

        public static void Set(StudioContact contact, IStudioContactDetails details)
        {
            contact.Name = details.Name!.Trim();
            contact.Email = StudioContacts.NormalizeEmail(details.Email);
            contact.Phone = StudioContacts.CleanPhone(details.Phone);
            contact.Status = StudioContactStatuses.Find(details.Status) ?? contact.Status ?? StudioContactStatuses.Lead;
            contact.Notes = string.IsNullOrWhiteSpace(details.Notes) ? null : details.Notes.Trim();
            contact.Tags = StudioContacts.JoinTags(details.Tags);
        }
    }

    /// <summary>
    /// Adds a person by hand
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record CreateStudioContactCommand(string? Name, string? Email, string? Phone = null, string? Status = null, string? Notes = null,
        IReadOnlyList<string>? Tags = null) : IRequest<StudioContactModel>, IStudioContactDetails
    {
        // Keeps a person's details out of request logging
        public override string ToString() => nameof(CreateStudioContactCommand);
    }

    public class CreateStudioContactCommandValidator : AbstractValidator<CreateStudioContactCommand>
    {
        public CreateStudioContactCommandValidator() => StudioContactRules.Apply(this);
    }

    public class CreateStudioContactCommandHandler(ElysianContext context, IMultiTenantContextAccessor<ElysianTenantInfo>? tenants = null) : IRequestHandler<CreateStudioContactCommand, StudioContactModel>
    {
        public async Task<StudioContactModel> Handle(CreateStudioContactCommand request, CancellationToken cancellationToken)
        {
            var email = StudioContacts.NormalizeEmail(request.Email);
            if (await context.StudioContacts.AnyAsync(c => c.Email == email, cancellationToken))
            {
                throw new ConflictException(StudioContacts.DuplicateEmailOn(tenants?.MultiTenantContext?.TenantInfo));
            }

            var contact = new StudioContact { ContactId = Guid.NewGuid(), Source = StudioContactSources.Manual };
            StudioContactRules.Set(contact, request);
            context.StudioContacts.Add(contact);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Added from somewhere else in the same moment
                throw new ConflictException(StudioContacts.DuplicateEmailOn(tenants?.MultiTenantContext?.TenantInfo));
            }

            return await context.ToContactModelAsync(contact, cancellationToken);
        }
    }

    /// <summary>
    /// Saves a person, whole. Changing their address changes which bookings and galleries are listed as
    /// theirs, since those are found by it.
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientWrite)]
    public record UpdateStudioContactCommand(Guid ContactId, string? Name, string? Email, string? Phone = null, string? Status = null,
        string? Notes = null, IReadOnlyList<string>? Tags = null) : IRequest<StudioContactModel>, IStudioContactDetails
    {
        public override string ToString() => $"{nameof(UpdateStudioContactCommand)} {{ ContactId = {ContactId} }}";
    }

    public class UpdateStudioContactCommandValidator : AbstractValidator<UpdateStudioContactCommand>
    {
        public UpdateStudioContactCommandValidator() => StudioContactRules.Apply(this);
    }

    public class UpdateStudioContactCommandHandler(ElysianContext context, IMultiTenantContextAccessor<ElysianTenantInfo>? tenants = null) : IRequestHandler<UpdateStudioContactCommand, StudioContactModel>
    {
        public async Task<StudioContactModel> Handle(UpdateStudioContactCommand request, CancellationToken cancellationToken)
        {
            var contact = await context.StudioContacts.FirstOrDefaultAsync(c => c.ContactId == request.ContactId, cancellationToken)
                ?? throw new NotFoundException(StudioContactReads.NotFound);

            var email = StudioContacts.NormalizeEmail(request.Email);
            if (email != contact.Email && await context.StudioContacts.AnyAsync(c => c.Email == email && c.ContactId != contact.ContactId, cancellationToken))
            {
                throw new ConflictException(StudioContacts.DuplicateEmailOn(tenants?.MultiTenantContext?.TenantInfo));
            }

            StudioContactRules.Set(contact, request);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                throw new ConflictException(StudioContacts.DuplicateEmailOn(tenants?.MultiTenantContext?.TenantInfo));
            }

            return await context.ToContactModelAsync(contact, cancellationToken);
        }
    }

    /// <summary>
    /// Removes a person for good, with their notes, the messages they sent and the replies to them. Their
    /// bookings and galleries are records of their own and stay where they are.
    /// </summary>
    [Authorize(Policy = PolicyNames.ClientDelete)]
    public record DeleteStudioContactCommand(Guid ContactId) : IRequest<bool>;

    public class DeleteStudioContactCommandHandler(ElysianContext context) : IRequestHandler<DeleteStudioContactCommand, bool>
    {
        public async Task<bool> Handle(DeleteStudioContactCommand request, CancellationToken cancellationToken)
        {
            var contact = await context.StudioContacts.FirstOrDefaultAsync(c => c.ContactId == request.ContactId, cancellationToken)
                ?? throw new NotFoundException(StudioContactReads.NotFound);

            var inquiries = await context.StudioInquiries.Where(i => i.ContactId == contact.ContactId).ToListAsync(cancellationToken);
            var inquiryIds = inquiries.Select(i => i.InquiryId).ToList();
            context.StudioInquiryMessages.RemoveRange(await context.StudioInquiryMessages.Where(m => inquiryIds.Contains(m.InquiryId)).ToListAsync(cancellationToken));
            context.StudioInquiries.RemoveRange(inquiries);
            context.StudioContacts.Remove(contact);
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }
    }
}
