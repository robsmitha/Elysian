using Elysian.Application.Features.Booking;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Settings;

namespace Elysian.Application.Features.Stays
{
    /// <summary>The emails about a stay after it is booked: changed, asked to pay more, given some back, a message, getting in, a review, a clean</summary>
    public static partial class StayEmails
    {
        /// <param name="lines">Each its own paragraph. Encoded here, so an owner's or a guest's words can be among them.</param>
        /// <param name="rows">With the stay's own rows under them, or null for none</param>
        private static OutgoingEmail Build(string to, string subject, string heading, IEnumerable<string?> lines, Details? rows, string? link, string? button, string? sign,
            string? replyTo, BookingSettings settings, string? after = null)
        {
            var said = lines.Where(l => !string.IsNullOrWhiteSpace(l)).Select(l => l!).ToList();
            var text = string.Join("\n\n", new[]
            {
                heading, string.Join("\n\n", said), rows == null ? null : TextRows(rows), link == null ? null : $"{button}: {link}", after, sign,
            }.Where(part => !string.IsNullOrWhiteSpace(part)));
            var html = $"""
                <h2 style="{H}">{Encode(heading)}</h2>
                {string.Join("\n", said.Select(l => $"<p style=\"{P} white-space: pre-wrap;\">{Encode(l)}</p>"))}
                {(rows == null ? "" : Table(rows))}
                {(link == null ? "" : $"<p style=\"{P}\"><a href=\"{Encode(link)}\">{Encode(button)}</a></p>")}
                {(after == null ? "" : $"<p style=\"{P}\">{Encode(after)}</p>")}
                {(sign == null ? "" : $"<p style=\"{P}\">{Encode(sign)}</p>")}
                """;
            return new OutgoingEmail(to, subject, html, text, ReplyTo: NullIfEmpty(replyTo), From: BookingEmails.FromAddress(settings));
        }

        private static OutgoingEmail ToGuest(Details stay, string subject, string heading, IEnumerable<string?> lines, bool rows, string? link, string? button,
            BookingSettings settings, string? after = "If you have a question, just reply to this email.") =>
            Build(stay.GuestEmail!, subject, heading, [$"Hi {stay.GuestName},", .. lines], rows ? stay : null, link, button, stay.SiteName, settings.ContactEmailAddress, settings, after);

        private static OutgoingEmail ToOwner(Details stay, string to, string subject, string heading, IEnumerable<string?> lines, BookingSettings settings) =>
            Build(to, subject, heading, [.. lines, $"Guest: {stay.GuestName}", stay.GuestEmail == null ? null : $"Email: {stay.GuestEmail}"], stay, null, null,
                "You can see it in the admin app, under Reservations.", stay.GuestEmail, settings);

        // ---- Changing a stay

        /// <param name="money">What happens about the price, in a sentence; null when nothing does</param>
        public static OutgoingEmail GuestChanged(Details stay, string? link, string before, string? money, string? note, BookingSettings settings) =>
            ToGuest(stay, $"Your stay at {stay.PropertyName} has changed: {Range(stay)}", "Your stay has changed",
                [$"Before, it was {before}. Here it is now.", money, note == null ? null : $"From your host: {note}"], true, link, "See your booking", settings);

        public static OutgoingEmail OwnerChangePaid(Details stay, string before, long cents, string to, BookingSettings settings) =>
            ToOwner(stay, to, $"A change was paid for: {stay.PropertyName}, {Range(stay)}", "A change was paid for, and the stay is changed",
                [$"Before, it was {before}.", $"{Money(cents)} was paid by card. It is in your Stripe account."], settings);

        /// <param name="after">The stay as it would be</param>
        /// <param name="until">When the nights stop being held, in words</param>
        public static OutgoingEmail GuestChangeToPay(Details stay, string link, string after, long cents, string until, string? note, BookingSettings settings) =>
            ToGuest(stay, $"To change your stay at {stay.PropertyName}: {Money(cents)} to pay", "Pay to change your stay",
                [$"Your stay would become {after}. That is {Money(cents)} more.", note == null ? null : $"From your host: {note}",
                    $"The extra nights are held for you until {until}. Until it is paid, your stay is as it was:"], true, link, "See the change and pay", settings);

