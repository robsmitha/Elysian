using System.Globalization;
using System.Net;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Studio;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Settings;

namespace Elysian.Application.Features.Stays
{
    /// <summary>
    /// The emails about a stay. Everything a guest typed (their name, phone, note) and everything an owner typed
    /// (a place's name, a reason) is HTML-encoded, and no guest's words go in a subject line.
    /// </summary>
    public static partial class StayEmails
    {
        private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("en-US");
        private const string P = "font-family: Arial, sans-serif; font-size: 14px;";
        private const string H = "font-family: Georgia, serif; font-weight: normal;";

        /// <param name="CheckInTime">Null when the property is gone</param>
        /// <param name="BalanceDueOn">The day the rest is due, on a stay paid in two parts</param>
        public sealed record Details(string SiteName, string PropertyName, DateOnly CheckIn, DateOnly CheckOut, TimeOnly? CheckInTime, TimeOnly? CheckOutTime, int Guests,
            string Reference, long TotalCents, long PaidCents, string GuestName, string? GuestEmail, string? GuestPhone, string? GuestNote, DateOnly? BalanceDueOn = null,
            long DepositCents = 0, long DepositPaidCents = 0, DateOnly? DepositReturnOn = null, bool PayOnline = true)
        {
            /// <summary>The owner's notes for this property, by email (<see cref="NotedEmails"/>)</summary>
            public IReadOnlyDictionary<string, string> Notes { get; init; } = EmailNotes.None;

            public int Nights => CheckOut.DayNumber - CheckIn.DayNumber;

            /// <summary>What is still to pay: the rest of the stay, and a security deposit not yet taken</summary>
            public long OwedCents => Math.Max(0, TotalCents - PaidCents) + Math.Max(0, DepositCents - DepositPaidCents);

            /// <summary>Everything the guest has paid: towards the stay, and the security deposit held for them</summary>
            public long PaidInAllCents => PaidCents + DepositPaidCents;

            /// <param name="payOnline">False when the site can't take a card right now: a security deposit not yet taken is then the host's to arrange</param>
            public static Details From(StayBooking booking, StayProperty? property, string siteName, bool payOnline = true) => new(siteName, booking.PropertyName, booking.CheckIn, booking.CheckOut,
                property?.CheckInTime, property?.CheckOutTime, booking.Guests, booking.Reference, booking.TotalCents, booking.NetPaidCents(), booking.GuestName, booking.GuestEmail,
                booking.GuestPhone, booking.GuestNote, booking.BalanceDueOn, booking.SecurityDepositCents, booking.DepositPaidCents, booking.DepositReturnOn, payOnline);

            // A guest's details stay out of logs
            public override string ToString() => $"{nameof(Details)} {{ Reference = {Reference} }}";
        }

        /// <param name="link">Where the guest can see their booking again, when the site has an address</param>
        public static OutgoingEmail GuestConfirmed(Details stay, string? link, BookingSettings settings)
        {
            var (paidLabel, paid) = PaidRow(stay);
            var text = $"""
                Hi {stay.GuestName},

                Your stay at {stay.PropertyName} is confirmed.

                {TextRows(stay)}
                {paidLabel}: {paid}{stay.Notes.Text(NotedEmails.StayConfirmed, stay.SiteName)}
                {(link == null ? "" : $"\nSee your booking: {link}\n")}
                If anything changes, or you have a question before you arrive, just reply to this email.

                {stay.SiteName}
                """;

            var html = $"""
                <h2 style="{H}">Your stay is confirmed, {Encode(stay.GuestName)}</h2>
                <p style="{P}">Thank you for booking {Encode(stay.PropertyName)}. Here are the details:</p>
                {Table(stay, (paidLabel, paid))}{stay.Notes.Html(NotedEmails.StayConfirmed, stay.SiteName)}
                {(link == null ? "" : $"<p style=\"{P}\"><a href=\"{Encode(link)}\">See your booking</a></p>")}
                <p style="{P}">If anything changes, or you have a question before you arrive, just reply to this email.</p>
                <p style="{P}">{Encode(stay.SiteName)}</p>
                """;

            return new OutgoingEmail(stay.GuestEmail!, $"Your stay at {stay.PropertyName} is confirmed: {Range(stay)}", html, text,
                ReplyTo: NullIfEmpty(settings.ContactEmailAddress), From: BookingEmails.FromAddress(settings));
        }

