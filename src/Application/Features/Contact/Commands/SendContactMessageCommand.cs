using System.Net;
using System.Text.Json.Serialization;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Contact;
using Elysian.Application.Features.Studio;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Settings;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.Contact.Commands
{
    /// <summary>
    /// Public contact form submission, emailed to Resend:ToEmailAddress with the visitor as Reply-To.
    /// Anonymous by design: protected by a honeypot (<see cref="Website"/>) and human verification
    /// (<see cref="TurnstileToken"/>). Hosts should also rate limit the endpoint per client.
    /// A message that reads like a sales pitch is still delivered, with its subject marked
    /// (<see cref="ContactSpamRules"/>, <see cref="IContactSpamFilter"/>).
    /// </summary>
    /// <param name="ReferralSource">How the visitor heard about the business, e.g. "Instagram" or "Other: a wedding fair". Optional.</param>
    /// <param name="SocialHandle">The visitor's Instagram or Facebook, e.g. "@janedoe", so the owner can see a real person sent it. Optional.</param>
    /// <param name="Subscribe">The visitor ticked "also send me news": they are emailed a button to confirm, and are on no list until they press it</param>
    public record SendContactMessageCommand(
        string? Name,
        string? Email,
        string? Phone,
        string? Subject,
        string? Message,
        string? TurnstileToken,
        string? Website,
        string? ReferralSource = null,
        string? SocialHandle = null,
        bool Subscribe = false) : IRequest<bool>
    {
        /// <summary>
        /// Caller's IP, passed to the verification provider. Set by the host, never read from the request body.
        /// </summary>
        [JsonIgnore]
        public string? RemoteIp { get; init; }

        /// <summary>
        /// Honeypot: hidden from people, so anything filled in here came from a bot
        /// </summary>
        public bool IsBot => !string.IsNullOrWhiteSpace(Website);

        // Keeps visitor details and the single-use token out of request logging
        public override string ToString() => $"{nameof(SendContactMessageCommand)} {{ Subject = {Subject}, IsBot = {IsBot} }}";
    }

    public class SendContactMessageCommandValidator : AbstractValidator<SendContactMessageCommand>
    {
        public SendContactMessageCommandValidator()
        {
            // Bots get a quiet success from the handler rather than a list of what to fix
            When(v => !v.IsBot, () =>
            {
                RuleFor(v => v.Name)
                    .NotEmpty().WithMessage("Please enter your name.")
                    .MaximumLength(100).WithMessage("Name must be 100 characters or fewer.");

                RuleFor(v => v.Email)
                    .NotEmpty().WithMessage("Please enter your email.")
                    .EmailAddress().WithMessage("Please enter a valid email address.")
                    .MaximumLength(320).WithMessage("Email must be 320 characters or fewer.");

                RuleFor(v => v.Phone)
                    .MaximumLength(30).WithMessage("Phone must be 30 characters or fewer.")
                    .Matches(@"^[0-9+()\-.\s]{7,30}$").WithMessage("Please enter a valid phone number.")
                    .When(v => !string.IsNullOrWhiteSpace(v.Phone));

                RuleFor(v => v.Subject)
                    .NotEmpty().WithMessage("Please enter a subject.")
                    .MaximumLength(200).WithMessage("Subject must be 200 characters or fewer.");

                RuleFor(v => v.Message)
                    .MaximumLength(5000).WithMessage("Message must be 5000 characters or fewer.");

                RuleFor(v => v.ReferralSource)
                    .MaximumLength(200).WithMessage("How you heard about us must be 200 characters or fewer.");

                RuleFor(v => v.SocialHandle)
                    .MaximumLength(SocialHandles.MaxLength).WithMessage(SocialHandles.TooLongMessage);

                RuleFor(v => v.TurnstileToken)
                    .NotEmpty().WithMessage("Please complete the verification.");
            });
        }
    }

    public class SendContactMessageCommandHandler(IHumanVerificationService humanVerificationService, IEmailService emailService,
        ITenantSettings<ResendSettings> resendSettings, ILogger<SendContactMessageCommandHandler> logger,
        Elysian.Infrastructure.Context.ElysianContext? context = null, IContactSpamFilter? spamFilter = null,
        ITenantModuleService? modules = null, TimeProvider? timeProvider = null,
        Elysian.Application.Features.MailingList.MailingListInvites? invites = null)
        : IRequestHandler<SendContactMessageCommand, bool>
    {
        /// <summary>Starts the subject of a message that reads like a sales pitch, so an inbox rule can file it</summary>
        public const string SpamSubjectPrefix = "[Possible spam] ";

        public async Task<bool> Handle(SendContactMessageCommand request, CancellationToken cancellationToken)
        {
            if (request.IsBot)
            {
                logger.LogInformation("Contact submission dropped by honeypot");
                return true;
            }

            if (!await humanVerificationService.VerifyAsync(request.TurnstileToken!, request.RemoteIp, cancellationToken))
            {
                throw new CustomValidationException([
                    new ValidationFailure(nameof(request.TurnstileToken),
                        "We couldn't verify you're human. Please complete the verification again and resubmit.")
                ]);
            }

            // The inbox the site was set up with, or else the address its owner confirmed in the admin app.
            // Never an address that hasn't been confirmed, and never another site's.
            var toAddress = resendSettings.Value.ToEmailAddress;
            if (string.IsNullOrWhiteSpace(toAddress) && context != null)
            {
                toAddress = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.FirstOrDefaultAsync(
                    System.Linq.Queryable.Select(Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AsNoTracking(context.TenantContactEmails), c => c.Email),
                    cancellationToken) ?? string.Empty;
            }
            var name = request.Name!.Trim();
            var email = request.Email!.Trim();
            var subject = request.Subject!.Trim();
            var phone = string.IsNullOrWhiteSpace(request.Phone) ? "Not provided" : request.Phone.Trim();
            var message = string.IsNullOrWhiteSpace(request.Message) ? "No message provided." : request.Message.Trim();
            var referral = string.IsNullOrWhiteSpace(request.ReferralSource) ? "Not provided" : request.ReferralSource.Trim();
            var social = SocialHandles.Clean(request.SocialHandle);

            // Read for a sales pitch. Whatever the answer, the message is delivered: a flagged one is marked,
            // never dropped, so a wrong guess can't lose an inquiry.
            var verdict = spamFilter == null
                ? ContactSpamVerdict.NotChecked
                : await spamFilter.CheckAsync(new ContactMessageText(name, email, subject, message), cancellationToken);
            string? flag = null;
            if (verdict.IsSpam)
            {
                flag = $"Marked as possible spam{(string.IsNullOrWhiteSpace(verdict.Reason) ? "" : $": {verdict.Reason}")}. Delivered anyway in case it is not.";
                logger.LogInformation("Contact submission marked as possible spam by {Source}: {Reason}", verdict.Source, verdict.Reason);
            }

            // A site with an inbox keeps the message before anything else is tried, so it is there whatever
            // happens to the email about it
            var inquiry = await KeepAsync(new NewInquiry(name, email, string.IsNullOrWhiteSpace(request.Phone) ? null : request.Phone.Trim(), subject,
                string.IsNullOrWhiteSpace(request.Message) ? null : request.Message.Trim(),
                string.IsNullOrWhiteSpace(request.ReferralSource) ? null : request.ReferralSource.Trim(), social, verdict.IsSpam,
                string.IsNullOrWhiteSpace(verdict.Reason) ? null : verdict.Reason, (timeProvider ?? TimeProvider.System).GetUtcNow()), cancellationToken);

            // A message that reads like a sales pitch is delivered, but its sender isn't written to on its say-so
            if (request.Subscribe && !verdict.IsSpam && invites != null)
            {
                await invites.AskQuietlyAsync(email, name, Elysian.Application.Features.MailingList.MailingListInvites.FromContact, cancellationToken);
            }

            if (string.IsNullOrWhiteSpace(toAddress))
            {
                if (inquiry != null)
                {
                    logger.LogWarning("This site has no contact email yet: a contact message was kept in its inbox and nobody was emailed");
                    return true;
                }

                throw new InvalidOperationException("This site has no contact email yet, so the message wasn't sent. Its owner sets one in the admin app.");
            }

            try
            {
                await SendAsync();
            }
            catch (Exception ex) when (inquiry != null && (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested))
            {
                // The visitor's message is safe in the inbox, which says it arrived without an email
                logger.LogError(ex, "A contact message was kept in the inbox, but the email about it couldn't be sent");
                return true;
            }

            if (inquiry != null)
            {
                await MarkEmailedAsync(inquiry, cancellationToken);
            }

            return true;

            Task<string?> SendAsync() => emailService.SendAsync(new OutgoingEmail(
                To: toAddress,
                Subject: $"{(verdict.IsSpam ? SpamSubjectPrefix : "")}New inquiry from {name}: {subject}",
                HtmlBody: BuildHtml(name, email, phone, subject, referral, social, message, flag),
                TextBody: $"{(flag == null ? "" : $"{flag}\n\n")}Name: {name}\nEmail: {email}\nPhone: {phone}\nSubject: {subject}\nHeard about us: {referral}{SocialHandles.TextLine(social)}\n\n{message}",
                ReplyTo: email), cancellationToken);
        }

        /// <summary>
        /// The message, kept for the inbox, on a site that has one (the studio module). Null on any other
        /// site, and when it couldn't be kept: the email still goes, as it always has.
        /// </summary>
        private async Task<StudioInquiry?> KeepAsync(NewInquiry message, CancellationToken cancellationToken)
        {
            if (context == null || modules == null)
            {
                return null;
            }

            try
            {
                // What the site has, not what is enforced: a site without the module has nowhere to read these
                if (!(await modules.GetActiveModulesAsync(cancellationToken)).Contains(ModuleNames.Studio))
                {
                    return null;
                }

                return await context.StoreInquiryAsync(message, logger, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "A contact message couldn't be kept in the inbox; it is still being emailed");
                return null;
            }
        }

        private async Task MarkEmailedAsync(StudioInquiry inquiry, CancellationToken cancellationToken)
        {
            try
            {
                inquiry.OwnerEmailedAt = (timeProvider ?? TimeProvider.System).GetUtcNow();
                await context!.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "A contact message was emailed, but the inbox couldn't be told");
            }
        }

        private static string BuildHtml(string name, string email, string phone, string subject, string referral, string? social, string message, string? flag = null)
        {
            static string Encode(string value) => WebUtility.HtmlEncode(value);

            var note = flag == null ? "" : $"<p style=\"font-family: Arial, sans-serif; font-size: 13px; color: #8a5a00; background: #fff6e0; padding: 8px 12px;\">{Encode(flag)}</p>";

            return $"""
                {note}
                <h2 style="font-family: Georgia, serif; font-weight: normal;">New contact form inquiry</h2>
                <table cellpadding="6" style="font-family: Arial, sans-serif; font-size: 14px;">
                    <tr><td><strong>Name</strong></td><td>{Encode(name)}</td></tr>
                    <tr><td><strong>Email</strong></td><td>{Encode(email)}</td></tr>
                    <tr><td><strong>Phone</strong></td><td>{Encode(phone)}</td></tr>
                    <tr><td><strong>Subject</strong></td><td>{Encode(subject)}</td></tr>
                    <tr><td><strong>Heard about us</strong></td><td>{Encode(referral)}</td></tr>{SocialHandles.HtmlRow(social)}
                </table>
                <p style="font-family: Arial, sans-serif; font-size: 14px; white-space: pre-wrap;">{Encode(message)}</p>
                """;
        }
    }
}
