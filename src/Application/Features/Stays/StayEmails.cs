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
        public sealed record Details(string SiteName, string PropertyName, DateOnly CheckIn, DateOnly CheckOut, TimeOnly? CheckInTime, TimeOnly? CheckOutTime, int Guests,
            string Reference, long TotalCents, long PaidCents, string GuestName, string? GuestEmail, string? GuestPhone, string? GuestNote)
        {
            public int Nights => CheckOut.DayNumber - CheckIn.DayNumber;

            public static Details From(StayBooking booking, StayProperty? property, string siteName) => new(siteName, booking.PropertyName, booking.CheckIn, booking.CheckOut,
                property?.CheckInTime, property?.CheckOutTime, booking.Guests, booking.Reference, booking.TotalCents, booking.PaidCents, booking.GuestName, booking.GuestEmail,
                booking.GuestPhone, booking.GuestNote);

            // A guest's details stay out of logs
            public override string ToString() => $"{nameof(Details)} {{ Reference = {Reference} }}";
        }

        /// <param name="link">Where the guest can see their booking again, when the site has an address</param>
        public static OutgoingEmail GuestConfirmed(Details stay, string? link, BookingSettings settings)
        {
            var paid = Money(stay.PaidCents);
            var text = $"""
                Hi {stay.GuestName},

                Your stay at {stay.PropertyName} is confirmed.

                {TextRows(stay)}
                Paid: {paid}
                {(link == null ? "" : $"\nSee your booking: {link}\n")}
                If anything changes, or you have a question before you arrive, just reply to this email.

                {stay.SiteName}
                """;

            var html = $"""
                <h2 style="{H}">Your stay is confirmed, {Encode(stay.GuestName)}</h2>
                <p style="{P}">Thank you for booking {Encode(stay.PropertyName)}. Here are the details:</p>
                {Table(stay, ("Paid", paid))}
                {(link == null ? "" : $"<p style=\"{P}\"><a href=\"{Encode(link)}\">See your booking</a></p>")}
                <p style="{P}">If anything changes, or you have a question before you arrive, just reply to this email.</p>
                <p style="{P}">{Encode(stay.SiteName)}</p>
                """;

            return new OutgoingEmail(stay.GuestEmail!, $"Your stay at {stay.PropertyName} is confirmed: {Range(stay)}", html, text,
                ReplyTo: NullIfEmpty(settings.ContactEmailAddress), From: BookingEmails.FromAddress(settings));
        }

        public static OutgoingEmail OwnerBooked(Details stay, string to, BookingSettings settings)
        {
            var paid = Money(stay.PaidCents);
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
