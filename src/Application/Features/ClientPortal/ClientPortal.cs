using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Invoices;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Studio;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.ClientPortal
{
    /// <param name="Link">A token that opens it on its own page (/client/contract), good for a couple of hours</param>
    public sealed record ClientPortalContractModel(string Title, string Status, DateTimeOffset? SentAt, DateTimeOffset? SignedAt, string Link);

    /// <param name="Link">A token that opens it on its own page (/client/invoice), good for a couple of hours</param>
    public sealed record ClientPortalInvoiceModel(int Number, string Title, string Status, long Total, long Paid, string? NextDueOn, string Link);

    public sealed record ClientPortalSessionModel(string Name, DateTimeOffset Start, bool Confirmed);

    /// <param name="Path">Where the gallery is on this site. The gallery asks for whatever it asks of any visitor.</param>
    public sealed record ClientPortalGalleryModel(string Title, string Path);

    /// <summary>Everything of one client's, for their own page. Nothing here but what they are party to.</summary>
    public sealed record ClientPortalModel(string SiteName, string ClientName, IReadOnlyList<ClientPortalContractModel> Contracts,
        IReadOnlyList<ClientPortalInvoiceModel> Invoices, IReadOnlyList<ClientPortalSessionModel> Sessions, IReadOnlyList<ClientPortalGalleryModel> Galleries);

    /// <summary>
    /// A client's own page: one place for their contracts, invoices, sessions and galleries. There is no
    /// password. They type their email address and are sent a link; the link is the way in for a day, and
    /// opens only what belongs to that address on this site.
    /// </summary>
    public static class ClientPortals
    {
        public const string PagePath = "/client";

        /// <summary>Hours an emailed link to the page works</summary>
        public const int HoursLinkWorks = 24;

        /// <summary>Hours the links the page hands out to one contract or invoice work</summary>
        public const int HoursItemLinkWorks = 2;

        /// <summary>Links one address can be sent in an hour, however many times it is asked for</summary>
        public const int MaxLinksAnHour = 3;

        public const string Gone = "This link has expired. Ask for a new one.";
    }

    /// <summary>
    /// Someone asking for a link to their page. Open to anyone, so it is protected the way the contact form
    /// is: a human check, a hidden field, and a rate limit at the host. It always answers the same, whether
    /// or not the address is a client's, and an address is sent a few links an hour at most.
    /// </summary>
    public record RequestClientPortalLinkCommand(string? Email, string? TurnstileToken, string? Website = null) : IRequest<bool>
    {
        /// <summary>Set by the host from the connection, never from the body</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string? RemoteIp { get; init; }

        public override string ToString() => nameof(RequestClientPortalLinkCommand);
    }

    public class RequestClientPortalLinkCommandValidator : AbstractValidator<RequestClientPortalLinkCommand>
    {
        public RequestClientPortalLinkCommandValidator()
        {
            // A filled hidden field is a bot: it is told it worked, so nothing else is checked
            When(v => string.IsNullOrEmpty(v.Website), () =>
            {
                RuleFor(v => v.Email)
                    .NotEmpty().WithMessage("Enter your email address.")
                    .MaximumLength(254).WithMessage("Enter a valid email address.")
                    .EmailAddress().WithMessage("Enter a valid email address.");
                RuleFor(v => v.TurnstileToken).NotEmpty().WithMessage("Please complete the verification.");
            });
        }
    }

    public class RequestClientPortalLinkCommandHandler(ElysianContext context, IHumanVerificationService humanVerificationService, IEmailService emailService,
        ITenantSettings<ResendSettings> resendSettings, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        TimeProvider timeProvider, ILogger<RequestClientPortalLinkCommandHandler> logger) : IRequestHandler<RequestClientPortalLinkCommand, bool>
    {
        public async Task<bool> Handle(RequestClientPortalLinkCommand request, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrEmpty(request.Website))
            {
                return true;
            }
            if (!await humanVerificationService.VerifyAsync(request.TurnstileToken!, request.RemoteIp, cancellationToken))
            {
                throw new CustomValidationException([
                    new ValidationFailure(nameof(request.TurnstileToken), "We couldn't verify you're human. Please complete the verification again and resubmit.")
                ]);
            }

            var now = timeProvider.GetUtcNow();
            var email = ClientGalleryEmailAddresses.Normalize(request.Email);
            // Only this site's contacts: the tenant filter leaves out everyone else's
            var contact = await context.StudioContacts.AsNoTracking().FirstOrDefaultAsync(c => c.Email == email, cancellationToken);
            var site = await context.PrimaryUrlAsync(cancellationToken);
            // Not a client, or nowhere for a link to lead: the answer is the same and nothing is sent
            if (contact == null || site == null)
            {
                return true;
            }
            var since = now.AddHours(ClientPortals.HoursLinkWorks - 1);
            if (await context.ClientLinks.CountAsync(l => l.Kind == ClientLinkKinds.Portal && l.RefId == contact.ContactId && l.ExpiresAt > since, cancellationToken)
                >= ClientPortals.MaxLinksAnHour)
            {
                return true;
            }

            var token = context.NewLink(ClientLinkKinds.Portal, contact.ContactId, now.AddHours(ClientPortals.HoursLinkWorks));
            // Kept first, so the button in the email always has something to find, and so the count above holds
            await context.SaveChangesAsync(cancellationToken);
            var siteName = multiTenantContextAccessor.SiteName();
            try
            {
                await emailService.SendAsync(StudioEmails.Build(contact.Email, $"Your link to {siteName}",
                    $"Hi {StudioEmails.FirstName(contact.Name)},\n\nHere is the link to your page with {siteName}: your contracts, invoices, sessions and galleries in one place.",
                    new EmailButton("Open your page", $"{site}{ClientPortals.PagePath}#{token}"), await context.OwnerAddressAsync(resendSettings.Value, cancellationToken),
                    $"The link works for {ClientPortals.HoursLinkWorks} hours and is only for you. If you didn't ask for it, you can ignore this email."), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The visitor is told to check their email either way; asking again sends another
                logger.LogError(ex, "A link to a client's page could not be sent");
            }
            return true;
        }
    }

    /// <summary>What a link to a client's page opens: everything of theirs on this site</summary>
    public record OpenClientPortalCommand(string? Token) : IRequest<ClientPortalModel>
    {
        public override string ToString() => nameof(OpenClientPortalCommand);
    }

    public class OpenClientPortalCommandHandler(ElysianContext context, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider)
        : IRequestHandler<OpenClientPortalCommand, ClientPortalModel>
    {
        public const int MaxEach = 50;

        public async Task<ClientPortalModel> Handle(OpenClientPortalCommand request, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var contactId = await context.LinkedAsync(ClientLinkKinds.Portal, request.Token, now, cancellationToken) ?? throw new NotFoundException(ClientPortals.Gone);
            var contact = await context.StudioContacts.AsNoTracking().FirstOrDefaultAsync(c => c.ContactId == contactId, cancellationToken)
                ?? throw new NotFoundException(ClientPortals.Gone);
            var itemLinkEnds = now.AddHours(ClientPortals.HoursItemLinkWorks);

            // Only what has been sent to them: a draft is the photographer's alone, and a withdrawn one is gone
            var contracts = await context.Contracts.AsNoTracking()
                .Where(c => c.ContactId == contactId && (c.Status == ContractStatuses.Sent || c.Status == ContractStatuses.Viewed || c.Status == ContractStatuses.Signed))
                .OrderByDescending(c => c.SentAt).Take(MaxEach).ToListAsync(cancellationToken);
            var invoices = await context.Invoices.AsNoTracking()
                .Where(i => i.ContactId == contactId && (i.Status == InvoiceStatuses.Sent || i.Status == InvoiceStatuses.Paid))
                .OrderByDescending(i => i.SentAt).Take(MaxEach).ToListAsync(cancellationToken);
            var invoiceIds = invoices.Select(i => i.InvoiceId).ToList();
            var payments = (await context.InvoicePayments.AsNoTracking().Where(p => invoiceIds.Contains(p.InvoiceId)).ToListAsync(cancellationToken)).ToLookup(p => p.InvoiceId);

            var email = contact.Email;
            var sessions = await context.SessionBookings.AsNoTracking()
                .Where(b => b.ClientEmail.ToLower() == email && (b.Status == SessionBookingStatuses.Requested || b.Status == SessionBookingStatuses.Confirmed))
                .OrderByDescending(b => b.Start).Take(MaxEach)
                .Select(b => new ClientPortalSessionModel(b.SessionName, b.Start, b.Status == SessionBookingStatuses.Confirmed))
                .ToListAsync(cancellationToken);
            // Galleries that are out and still open. The gallery's own page asks for whatever it asks of anyone.
            var galleries = await (
                    from person in context.ClientGalleryContacts.AsNoTracking()
                    join gallery in context.ClientGalleries.AsNoTracking() on person.GalleryId equals gallery.GalleryId
                    where person.Email == email && gallery.PublishedAt != null && (gallery.ExpiresAt == null || gallery.ExpiresAt > now)
                    orderby gallery.PublishedAt descending
                    select new { gallery.Title, gallery.Slug })
                .Take(MaxEach).ToListAsync(cancellationToken);

            var model = new ClientPortalModel(multiTenantContextAccessor.SiteName(), contact.Name,
                [.. contracts.Select(c => new ClientPortalContractModel(c.Title, c.Status == ContractStatuses.Signed ? ContractStatuses.Signed : ContractStatuses.Sent, c.SentAt, c.SignedAt,
                    context.NewLink(ClientLinkKinds.Contract, c.ContractId, itemLinkEnds)))],
                [.. invoices.Select(i =>
                {
                    var plan = payments[i.InvoiceId].ToList();
                    return new ClientPortalInvoiceModel(i.Number, i.Title, i.Status, i.Total, Invoices.Invoices.PaidOf(plan),
                        plan.Where(p => p.PaidAt == null).OrderBy(p => p.DueOn).Select(p => Invoices.Invoices.Day(p.DueOn)).FirstOrDefault(),
                        context.NewLink(ClientLinkKinds.Invoice, i.InvoiceId, itemLinkEnds));
                })],
                sessions,
                [.. galleries.Select(g => new ClientPortalGalleryModel(g.Title, $"/g/{g.Slug}"))]);
            // The links just handed out
            await context.SaveChangesAsync(cancellationToken);
            return model;
        }
    }
}