        public static OutgoingEmail GuestChangeGone(Details stay, string? link, BookingSettings settings) =>
            ToGuest(stay, $"Your stay at {stay.PropertyName} is as it was", "Your stay is as it was",
                ["The change to your stay wasn't paid for in time, so it wasn't made and nothing was charged. Your stay is as you booked it:"], true, link, "See your booking", settings);

        /// <summary>A change was paid for in the moment its nights were let go: the money goes back</summary>
        public static OutgoingEmail GuestChangeTooLate(Details stay, string? link, long cents, BookingSettings settings) =>
            ToGuest(stay, $"Your payment for {stay.PropertyName} is being returned", "Your payment is being returned",
                [$"Your {Money(cents)} payment arrived after the extra nights had been let go, so the change couldn't be made. The {Money(cents)} is being returned to your card. It usually arrives within 5 to 10 business days.",
                    "Your stay is as you booked it:"], true, link, "See your booking", settings);

        public static OutgoingEmail OwnerChangeTooLate(Details stay, long cents, string to, BookingSettings settings) =>
            ToOwner(stay, to, $"A payment was returned: {stay.PropertyName}, {Range(stay)}", "A change was paid for too late",
                [$"{Money(cents)} arrived after the nights for the change had been let go. It is being returned to the guest, and they have been told. The stay is as it was."], settings);

        /// <param name="wanted">What they asked for, in words</param>
        public static OutgoingEmail OwnerChangeAsked(Details stay, string wanted, string? note, string to, BookingSettings settings) =>
            ToOwner(stay, to, $"A guest asks to change their stay: {stay.PropertyName}, {Range(stay)}", "A guest asks to change their stay",
                [$"They would like {wanted}.", note == null ? null : $"They wrote: {note}", "Nothing is changed or held until you answer. Open the stay to make the change or to say no. This is how it is now:"], settings);

        public static OutgoingEmail GuestChangeDeclined(Details stay, string? link, string? reason, BookingSettings settings) =>
            ToGuest(stay, $"About changing your stay at {stay.PropertyName}", "Your stay can't be changed that way",
                ["Your host can't make the change you asked for.", reason == null ? null : $"From your host: {reason}", "Your stay is as you booked it:"], true, link, "See your booking", settings);

        // ---- Money after booking

        public static OutgoingEmail GuestAskedToPay(Details stay, string link, string label, long cents, BookingSettings settings) =>
            ToGuest(stay, $"{Money(cents)} to pay for your stay at {stay.PropertyName}", "Something to pay for your stay", [$"Your host has added {label}: {Money(cents)}."],
                false, link, "Pay", settings);

        public static OutgoingEmail GuestGivenBack(Details stay, string? link, string label, long cents, BookingSettings settings) =>
            ToGuest(stay, $"{Money(cents)} is being returned to you", "Some of your payment is being returned",
                [$"{Money(cents)} is being returned to the card you paid with. It usually arrives within 5 to 10 business days.", $"From your host: {label}", "Your stay hasn't changed."],
                false, link, "See your booking", settings);

        /// <param name="until">When the dates stop being held, in words</param>
        public static OutgoingEmail GuestOffered(Details stay, string link, long dueNowCents, string until, string? note, BookingSettings settings) =>
            ToGuest(stay, $"Your stay at {stay.PropertyName}: {Range(stay)}", "Your dates are held",
                [$"Your host is holding these dates for you until {until}.", note == null ? null : $"From your host: {note}", $"To book them, pay {Money(dueNowCents)}."], true, link, "See it and pay", settings);

        // ---- Messages

