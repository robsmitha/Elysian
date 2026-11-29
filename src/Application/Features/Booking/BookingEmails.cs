using System.Globalization;
using System.Net;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Settings;

namespace Elysian.Application.Features.Booking
{
    /// <summary>
    /// Emails sent when a session is booked. Every client-supplied value is HTML-encoded.
    /// </summary>
    public static class BookingEmails
    {
        private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("en-US");

        public record Details(string Title, int DurationMinutes, decimal? Price, bool IsPriceFrom, string? Location,
            DateTimeOffset Start, string Name, string Email, string? Phone, string? Message, string? ReferralSource = null);

        /// <summary>
        /// Inbox told about bookings and calendar problems: Booking:NotificationEmailAddress, else Resend:ToEmailAddress
        /// </summary>
        public static string? OwnerAddress(BookingSettings booking, ResendSettings resend) =>
            string.IsNullOrWhiteSpace(booking.NotificationEmailAddress) ? NullIfEmpty(resend.ToEmailAddress) : booking.NotificationEmailAddress;

        public static string? FromAddress(BookingSettings booking) => NullIfEmpty(booking.FromEmailAddress);

        public static OutgoingEmail ToClient(Details details, TimeZoneInfo clientTimeZone, BookingSettings booking)
        {
            var when = FormatWhen(details.Start, clientTimeZone);
            var contact = NullIfEmpty(booking.ContactEmailAddress);
            var contactLine = contact == null ? "just reply to this email" : $"email me at {contact}";

            var text = $"""
                Hi {details.Name},

                Thank you for booking! Here's what you requested:

                Session: {details.Title} ({FormatDuration(details.DurationMinutes)})
                Date: {when}
                Price: {FormatPrice(details.Price, details.IsPriceFrom)}
                {(details.Location == null ? "" : $"Location: {details.Location}\n")}
                What happens next: your time is being held for you. I'll be in touch within a day or two to collect your deposit, which confirms your session. If anything changes in the meantime, {contactLine}.

                I can't wait to work with you!
                """;

            var html = $"""
                <h2 style="font-family: Georgia, serif; font-weight: normal;">Thank you for booking, {Encode(details.Name)}!</h2>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">Here's what you requested:</p>
                {DetailsTable(details, when)}
                <p style="font-family: Arial, sans-serif; font-size: 14px;"><strong>What happens next:</strong> your time is being held for you.
                I'll be in touch within a day or two to collect your deposit, which confirms your session.
                If anything changes in the meantime, {Encode(contactLine)}.</p>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">I can't wait to work with you!</p>
                """;

            return new OutgoingEmail(details.Email, $"Your {details.Title} session request: {FormatDate(details.Start, clientTimeZone)}",
                html, text, ReplyTo: contact, From: FromAddress(booking));
        }

        /// <param name="note">Something the photographer should know about this booking, shown first</param>
        public static OutgoingEmail ToOwner(Details details, TimeZoneInfo ownerTimeZone, string? clientTimeZone, string to, BookingSettings booking,
            string? note = null)
        {
            var when = FormatWhen(details.Start, ownerTimeZone);
            var phone = string.IsNullOrWhiteSpace(details.Phone) ? "Not provided" : details.Phone;
            var message = string.IsNullOrWhiteSpace(details.Message) ? "No message provided." : details.Message;
            var referral = string.IsNullOrWhiteSpace(details.ReferralSource) ? "Not provided" : details.ReferralSource;

            var text = $"""
                New booking request (tentative on your calendar until the deposit is paid)
                {(note == null ? "" : $"\n{note}\n")}
                Session: {details.Title} ({FormatDuration(details.DurationMinutes)})
                Date: {when}
                Price: {FormatPrice(details.Price, details.IsPriceFrom)}
                Client: {details.Name}
                Email: {details.Email}
                Phone: {phone}
                Client's time zone: {clientTimeZone ?? "Unknown"}
                Heard about us: {referral}

                {message}
                """;

            var html = $"""
                <h2 style="font-family: Georgia, serif; font-weight: normal;">New booking request</h2>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">It's on your calendar as <strong>tentative</strong>. Once the deposit is paid,
                change the event to confirmed and remove "PENDING" from its title.</p>
                {(note == null ? "" : $"<p style=\"font-family: Arial, sans-serif; font-size: 14px;\"><strong>{Encode(note)}</strong></p>")}
                {DetailsTable(details, when)}
                <table cellpadding="6" style="font-family: Arial, sans-serif; font-size: 14px;">
                    <tr><td><strong>Client</strong></td><td>{Encode(details.Name)}</td></tr>
                    <tr><td><strong>Email</strong></td><td>{Encode(details.Email)}</td></tr>
                    <tr><td><strong>Phone</strong></td><td>{Encode(phone)}</td></tr>
                    <tr><td><strong>Client's time zone</strong></td><td>{Encode(clientTimeZone ?? "Unknown")}</td></tr>
                    <tr><td><strong>Heard about us</strong></td><td>{Encode(referral)}</td></tr>
                </table>
                <p style="font-family: Arial, sans-serif; font-size: 14px; white-space: pre-wrap;">{Encode(message)}</p>
                """;

            return new OutgoingEmail(to, $"New booking: {details.Title} with {details.Name}, {FormatDate(details.Start, ownerTimeZone)}",
                html, text, ReplyTo: details.Email, From: FromAddress(booking));
        }