        public static OutgoingEmail OwnerBooked(Details stay, string to, BookingSettings settings)
        {
            var paid = stay.OwedCents > 0 && stay.BalanceDueOn is { } dueOn
                ? $"{Money(stay.PaidInAllCents)} of {Money(stay.TotalCents)}. The guest is emailed a link to pay the other {Money(stay.OwedCents)} by {Date(dueOn)}"
                : Money(stay.PaidInAllCents);
            var phone = string.IsNullOrWhiteSpace(stay.GuestPhone) ? "Not given" : stay.GuestPhone;
            var note = string.IsNullOrWhiteSpace(stay.GuestNote) ? "No note." : stay.GuestNote;
            var text = $"""
                New stay booked and paid

                {TextRows(stay)}
                Paid by card: {paid}. It is in your Stripe account.

                Guest: {stay.GuestName}
                Email: {stay.GuestEmail}
                Phone: {phone}

                {note}

                You can see it in the admin app, under Reservations.
                """;

            var html = $"""
                <h2 style="{H}">New stay booked and paid</h2>
                {Table(stay, ("Paid by card", $"{paid}. It is in your Stripe account."))}
                <table cellpadding="6" style="{P}">
                    <tr><td><strong>Guest</strong></td><td>{Encode(stay.GuestName)}</td></tr>
                    <tr><td><strong>Email</strong></td><td>{Encode(stay.GuestEmail)}</td></tr>
                    <tr><td><strong>Phone</strong></td><td>{Encode(phone)}</td></tr>
                </table>
                <p style="{P} white-space: pre-wrap;">{Encode(note)}</p>
                <p style="{P}">You can see it in the admin app, under Reservations.</p>
                """;

            return new OutgoingEmail(to, $"New stay booked: {stay.PropertyName}, {Range(stay)}", html, text,
                ReplyTo: NullIfEmpty(stay.GuestEmail), From: BookingEmails.FromAddress(settings));
        }

        /// <param name="refundedCents">What is being returned to the guest's card with this cancellation; 0 for none</param>
        /// <param name="reason">The owner's own words, when they gave any</param>
        public static OutgoingEmail GuestCancelled(Details stay, long refundedCents, string? reason, BookingSettings settings)
        {
            var money = refundedCents > 0
                ? $"{Money(refundedCents)} is being returned to the card you paid with. It usually arrives within 5 to 10 business days."
                : stay.PaidInAllCents > 0 ? "If you have a question about what you paid, just reply to this email." : "";
            var text = $"""
                Hi {stay.GuestName},

                Your stay at {stay.PropertyName} has been cancelled.

                {TextRows(stay)}
                {(reason == null ? "" : $"\n{reason}\n")}{(money.Length == 0 ? "" : $"\n{money}\n")}
                {stay.SiteName}
                """;

            var html = $"""
                <h2 style="{H}">Your stay has been cancelled</h2>
                <p style="{P}">Hi {Encode(stay.GuestName)}, your stay at {Encode(stay.PropertyName)} has been cancelled.</p>
                {Table(stay)}
                {(reason == null ? "" : $"<p style=\"{P}\">{Encode(reason)}</p>")}
                {(money.Length == 0 ? "" : $"<p style=\"{P}\">{Encode(money)}</p>")}
                <p style="{P}">{Encode(stay.SiteName)}</p>
                """;

            return new OutgoingEmail(stay.GuestEmail!, $"Your stay at {stay.PropertyName} has been cancelled", html, text,
                ReplyTo: NullIfEmpty(settings.ContactEmailAddress), From: BookingEmails.FromAddress(settings));
        }

        /// <summary>A guest who called their own stay off: what comes back, by the terms they booked under</summary>
        public static OutgoingEmail GuestCancelledThemselves(Details stay, long refundedCents, BookingSettings settings)
        {
            var money = refundedCents > 0
                ? $"{Money(refundedCents)} is being returned to the card you paid with. It usually arrives within 5 to 10 business days."
                : stay.PaidInAllCents > 0 ? "By the cancellation terms you booked under, nothing is returned. If you have a question about that, just reply to this email."
                : "You had not been charged anything.";
            var text = $"""
                Hi {stay.GuestName},

                You have cancelled your stay at {stay.PropertyName}.

                {TextRows(stay)}

                {money}

                {stay.SiteName}
                """;

            var html = $"""
                <h2 style="{H}">Your stay is cancelled</h2>
                <p style="{P}">Hi {Encode(stay.GuestName)}, you have cancelled your stay at {Encode(stay.PropertyName)}.</p>
                {Table(stay)}
                <p style="{P}">{Encode(money)}</p>
                <p style="{P}">{Encode(stay.SiteName)}</p>
                """;

            return new OutgoingEmail(stay.GuestEmail!, $"You have cancelled your stay at {stay.PropertyName}", html, text,
                ReplyTo: NullIfEmpty(settings.ContactEmailAddress), From: BookingEmails.FromAddress(settings));
        }

