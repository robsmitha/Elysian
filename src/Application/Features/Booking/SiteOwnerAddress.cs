using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Booking
{
    /// <summary>
    /// Where mail for a site's photographer goes: Booking:NotificationEmailAddress, else Resend:ToEmailAddress,
    /// else the address the site's owner confirmed in the admin app. One rule, used for booking notifications
    /// and for the client galleries' daily summary, so the two can't drift.
    ///
    /// Never the sign-in address of an owner or an editor: mail goes only to an address someone proved they read.
    /// </summary>
    public static class SiteOwnerAddress
    {
        /// <summary>The inbox the site's settings name, or null when they name none</summary>
        public static string? Configured(BookingSettings booking, ResendSettings resend) => BookingEmails.OwnerAddress(booking, resend);

        /// <summary>
        /// The address the site's owner confirmed in the admin app, read only when the settings name no inbox:
        /// null when they do, when none is confirmed, and when it couldn't be read (which is logged, not thrown)
        /// </summary>
        /// <param name="purpose">What the address was wanted for, for the log: "a booking's emails"</param>
        public static async Task<string?> ConfirmedAsync(ElysianContext context, BookingSettings booking, ResendSettings resend, ILogger logger, string purpose,
            CancellationToken cancellationToken)
        {
            if (Configured(booking, resend) != null)
            {
                return null;
            }

            try
            {
                return await context.TenantContactEmails.Select(c => c.Email).FirstOrDefaultAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "The site's contact email couldn't be read for {Purpose}", purpose);
                return null;
            }
        }

        /// <summary>The photographer's address, given what <see cref="ConfirmedAsync"/> found; null when there is nowhere to send</summary>
        public static string? From(BookingSettings booking, ResendSettings resend, string? confirmed) =>
            Configured(booking, resend) ?? (string.IsNullOrWhiteSpace(confirmed) ? null : confirmed);

        /// <summary>The photographer's address, or null when the site has nowhere to send mail for them</summary>
        public static async Task<string?> ResolveAsync(ElysianContext context, BookingSettings booking, ResendSettings resend, ILogger logger, string purpose,
            CancellationToken cancellationToken) =>
            From(booking, resend, await ConfirmedAsync(context, booking, resend, logger, purpose, cancellationToken));
    }
}
