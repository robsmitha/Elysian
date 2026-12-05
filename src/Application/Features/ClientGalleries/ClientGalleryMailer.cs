using System.Net;
using Elysian.Application.Exceptions;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.ClientGalleries
{
    /// <summary>
    /// Client-gallery email for the current site, and the record of every send.
    ///
    /// This is the first, small part of it: the one email a visitor waits on, the six-digit code that proves
    /// they read a contact's address, in plain standard wording. What is still to come is built on the same
    /// three steps, <see cref="WriteAsync"/>, the send, and <see cref="CloseAsync"/>: the site's own wording
    /// (<see cref="ClientGalleryEmailTemplate"/>), the one layout every kind shares, invitations and their
    /// smaller part of the day's share, and "your download is ready".
    ///
    /// A send goes through <see cref="IEmailService"/> as the site, so it also counts against the site's own
    /// daily limit. Everything typed by anyone is HTML-encoded in the body.
    /// </summary>
    public class ClientGalleryMailer(ElysianContext context, IOptions<ClientGallerySettings> settings,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider, ILogger<ClientGalleryMailer> logger,
        IEmailService? emailService = null) : IClientGalleryMailer
    {
        /// <summary>What a code is replaced with in the subject that is kept</summary>
        public const string HiddenCode = "......";

        public const string NotFinished = "The send did not finish.";

        public async Task<ClientGalleryMailQuota> QuotaAsync(CancellationToken cancellationToken = default)
        {
            var now = timeProvider.GetUtcNow();
            var today = new DateTimeOffset(now.UtcDateTime.Date, TimeSpan.Zero);

            // Counted from the rows, per site: the context sees only this tenant's
            var sent = await context.ClientGalleryEmails.CountAsync(e => e.SentAt != null && e.SentAt >= today, cancellationToken);
            return Quota(settings.Value, sent, today.AddDays(1));
        }

        /// <summary>
        /// The day's arithmetic: codes and "download ready" may use the whole share, invitations the share
        /// less the reserve
        /// </summary>
        public static ClientGalleryMailQuota Quota(ClientGallerySettings settings, int sentToday, DateTimeOffset resetsAt)
        {
            var share = Math.Max(0, settings.DailyEmailShare);
            var left = Math.Max(0, share - sentToday);
            return new ClientGalleryMailQuota(share, sentToday, left, Math.Max(0, left - Math.Max(0, settings.DailyEmailReserve)), resetsAt);
        }

        public async Task<ClientGalleryMailResult> SendVerificationAsync(ClientGallery gallery, Guid visitorId, string toEmail, string? toName, string code,
            CancellationToken cancellationToken = default)
        {
            var minutes = Math.Max(1, settings.Value.ContactCodeMinutes);
            var subject = Subject($"{code} is your code for {gallery.Title}");

            // The code is in the email and nowhere else: the row keeps the subject with dots in its place
            var row = await WriteAsync(gallery.GalleryId, ClientGalleryEmailKinds.Verification, toEmail, toName, Subject($"{HiddenCode} is your code for {gallery.Title}"),
                message: null, visitorId: visitorId, cancellationToken: cancellationToken);

            if ((await QuotaAsync(cancellationToken)).LeftToday <= 0)
            {
                return await CloseAsync(row, ClientGalleryEmailStatuses.Refused, null, "Today's share of client-gallery emails is used up.", cancellationToken);
            }

            var text = $"""
                Enter this code to confirm it is you: {code}

                It works for {minutes} minutes. If you did not ask for it, you can ignore this email.
                """;
            var html = $"""
                <p style="font-family: Arial, sans-serif; font-size: 16px;"><strong>{WebUtility.HtmlEncode(gallery.Title)}</strong></p>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">Enter this code to confirm it is you:</p>
                <p style="font-family: Arial, sans-serif; font-size: 28px; letter-spacing: 4px;"><strong>{WebUtility.HtmlEncode(code)}</strong></p>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">It works for {minutes} minutes. If you did not ask for it, you can ignore this email.</p>
                """;

            return await SendAsync(row, new OutgoingEmail(toEmail, subject, html, text, await ReplyToAsync(cancellationToken)), cancellationToken);
        }

        /// <summary>
        /// The row for one email to one person, saved before the send is tried. It starts as failed with
        /// "did not finish", so a host that stops halfway leaves the truth behind.
        /// </summary>
        public async Task<ClientGalleryEmail> WriteAsync(Guid? galleryId, string kind, string toEmail, string? toName, string subject, string? message,
            Guid? contactId = null, Guid? visitorId = null, Guid? archiveId = null, CancellationToken cancellationToken = default)
        {
            var row = new ClientGalleryEmail
            {
                EmailId = Guid.NewGuid(),
                GalleryId = galleryId,
                Kind = kind,
                ToEmail = toEmail,
                ToName = string.IsNullOrWhiteSpace(toName) ? null : toName.Trim(),
                ContactId = contactId,
                VisitorId = visitorId,
                ArchiveId = archiveId,
                Subject = subject,
                Message = message,
                Status = ClientGalleryEmailStatuses.Failed,
                Error = NotFinished,
            };
            context.ClientGalleryEmails.Add(row);
            await context.SaveChangesAsync(cancellationToken);
            return row;
        }

        /// <summary>
        /// Sends one email and marks its row. A send that the site's daily limit or the provider's own limit
        /// refuses is "refused"; anything else that goes wrong is "failed". Neither throws.
        /// </summary>
        public async Task<ClientGalleryMailResult> SendAsync(ClientGalleryEmail row, OutgoingEmail email, CancellationToken cancellationToken)
        {
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier;
            row.Attempts++;
            try
            {
                if (emailService == null)
                {
                    throw new InvalidOperationException("This host has no email service.");
                }
                var providerId = await emailService.SendAsync(email, cancellationToken);
                return await CloseAsync(row, ClientGalleryEmailStatuses.Sent, providerId, null, cancellationToken);
            }
            catch (Exception ex) when (IsRefusal(ex))
            {
                logger.LogWarning("A client-gallery email ({Kind}) of {Tenant} was refused: {Reason}", row.Kind, tenant, ex.GetType().Name);
                return await CloseAsync(row, ClientGalleryEmailStatuses.Refused, null, "Today's email limit was reached.", cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The kind and the site, never the address or what the email said
                logger.LogError(ex, "A client-gallery email ({Kind}) of {Tenant} could not be sent", row.Kind, tenant);
                return await CloseAsync(row, ClientGalleryEmailStatuses.Failed, null, "The email could not be sent.", cancellationToken);
            }
        }

        public async Task<ClientGalleryMailResult> CloseAsync(ClientGalleryEmail row, string status, string? providerId, string? error, CancellationToken cancellationToken)
        {
            row.Status = status;
            row.ProviderId = providerId is { Length: > 100 } ? providerId[..100] : providerId;
            row.SentAt = status == ClientGalleryEmailStatuses.Sent ? timeProvider.GetUtcNow() : null;
            row.Error = error;
            await context.SaveChangesAsync(cancellationToken);
            return new ClientGalleryMailResult(row.EmailId, status);
        }

        /// <summary>
        /// The site's own daily limit, or the email provider saying its limit is reached
        /// </summary>
        public static bool IsRefusal(Exception exception) =>
            exception is TooManyRequestsException
            || exception is Resend.ResendException { ErrorType: Resend.ErrorType.DailyQuotaExceeded or Resend.ErrorType.MonthlyQuotaExceeded or Resend.ErrorType.RateLimitExceeded };

        /// <summary>A subject is one line, and fits its column</summary>
        public static string Subject(string subject)
        {
            var line = subject.ReplaceLineEndings(" ").Trim();
            return line.Length > 200 ? line[..200] : line;
        }

        /// <summary>The site's confirmed contact address, when it has one: replies go to the photographer</summary>
        private async Task<string?> ReplyToAsync(CancellationToken cancellationToken) =>
            await context.TenantContactEmails.AsNoTracking().Select(c => c.Email).FirstOrDefaultAsync(cancellationToken);
    }
}