        public static OutgoingEmail OwnerGuestCancelled(Details stay, long refundedCents, string to, BookingSettings settings)
        {
            var money = refundedCents > 0
                ? $"By the cancellation terms they booked under, {Money(refundedCents)} was returned to their card from your Stripe account."
                : "By the cancellation terms they booked under, nothing was returned.";
            var text = $"""
                A guest cancelled their stay

                The dates are open again. {money}

                {TextRows(stay)}

                Guest: {stay.GuestName}
                Email: {stay.GuestEmail}
                """;

            var html = $"""
                <h2 style="{H}">A guest cancelled their stay</h2>
                <p style="{P}">The dates are open again. {Encode(money)}</p>
                {Table(stay)}
                <table cellpadding="6" style="{P}">
                    <tr><td><strong>Guest</strong></td><td>{Encode(stay.GuestName)}</td></tr>
                    <tr><td><strong>Email</strong></td><td>{Encode(stay.GuestEmail)}</td></tr>
                </table>
                """;

            return new OutgoingEmail(to, $"A guest cancelled: {stay.PropertyName}, {Range(stay)}", html, text,
                ReplyTo: NullIfEmpty(stay.GuestEmail), From: BookingEmails.FromAddress(settings));
        }

        // ---- The security deposit after the stay

        /// <param name="returnedCents">What is going back to the guest's card; 0 when all of it was kept</param>
        /// <param name="note">The owner's own words about what was kept</param>
        public static OutgoingEmail GuestDepositReturned(Details stay, string? link, long returnedCents, long keptCents, string? note, BookingSettings settings)
        {
            var lead = returnedCents > 0 && keptCents > 0
                ? $"{Money(returnedCents)} of your {Money(stay.DepositPaidCents)} security deposit for {stay.PropertyName} is being returned to the card you paid with, and {Money(keptCents)} has been kept."
                : returnedCents > 0 ? $"Your {Money(returnedCents)} security deposit for {stay.PropertyName} is being returned to the card you paid with."
                : $"Your {Money(stay.DepositPaidCents)} security deposit for {stay.PropertyName} has been kept.";
            var when = returnedCents > 0 ? " It usually arrives within 5 to 10 business days." : "";
            var text = $"""
                Hi {stay.GuestName},

                {lead}{when}
                {(keptCents > 0 && note != null ? $"\nFrom your host: {note}\n" : "")}
                {TextRows(stay)}
                {(link == null ? "" : $"\nSee your booking: {link}\n")}
                If you have a question about this, just reply to this email.

                {stay.SiteName}
                """;

            var html = $"""
                <h2 style="{H}">About your security deposit</h2>
                <p style="{P}">Hi {Encode(stay.GuestName)}, {Encode(char.ToLowerInvariant(lead[0]) + lead[1..])}{when}</p>
                {(keptCents > 0 && note != null ? $"<p style=\"{P}\"><strong>From your host:</strong> {Encode(note)}</p>" : "")}
                {Table(stay)}
                {(link == null ? "" : $"<p style=\"{P}\"><a href=\"{Encode(link)}\">See your booking</a></p>")}
                <p style="{P}">If you have a question about this, just reply to this email.</p>
                <p style="{P}">{Encode(stay.SiteName)}</p>
                """;

            return new OutgoingEmail(stay.GuestEmail!, $"Your security deposit for {stay.PropertyName}", html, text,
                ReplyTo: NullIfEmpty(settings.ContactEmailAddress), From: BookingEmails.FromAddress(settings));
        }

        /// <summary>The security deposit wasn't given back by itself, and the owner has to see to it</summary>
        /// <param name="cents">What was to go back</param>
        /// <param name="alreadyCents">
        /// Money Stripe shows as already returned to this guest that wasn't sent from here, which is why nothing
        /// was sent; 0 when Stripe simply wouldn't take the refund for a day
        /// </param>
        public static OutgoingEmail OwnerDepositNotReturned(Details stay, long cents, long alreadyCents, string to, BookingSettings settings)
        {
            var why = alreadyCents > 0
                ? $"{Money(alreadyCents)} has already been returned to this guest in your Stripe account, and we can't tell whether that was their security deposit. So that nobody is paid twice, we have not returned the {Money(cents)} deposit."
                : $"We tried for a day to return {Money(cents)} to this guest's card and Stripe wouldn't take it. The usual reason is that your Stripe balance didn't cover it. It has not been returned, and we have stopped trying.";
            var todo = alreadyCents > 0
                ? "Open this stay in the admin app, under Reservations, and choose Return deposit. What was already returned counts towards it, so the guest is only sent what is still missing."
                : "Once your Stripe balance covers it, open this stay in the admin app, under Reservations, and choose Return deposit.";
            var text = $"""
                A security deposit needs you

                {why}

                {todo} The guest has not been told anything.

                {TextRows(stay)}

                Guest: {stay.GuestName}
                Email: {stay.GuestEmail}
                """;

            var html = $"""
                <h2 style="{H}">A security deposit needs you</h2>
                <p style="{P}">{Encode(why)}</p>
                <p style="{P}"><strong>{Encode(todo)}</strong> The guest has not been told anything.</p>
                {Table(stay)}
                <table cellpadding="6" style="{P}">
                    <tr><td><strong>Guest</strong></td><td>{Encode(stay.GuestName)}</td></tr>
                    <tr><td><strong>Email</strong></td><td>{Encode(stay.GuestEmail)}</td></tr>
                </table>
                """;

            return new OutgoingEmail(to, $"Needs you: a security deposit to return for {stay.PropertyName}, {Range(stay)}", html, text,
                ReplyTo: NullIfEmpty(stay.GuestEmail), From: BookingEmails.FromAddress(settings));
        }

