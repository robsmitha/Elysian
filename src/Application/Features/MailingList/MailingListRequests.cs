using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.ClientGalleries;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Studio;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.MailingList
{
    // ---- The owner's side

    /// <summary>The site's mailing list: whether it invites people, in what words, and who joined</summary>
    [Authorize(Policy = PolicyNames.SiteRead)]
    public record GetMailingListQuery : IRequest<MailingListModel>;

    public class GetMailingListQueryHandler(ElysianContext context, SiteExtrasPublisher? publisher = null) : IRequestHandler<GetMailingListQuery, MailingListModel>
    {
        public Task<MailingListModel> Handle(GetMailingListQuery request, CancellationToken cancellationToken) =>
            context.ToMailingListModelAsync(publisher, null, cancellationToken);
    }

    /// <summary>
    /// Turns the invitation on or off and sets its words. Like a testimonial, it is part of what is
    /// published, so the live site is updated at once.
    /// </summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record SaveMailingListSettingsCommand(bool Enabled, string? Heading, string? Text) : IRequest<MailingListModel>;

    public class SaveMailingListSettingsCommandValidator : AbstractValidator<SaveMailingListSettingsCommand>
    {
        public SaveMailingListSettingsCommandValidator()
        {
            RuleFor(v => v.Heading)
                .Must(h => SiteTestimonials.CleanLine(h) != null).WithMessage("Enter a heading.")
                .Must(h => (SiteTestimonials.CleanLine(h)?.Length ?? 0) <= MailingListSettings.MaxHeadingLength).WithMessage($"A heading must be {MailingListSettings.MaxHeadingLength} characters or fewer.")
                .Must(h => !(h ?? string.Empty).Any(char.IsControl)).WithMessage("A heading must be a single line.");
            RuleFor(v => v.Text)
                .Must(t => SiteTestimonials.CleanLine(t) != null).WithMessage("Say what people are joining.")
                .Must(t => (SiteTestimonials.CleanLine(t)?.Length ?? 0) <= MailingListSettings.MaxTextLength).WithMessage($"Keep it to {MailingListSettings.MaxTextLength} characters or fewer.")
                .Must(t => !(t ?? string.Empty).Any(char.IsControl)).WithMessage("It must be a single paragraph.");
        }
    }

    public class SaveMailingListSettingsCommandHandler(ElysianContext context, SiteExtrasPublisher? publisher = null)
        : IRequestHandler<SaveMailingListSettingsCommand, MailingListModel>
    {
        public async Task<MailingListModel> Handle(SaveMailingListSettingsCommand request, CancellationToken cancellationToken)
        {
            var settings = await context.SettingsAsync(cancellationToken);
            if (settings == null)
            {
                settings = new MailingListSettings();
                context.MailingListSettings.Add(settings);
            }
            settings.Enabled = request.Enabled;
            settings.Heading = SiteTestimonials.CleanLine(request.Heading)!;
            settings.Text = SiteTestimonials.CleanLine(request.Text)!;
            await context.SaveChangesAsync(cancellationToken);

            var onSite = publisher == null || await publisher.PublishAsync(cancellationToken);
            return await context.ToMailingListModelAsync(publisher, onSite, cancellationToken);
        }
    }

    /// <summary>Takes someone off the list for good, at their request to the owner. Their row is deleted.</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record RemoveSubscriberCommand(Guid SubscriberId) : IRequest<MailingListModel>;

    public class RemoveSubscriberCommandHandler(ElysianContext context, SiteExtrasPublisher? publisher = null) : IRequestHandler<RemoveSubscriberCommand, MailingListModel>
    {
        public async Task<MailingListModel> Handle(RemoveSubscriberCommand request, CancellationToken cancellationToken)
        {
            var subscriber = await context.Subscribers.FirstOrDefaultAsync(s => s.SubscriberId == request.SubscriberId, cancellationToken);
            if (subscriber != null)
            {
                context.Subscribers.Remove(subscriber);
                await context.SaveChangesAsync(cancellationToken);
            }
            return await context.ToMailingListModelAsync(publisher, null, cancellationToken);
        }
    }

    // ---- A visitor's side

    /// <summary>
    /// A visitor asking to join. Open to anyone, so it is protected the way the contact form is: a human
    /// check, a hidden field, and a rate limit at the host. It always answers the same, whether or not the
    /// address was already known, and sends the address one email with a button; nobody is on the list
    /// until that button is pressed.
    /// </summary>
    public record SubscribeCommand(string? Email, string? Name, string? TurnstileToken, string? Website = null) : IRequest<bool>
    {
        /// <summary>Set by the host from the connection, never from the body</summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string? RemoteIp { get; init; }

        public override string ToString() => nameof(SubscribeCommand);
    }

    public class SubscribeCommandValidator : AbstractValidator<SubscribeCommand>
    {
        public SubscribeCommandValidator()
        {
            // A filled hidden field is a bot: it is told it worked, so nothing else is checked
            When(v => string.IsNullOrEmpty(v.Website), () =>
            {
                RuleFor(v => v.Email)
                    .NotEmpty().WithMessage("Enter your email address.")
                    .MaximumLength(Subscriber.MaxEmailLength).WithMessage("Enter a valid email address.")
                    .EmailAddress().WithMessage("Enter a valid email address.");
                RuleFor(v => v.Name)
                    .MaximumLength(Subscriber.MaxNameLength).WithMessage($"A name must be {Subscriber.MaxNameLength} characters or fewer.")
                    .Must(n => !(n ?? string.Empty).Any(char.IsControl)).WithMessage("A name must be a single line.");
                RuleFor(v => v.TurnstileToken).NotEmpty().WithMessage("Please complete the verification.");
            });
        }
    }

    public class SubscribeCommandHandler(ElysianContext context, IHumanVerificationService humanVerificationService, IEmailService emailService,
        ITenantSettings<ResendSettings> resendSettings, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        TimeProvider timeProvider, ILogger<SubscribeCommandHandler> logger) : IRequestHandler<SubscribeCommand, bool>
    {
        public async Task<bool> Handle(SubscribeCommand request, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrEmpty(request.Website))
            {
                return true;
            }

            var settings = await context.MailingListSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
            if (settings is not { Enabled: true })
            {
                throw new NotFoundException(MailingLists.NotFound);
            }

            if (!await humanVerificationService.VerifyAsync(request.TurnstileToken!, request.RemoteIp, cancellationToken))
            {
                throw new CustomValidationException([
                    new ValidationFailure(nameof(request.TurnstileToken), "We couldn't verify you're human. Please complete the verification again and resubmit.")
                ]);
            }

            await MailingListInvites.AskAsync(context, emailService, resendSettings.Value, multiTenantContextAccessor, timeProvider.GetUtcNow(), logger,
                settings, request.Email, request.Name, "site", cancellationToken);
            return true;
        }
    }

    public sealed record SubscriptionModel(string Status);

    /// <summary>The button in the confirmation email: puts its holder on the list. Pressing it twice is fine.</summary>
    public record ConfirmSubscriptionCommand(string? Token) : IRequest<SubscriptionModel>
    {
        public override string ToString() => nameof(ConfirmSubscriptionCommand);
    }

    public class ConfirmSubscriptionCommandHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<ConfirmSubscriptionCommand, SubscriptionModel>
    {
        public async Task<SubscriptionModel> Handle(ConfirmSubscriptionCommand request, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var subscriber = await context.SubscriberByTokenAsync(request.Token, cancellationToken);
            if (subscriber == null || subscriber.Status == SubscriberStatuses.Left
                || (subscriber.Status == SubscriberStatuses.Waiting && subscriber.ConfirmSentAt.AddDays(Subscriber.DaysToConfirm) <= now))
            {
                throw new NotFoundException(MailingLists.LinkGone);
            }
            if (subscriber.Status == SubscriberStatuses.Waiting)
            {
                subscriber.Status = SubscriberStatuses.Confirmed;
                subscriber.ConfirmedAt = now;
                await context.SaveChangesAsync(cancellationToken);
            }
            return new SubscriptionModel(subscriber.Status);
        }
    }

    /// <summary>Takes the holder of a link off the list. It works however old the link is, and twice.</summary>
    public record LeaveMailingListCommand(string? Token) : IRequest<SubscriptionModel>
    {
        public override string ToString() => nameof(LeaveMailingListCommand);
    }

    public class LeaveMailingListCommandHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<LeaveMailingListCommand, SubscriptionModel>
    {
        public async Task<SubscriptionModel> Handle(LeaveMailingListCommand request, CancellationToken cancellationToken)
        {
            // The link in the email that confirmed them, or the one at the foot of any email to the list
            var subscriber = await context.SubscriberByTokenAsync(request.Token, cancellationToken)
                ?? await context.SubscriberByMailingTokenAsync(request.Token, cancellationToken)
                ?? throw new NotFoundException(MailingLists.LinkGone);
            if (subscriber.Status != SubscriberStatuses.Left)
            {
                subscriber.Status = SubscriberStatuses.Left;
                subscriber.LeftAt = timeProvider.GetUtcNow();
                await context.SaveChangesAsync(cancellationToken);
            }
            return new SubscriptionModel(subscriber.Status);
        }
    }

    /// <summary>
    /// Asking someone whether they want to be on a site's mailing list: the email with the button. Nobody
    /// is on the list until they press it, wherever the asking began (the sign-up page, or a box ticked on
    /// the contact or booking form).
    /// </summary>
    public class MailingListInvites(ElysianContext context, IEmailService emailService, ITenantSettings<ResendSettings> resendSettings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider, ILogger<MailingListInvites> logger)
    {
        public const string FromContact = "contact";
        public const string FromBooking = "booking";

        /// <summary>
        /// For a box ticked on another form. Does nothing on a site whose list is off, and never throws:
        /// the message or booking the box came with matters more than the list.
        /// </summary>
        public async Task AskQuietlyAsync(string? address, string? named, string source, CancellationToken cancellationToken)
        {
            try
            {
                var settings = await context.MailingListSettings.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
                if (settings is not { Enabled: true } || string.IsNullOrWhiteSpace(address))
                {
                    return;
                }
                await AskAsync(context, emailService, resendSettings.Value, multiTenantContextAccessor, timeProvider.GetUtcNow(), logger, settings, address, named, source, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Someone ticked the mailing list box on a form and couldn't be asked to confirm");
            }
        }

        public static async Task AskAsync(ElysianContext context, IEmailService emailService, ResendSettings resend,
            IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, DateTimeOffset now, ILogger logger,
            MailingListSettings settings, string? address, string? named, string source, CancellationToken cancellationToken)
        {
            var email = ClientGalleryEmailAddresses.Normalize(address);
            var name = SiteTestimonials.CleanLine(named);
            var subscriber = await context.Subscribers.FirstOrDefaultAsync(s => s.Email == email, cancellationToken);

            // Already on the list: nothing to do, and nothing in the answer says so
            if (subscriber is { Status: SubscriberStatuses.Confirmed })
            {
                return;
            }
            // An address that is waiting is written to a few times at most, and not in quick succession
            if (subscriber is { Status: SubscriberStatuses.Waiting }
                && (subscriber.ConfirmEmails >= Subscriber.MaxConfirmEmails || subscriber.ConfirmSentAt > now.AddMinutes(-Subscriber.MinutesBetweenConfirmEmails)))
            {
                return;
            }

            var site = await context.PrimaryUrlAsync(cancellationToken);
            if (site == null)
            {
                logger.LogWarning("Someone asked to join a mailing list on a site with no address");
                return;
            }

            var token = BookingLinkTokens.New();
            if (subscriber == null)
            {
                subscriber = new Subscriber { SubscriberId = Guid.NewGuid(), Email = email, Source = source };
                context.Subscribers.Add(subscriber);
            }
            else if (subscriber.Status == SubscriberStatuses.Left)
            {
                // Someone who left and asks again starts over, and must confirm again
                subscriber.ConfirmEmails = 0;
                subscriber.LeftAt = null;
            }
            subscriber.Name = name ?? subscriber.Name;
            subscriber.Status = SubscriberStatuses.Waiting;
            subscriber.ConsentText = settings.Text;
            subscriber.TokenHash = BookingLinkTokens.Hash(token);
            subscriber.ConfirmSentAt = now;
            subscriber.ConfirmEmails++;
            // Kept first, so the button in the email always has something to find
            await context.SaveChangesAsync(cancellationToken);

            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!;
            var siteName = string.IsNullOrWhiteSpace(tenant.Name) ? tenant.Identifier! : tenant.Name.Trim();
            try
            {
                var replyTo = await context.OwnerAddressAsync(resend, cancellationToken);
                await emailService.SendAsync(MailingLists.ConfirmEmail(siteName, email, $"{site}{MailingLists.PagePath}#c.{token}", replyTo), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The visitor is told to check their email either way; asking again sends another
                logger.LogError(ex, "A mailing list confirmation could not be sent");
                subscriber.ConfirmSentAt = now.AddMinutes(-Subscriber.MinutesBetweenConfirmEmails);
                subscriber.ConfirmEmails--;
                await context.SaveChangesAsync(cancellationToken);
            }
        }
    }
}