        /// <summary>
        /// Said to the photographer when a deposit should have been taken online and couldn't be
        /// </summary>
        public const string DepositNotTaken = "The deposit couldn't be taken online for this booking, so it came through as a request "
            + "and the deposit is yours to collect. If this keeps happening, open Integrations > Payments in the admin app.";

        /// <summary>
        /// To the client, once their deposit is paid: the session is confirmed
        /// </summary>
        public static OutgoingEmail ToClientPaid(Details details, int depositCents, TimeZoneInfo clientTimeZone, BookingSettings booking)
        {
            var when = FormatWhen(details.Start, clientTimeZone);
            var deposit = FormatCents(depositCents);
            var contact = NullIfEmpty(booking.ContactEmailAddress);
            var contactLine = contact == null ? "just reply to this email" : $"email me at {contact}";

            var text = $"""
                Hi {details.Name},

                Your session is confirmed, and your {deposit} deposit has been received. Thank you!

                Session: {details.Title} ({FormatDuration(details.DurationMinutes)})
                Date: {when}
                Price: {FormatPrice(details.Price, details.IsPriceFrom)}
                Deposit paid: {deposit}
                {(details.Location == null ? "" : $"Location: {details.Location}\n")}
                Your card receipt comes separately from Stripe. If anything changes before your session, {contactLine}.

                I can't wait to work with you!
                """;

            var html = $"""
                <h2 style="font-family: Georgia, serif; font-weight: normal;">You're booked, {Encode(details.Name)}!</h2>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">Your session is confirmed, and your <strong>{Encode(deposit)}</strong> deposit has been received. Thank you!</p>
                {DetailsTable(details, when, deposit)}
                <p style="font-family: Arial, sans-serif; font-size: 14px;">Your card receipt comes separately from Stripe.
                If anything changes before your session, {Encode(contactLine)}.</p>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">I can't wait to work with you!</p>
                """;

            return new OutgoingEmail(details.Email, $"Your {details.Title} session is confirmed: {FormatDate(details.Start, clientTimeZone)}",
                html, text, ReplyTo: contact, From: FromAddress(booking));
        }

        /// <summary>
        /// To the photographer, once a client's deposit is paid
        /// </summary>
        /// <param name="onCalendar">False when the calendar event couldn't be changed to confirmed yet; it is tried again</param>
        public static OutgoingEmail ToOwnerPaid(Details details, int depositCents, TimeZoneInfo ownerTimeZone, string? clientTimeZone, string to,
            BookingSettings booking, bool onCalendar = true)
        {
            var when = FormatWhen(details.Start, ownerTimeZone);
            var deposit = FormatCents(depositCents);
            var phone = string.IsNullOrWhiteSpace(details.Phone) ? "Not provided" : details.Phone;
            var message = string.IsNullOrWhiteSpace(details.Message) ? "No message provided." : details.Message;
            var referral = string.IsNullOrWhiteSpace(details.ReferralSource) ? "Not provided" : details.ReferralSource;
            var calendar = onCalendar
                ? "It's on your calendar as confirmed."
                : "Your calendar couldn't be updated just now, so the event may still say PENDING. It will be tried again; the booking itself is confirmed.";

            var text = $"""
                New booking: the {deposit} deposit is paid

                {calendar} The payment is in your Stripe dashboard.

                Session: {details.Title} ({FormatDuration(details.DurationMinutes)})
                Date: {when}
                Price: {FormatPrice(details.Price, details.IsPriceFrom)}
                Deposit paid: {deposit}
                Client: {details.Name}
                Email: {details.Email}
                Phone: {phone}
                Client's time zone: {clientTimeZone ?? "Unknown"}
                Heard about us: {referral}

                {message}
                """;

            var html = $"""
                <h2 style="font-family: Georgia, serif; font-weight: normal;">New booking, deposit paid</h2>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">The <strong>{Encode(deposit)}</strong> deposit is paid. {Encode(calendar)}
                The payment is in your Stripe dashboard.</p>
                {DetailsTable(details, when, deposit)}
                <table cellpadding="6" style="font-family: Arial, sans-serif; font-size: 14px;">
                    <tr><td><strong>Client</strong></td><td>{Encode(details.Name)}</td></tr>
                    <tr><td><strong>Email</strong></td><td>{Encode(details.Email)}</td></tr>
                    <tr><td><strong>Phone</strong></td><td>{Encode(phone)}</td></tr>
                    <tr><td><strong>Client's time zone</strong></td><td>{Encode(clientTimeZone ?? "Unknown")}</td></tr>
                    <tr><td><strong>Heard about us</strong></td><td>{Encode(referral)}</td></tr>
                </table>
                <p style="font-family: Arial, sans-serif; font-size: 14px; white-space: pre-wrap;">{Encode(message)}</p>
                """;

            return new OutgoingEmail(to, $"New booking, deposit paid: {details.Title} with {details.Name}, {FormatDate(details.Start, ownerTimeZone)}",
                html, text, ReplyTo: details.Email, From: FromAddress(booking));
        }