        /// <summary>
        /// Should never be sent: a page is closed at Stripe before its dates are let go. If money arrives for
        /// a stay that no longer has its dates all the same, the owner has to know at once.
        /// </summary>
        public static OutgoingEmail OwnerPaidWithoutDates(Details stay, long cents, string to, BookingSettings settings)
        {
            var text = $"""
                A guest paid for dates that are no longer held for them

                {Money(cents)} was paid by card for booking {stay.Reference}, after its dates had been let go.
                The dates are not theirs. Please look at your calendar, then either add the stay yourself
                or refund the payment in your Stripe dashboard, and let the guest know.

                {TextRows(stay)}
                Guest: {stay.GuestName}
                Email: {stay.GuestEmail}
                """;

            var html = $"""
                <h2 style="{H}">A guest paid for dates that are no longer held for them</h2>
                <p style="{P}"><strong>{Money(cents)}</strong> was paid by card for booking {Encode(stay.Reference)}, after its dates had been let go.
                The dates are not theirs. Please look at your calendar, then either add the stay yourself or refund the payment
                in your Stripe dashboard, and let the guest know.</p>
                {Table(stay)}
                <table cellpadding="6" style="{P}">
                    <tr><td><strong>Guest</strong></td><td>{Encode(stay.GuestName)}</td></tr>
                    <tr><td><strong>Email</strong></td><td>{Encode(stay.GuestEmail)}</td></tr>
                </table>
                """;

            return new OutgoingEmail(to, $"Needs your attention: a payment for booking {stay.Reference}", html, text, From: BookingEmails.FromAddress(settings));
        }

        // ---- A request the owner answers

        public static OutgoingEmail GuestRequested(Details stay, string? link, BookingSettings settings)
        {
            var text = $"""
                Hi {stay.GuestName},

                Thank you for your request to stay at {stay.PropertyName}. The dates are being kept for you while
                your host looks at it, and you will hear back within {StaySettings.AnswerHours} hours.

                You have not been charged anything.

                {TextRows(stay)}
                {(link == null ? "" : $"\nSee your request: {link}\n")}
                {stay.SiteName}
                """;

            var html = $"""
                <h2 style="{H}">We have your request, {Encode(stay.GuestName)}</h2>
                <p style="{P}">Thank you for your request to stay at {Encode(stay.PropertyName)}. The dates are being kept for you while your host
                looks at it, and you will hear back within {StaySettings.AnswerHours} hours.</p>
                <p style="{P}"><strong>You have not been charged anything.</strong></p>
                {Table(stay)}
                {(link == null ? "" : $"<p style=\"{P}\"><a href=\"{Encode(link)}\">See your request</a></p>")}
                <p style="{P}">{Encode(stay.SiteName)}</p>
                """;

            return new OutgoingEmail(stay.GuestEmail!, $"We have your request to stay at {stay.PropertyName}: {Range(stay)}", html, text,
                ReplyTo: NullIfEmpty(settings.ContactEmailAddress), From: BookingEmails.FromAddress(settings));
        }

        public static OutgoingEmail OwnerRequested(Details stay, string to, BookingSettings settings)
        {
            var phone = string.IsNullOrWhiteSpace(stay.GuestPhone) ? "Not given" : stay.GuestPhone;
            var note = string.IsNullOrWhiteSpace(stay.GuestNote) ? "No note." : stay.GuestNote;
            var text = $"""
                A guest has asked to book. It needs your answer within {StaySettings.AnswerHours} hours.

                {TextRows(stay)}

                Guest: {stay.GuestName}
                Email: {stay.GuestEmail}
                Phone: {phone}

                {note}

                Approve or decline it in the admin app, under Reservations. The dates are kept for this guest
                until you answer. If you haven't answered in {StaySettings.AnswerHours} hours, the request is declined for you
                and the dates open again.
                """;

            var html = $"""
                <h2 style="{H}">A guest has asked to book</h2>
                <p style="{P}"><strong>It needs your answer within {StaySettings.AnswerHours} hours.</strong></p>
                {Table(stay)}
                <table cellpadding="6" style="{P}">
                    <tr><td><strong>Guest</strong></td><td>{Encode(stay.GuestName)}</td></tr>
                    <tr><td><strong>Email</strong></td><td>{Encode(stay.GuestEmail)}</td></tr>
                    <tr><td><strong>Phone</strong></td><td>{Encode(phone)}</td></tr>
                </table>
                <p style="{P} white-space: pre-wrap;">{Encode(note)}</p>
                <p style="{P}">Approve or decline it in the admin app, under Reservations. The dates are kept for this guest until you answer.
                If you haven't answered in {StaySettings.AnswerHours} hours, the request is declined for you and the dates open again.</p>
                """;

            return new OutgoingEmail(to, $"Needs your answer: a request to book {stay.PropertyName}, {Range(stay)}", html, text,
                ReplyTo: NullIfEmpty(stay.GuestEmail), From: BookingEmails.FromAddress(settings));
        }

