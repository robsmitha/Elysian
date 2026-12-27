using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Booking
{
    /// <summary>
    /// Sends a booking's pair of emails: one to the client, one to the photographer. By the time they go the
    /// booking already exists, so a failure is logged and never thrown. Nothing about the client is logged.
    /// </summary>
    public class BookingMailer(ElysianContext context, IEmailService emailService, ITenantSettings<BookingSettings> bookingOptions,
        ITenantSettings<ResendSettings> resendOptions, ILogger<BookingMailer> logger)
    {
        public BookingSettings Settings => bookingOptions.Value;

        /// <param name="toClient">Builds the client's email</param>
        /// <param name="toOwner">Builds the photographer's, given their address</param>
        /// <param name="testLine">For a test booking: what both emails say before anything else. Their subjects are marked too.</param>
        public async Task SendAsync(string slug, DateTimeOffset start, Func<OutgoingEmail> toClient, Func<string, OutgoingEmail> toOwner,
            CancellationToken cancellationToken, string? testLine = null)
        {
            var confirmed = await ConfirmedAddressAsync(cancellationToken);

            try
            {
                var email = Marked(toClient(), testLine);
                await emailService.SendAsync(email with { ReplyTo = email.ReplyTo ?? confirmed }, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Booking confirmation email to the client failed for {Slug} at {Start:O}", slug, start);
            }

            var owner = OwnerAddress(confirmed);
            if (owner == null)
            {
                logger.LogWarning("No booking notification address is configured (Booking:NotificationEmailAddress, Resend:ToEmailAddress or a confirmed contact email)");
                return;
            }

            try
            {
                await emailService.SendAsync(Marked(toOwner(owner), testLine), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Booking notification email failed for {Slug} at {Start:O}", slug, start);
            }
        }

        /// <summary>
        /// One email to the client alone, about something the photographer just did (approved, declined,
        /// marked as paid). False when it couldn't be sent, so the photographer can be told.
        /// </summary>
        /// <param name="testLine">As on <see cref="SendAsync"/></param>
        public async Task<bool> TellClientAsync(string slug, DateTimeOffset start, Func<OutgoingEmail> toClient, CancellationToken cancellationToken,
            string? testLine = null)
        {
            var confirmed = await ConfirmedAddressAsync(cancellationToken);

            try
            {
                var email = Marked(toClient(), testLine);
                await emailService.SendAsync(email with { ReplyTo = email.ReplyTo ?? confirmed }, cancellationToken);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "An email to the client failed for {Slug} at {Start:O}", slug, start);
                return false;
            }
        }

        /// <summary>
        /// Something the photographer needs to know that isn't about one booking. Returns false when there is
        /// nowhere to send it, or it couldn't be sent.
        /// </summary>
        /// <param name="testLine">As on <see cref="SendAsync"/>, when it is about a test booking after all</param>
        public async Task<bool> TellOwnerAsync(Func<string, OutgoingEmail> email, CancellationToken cancellationToken, string? testLine = null)
        {
            var owner = OwnerAddress(await ConfirmedAddressAsync(cancellationToken));
            if (owner == null)
            {
                return false;
            }

            try
            {
                await emailService.SendAsync(Marked(email(owner), testLine), cancellationToken);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "An email to the site's owner couldn't be sent");
                return false;
            }
        }

        private static OutgoingEmail Marked(OutgoingEmail email, string? testLine) => testLine == null ? email : Payments.TestMarks.Mark(email, testLine);

        // The rule for the photographer's address is SiteOwnerAddress's, shared with the client galleries' daily summary

        private string? OwnerAddress(string? confirmed) => SiteOwnerAddress.From(bookingOptions.Value, resendOptions.Value, confirmed);

        /// <summary>
        /// A site with no inbox of its own in its settings uses the address its owner confirmed in the admin
        /// app: bookings are sent there, and a client's reply goes there
        /// </summary>
        private Task<string?> ConfirmedAddressAsync(CancellationToken cancellationToken) =>
            SiteOwnerAddress.ConfirmedAsync(context, bookingOptions.Value, resendOptions.Value, logger, "a booking's emails", cancellationToken);
    }
}
