using System.Text;
using Elysian.Application.Features.Contact;

namespace Elysian.Application.Features.Booking
{
    /// <summary>
    /// What a booking's calendar event says. The event is what the photographer reads and edits, so it carries
    /// the client's details and, in its first lines, where the booking stands.
    /// </summary>
    public static class BookingEvents
    {
        /// <summary>
        /// Starts the title of a booking that isn't confirmed yet: a request, or a time held while its
        /// deposit is paid
        /// </summary>
        public const string PendingPrefix = "PENDING – ";

        /// <summary>A request: the photographer collects the deposit themselves</summary>
        public const string RequestedStatus = "PENDING DEPOSIT. Once it's paid, mark this event as confirmed and remove \"PENDING\" from the title.";

        /// <summary>Starts the title of a test booking's event, before anything else, so it is never read as a real one</summary>
        public const string TestPrefix = "TEST – ";

        /// <summary>The first line of a test booking's event</summary>
        public const string TestLine = "TEST BOOKING, made through your site's test link. Nothing is booked and no money was taken. Remove it from Bookings in the admin app.";

        public static string PendingTitle(string sessionName, string clientName, bool test = false) =>
            $"{(test ? TestPrefix : string.Empty)}{PendingPrefix}{sessionName} – {clientName}";

        public static string ConfirmedTitle(string sessionName, string clientName, bool test = false) =>
            $"{(test ? TestPrefix : string.Empty)}{sessionName} – {clientName}";

        /// <summary>The client is on Stripe's page right now</summary>
        public static string HoldStatus(int depositCents, DateTimeOffset holdEndsAt, TimeZoneInfo timeZone) =>
            $"AWAITING PAYMENT of the {BookingEmails.FormatCents(depositCents)} deposit. Held until "
            + $"{TimeZoneInfo.ConvertTime(holdEndsAt, timeZone):h:mm tt}; if it isn't paid by then, this event is removed automatically.";

        public static string PaidStatus(int depositCents, DateTimeOffset paidAt, TimeZoneInfo timeZone) =>
            $"CONFIRMED. Deposit of {BookingEmails.FormatCents(depositCents)} paid online on "
            + $"{TimeZoneInfo.ConvertTime(paidAt, timeZone):MMMM d, yyyy} (see your Stripe dashboard).";

        /// <summary>A request on a site where the photographer approves first</summary>
        public static string ApprovalStatus(int depositCents) =>
            $"WAITING FOR YOUR APPROVAL. Approve or decline it in the admin app, under Bookings. Approving emails the client a link "
            + $"to pay the {BookingEmails.FormatCents(depositCents)} deposit.";

        /// <summary>Approved: the client has the link and hasn't paid yet</summary>
        public static string ApprovedStatus(int depositCents, DateTimeOffset approvedAt, TimeZoneInfo timeZone) =>
            $"APPROVED on {TimeZoneInfo.ConvertTime(approvedAt, timeZone):MMMM d, yyyy}. Awaiting the {BookingEmails.FormatCents(depositCents)} deposit: "
            + "the client has been emailed a link to pay. This event is confirmed automatically when it is paid.";

        /// <summary>The photographer said the deposit reached them some other way</summary>
        public static string PaidOutsideStatus(DateTimeOffset markedAt, TimeZoneInfo timeZone) =>
            $"CONFIRMED. Deposit marked as paid by you on {TimeZoneInfo.ConvertTime(markedAt, timeZone):MMMM d, yyyy} (not taken online).";

        /// <param name="status">Where the booking stands, e.g. <see cref="RequestedStatus"/></param>
        /// <param name="clientLocalTime">The start in the client's own time zone, when it differs from the photographer's</param>
        public static string Description(string sessionName, int durationMinutes, decimal? price, bool isPriceFrom, string status,
            string name, string email, string? phone, string? referral, string? message, string? clientLocalTime, string? socialHandle = null, bool test = false)
        {
            var builder = new StringBuilder();
            if (test)
            {
                builder.AppendLine(TestLine).AppendLine();
            }
            builder
                .AppendLine($"Session: {sessionName} ({BookingEmails.FormatDuration(durationMinutes)})")
                .AppendLine($"Price: {BookingEmails.FormatPrice(price, isPriceFrom)}")
                .AppendLine($"Status: {status}")
                .AppendLine()
                .AppendLine($"Client: {name}")
                .AppendLine($"Email: {email}")
                .AppendLine($"Phone: {phone ?? "Not provided"}")
                .AppendLine($"Heard about us: {referral ?? "Not provided"}");

            if (socialHandle != null)
            {
                builder.AppendLine($"{SocialHandles.Label}: {socialHandle}");
            }

            if (clientLocalTime != null)
            {
                builder.AppendLine($"Client's local time: {clientLocalTime}");
            }

            builder.AppendLine().AppendLine("Message:").AppendLine(message ?? "No message provided.")
                .AppendLine().Append("Booked online through the website.");
            return builder.ToString();
        }

        /// <summary>
        /// The start as the client sees it, or null when they are in the photographer's zone or theirs isn't known
        /// </summary>
        public static string? ClientLocalTime(DateTimeOffset start, TimeZoneInfo? clientTimeZone, TimeZoneInfo ownerTimeZone) =>
            clientTimeZone != null && clientTimeZone.Id != ownerTimeZone.Id ? BookingEmails.FormatWhen(start, clientTimeZone) : null;
    }
}