        /// <param name="dueNowCents">What the guest pays to confirm</param>
        public static OutgoingEmail GuestApproved(Details stay, string link, long dueNowCents, BookingSettings settings)
        {
            var later = stay.TotalCents + stay.DepositCents - dueNowCents;
            var rest = later > 0 && stay.BalanceDueOn is { } dueOn ? $" The other {Money(later)} is due by {Date(dueOn)}, and we will email you a link for it." : "";
            var text = $"""
                Hi {stay.GuestName},

                Good news: your request to stay at {stay.PropertyName} has been approved.

                To confirm it, pay {Money(dueNowCents)} within {StaySettings.PayHours} hours.{rest}
                After {StaySettings.PayHours} hours the dates are offered to other guests again.

                Pay now: {link}

                {TextRows(stay)}

                {stay.SiteName}
                """;

            var html = $"""
                <h2 style="{H}">Your request has been approved, {Encode(stay.GuestName)}</h2>
                <p style="{P}">To confirm your stay at {Encode(stay.PropertyName)}, pay <strong>{Money(dueNowCents)}</strong> within {StaySettings.PayHours} hours.{Encode(rest)}
                After {StaySettings.PayHours} hours the dates are offered to other guests again.</p>
                <p style="{P}"><a href="{Encode(link)}">Pay now</a></p>
                {Table(stay)}
                <p style="{P}">{Encode(stay.SiteName)}</p>
                """;

            return new OutgoingEmail(stay.GuestEmail!, $"Approved: pay to confirm your stay at {stay.PropertyName}", html, text,
                ReplyTo: NullIfEmpty(settings.ContactEmailAddress), From: BookingEmails.FromAddress(settings));
        }

        /// <param name="reason">The owner's own words, when they gave any. Null when nobody answered in time.</param>
        public static OutgoingEmail GuestDeclined(Details stay, string? reason, BookingSettings settings)
        {
            var text = $"""
                Hi {stay.GuestName},

                We're sorry: your request to stay at {stay.PropertyName} couldn't be accepted for these dates.
                You have not been charged anything.

                {TextRows(stay)}
                {(reason == null ? "" : $"\n{reason}\n")}
                {stay.SiteName}
                """;

            var html = $"""
                <h2 style="{H}">We couldn't accept your request</h2>
                <p style="{P}">Hi {Encode(stay.GuestName)}, we're sorry: your request to stay at {Encode(stay.PropertyName)} couldn't be accepted for these dates.
                <strong>You have not been charged anything.</strong></p>
                {Table(stay)}
                {(reason == null ? "" : $"<p style=\"{P}\">{Encode(reason)}</p>")}
                <p style="{P}">{Encode(stay.SiteName)}</p>
                """;

            return new OutgoingEmail(stay.GuestEmail!, $"About your request to stay at {stay.PropertyName}", html, text,
                ReplyTo: NullIfEmpty(settings.ContactEmailAddress), From: BookingEmails.FromAddress(settings));
        }

        /// <summary>An approved guest who never paid: the dates were let go</summary>
        public static OutgoingEmail GuestPaymentRanOut(Details stay, string? site, BookingSettings settings)
        {
            var again = site == null ? "" : $" If you would still like to come, you can ask again at {site}.";
            var text = $"""
                Hi {stay.GuestName},

                The time to pay for your stay at {stay.PropertyName} has run out, so the dates have been released.
                You have not been charged anything.{again}

                {TextRows(stay)}

                {stay.SiteName}
                """;

            var html = $"""
                <h2 style="{H}">The time to pay has run out</h2>
                <p style="{P}">Hi {Encode(stay.GuestName)}, the time to pay for your stay at {Encode(stay.PropertyName)} has run out, so the dates have been released.
                <strong>You have not been charged anything.</strong>{Encode(again)}</p>
                {Table(stay)}
                <p style="{P}">{Encode(stay.SiteName)}</p>
                """;

            return new OutgoingEmail(stay.GuestEmail!, $"Your dates at {stay.PropertyName} have been released", html, text,
                ReplyTo: NullIfEmpty(settings.ContactEmailAddress), From: BookingEmails.FromAddress(settings));
        }