        /// <summary>
        /// Alert for the photographer when Stripe stops taking payments for their account
        /// </summary>
        public static OutgoingEmail PaymentsNeedAttention(string to, BookingSettings booking)
        {
            const string subject = "Action needed: Stripe has paused payments on your account";
            const string what = "Stripe has stopped taking card payments for your account until you give it more information. "
                + "Clients can still book: their bookings come through as requests, and the deposit is yours to collect.";
            var text = $"""
                {what}

                To fix it, sign in to the admin app, open Integrations > Payments, and follow the button back to Stripe.
                """;
            var html = $"""
                <h2 style="font-family: Georgia, serif; font-weight: normal;">Online deposits are paused</h2>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">{Encode(what)}</p>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">To fix it, sign in to the admin app, open <strong>Integrations &rsaquo; Payments</strong>, and follow the button back to Stripe.</p>
                """;
            return new OutgoingEmail(to, subject, html, text, From: FromAddress(booking));
        }

        /// <summary>
        /// Alert for the photographer when Google Calendar stops working
        /// </summary>
        public static OutgoingEmail CalendarNeedsAttention(string to, string problem, BookingSettings booking)
        {
            const string subject = "Action needed: online booking is paused (Google Calendar)";
            var text = $"""
                Online booking can't reach your Google Calendar, so clients are being sent to the Contact page instead.

                {problem}

                To fix it, sign in to the admin app, open Integrations > Google Calendar, and choose Connect Google Calendar.
                """;
            var html = $"""
                <h2 style="font-family: Georgia, serif; font-weight: normal;">Online booking is paused</h2>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">Online booking can't reach your Google Calendar, so clients are being sent to the Contact page instead.</p>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">{Encode(problem)}</p>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">To fix it, sign in to the admin app, open <strong>Integrations &rsaquo; Google Calendar</strong>, and choose <strong>Connect Google Calendar</strong>.</p>
                """;
            return new OutgoingEmail(to, subject, html, text, From: FromAddress(booking));
        }

        /// <summary>
        /// "Sunday, October 18, 2026 at 7:30 AM Eastern Daylight Time"
        /// </summary>
        public static string FormatWhen(DateTimeOffset start, TimeZoneInfo timeZone)
        {
            var local = TimeZoneInfo.ConvertTime(start, timeZone);
            var zoneName = timeZone.IsDaylightSavingTime(local) ? timeZone.DaylightName : timeZone.StandardName;
            return $"{local.ToString("dddd, MMMM d, yyyy 'at' h:mm tt", Culture)} {zoneName}";
        }

        public static string FormatPrice(decimal? price, bool isPriceFrom) =>
            price is decimal p ? $"{p.ToString(p % 1 == 0 ? "C0" : "C2", Culture)}{(isPriceFrom ? "+" : "")}" : "Inquire for pricing";

        /// <summary>
        /// "$100", or "$62.50"
        /// </summary>
        public static string FormatCents(int cents) => (cents / 100m).ToString(cents % 100 == 0 ? "C0" : "C2", Culture);

        public static string FormatDuration(int minutes) => minutes switch
        {
            < 60 => $"{minutes} minutes",
            60 => "1 hour",
            _ when minutes % 60 == 0 => $"{minutes / 60} hours",
            _ => $"{minutes / 60.0:0.#} hours",
        };

        private static string FormatDate(DateTimeOffset start, TimeZoneInfo timeZone) =>
            TimeZoneInfo.ConvertTime(start, timeZone).ToString("MMMM d, yyyy", Culture);

        private static string DetailsTable(Details details, string when, string? depositPaid = null) => $"""
            <table cellpadding="6" style="font-family: Arial, sans-serif; font-size: 14px;">
                <tr><td><strong>Session</strong></td><td>{Encode(details.Title)} ({FormatDuration(details.DurationMinutes)})</td></tr>
                <tr><td><strong>Date</strong></td><td>{Encode(when)}</td></tr>
                <tr><td><strong>Price</strong></td><td>{Encode(FormatPrice(details.Price, details.IsPriceFrom))}</td></tr>
                {(depositPaid == null ? "" : $"<tr><td><strong>Deposit paid</strong></td><td>{Encode(depositPaid)}</td></tr>")}
                {(details.Location == null ? "" : $"<tr><td><strong>Location</strong></td><td>{Encode(details.Location)}</td></tr>")}
            </table>
            """;

        private static string Encode(string value) => WebUtility.HtmlEncode(value);

        private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
