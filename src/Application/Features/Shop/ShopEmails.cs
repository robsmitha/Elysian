using System.Globalization;
using System.Net;
using System.Text.Json;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Studio;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Settings;

namespace Elysian.Application.Features.Shop
{
    /// <summary>Where a customer's order sends them on the site, and where a parcel can be followed</summary>
    public static class ShopLinks
    {
        /// <summary>Where a customer sees their order, comes back to after paying, and is led by the link in their email</summary>
        public const string OrderPath = "/order";

        /// <summary>The public site's list of everything for sale</summary>
        public const string ShopPath = "/shop";

        /// <summary>The cart, which a site has while it takes orders some way: where a test link leads, and where its key is kept from</summary>
        public const string CartPath = "/cart";

        public const string NoCart = "Switch on a way of ordering first (pickup, delivery, shipping or bookings), so there is a cart for a test link to lead to.";

        public const string PaidParameter = "paid";
        public const string CancelledParameter = "cancelled";

        /// <summary>The key goes after the #, which a browser sends to no server: it is in no log</summary>
        public static string Order(string site, string token) => $"{site}{OrderPath}#o={token}";

        public static readonly IReadOnlyDictionary<string, string> CarrierNames = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["usps"] = "USPS", ["ups"] = "UPS", ["fedex"] = "FedEx", ["dhl"] = "DHL",
        };