        public static OutgoingEmail GuestMessage(Details stay, string? link, string body, BookingSettings settings) =>
            ToGuest(stay, $"A message about your stay at {stay.PropertyName}", "A message from your host", [body], false, link, "Answer", settings,
                link == null ? "To answer, just reply to this email." : null);

        public static OutgoingEmail OwnerMessage(Details stay, string body, string to, BookingSettings settings) =>
            ToOwner(stay, to, $"A guest wrote: {stay.PropertyName}, {Range(stay)}", "A guest wrote to you",
                [body, "Answer it with the reservation in the admin app, and the whole conversation stays there. Replying to this email goes straight to the guest and isn't kept."], settings);

        // ---- Arriving and leaving

        /// <summary>Two days before. Never holds a code or a password: they are on the page the link opens.</summary>
        public static OutgoingEmail GuestArriving(Details stay, string link, bool hasCodes, BookingSettings settings) =>
            ToGuest(stay, $"Getting in to {stay.PropertyName}", "Almost time for your stay",
                [hasCodes ? "How to get in is ready for you: the way there, the code for the door and the wifi." : "How to find the place and what to know when you get there is ready for you.",
                    "Keep the link to yourself, since anyone with it can see them."], true, link, "See how to get in", settings);

        public static OutgoingEmail GuestReviewAsked(Details stay, string link, BookingSettings settings) =>
            ToGuest(stay, $"How was {stay.PropertyName}?", "How was your stay?",
                [$"Thank you for staying at {stay.PropertyName}. Would you tell others how it was? It takes a minute, and helps the next guest choose."], false, link, "Leave a review", settings);

        public static OutgoingEmail OwnerReviewed(Details stay, int stars, string text, int days, string to, BookingSettings settings) =>
            ToOwner(stay, to, $"A new review of {stay.PropertyName}", $"{Count(stars, "star", "stars")} from a guest",
                [text, $"It goes on your site in {days} days, or sooner if you say so. Under Reviews in the admin app you can answer it, or leave it off."], settings);

        // ---- Cleaning. Nothing in these says who stayed.

        /// <param name="what">"Clean after a stay"</param>
        /// <param name="when">"Friday, January 8, 2027, from 11 AM. Someone arrives that day at 3 PM."</param>
        public static OutgoingEmail CleanerAsked(string to, string name, string propertyName, string what, string when, string? note, string link, string siteName, BookingSettings settings) =>
            Build(to, $"Can you do this? {propertyName}, {when.Split('.')[0]}", "Can you do this?", [$"Hi {name},", $"{what} at {propertyName}.", when, note], null, link, "Say yes or no", siteName,
                settings.ContactEmailAddress, settings, "The link is for this job only. It has the address and the list.");

        public static OutgoingEmail CleanerCalledOff(string to, string name, string propertyName, string when, string siteName, BookingSettings settings) =>
            Build(to, $"Not needed after all: {propertyName}", "Not needed after all", [$"Hi {name},", $"The job at {propertyName} is off: {when}", "There is nothing for you to do."], null, null, null, siteName,
                settings.ContactEmailAddress, settings);

        public static OutgoingEmail CleanerMoved(string to, string name, string propertyName, string when, string link, string siteName, BookingSettings settings) =>
            Build(to, $"A new day: {propertyName}, {when.Split('.')[0]}", "The day has changed", [$"Hi {name},", $"The job at {propertyName} has moved.", when, "Can you still do it?"], null, link, "Say yes or no",
                siteName, settings.ContactEmailAddress, settings);

        /// <param name="what">What happened: "Rosa can't do it", "Rosa reported something"</param>
        public static OutgoingEmail OwnerClean(string to, string propertyName, string what, string when, string? note, BookingSettings settings) =>
            Build(to, $"Cleaning at {propertyName}: {what}", what, [$"{propertyName}, {when}", note == null ? null : $"They wrote: {note}", "You can see it in the admin app, under Cleaning."], null, null, null, null, null, settings);
    }
}
