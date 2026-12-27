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

    /// <param name="BookingId">Names the session when the client asks to move it. It opens nothing.</param>
    /// <param name="Upcoming">Still to come, so it can be asked to be moved</param>
    public sealed record ClientPortalSessionModel(string Name, DateTimeOffset Start, bool Confirmed, Guid? BookingId = null, bool Upcoming = false);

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

        public const int MaxMessageLength = 2000;

        /// <summary>Messages one client can send from their page in a day</summary>
        public const int MaxMessagesADay = 10;

        /// <summary>How the inbox says where a message came from</summary>
        public const string MessageSource = "Their client page";

        public const string TooManyMessages = "You have sent several messages today. Please wait for a reply, or try again tomorrow.";
        public const string NoSession = "That session isn't one that can be moved. Send a message instead.";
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
                .Where(i => i.ContactId == contactId && !i.IsTest && (i.Status == InvoiceStatuses.Sent || i.Status == InvoiceStatuses.Paid))
                .OrderByDescending(i => i.SentAt).Take(MaxEach).ToListAsync(cancellationToken);
            var invoiceIds = invoices.Select(i => i.InvoiceId).ToList();
            var payments = (await context.InvoicePayments.AsNoTracking().Where(p => invoiceIds.Contains(p.InvoiceId)).ToListAsync(cancellationToken)).ToLookup(p => p.InvoiceId);

            var email = contact.Email;
            var sessions = await context.SessionBookings.AsNoTracking()
                .Where(b => b.ClientEmail.ToLower() == email && !b.IsTest && (b.Status == SessionBookingStatuses.Requested || b.Status == SessionBookingStatuses.Confirmed))
                .OrderByDescending(b => b.Start).Take(MaxEach)
                .Select(b => new ClientPortalSessionModel(b.SessionName, b.Start, b.Status == SessionBookingStatuses.Confirmed, b.SessionBookingId, b.Start > now))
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

    /// <summary>
    /// A client writing to the photographer from their own page, or asking to move one of their sessions.
    /// It lands in the inbox like a message from the contact form and the photographer is emailed; they
    /// answer by email. Asking to move a session changes nothing: it is a message that names the session.
    /// The page's link is the key, so there is no human check; a client can send a few a day.
    /// </summary>
    /// <param name="BookingId">The session they ask to move, or null for a plain message</param>
    public record SendClientMessageCommand(string? Token, string? Message, Guid? BookingId = null) : IRequest<bool>
    {
        public override string ToString() => nameof(SendClientMessageCommand);
    }

    public class SendClientMessageCommandValidator : AbstractValidator<SendClientMessageCommand>
    {
        public SendClientMessageCommandValidator()
        {
            RuleFor(v => v.Message)
                .Must(m => !string.IsNullOrWhiteSpace(m)).WithMessage("Write your message.")
                .Must(m => (m?.Trim().Length ?? 0) <= ClientPortals.MaxMessageLength).WithMessage($"Keep your message to {ClientPortals.MaxMessageLength:N0} characters or fewer.");
        }
    }

    public class SendClientMessageCommandHandler(ElysianContext context, IEmailService emailService, ITenantSettings<ResendSettings> resendSettings,
        TimeProvider timeProvider, ILogger<SendClientMessageCommandHandler> logger, ITenantSettings<BookingSettings>? bookingSettings = null)
        : IRequestHandler<SendClientMessageCommand, bool>
    {
        public async Task<bool> Handle(SendClientMessageCommand request, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var contactId = await context.LinkedAsync(ClientLinkKinds.Portal, request.Token, now, cancellationToken) ?? throw new NotFoundException(ClientPortals.Gone);
            var contact = await context.StudioContacts.AsNoTracking().FirstOrDefaultAsync(c => c.ContactId == contactId, cancellationToken)
                ?? throw new NotFoundException(ClientPortals.Gone);

            var since = now.AddDays(-1);
            if (await context.StudioInquiries.CountAsync(i => i.Email == contact.Email && i.ReferralSource == ClientPortals.MessageSource && i.ReceivedAt > since, cancellationToken)
                >= ClientPortals.MaxMessagesADay)
            {
                throw new ConflictException(ClientPortals.TooManyMessages);
            }

            var subject = "A message from their page";
            if (request.BookingId is { } bookingId)
            {
                // Only a session of theirs that is still to come: the tenant filter leaves out every other site's
                var email = contact.Email;
                var session = await context.SessionBookings.AsNoTracking()
                    .Where(b => b.SessionBookingId == bookingId && b.ClientEmail.ToLower() == email && !b.IsTest && b.Start > now
                        && (b.Status == SessionBookingStatuses.Requested || b.Status == SessionBookingStatuses.Confirmed))
                    .Select(b => new { b.SessionName, b.Start }).FirstOrDefaultAsync(cancellationToken)
                    ?? throw new ConflictException(ClientPortals.NoSession);
                var zone = StudioEmails.Zone(bookingSettings?.Value);
                var local = TimeZoneInfo.ConvertTime(session.Start, zone);
                subject = $"Asked to move {session.SessionName} on {StudioEmails.Day(DateOnly.FromDateTime(local.Date))} at {local.ToString("h:mm tt", System.Globalization.CultureInfo.GetCultureInfo("en-US"))}";
                subject = subject.Length > 200 ? subject[..200] : subject;
            }

            var message = request.Message!.ReplaceLineEndings("\n").Trim();
            // Kept before anything else is tried, so it is in the inbox whatever happens to the email about it
            var inquiry = await context.StoreInquiryAsync(new NewInquiry(contact.Name, contact.Email, contact.Phone, subject, message, ClientPortals.MessageSource,
                null, false, null, now), logger, cancellationToken);

            try
            {
                var owner = await context.OwnerAddressAsync(resendSettings.Value, cancellationToken);
                if (!string.IsNullOrWhiteSpace(owner))
                {
                    // What the client typed is encoded by the builder, like every message
                    await emailService.SendAsync(StudioEmails.Build(owner, $"{contact.Name}: {subject}",
                        $"{contact.Name} wrote from their page on your site.\n\n{message}\n\nReply to this email to answer them. It is also in your inbox.{(request.BookingId == null ? string.Empty : "\n\nNothing has been changed: the session is where it was until you move it.")}",
                        null, contact.Email), cancellationToken);
                    inquiry.OwnerEmailedAt = timeProvider.GetUtcNow();
                    await context.SaveChangesAsync(cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "A client's message was kept in the inbox, but the email about it couldn't be sent");
            }
            return true;
        }
    }
}
