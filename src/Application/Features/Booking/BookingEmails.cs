using System.Globalization;
using System.Net;
using Elysian.Application.Features.Contact;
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

        /// <param name="Reference">The booking's short name, e.g. "4F7K-2M9Q"; null when it has no record</param>
        public record Details(string Title, int DurationMinutes, decimal? Price, bool IsPriceFrom, string? Location,
            DateTimeOffset Start, string Name, string Email, string? Phone, string? Message, string? ReferralSource = null,
            string? Reference = null, string? SocialHandle = null);

        /// <summary>
        /// Inbox told about bookings and calendar problems: Booking:NotificationEmailAddress, else Resend:ToEmailAddress
        /// </summary>
        public static string? OwnerAddress(BookingSettings booking, ResendSettings resend) =>
            string.IsNullOrWhiteSpace(booking.NotificationEmailAddress) ? NullIfEmpty(resend.ToEmailAddress) : booking.NotificationEmailAddress;

        public static string? FromAddress(BookingSettings booking) => NullIfEmpty(booking.FromEmailAddress);

        /// <param name="depositOnApprovalCents">
        /// Set on a site where the photographer approves first: the deposit the client will be sent a link to pay
        /// </param>
        public static OutgoingEmail ToClient(Details details, TimeZoneInfo clientTimeZone, BookingSettings booking, int? depositOnApprovalCents = null)
        {
            var when = FormatWhen(details.Start, clientTimeZone);
            var contact = NullIfEmpty(booking.ContactEmailAddress);
            var contactLine = contact == null ? "just reply to this email" : $"email me at {contact}";
            var next = depositOnApprovalCents is int deposit
                ? $"your time is being held for you while I look over your request. Once I've approved it, I'll email you a link to pay your {FormatCents(deposit)} deposit, which confirms your session."
                : "your time is being held for you. I'll be in touch within a day or two to collect your deposit, which confirms your session.";

            var text = $"""
                Hi {details.Name},

                Thank you for booking! Here's what you requested:

                Session: {details.Title} ({FormatDuration(details.DurationMinutes)}){ReferenceText(details)}
                Date: {when}
                Price: {FormatPrice(details.Price, details.IsPriceFrom)}
                {(details.Location == null ? "" : $"Location: {details.Location}\n")}
                What happens next: {next} If anything changes in the meantime, {contactLine}.

                I can't wait to work with you!
                """;

            var html = $"""
                <h2 style="font-family: Georgia, serif; font-weight: normal;">Thank you for booking, {Encode(details.Name)}!</h2>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">Here's what you requested:</p>
                {DetailsTable(details, when)}
                <p style="font-family: Arial, sans-serif; font-size: 14px;"><strong>What happens next:</strong> {Encode(next)}
                If anything changes in the meantime, {Encode(contactLine)}.</p>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">I can't wait to work with you!</p>
                """;

            return new OutgoingEmail(details.Email, $"Your {details.Title} session request: {FormatDate(details.Start, clientTimeZone)}",
                html, text, ReplyTo: contact, From: FromAddress(booking));
        }

        /// <param name="note">Something the photographer should know about this booking, shown first</param>
        /// <param name="approvalDepositCents">
        /// Set on a site where the photographer approves first: the deposit the client is asked for once they do
        /// </param>
        public static OutgoingEmail ToOwner(Details details, TimeZoneInfo ownerTimeZone, string? clientTimeZone, string to, BookingSettings booking,
            string? note = null, int? approvalDepositCents = null)
        {
            var heading = approvalDepositCents == null
                ? "New booking request (tentative on your calendar until the deposit is paid)"
                : "New booking request (waiting for your approval)";
            var todo = approvalDepositCents is int deposit
                ? $"Approve or decline it in the admin app, under Bookings. Approving emails the client a link to pay the {FormatCents(deposit)} deposit, and paying it confirms the session."
                : "Once the deposit is paid, change the event to confirmed and remove \"PENDING\" from its title.";
            var when = FormatWhen(details.Start, ownerTimeZone);
            var phone = string.IsNullOrWhiteSpace(details.Phone) ? "Not provided" : details.Phone;
            var message = string.IsNullOrWhiteSpace(details.Message) ? "No message provided." : details.Message;
            var referral = string.IsNullOrWhiteSpace(details.ReferralSource) ? "Not provided" : details.ReferralSource;

            var text = $"""
                {heading}
                {(approvalDepositCents == null ? "" : $"\n{todo}\n")}{(note == null ? "" : $"\n{note}\n")}
                Session: {details.Title} ({FormatDuration(details.DurationMinutes)}){ReferenceText(details)}
                Date: {when}
                Price: {FormatPrice(details.Price, details.IsPriceFrom)}
                Client: {details.Name}
                Email: {details.Email}
                Phone: {phone}
                Client's time zone: {clientTimeZone ?? "Unknown"}
                Heard about us: {referral}{SocialHandles.TextLine(details.SocialHandle)}

                {message}
                """;

            var html = $"""
                <h2 style="font-family: Georgia, serif; font-weight: normal;">New booking request</h2>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">It's on your calendar as <strong>tentative</strong>. {Encode(todo)}</p>
                {(note == null ? "" : $"<p style=\"font-family: Arial, sans-serif; font-size: 14px;\"><strong>{Encode(note)}</strong></p>")}
                {DetailsTable(details, when)}
                <table cellpadding="6" style="font-family: Arial, sans-serif; font-size: 14px;">
                    <tr><td><strong>Client</strong></td><td>{Encode(details.Name)}</td></tr>
                    <tr><td><strong>Email</strong></td><td>{Encode(details.Email)}</td></tr>
                    <tr><td><strong>Phone</strong></td><td>{Encode(phone)}</td></tr>
                    <tr><td><strong>Client's time zone</strong></td><td>{Encode(clientTimeZone ?? "Unknown")}</td></tr>
                    <tr><td><strong>Heard about us</strong></td><td>{Encode(referral)}</td></tr>{SocialHandles.HtmlRow(details.SocialHandle)}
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

                Session: {details.Title} ({FormatDuration(details.DurationMinutes)}){ReferenceText(details)}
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

                Session: {details.Title} ({FormatDuration(details.DurationMinutes)}){ReferenceText(details)}
                Date: {when}
                Price: {FormatPrice(details.Price, details.IsPriceFrom)}
                Deposit paid: {deposit}
                Client: {details.Name}
                Email: {details.Email}
                Phone: {phone}
                Client's time zone: {clientTimeZone ?? "Unknown"}
                Heard about us: {referral}{SocialHandles.TextLine(details.SocialHandle)}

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
                    <tr><td><strong>Heard about us</strong></td><td>{Encode(referral)}</td></tr>{SocialHandles.HtmlRow(details.SocialHandle)}
                </table>
                <p style="font-family: Arial, sans-serif; font-size: 14px; white-space: pre-wrap;">{Encode(message)}</p>
                """;

            return new OutgoingEmail(to, $"New booking, deposit paid: {details.Title} with {details.Name}, {FormatDate(details.Start, ownerTimeZone)}",
                html, text, ReplyTo: details.Email, From: FromAddress(booking));
        }

        /// <summary>
        /// To the client, once the photographer has approved their request: where to pay the deposit
        /// </summary>
        /// <param name="payUrl">The session's page on the site, with the booking's token. Whoever has it can pay this deposit.</param>
        public static OutgoingEmail ToClientApproved(Details details, int depositCents, string payUrl, TimeZoneInfo clientTimeZone, BookingSettings booking)
        {
            var when = FormatWhen(details.Start, clientTimeZone);
            var deposit = FormatCents(depositCents);
            var contact = NullIfEmpty(booking.ContactEmailAddress);
            var contactLine = contact == null ? "just reply to this email" : $"email me at {contact}";

            var text = $"""
                Hi {details.Name},

                Good news: your session is approved! To confirm it, please pay your {deposit} deposit here:

                {payUrl}

                Session: {details.Title} ({FormatDuration(details.DurationMinutes)}){ReferenceText(details)}
                Date: {when}
                Price: {FormatPrice(details.Price, details.IsPriceFrom)}
                Deposit due: {deposit}
                {(details.Location == null ? "" : $"Location: {details.Location}\n")}
                Your time is held for you in the meantime. The payment is taken by card on Stripe's secure page. If you have any questions, {contactLine}.

                I can't wait to work with you!
                """;

            var html = $"""
                <h2 style="font-family: Georgia, serif; font-weight: normal;">Your session is approved, {Encode(details.Name)}!</h2>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">To confirm it, please pay your <strong>{Encode(deposit)}</strong> deposit:</p>
                <p style="font-family: Arial, sans-serif; font-size: 16px;"><a href="{Encode(payUrl)}"><strong>Pay your deposit</strong></a></p>
                {DetailsTable(details, when)}
                <p style="font-family: Arial, sans-serif; font-size: 14px;">Your time is held for you in the meantime.
                The payment is taken by card on Stripe's secure page. If you have any questions, {Encode(contactLine)}.</p>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">I can't wait to work with you!</p>
                """;

            return new OutgoingEmail(details.Email, $"Your {details.Title} session is approved: pay your deposit to confirm",
                html, text, ReplyTo: contact, From: FromAddress(booking));
        }

        /// <summary>
        /// To the client, when the photographer turns their request down
        /// </summary>
        /// <param name="note">The photographer's own words to the client, if they wrote any</param>
        public static OutgoingEmail ToClientDeclined(Details details, string? note, TimeZoneInfo clientTimeZone, BookingSettings booking)
        {
            var when = FormatWhen(details.Start, clientTimeZone);
            var contact = NullIfEmpty(booking.ContactEmailAddress);
            var contactLine = contact == null ? "just reply to this email" : $"email me at {contact}";
            var words = string.IsNullOrWhiteSpace(note) ? null : note.Trim();

            var text = $"""
                Hi {details.Name},

                Thank you for asking about a {details.Title} session on {when}. I'm sorry, but I'm not able to take this booking, and the time is no longer being held for you. Nothing was charged.
                {(words == null ? "" : $"\n{words}\n")}
                If you'd like to find another time, {contactLine}.
                """;

            var html = $"""
                <h2 style="font-family: Georgia, serif; font-weight: normal;">About your session request</h2>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">Hi {Encode(details.Name)}, thank you for asking about a {Encode(details.Title)} session
                on {Encode(when)}. I'm sorry, but I'm not able to take this booking, and the time is no longer being held for you. Nothing was charged.</p>
                {(words == null ? "" : $"<p style=\"font-family: Arial, sans-serif; font-size: 14px; white-space: pre-wrap;\">{Encode(words)}</p>")}
                <p style="font-family: Arial, sans-serif; font-size: 14px;">If you'd like to find another time, {Encode(contactLine)}.</p>
                """;

            return new OutgoingEmail(details.Email, $"About your {details.Title} session request for {FormatDate(details.Start, clientTimeZone)}",
                html, text, ReplyTo: contact, From: FromAddress(booking));
        }

        /// <summary>
        /// To the client, when the photographer cancels their confirmed session
        /// </summary>
        /// <param name="refundedCents">
        /// What was just given back of their deposit; null when nothing was. The email then says nothing about
        /// the deposit: why it is kept, or how it was settled, is for the photographer to say in their note.
        /// </param>
        /// <param name="note">The photographer's own words to the client, if they wrote any</param>
        public static OutgoingEmail ToClientCancelled(Details details, int? refundedCents, string? note, TimeZoneInfo clientTimeZone, BookingSettings booking)
        {
            var when = FormatWhen(details.Start, clientTimeZone);
            var contact = NullIfEmpty(booking.ContactEmailAddress);
            var contactLine = contact == null ? "just reply to this email" : $"email me at {contact}";
            var words = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
            var refund = refundedCents is int cents
                ? $"I've refunded {FormatCents(cents)} to the card you paid your deposit with. It can take 5 to 10 business days to show on your statement."
                : null;

            var text = $"""
                Hi {details.Name},

                I'm sorry, but your {details.Title} session on {when} has been cancelled.
                {(words == null ? "" : $"\n{words}\n")}{(refund == null ? "" : $"\n{refund}\n")}
                If you have any questions or would like to find another time, {contactLine}.{ReferenceText(details)}
                """;

            var html = $"""
                <h2 style="font-family: Georgia, serif; font-weight: normal;">Your session is cancelled</h2>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">Hi {Encode(details.Name)}, I'm sorry, but your <strong>{Encode(details.Title)}</strong> session
                on <strong>{Encode(when)}</strong> has been cancelled.</p>
                {(words == null ? "" : $"<p style=\"font-family: Arial, sans-serif; font-size: 14px; white-space: pre-wrap;\">{Encode(words)}</p>")}
                {(refund == null ? "" : $"<p style=\"font-family: Arial, sans-serif; font-size: 14px;\">{Encode(refund)}</p>")}
                <p style="font-family: Arial, sans-serif; font-size: 14px;">If you have any questions or would like to find another time, {Encode(contactLine)}.</p>
                {(details.Reference == null ? "" : $"<p style=\"font-family: Arial, sans-serif; font-size: 12px; color: #666;\">Reference: {Encode(details.Reference)}</p>")}
                """;

            return new OutgoingEmail(details.Email, $"Your {details.Title} session on {FormatDate(details.Start, clientTimeZone)} is cancelled",
                html, text, ReplyTo: contact, From: FromAddress(booking));
        }

        /// <summary>
        /// To the client, when the photographer says the deposit reached them some other way: the session is confirmed
        /// </summary>
        public static OutgoingEmail ToClientConfirmed(Details details, TimeZoneInfo clientTimeZone, BookingSettings booking)
        {
            var when = FormatWhen(details.Start, clientTimeZone);
            var contact = NullIfEmpty(booking.ContactEmailAddress);
            var contactLine = contact == null ? "just reply to this email" : $"email me at {contact}";

            var text = $"""
                Hi {details.Name},

                Your session is confirmed, and your deposit has been received. Thank you!

                Session: {details.Title} ({FormatDuration(details.DurationMinutes)}){ReferenceText(details)}
                Date: {when}
                Price: {FormatPrice(details.Price, details.IsPriceFrom)}
                {(details.Location == null ? "" : $"Location: {details.Location}\n")}
                If anything changes before your session, {contactLine}.

                I can't wait to work with you!
                """;

            var html = $"""
                <h2 style="font-family: Georgia, serif; font-weight: normal;">You're booked, {Encode(details.Name)}!</h2>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">Your session is confirmed, and your deposit has been received. Thank you!</p>
                {DetailsTable(details, when)}
                <p style="font-family: Arial, sans-serif; font-size: 14px;">If anything changes before your session, {Encode(contactLine)}.</p>
                <p style="font-family: Arial, sans-serif; font-size: 14px;">I can't wait to work with you!</p>
                """;

            return new OutgoingEmail(details.Email, $"Your {details.Title} session is confirmed: {FormatDate(details.Start, clientTimeZone)}",
                html, text, ReplyTo: contact, From: FromAddress(booking));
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

        /// <summary>A second line under the session's, in a plain-text email: only when there is a reference</summary>
        private static string ReferenceText(Details details) => details.Reference == null ? "" : $"\nReference: {details.Reference}";

        private static string DetailsTable(Details details, string when, string? depositPaid = null) => $"""
            <table cellpadding="6" style="font-family: Arial, sans-serif; font-size: 14px;">
                <tr><td><strong>Session</strong></td><td>{Encode(details.Title)} ({FormatDuration(details.DurationMinutes)})</td></tr>
                {(details.Reference == null ? "" : $"<tr><td><strong>Reference</strong></td><td>{Encode(details.Reference)}</td></tr>")}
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