        /// <summary>For the owner: something ended without them doing it. <paramref name="what"/> is a whole sentence of ours, never a guest's words.</summary>
        public static OutgoingEmail OwnerEnded(Details stay, string heading, string what, string to, BookingSettings settings)
        {
            var text = $"""
                {heading}

                {what}

                {TextRows(stay)}

                Guest: {stay.GuestName}
                Email: {stay.GuestEmail}
                """;

            var html = $"""
                <h2 style="{H}">{Encode(heading)}</h2>
                <p style="{P}">{Encode(what)}</p>
                {Table(stay)}
                <table cellpadding="6" style="{P}">
                    <tr><td><strong>Guest</strong></td><td>{Encode(stay.GuestName)}</td></tr>
                    <tr><td><strong>Email</strong></td><td>{Encode(stay.GuestEmail)}</td></tr>
                </table>
                """;

            return new OutgoingEmail(to, $"{heading}: {stay.PropertyName}, {Range(stay)}", html, text,
                ReplyTo: NullIfEmpty(stay.GuestEmail), From: BookingEmails.FromAddress(settings));
        }

        public const string RequestRanOutHeading = "A request ran out without an answer";
        public const string RequestRanOut = "Nobody answered this request in time, so it was declined and the guest was told. The dates are open again.";
        public const string PaymentRanOutHeading = "An approved guest didn't pay";
        public const string PaymentRanOut = "You approved this request, and the guest didn't pay in time. The dates are open again and the guest was told.";
        public const string WithdrawnHeading = "A guest withdrew their request";
        public const string Withdrawn = "The guest decided not to go ahead. The dates are open again. Nothing was charged.";

        // ---- The rest of a stay paid in two parts

        /// <param name="overdue">The day it was due has passed</param>
        public static OutgoingEmail GuestBalanceDue(Details stay, string link, bool overdue, BookingSettings settings)
        {
            var dueOn = stay.BalanceDueOn is { } day ? Date(day) : "now";
            var lead = overdue
                ? $"The rest of the payment for your stay at {stay.PropertyName}, {Money(stay.OwedCents)}, was due on {dueOn} and hasn't been paid yet. Please pay it now to keep your stay."
                : $"The rest of the payment for your stay at {stay.PropertyName}, {Money(stay.OwedCents)}, is due by {dueOn}.";
            var text = $"""
                Hi {stay.GuestName},

                {lead}

                Pay now: {link}

                {TextRows(stay)}
                Paid so far: {Money(stay.PaidInAllCents)}
                Still to pay: {Money(stay.OwedCents)}

                If you have a question, just reply to this email.

                {stay.SiteName}
                """;

            var html = $"""
                <h2 style="{H}">{(overdue ? "Your payment is overdue" : "The rest of your payment is due soon")}</h2>
                <p style="{P}">Hi {Encode(stay.GuestName)}, {Encode(char.ToLowerInvariant(lead[0]) + lead[1..])}</p>
                <p style="{P}"><a href="{Encode(link)}">Pay now</a></p>
                {Table(stay, ("Paid so far", Money(stay.PaidInAllCents)), ("Still to pay", Money(stay.OwedCents)))}
                <p style="{P}">If you have a question, just reply to this email.</p>
                <p style="{P}">{Encode(stay.SiteName)}</p>
                """;

            return new OutgoingEmail(stay.GuestEmail!, overdue ? $"Overdue: the rest of your payment for {stay.PropertyName}" : $"The rest of your payment for {stay.PropertyName} is due by {dueOn}",
                html, text, ReplyTo: NullIfEmpty(settings.ContactEmailAddress), From: BookingEmails.FromAddress(settings));
        }

        public static OutgoingEmail OwnerBalanceOverdue(Details stay, string to, BookingSettings settings)
        {
            var dueOn = stay.BalanceDueOn is { } day ? Date(day) : "its day";
            var text = $"""
                A guest hasn't paid the rest of their stay

                {Money(stay.OwedCents)} was due on {dueOn} and hasn't been paid. The guest has been emailed the link again.

                The stay is still confirmed and the dates are still theirs: nothing is cancelled unless you cancel it.
                In the admin app, under Reservations, you can send the link again, record a payment made another way,
                or cancel the stay.

                {TextRows(stay)}
                Paid so far: {Money(stay.PaidInAllCents)}

                Guest: {stay.GuestName}
                Email: {stay.GuestEmail}
                """;

            var html = $"""
                <h2 style="{H}">A guest hasn't paid the rest of their stay</h2>
                <p style="{P}"><strong>{Money(stay.OwedCents)}</strong> was due on {Encode(dueOn)} and hasn't been paid. The guest has been emailed the link again.</p>
                <p style="{P}">The stay is still confirmed and the dates are still theirs: nothing is cancelled unless you cancel it. In the admin app,
                under Reservations, you can send the link again, record a payment made another way, or cancel the stay.</p>
                {Table(stay, ("Paid so far", Money(stay.PaidInAllCents)))}
                <table cellpadding="6" style="{P}">
                    <tr><td><strong>Guest</strong></td><td>{Encode(stay.GuestName)}</td></tr>
                    <tr><td><strong>Email</strong></td><td>{Encode(stay.GuestEmail)}</td></tr>
                </table>
                """;

            return new OutgoingEmail(to, $"Unpaid: the rest of the stay at {stay.PropertyName}, {Range(stay)}", html, text,
                ReplyTo: NullIfEmpty(stay.GuestEmail), From: BookingEmails.FromAddress(settings));
        }

