using System.Net;
using System.Net.Mail;
using System.Text;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Services
{
    /// <summary>
    /// Where email goes on a developer's machine: a mail catcher such as Mailpit, over SMTP, instead of Resend.
    /// Nothing leaves the machine, and every email can be read and its links followed in the catcher's inbox.
    /// </summary>
    public interface ILocalMailbox
    {
        Task DeliverAsync(string from, OutgoingEmail email, CancellationToken cancellationToken);
    }

    /// <summary>
    /// Hands email to an SMTP server on this machine. Only ever this machine: see
    /// <see cref="LocalEmailSettings.IsLoopback"/>, which the registration checks.
    /// </summary>
    public class SmtpLocalMailbox(IOptions<LocalEmailSettings> options) : ILocalMailbox
    {
        public async Task DeliverAsync(string from, OutgoingEmail email, CancellationToken cancellationToken)
        {
            using var message = new MailMessage
            {
                From = new MailAddress(from),
                Subject = email.Subject.ReplaceLineEndings(" "),
                SubjectEncoding = Encoding.UTF8,
                Body = email.TextBody,
                BodyEncoding = Encoding.UTF8,
            };
            message.To.Add(new MailAddress(email.To));
            if (!string.IsNullOrWhiteSpace(email.ReplyTo))
            {
                message.ReplyToList.Add(new MailAddress(email.ReplyTo));
            }
            foreach (var header in email.Headers ?? new Dictionary<string, string>())
            {
                message.Headers.Add(header.Key, header.Value.ReplaceLineEndings(" "));
            }
            message.AlternateViews.Add(AlternateView.CreateAlternateViewFromString(email.HtmlBody, Encoding.UTF8, "text/html"));

            using var client = new SmtpClient(options.Value.SmtpHost, options.Value.SmtpPort)
            {
                // A mail catcher takes anything, unencrypted, from this machine
                EnableSsl = false,
                Credentials = CredentialCache.DefaultNetworkCredentials,
                DeliveryMethod = SmtpDeliveryMethod.Network,
            };
            await client.SendMailAsync(message, cancellationToken);
        }
    }
}
