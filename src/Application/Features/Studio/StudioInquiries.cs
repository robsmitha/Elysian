using System.Net;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Studio
{
    /// <summary>
    /// A contact-form message as it arrived, for the inbox
    /// </summary>
    public record NewInquiry(string Name, string Email, string? Phone, string Subject, string? Message, string? ReferralSource,
        string? SocialHandle, bool IsSpam, string? SpamReason, DateTimeOffset ReceivedAt)
    {
        // Keeps what a visitor typed out of logging
        public override string ToString() => $"{nameof(NewInquiry)} {{ IsSpam = {IsSpam} }}";
    }

    public static class StudioInquiries
    {
        public const int PreviewLength = 140;

        /// <summary>
        /// Keeps the message, and the person who sent it as a contact. The message is what matters: it is
        /// saved even when the contact can't be. A message that reads like a sales pitch is kept and marked,
        /// and its sender is not made a contact.
        /// </summary>
        public static async Task<StudioInquiry> StoreInquiryAsync(this ElysianContext context, NewInquiry message, ILogger logger,
            CancellationToken cancellationToken = default)
        {
            Guid? contactId = message.IsSpam
                ? null
                : await context.TrySeeContactAsync(
                    new SeenContact(message.Name, message.Email, message.Phone, StudioContactSources.Inquiry, IsClient: false, message.ReceivedAt),
                    logger, cancellationToken);

            var inquiry = new StudioInquiry
            {
                InquiryId = Guid.NewGuid(),
                ContactId = contactId,
                Name = message.Name,
                Email = message.Email,
                Phone = message.Phone,
                Subject = message.Subject,
                Message = message.Message,
                ReferralSource = message.ReferralSource,
                SocialHandle = message.SocialHandle,
                IsSpam = message.IsSpam,
                SpamReason = message.SpamReason is { Length: > 400 } reason ? reason[..400] : message.SpamReason,
                Status = StudioInquiryStatuses.New,
                ReceivedAt = message.ReceivedAt,
            };
            context.StudioInquiries.Add(inquiry);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch
            {
                // Not left on the context: the caller goes on to email the photographer
                context.Entry(inquiry).State = EntityState.Detached;
                throw;
            }

            return inquiry;
        }

        /// <summary>
        /// The start of a message, on one line, for a list
        /// </summary>
        public static string Preview(string? message)
        {
            var text = string.Join(' ', (message ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return text.Length <= PreviewLength ? text : text[..PreviewLength].TrimEnd() + "…";
        }

        /// <summary>
        /// Where a client's answer to the photographer's reply should go: the inbox the site was set up with,
        /// or else the address its owner confirmed in the admin app. Null when the site has neither.
        /// </summary>
        public static async Task<string?> OwnerAddressAsync(this ElysianContext context, ResendSettings resend, CancellationToken cancellationToken)
        {
            if (!string.IsNullOrWhiteSpace(resend.ToEmailAddress))
            {
                return resend.ToEmailAddress.Trim();
            }

            var confirmed = await context.TenantContactEmails.AsNoTracking().Select(c => c.Email).FirstOrDefaultAsync(cancellationToken);
            return string.IsNullOrWhiteSpace(confirmed) ? null : confirmed;
        }

        /// <summary>
        /// The photographer's reply, as the email the client gets. Both the reply and the client's own words
        /// below it are text someone typed: every piece is encoded.
        /// </summary>
        public static OutgoingEmail ReplyEmail(StudioInquiry inquiry, string body, string replyTo)
        {
            static string Encode(string value) => WebUtility.HtmlEncode(value);

            var subject = inquiry.Subject.StartsWith("Re:", StringComparison.OrdinalIgnoreCase) ? inquiry.Subject : $"Re: {inquiry.Subject}";
            var original = string.IsNullOrWhiteSpace(inquiry.Message) ? null : inquiry.Message;
            var wrote = $"On {inquiry.ReceivedAt:MMMM d, yyyy} you wrote:";

            var html = $"""
                <p style="font-family: Arial, sans-serif; font-size: 15px; white-space: pre-wrap;">{Encode(body)}</p>
                """;
            var text = body;
            if (original != null)
            {
                html += $"""

                    <p style="font-family: Arial, sans-serif; font-size: 13px; color: #555555;">{Encode(wrote)}</p>
                    <blockquote style="font-family: Arial, sans-serif; font-size: 13px; color: #555555; white-space: pre-wrap; margin: 0; padding-left: 12px; border-left: 2px solid #cccccc;">{Encode(original)}</blockquote>
                    """;
                text += $"\n\n{wrote}\n{string.Join('\n', original.ReplaceLineEndings("\n").Split('\n').Select(line => $"> {line}"))}";
            }

            return new OutgoingEmail(inquiry.Email, subject, html, text, ReplyTo: replyTo);
        }
    }
}