        /// <param name="cents">What was just paid</param>
        public static OutgoingEmail GuestBalancePaid(Details stay, string? link, long cents, BookingSettings settings)
        {
            var left = stay.OwedCents > 0 ? $"Still to pay: {Money(stay.OwedCents)}" : "Your stay is paid in full.";
            var text = $"""
                Hi {stay.GuestName},

                Thank you: we have your payment of {Money(cents)} for your stay at {stay.PropertyName}. {left}

                {TextRows(stay)}
                Paid: {Money(stay.PaidInAllCents)}
                {(link == null ? "" : $"\nSee your booking: {link}\n")}
                {stay.SiteName}
                """;

            var html = $"""
                <h2 style="{H}">Thank you, {Encode(stay.GuestName)}</h2>
                <p style="{P}">We have your payment of <strong>{Money(cents)}</strong> for your stay at {Encode(stay.PropertyName)}. {Encode(left)}</p>
                {Table(stay, ("Paid", Money(stay.PaidInAllCents)))}
                {(link == null ? "" : $"<p style=\"{P}\"><a href=\"{Encode(link)}\">See your booking</a></p>")}
                <p style="{P}">{Encode(stay.SiteName)}</p>
                """;

            return new OutgoingEmail(stay.GuestEmail!, $"Payment received for your stay at {stay.PropertyName}", html, text,
                ReplyTo: NullIfEmpty(settings.ContactEmailAddress), From: BookingEmails.FromAddress(settings));
        }

        public static OutgoingEmail OwnerBalancePaid(Details stay, long cents, string to, BookingSettings settings)
        {
            var left = stay.OwedCents > 0 ? $"{Money(stay.OwedCents)} is still to pay." : "The stay is now paid in full.";
            var text = $"""
                A guest paid {Money(cents)} towards their stay

                {left} It is in your Stripe account.

                {TextRows(stay)}
                Paid: {Money(stay.PaidInAllCents)}

                Guest: {stay.GuestName}
                """;

            var html = $"""
                <h2 style="{H}">A guest paid {Money(cents)} towards their stay</h2>
                <p style="{P}">{Encode(left)} It is in your Stripe account.</p>
                {Table(stay, ("Paid", Money(stay.PaidInAllCents)), ("Guest", stay.GuestName))}
                """;

            return new OutgoingEmail(to, $"Payment received: {stay.PropertyName}, {Range(stay)}", html, text,
                ReplyTo: NullIfEmpty(stay.GuestEmail), From: BookingEmails.FromAddress(settings));
        }

        /// <summary>What the guest's confirmation says about money: what was paid, and when the rest is due; or that the host will arrange it</summary>
        private static (string Label, string Value) PaidRow(Details stay) =>
            stay.PaidInAllCents <= 0 ? ("Payment", "Your host will be in touch to arrange it")
            : stay.OwedCents > 0 && stay.BalanceDueOn is { } dueOn ? ("Paid", $"{Money(stay.PaidInAllCents)}. The other {Money(stay.OwedCents)} is due by {Date(dueOn)}, and we will email you a link for it")
            : ("Paid", Money(stay.PaidInAllCents));

        // ---- Other calendars

        /// <summary>A stay booked here that another site's reservation crosses</summary>
        public sealed record Crossed(string Reference, string GuestName, DateOnly CheckIn, DateOnly CheckOut, string Status)
        {
            public override string ToString() => $"{nameof(Crossed)} {{ Reference = {Reference} }}";
        }

        /// <summary>The same nights were sold here and on another site. Only the owner can decide which guest to move.</summary>
        /// <param name="feedName">The owner's own name for the other calendar</param>
        public static OutgoingEmail OwnerDoubleBooked(string propertyName, string feedName, DateOnly start, DateOnly end, IReadOnlyList<Crossed> stays, string to, BookingSettings settings)
        {
            var theirs = $"{Range(start, end)}";
            string Line(Crossed stay) => $"{stay.GuestName}, {Range(stay.CheckIn, stay.CheckOut)}, booking {stay.Reference}{(stay.Status == StayBookingStatuses.Confirmed ? "" : " (not confirmed yet)")}";
            var text = $"""
                {propertyName} is booked twice

                Your {feedName} calendar has a reservation for {theirs}. Some of those nights are already taken by a stay booked on your own site:

                {string.Join("\n", stays.Select(Line))}

                Nothing has been cancelled, and nobody has been told. One of the two has to move: cancel the stay here from Reservations in the admin app (you choose what to refund), or cancel the reservation on {feedName}.

                The nights that were still free have been closed here so nobody else can book them.
                """;

            var html = $"""
                <h2 style="{H}">{Encode(propertyName)} is booked twice</h2>
                <p style="{P}">Your <strong>{Encode(feedName)}</strong> calendar has a reservation for <strong>{Encode(theirs)}</strong>. Some of those nights are already taken by a stay booked on your own site:</p>
                <ul style="{P}">{string.Concat(stays.Select(s => $"<li>{Encode(Line(s))}</li>"))}</ul>
                <p style="{P}">Nothing has been cancelled, and nobody has been told. One of the two has to move: cancel the stay here from Reservations in the admin app (you choose what to refund), or cancel the reservation on {Encode(feedName)}.</p>
                <p style="{P}">The nights that were still free have been closed here so nobody else can book them.</p>
                """;

            return new OutgoingEmail(to, $"Needs you: {propertyName} is booked twice, {theirs}", html, text, From: BookingEmails.FromAddress(settings));
        }