        /// <summary>The carrier's own page for a parcel; null for a carrier that isn't one of ours or a number that isn't one</summary>
        public static string? Tracking(string? carrier, string? number)
        {
            if (string.IsNullOrWhiteSpace(number))
            {
                return null;
            }
            var n = Uri.EscapeDataString(number.Trim());
            return carrier switch
            {
                "usps" => $"https://tools.usps.com/go/TrackConfirmAction?tLabels={n}",
                "ups" => $"https://www.ups.com/track?tracknum={n}",
                "fedex" => $"https://www.fedex.com/fedextrack/?trknbr={n}",
                "dhl" => $"https://www.dhl.com/us-en/home/tracking.html?tracking-id={n}",
                _ => null,
            };
        }
    }

    /// <summary>
    /// The emails about an order. Everything a customer typed (their name, a note, a card message, an address)
    /// and everything an owner typed (an item's name, a reason) is HTML-encoded, and nothing a customer
    /// typed goes in a subject line.
    /// </summary>
    public static class ShopEmails
    {
        private static readonly CultureInfo Culture = CultureInfo.GetCultureInfo("en-US");
        private const string P = "font-family: Arial, sans-serif; font-size: 14px;";
        private const string H = "font-family: Georgia, serif; font-weight: normal;";

        public sealed record Line(string Name, string? Options, IReadOnlyList<ShopQuoteAddOn> AddOns, int Quantity, long TotalCents, string? NoteLabel, string? Note);

        public sealed record Details(string SiteName, int Number, string Method, string LocationName, string? When, string CustomerName, string CustomerEmail,
            string? CustomerPhone, string? Address, string? RecipientName, string? RecipientPhone, string? CardMessage, string? Instructions, IReadOnlyList<Line> Lines,
            long SubtotalCents, long DiscountCents, string? DiscountCode, long FeeCents, long TaxCents, long TipCents, long TotalCents, string? TrackingCarrier,
            string? TrackingNumber)
        {
            /// <summary>For a service: where it is done (<see cref="ShopServicePlaces"/>)</summary>
            public string? ServiceAt { get; init; }

            /// <summary>For a service booked with a deposit: what was paid online. The rest is paid in person.</summary>
            public long? DepositCents { get; init; }

            /// <summary>The owner's notes for this location, by email (<see cref="NotedEmails"/>)</summary>
            public IReadOnlyDictionary<string, string> Notes { get; init; } = EmailNotes.None;

            public bool IsService => Method == ShopMethods.Service;

            /// <summary>What it is called to the people it is for: an order, or a booking</summary>
            public string Noun => IsService ? "booking" : "order";

            public static Details From(ShopOrder order, string siteName) => new(siteName, order.Number, order.Method, order.LocationName, ShopEmails.When(order),
                order.CustomerName, order.CustomerEmail, order.CustomerPhone, AddressOf(order), order.RecipientName, order.RecipientPhone, order.CardMessage,
                order.Instructions,
                [.. order.Lines.OrderBy(l => l.SortOrder).Select(l => new Line(l.Name, l.Options, AddOns(l.AddOnsJson), l.Quantity, l.TotalCents, l.NoteLabel, l.Note))],
                order.SubtotalCents, order.DiscountCents, order.DiscountCode, order.FeeCents, order.TaxCents, order.TipCents, order.TotalCents, order.TrackingCarrier,
                order.TrackingNumber)
            {
                ServiceAt = order.ServiceAt, DepositCents = order.DepositCents,
            };

            // Keeps the customer's details out of logs
            public override string ToString() => $"{nameof(Details)} {{ Number = {Number} }}";
        }

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        public static IReadOnlyList<ShopQuoteAddOn> AddOns(string? json)
        {
            try
            {
                return string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<ShopQuoteAddOn>>(json, Json) ?? [];
            }
            catch (JsonException)
            {
                return [];
            }
        }

        public static string AddOnsJson(IReadOnlyList<ShopQuoteAddOn> addOns) => JsonSerializer.Serialize(addOns, Json);

        /// <summary>The order's time in words, on its location's own clock: "Saturday, May 3, 2:00 PM to 2:30 PM". Null for an order that is shipped.</summary>
        public static string? When(ShopOrder order)
        {
            if (order.WindowStart is not { } start)
            {
                return null;
            }
            var zone = TimeZoneInfo.TryFindSystemTimeZoneById(order.TimeZone, out var found) ? found : TimeZoneInfo.Utc;
            var from = TimeZoneInfo.ConvertTime(start, zone);
            var day = from.ToString("dddd, MMMM d", Culture);
            return order.WindowEnd is { } end
                ? $"{day}, {from.ToString("h:mm tt", Culture)} to {TimeZoneInfo.ConvertTime(end, zone).ToString("h:mm tt", Culture)}"
                : $"{day}, {from.ToString("h:mm tt", Culture)}";
        }

        public static string? AddressOf(ShopOrder order) => order.AddressLine1 == null ? null
            : string.Join(", ", new[] { order.AddressLine1, order.AddressLine2, order.City, $"{order.Region} {order.PostalCode}".Trim() }.Where(s => !string.IsNullOrWhiteSpace(s)));

        public static string Money(long cents) => (cents / 100m).ToString("C2", Culture);

        private static string Way(Details o, bool forShop = false) => o.Method switch
        {
            ShopMethods.Pickup => $"Pickup at {o.LocationName}",
            ShopMethods.Delivery => "Delivery",
            ShopMethods.Service => o.ServiceAt == ShopServicePlaces.Customer ? forShop ? "At the customer's address" : "At your address" : $"At {o.LocationName}",
            _ => "Shipping",
        };

        private static IEnumerable<(string Label, string Value)> Rows(Details o, bool forShop)
        {
            yield return (o.IsService ? "Booking" : "Order", $"#{o.Number}");
            yield return (o.IsService ? "Where" : "How", Way(o, forShop));
            if (o.When != null) { yield return ("When", o.When); }
            if (o.Address != null) { yield return (o.IsService ? "Address" : o.Method == ShopMethods.Shipping ? "Ship to" : "Deliver to", o.Address); }
            if (o.RecipientName != null) { yield return ("For", o.RecipientPhone == null ? o.RecipientName : $"{o.RecipientName}, {o.RecipientPhone}"); }
            if (forShop && o.CardMessage != null) { yield return ("Card message", o.CardMessage); }
            if (forShop && o.Instructions != null) { yield return ("Instructions", o.Instructions); }
        }

        private static IEnumerable<(string Label, string Value)> Sums(Details o)
        {
            yield return (o.IsService ? "Price" : "Items", Money(o.SubtotalCents));
            if (o.DiscountCents > 0) { yield return (o.DiscountCode == null ? "Discount" : $"Discount ({o.DiscountCode})", $"-{Money(o.DiscountCents)}"); }
            if (o.FeeCents > 0) { yield return (o.Method == ShopMethods.Shipping ? "Shipping" : "Delivery", Money(o.FeeCents)); }
            if (o.TaxCents > 0) { yield return ("Tax", Money(o.TaxCents)); }
            if (o.TipCents > 0) { yield return ("Tip", Money(o.TipCents)); }
            yield return ("Total", Money(o.TotalCents));
            if (o.DepositCents is { } deposit && deposit < o.TotalCents)
            {
                yield return ("Deposit paid", Money(deposit));
                yield return ("To pay at the appointment", Money(o.TotalCents - deposit));
            }
        }

        private static string LineText(Line l)
        {
            var what = l.Options == null ? l.Name : $"{l.Name} ({l.Options})";
            var extras = l.AddOns.Count == 0 ? "" : $" + {string.Join(", ", l.AddOns.Select(a => a.Name))}";
            var note = l.Note == null ? "" : $"\n    {l.NoteLabel ?? "Note"}: {l.Note}";
            return $"{l.Quantity} x {what}{extras}: {Money(l.TotalCents)}{note}";
        }

        private static string Text(Details o, bool forShop) =>
            string.Join("\n", Rows(o, forShop).Select(r => $"{r.Label}: {r.Value}")) + "\n\n"
            + string.Join("\n", o.Lines.Select(LineText)) + "\n\n"
            + string.Join("\n", Sums(o).Select(r => $"{r.Label}: {r.Value}"));

        private static string Html(Details o, bool forShop) =>
            $"<table cellpadding=\"6\" style=\"{P}\">"
            + string.Concat(Rows(o, forShop).Select(r => $"<tr><td><strong>{Encode(r.Label)}</strong></td><td style=\"white-space: pre-wrap;\">{Encode(r.Value)}</td></tr>"))
            + "</table>"
            + $"<table cellpadding=\"6\" style=\"{P}\">"
            + string.Concat(o.Lines.Select(l =>
                $"<tr><td valign=\"top\">{l.Quantity} &times;</td><td>{Encode(l.Name)}"
                + (l.Options == null ? "" : $"<br><span style=\"color: #555555;\">{Encode(l.Options)}</span>")
                + (l.AddOns.Count == 0 ? "" : $"<br><span style=\"color: #555555;\">+ {Encode(string.Join(", ", l.AddOns.Select(a => a.Name)))}</span>")
                + (l.Note == null ? "" : $"<br><span style=\"color: #555555; white-space: pre-wrap;\">{Encode(l.NoteLabel ?? "Note")}: {Encode(l.Note)}</span>")
                + $"</td><td valign=\"top\" align=\"right\">{Money(l.TotalCents)}</td></tr>"))
            + string.Concat(Sums(o).Select(r => $"<tr><td></td><td align=\"right\"><strong>{Encode(r.Label)}</strong></td><td align=\"right\">{Encode(r.Value)}</td></tr>"))
            + "</table>";

        private static string Link(string? link, string words) => link == null ? "" : $"<p style=\"{P}\"><a href=\"{Encode(link)}\">{words}</a></p>";

        private static string LinkText(string? link, string words) => link == null ? "" : $"\n{words}: {link}\n";

        private static OutgoingEmail ToCustomer(Details o, string subject, string html, string text, BookingSettings settings, string kind, Guid orderId) =>
            new(o.CustomerEmail, subject, html, text, ReplyTo: NullIfEmpty(settings.ContactEmailAddress), From: BookingEmails.FromAddress(settings))
            {
                IdempotencyKey = $"shop-{orderId:N}-{kind}",
            };

        private static OutgoingEmail ToShop(string to, string subject, string html, string text, BookingSettings settings, string kind, Guid orderId, string? replyTo = null) =>
            new(to, subject, html, text, ReplyTo: NullIfEmpty(replyTo), From: BookingEmails.FromAddress(settings)) { IdempotencyKey = $"shop-{orderId:N}-{kind}-shop" };

        /// <param name="waits">The shop accepts orders by hand, and hasn't yet</param>
        public static OutgoingEmail CustomerReceived(Details o, Guid orderId, string? link, bool waits, BookingSettings settings)
        {
            var next = o.Method switch
            {
                ShopMethods.Pickup => "We'll email you when it's ready to collect.",
                ShopMethods.Delivery => "We'll email you when it's on its way.",
                _ => "We'll email you when it has been sent.",
            };
            var lead = waits ? "Thank you. We have your order and your payment, and we'll confirm it shortly." : "Thank you. We have your order and your payment.";
            if (o.IsService)
            {
                lead = "Thank you. Your appointment is booked.";
                next = o.DepositCents is { } deposit && deposit < o.TotalCents
                    ? $"Your deposit of {Money(deposit)} is paid, and the rest ({Money(o.TotalCents - deposit)}) is paid at your appointment."
                    : "It is paid for in full.";
            }
            var note = o.IsService ? NotedEmails.AppointmentBooked : NotedEmails.OrderReceived;
            var see = o.IsService ? "See your booking" : "See your order";
            var text = $"""
                Hi {o.CustomerName},

                {lead} {next}

                {Text(o, false)}{o.Notes.Text(note, o.SiteName)}
                {LinkText(link, see)}
                If anything needs changing, just reply to this email.

                {o.SiteName}
                """;
            var html = $"""
                <h2 style="{H}">Thank you, {Encode(o.CustomerName)}</h2>
                <p style="{P}">{lead} {next}</p>
                {Html(o, false)}{o.Notes.Html(note, o.SiteName)}
                {Link(link, see)}
                <p style="{P}">If anything needs changing, just reply to this email.</p>
                <p style="{P}">{Encode(o.SiteName)}</p>
                """;
            return ToCustomer(o, o.IsService ? $"Your booking #{o.Number} with {o.SiteName}" : $"Your order #{o.Number} from {o.SiteName}", html, text, settings,
                "received", orderId);
        }

        public static OutgoingEmail OwnerNew(Details o, Guid orderId, string to, bool waits, BookingSettings settings)
        {
            var phone = string.IsNullOrWhiteSpace(o.CustomerPhone) ? "Not given" : o.CustomerPhone;
            var todo = waits ? "It is waiting for you to accept it in the admin app, under Orders." : "You can see it in the admin app, under Orders.";
            var title = !o.IsService ? $"New order #{o.Number}, paid by card"
                : o.DepositCents is { } deposit && deposit < o.TotalCents ? $"New booking #{o.Number}, deposit paid by card" : $"New booking #{o.Number}, paid by card";
            var text = $"""
                {title}

                {Text(o, true)}

                Customer: {o.CustomerName}
                Email: {o.CustomerEmail}
                Phone: {phone}

                {todo}
                """;
            var html = $"""
                <h2 style="{H}">{title}</h2>
                {Html(o, true)}
                <table cellpadding="6" style="{P}">
                    <tr><td><strong>Customer</strong></td><td>{Encode(o.CustomerName)}</td></tr>
                    <tr><td><strong>Email</strong></td><td>{Encode(o.CustomerEmail)}</td></tr>
                    <tr><td><strong>Phone</strong></td><td>{Encode(phone)}</td></tr>
                </table>
                <p style="{P}">{todo}</p>
                """;
            return ToShop(to, $"New {o.Noun} #{o.Number}: {Way(o, true)}{(o.When == null ? "" : $", {o.When}")}", html, text, settings, "new", orderId, o.CustomerEmail);
        }

        /// <summary>Ready to collect, on its way, or sent: whichever the order's way makes it</summary>
        public static OutgoingEmail CustomerReady(Details o, Guid orderId, string? link, BookingSettings settings)
        {
            var tracking = ShopLinks.Tracking(o.TrackingCarrier, o.TrackingNumber);
            var carrier = o.TrackingCarrier != null && ShopLinks.CarrierNames.TryGetValue(o.TrackingCarrier, out var name) ? name : null;
            var (subject, heading, body) = o.Method switch
            {
                ShopMethods.Pickup => ($"Your order #{o.Number} is ready to collect", "Your order is ready", $"Your order is ready to collect at {o.LocationName}."),
                ShopMethods.Delivery => ($"Your order #{o.Number} is on its way", "Your order is on its way", "Your order has left and is on its way to you."),
                _ => ($"Your order #{o.Number} has been sent", "Your order has been sent",
                    o.TrackingNumber == null ? "Your order has been sent." : $"Your order has been sent{(carrier == null ? "" : $" with {carrier}")}. Its tracking number is {o.TrackingNumber}."),
            };
            var text = $"""
                Hi {o.CustomerName},

                {body}{o.Notes.Text(NotedEmails.OrderReady, o.SiteName)}
                {LinkText(tracking, "Follow your parcel")}{LinkText(link, "See your order")}
                {o.SiteName}
                """;
            var html = $"""
                <h2 style="{H}">{heading}, {Encode(o.CustomerName)}</h2>
                <p style="{P}">{Encode(body)}</p>{o.Notes.Html(NotedEmails.OrderReady, o.SiteName)}
                {Link(tracking, "Follow your parcel")}
                {Link(link, "See your order")}
                <p style="{P}">{Encode(o.SiteName)}</p>
                """;
            return ToCustomer(o, subject, html, text, settings, "ready", orderId);
        }

        /// <param name="refundedCents">What is going back to the customer's card; 0 for none</param>
        /// <param name="reason">The shop's own words, when it gave any</param>
        public static OutgoingEmail CustomerCancelled(Details o, Guid orderId, long refundedCents, string? reason, bool byCustomer, BookingSettings settings)
        {
            var lead = byCustomer ? $"Your {o.Noun} #{o.Number} is cancelled, as you asked." : $"We're sorry: your {o.Noun} #{o.Number} has been cancelled.";
            var money = refundedCents > 0 ? $"{Money(refundedCents)} is going back to the card you paid with. It usually arrives within 5 to 10 working days." : "";
            var text = $"""
                Hi {o.CustomerName},

                {lead} {money}
                {(string.IsNullOrWhiteSpace(reason) || byCustomer ? "" : $"\n{reason}\n")}
                If you have a question, just reply to this email.

                {o.SiteName}
                """;
            var html = $"""
                <h2 style="{H}">Your {o.Noun} is cancelled</h2>
                <p style="{P}">{Encode(lead)} {Encode(money)}</p>
                {(string.IsNullOrWhiteSpace(reason) || byCustomer ? "" : $"<p style=\"{P} white-space: pre-wrap;\">{Encode(reason)}</p>")}
                <p style="{P}">If you have a question, just reply to this email.</p>
                <p style="{P}">{Encode(o.SiteName)}</p>
                """;
            return ToCustomer(o, $"Your {o.Noun} #{o.Number} is cancelled", html, text, settings, "cancelled", orderId);
        }

        public static OutgoingEmail OwnerCustomerCancelled(Details o, Guid orderId, long refundedCents, string to, BookingSettings settings)
        {
            var body = o.IsService
                ? $"{o.CustomerName} cancelled booking #{o.Number}{(o.When == null ? "" : $" ({o.When})")}. {Money(refundedCents)} went back to their card, and the time is free again."
                : $"{o.CustomerName} cancelled order #{o.Number} before you started on it. {Money(refundedCents)} went back to their card, and what it held is back on sale.";
            var what = o.IsService ? "Booking" : "Order";
            return ToShop(to, $"{what} #{o.Number} was cancelled by the customer", $"<h2 style=\"{H}\">{what} #{o.Number} was cancelled</h2><p style=\"{P}\">{Encode(body)}</p>",
                body, settings, "customer-cancelled", orderId);
        }

        /// <param name="refundId">Each refund is its own email: an order can have several</param>
        public static OutgoingEmail CustomerRefunded(Details o, Guid orderId, Guid refundId, long cents, string? link, BookingSettings settings)
        {
            var body = $"{Money(cents)} from your {o.Noun} #{o.Number} is going back to the card you paid with. It usually arrives within 5 to 10 working days.";
            var text = $"""
                Hi {o.CustomerName},

                {body}
                {LinkText(link, $"See your {o.Noun}")}
                If you have a question, just reply to this email.

                {o.SiteName}
                """;
            var html = $"""
                <h2 style="{H}">A refund is on its way</h2>
                <p style="{P}">{Encode(body)}</p>
                {Link(link, $"See your {o.Noun}")}
                <p style="{P}">If you have a question, just reply to this email.</p>
                <p style="{P}">{Encode(o.SiteName)}</p>
                """;
            return ToCustomer(o, $"A refund for your {o.Noun} #{o.Number}", html, text, settings, $"refund-{refundId:N}", orderId);
        }

        /// <summary>The day before an appointment: when, where, and what is still to pay</summary>
        public static OutgoingEmail CustomerReminder(Details o, Guid orderId, string? link, BookingSettings settings)
        {
            var what = o.Lines.Count > 0 ? o.Lines[0].Name : "appointment";
            var where = o.ServiceAt == ShopServicePlaces.Customer ? "at your address" : $"at {o.LocationName}";
            var body = $"A reminder of your appointment: {what}, {o.When}, {where}.";
            var due = o.DepositCents is { } deposit && deposit < o.TotalCents ? $"{Money(o.TotalCents - deposit)} is still to pay at your appointment." : "";
            var text = $"""
                Hi {o.CustomerName},

                {body} {due}{o.Notes.Text(NotedEmails.AppointmentReminder, o.SiteName)}
                {LinkText(link, "See your booking")}
                If you can't make it, reply to this email as soon as you can.

                {o.SiteName}
                """;
            var html = $"""
                <h2 style="{H}">See you soon, {Encode(o.CustomerName)}</h2>
                <p style="{P}">{Encode(body)} {Encode(due)}</p>{o.Notes.Html(NotedEmails.AppointmentReminder, o.SiteName)}
                {Link(link, "See your booking")}
                <p style="{P}">If you can't make it, reply to this email as soon as you can.</p>
                <p style="{P}">{Encode(o.SiteName)}</p>
                """;
            return ToCustomer(o, $"A reminder of your appointment with {o.SiteName}", html, text, settings, "reminder", orderId);
        }

        /// <summary>A customer paid in the moment their order's time to pay ran out: the shop has their money and nothing held for them</summary>
        public static OutgoingEmail OwnerPaidAfterRelease(Details o, Guid orderId, long cents, string to, BookingSettings settings)
        {
            var body = $"Order #{o.Number} was paid ({Money(cents)}) just as its time to pay ran out, so what it held had already gone back on sale. "
                + "The money is in your Stripe account. Open the order in the admin app, under Orders: make it up if you still can, or refund it there.";
            var text = $"{body}\n\n{Text(o, true)}\n\nCustomer: {o.CustomerName}, {o.CustomerEmail}";
            var html = $"<h2 style=\"{H}\">An order was paid after its time ran out</h2><p style=\"{P}\">{Encode(body)}</p>{Html(o, true)}"
                + $"<p style=\"{P}\">Customer: {Encode(o.CustomerName)}, {Encode(o.CustomerEmail)}</p>";
            return ToShop(to, $"Order #{o.Number} needs a look: it was paid late", html, text, settings, "paid-late", orderId, o.CustomerEmail);
        }

        public static OutgoingEmail OwnerUnaccepted(Details o, Guid orderId, string to, int minutes, BookingSettings settings)
        {
            var body = $"Order #{o.Number} was paid more than {minutes} minutes ago and nobody has accepted it yet. Open the admin app, under Orders, to accept it or cancel it.";
            return ToShop(to, $"Order #{o.Number} is still waiting to be accepted", $"<h2 style=\"{H}\">An order is waiting</h2><p style=\"{P}\">{Encode(body)}</p>{Html(o, true)}",
                $"{body}\n\n{Text(o, true)}", settings, "unaccepted", orderId);
        }

        /// <param name="reason">Stripe's word for why, which is nothing a person typed</param>
        public static OutgoingEmail OwnerDispute(Details o, Guid orderId, string disputeId, long cents, string? reason, DateTimeOffset? respondBy, string to, BookingSettings settings)
        {
            var by = respondBy is { } due ? $" Stripe needs your answer by {due.UtcDateTime.ToString("MMMM d, yyyy", Culture)}." : "";
            var why = string.IsNullOrWhiteSpace(reason) ? "" : $" The reason given is \"{reason.Replace('_', ' ')}\".";
            var body = $"The bank of the customer who paid for order #{o.Number} is questioning the payment of {Money(cents)}.{why} "
                + $"Stripe has taken the amount out of your balance while it is looked at. You answer a dispute in your Stripe dashboard, not here.{by}";
            return ToShop(to, $"A payment is being disputed: order #{o.Number}", $"<h2 style=\"{H}\">A payment is being disputed</h2><p style=\"{P}\">{Encode(body)}</p>{Html(o, true)}",
                $"{body}\n\n{Text(o, true)}", settings, $"dispute-{disputeId}", orderId);
        }

        private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

        private static string? NullIfEmpty(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}
