using System.Globalization;
using System.Net;
using Elysian.Application.Features.Booking;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Settings;

namespace Elysian.Application.Features.Stays
{
    /// <summary>
    /// The emails about a stay. Everything a guest typed (their name, phone, note) and everything an owner typed
    /// (a place's name, a reason) is HTML-encoded, and no guest's words go in a subject line.
    /// </summary>
    public static class StayEmails
    {
        private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("en-US");
        private const string P = "font-family: Arial, sans-serif; font-size: 14px;";
        private const string H = "font-family: Georgia, serif; font-weight: normal;";

        /// <param name="CheckInTime">Null when the property is gone</param>
        /// <param name="BalanceDueOn">The day the rest is due, on a stay paid in two parts</param>
        public sealed record Details(string SiteName, string PropertyName, DateOnly CheckIn, DateOnly CheckOut, TimeOnly? CheckInTime, TimeOnly? CheckOutTime, int Guests,
            string Reference, long TotalCents, long PaidCents, string GuestName, string? GuestEmail, string? GuestPhone, string? GuestNote, DateOnly? BalanceDueOn = null)
        {
            public int Nights => CheckOut.DayNumber - CheckIn.DayNumber;

            /// <summary>What is still to pay</summary>
            public long OwedCents => Math.Max(0, TotalCents - PaidCents);

            public static Details From(StayBooking booking, StayProperty? property, string siteName) => new(siteName, booking.PropertyName, booking.CheckIn, booking.CheckOut,
                property?.CheckInTime, property?.CheckOutTime, booking.Guests, booking.Reference, booking.TotalCents, booking.PaidCents, booking.GuestName, booking.GuestEmail,
                booking.GuestPhone, booking.GuestNote, booking.BalanceDueOn);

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
                {paidLabel}: {paid}
                {(link == null ? "" : $"\nSee your booking: {link}\n")}
                If anything changes, or you have a question before you arrive, just reply to this email.

                {stay.SiteName}
                """;

            var html = $"""
                <h2 style="{H}">Your stay is confirmed, {Encode(stay.GuestName)}</h2>
                <p style="{P}">Thank you for booking {Encode(stay.PropertyName)}. Here are the details:</p>
                {Table(stay, (paidLabel, paid))}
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
                ? $"{Money(stay.PaidCents)} of {Money(stay.TotalCents)}. The guest is emailed a link to pay the other {Money(stay.OwedCents)} by {Date(dueOn)}"
                : Money(stay.PaidCents);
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
                : stay.PaidCents > 0 ? "If you have a question about what you paid, just reply to this email." : "";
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
            var rest = stay.TotalCents - dueNowCents > 0 && stay.BalanceDueOn is { } dueOn
                ? $" The other {Money(stay.TotalCents - dueNowCents)} is due by {Date(dueOn)}, and we will email you a link for it."
                : "";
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
                Paid so far: {Money(stay.PaidCents)}
                Still to pay: {Money(stay.OwedCents)}

                If you have a question, just reply to this email.

                {stay.SiteName}
                """;

            var html = $"""
                <h2 style="{H}">{(overdue ? "Your payment is overdue" : "The rest of your payment is due soon")}</h2>
                <p style="{P}">Hi {Encode(stay.GuestName)}, {Encode(char.ToLowerInvariant(lead[0]) + lead[1..])}</p>
                <p style="{P}"><a href="{Encode(link)}">Pay now</a></p>
                {Table(stay, ("Paid so far", Money(stay.PaidCents)), ("Still to pay", Money(stay.OwedCents)))}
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
                Paid so far: {Money(stay.PaidCents)}

                Guest: {stay.GuestName}
                Email: {stay.GuestEmail}
                """;

            var html = $"""
                <h2 style="{H}">A guest hasn't paid the rest of their stay</h2>
                <p style="{P}"><strong>{Money(stay.OwedCents)}</strong> was due on {Encode(dueOn)} and hasn't been paid. The guest has been emailed the link again.</p>
                <p style="{P}">The stay is still confirmed and the dates are still theirs: nothing is cancelled unless you cancel it. In the admin app,
                under Reservations, you can send the link again, record a payment made another way, or cancel the stay.</p>
                {Table(stay, ("Paid so far", Money(stay.PaidCents)))}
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
                Paid: {Money(stay.PaidCents)}
                {(link == null ? "" : $"\nSee your booking: {link}\n")}
                {stay.SiteName}
                """;

            var html = $"""
                <h2 style="{H}">Thank you, {Encode(stay.GuestName)}</h2>
                <p style="{P}">We have your payment of <strong>{Money(cents)}</strong> for your stay at {Encode(stay.PropertyName)}. {Encode(left)}</p>
                {Table(stay, ("Paid", Money(stay.PaidCents)))}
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
                Paid: {Money(stay.PaidCents)}

                Guest: {stay.GuestName}
                """;

            var html = $"""
                <h2 style="{H}">A guest paid {Money(cents)} towards their stay</h2>
                <p style="{P}">{Encode(left)} It is in your Stripe account.</p>
                {Table(stay, ("Paid", Money(stay.PaidCents)), ("Guest", stay.GuestName))}
                """;

            return new OutgoingEmail(to, $"Payment received: {stay.PropertyName}, {Range(stay)}", html, text,
                ReplyTo: NullIfEmpty(stay.GuestEmail), From: BookingEmails.FromAddress(settings));
        }

        /// <summary>What the guest's confirmation says about money: what was paid, and when the rest is due; or that the host will arrange it</summary>
        private static (string Label, string Value) PaidRow(Details stay) =>
            stay.PaidCents <= 0 ? ("Payment", "Your host will be in touch to arrange it")
            : stay.OwedCents > 0 && stay.BalanceDueOn is { } dueOn ? ("Paid", $"{Money(stay.PaidCents)}. The other {Money(stay.OwedCents)} is due by {Date(dueOn)}, and we will email you a link for it")
            : ("Paid", Money(stay.PaidCents));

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