        /// <summary>Another site's calendar hasn't been readable for a day: reservations made there are not closing nights here</summary>
        /// <param name="error">Why, in our own words</param>
        public static OutgoingEmail OwnerFeedFailing(string propertyName, string feedName, string error, string to, BookingSettings settings)
        {
            var text = $"""
                We can't read your {feedName} calendar

                For a day now we haven't been able to read the {feedName} calendar for {propertyName}. {error}

                Until it can be read again, a reservation made on {feedName} does not close those nights on your own site, and a guest could book them here too. Dates that were already closed stay closed.

                To fix it, copy the calendar address from {feedName} again and add it to {propertyName} in the admin app, under its calendars, then remove the old one. We keep trying the old one meanwhile.
                """;

            var html = $"""
                <h2 style="{H}">We can't read your {Encode(feedName)} calendar</h2>
                <p style="{P}">For a day now we haven't been able to read the {Encode(feedName)} calendar for {Encode(propertyName)}. {Encode(error)}</p>
                <p style="{P}"><strong>Until it can be read again, a reservation made on {Encode(feedName)} does not close those nights on your own site</strong>, and a guest could book them here too. Dates that were already closed stay closed.</p>
                <p style="{P}">To fix it, copy the calendar address from {Encode(feedName)} again and add it to {Encode(propertyName)} in the admin app, under its calendars, then remove the old one. We keep trying the old one meanwhile.</p>
                """;

            return new OutgoingEmail(to, $"Needs you: we can't read the {feedName} calendar for {propertyName}", html, text, From: BookingEmails.FromAddress(settings));
        }

        // ---- Formatting

        public static string Money(long cents) => (cents / 100m).ToString("C2", Culture);

        public static string Date(DateOnly date) => date.ToString("dddd, MMMM d, yyyy", Culture);

        /// <summary>"Jan 4 to Jan 8, 2027"</summary>
        public static string Range(DateOnly checkIn, DateOnly checkOut) =>
            $"{checkIn.ToString(checkIn.Year == checkOut.Year ? "MMM d" : "MMM d, yyyy", Culture)} to {checkOut.ToString("MMM d, yyyy", Culture)}";

        private static string Range(Details stay) => Range(stay.CheckIn, stay.CheckOut);

        /// <summary>"3:00 PM"</summary>
        public static string? Time(TimeOnly? time) => time?.ToString("h:mm tt", Culture);

        public static string Count(int count, string one, string many) => count == 1 ? $"1 {one}" : $"{count} {many}";

        private static IEnumerable<(string Label, string Value)> Rows(Details stay)
        {
            yield return ("Place", stay.PropertyName);
            yield return ("Check-in", Time(stay.CheckInTime) is { } from ? $"{Date(stay.CheckIn)}, from {from}" : Date(stay.CheckIn));
            yield return ("Check-out", Time(stay.CheckOutTime) is { } by ? $"{Date(stay.CheckOut)}, by {by}" : Date(stay.CheckOut));
            yield return ("Length", $"{Count(stay.Nights, "night", "nights")}, {Count(stay.Guests, "guest", "guests")}");
            yield return ("Total", Money(stay.TotalCents));
            if (stay.DepositCents > 0)
            {
                yield return ("Security deposit", stay.DepositPaidCents > 0
                    ? $"{Money(stay.DepositCents)}, paid and held on top of the total.{(stay.DepositReturnOn is { } back ? $" It is returned by {Date(back)}." : "")}"
                    // Read by the guest and by the owner alike, so it names the host rather than "you"
                    : stay.PayOnline
                        ? $"{Money(stay.DepositCents)}, on top of the total. It is taken with the last payment and returned after the stay."
                        : $"{Money(stay.DepositCents)}, on top of the total. It is arranged with the host, not taken on the site.");
            }
            yield return ("Booking", stay.Reference);
        }

        private static string TextRows(Details stay) => string.Join("\n", Rows(stay).Select(r => $"{r.Label}: {r.Value}"));

        private static string Table(Details stay, params (string Label, string Value)[] more) =>
            $"<table cellpadding=\"6\" style=\"{P}\">"
            + string.Concat(Rows(stay).Concat(more).Select(r => $"<tr><td><strong>{Encode(r.Label)}</strong></td><td>{Encode(r.Value)}</td></tr>"))
            + "</table>";

        private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

        private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
