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

        public sealed record Line(string Name, string? Options, IReadOnlyList<ShopQuoteAddOn> AddOns, int Quantity, long TotalCents, string? NoteLabel, string? Note)
        {
            /// <summary>It wasn't there when it was ordered: "Preorder, ready from March 3"</summary>
            public string? Waits { get; init; }
        }

        public sealed record Details(string SiteName, int Number, string Method, string LocationName, string? When, string CustomerName, string CustomerEmail,
            string? CustomerPhone, string? Address, string? RecipientName, string? RecipientPhone, string? CardMessage, string? Instructions, IReadOnlyList<Line> Lines,
            long SubtotalCents, long DiscountCents, string? DiscountCode, long FeeCents, long TaxCents, long TipCents, long TotalCents, string? TrackingCarrier,
            string? TrackingNumber)
        {
            /// <summary>For a service: where it is done (<see cref="ShopServicePlaces"/>)</summary>
            public string? ServiceAt { get; init; }

            /// <summary>For a service booked with a deposit: what was paid online. The rest is paid in person.</summary>
            public long? DepositCents { get; init; }

            /// <summary>The day the whole order is ready from, in words; null when nothing in it is waited for</summary>
            public string? ReadyFrom { get; init; }

            /// <summary>The owner's notes for this location, by email (<see cref="NotedEmails"/>)</summary>
            public IReadOnlyDictionary<string, string> Notes { get; init; } = EmailNotes.None;

            /// <summary>The shop's own words on returns, when it has written any</summary>
            public string? Returns { get; init; }

            /// <summary>What took something off, by name, when it was more than one code</summary>
            public IReadOnlyList<ShopOfferLine> Offers { get; init; } = [];

            public bool IsService => Method == ShopMethods.Service;

            /// <summary>What it is called to the people it is for: an order, or a booking</summary>
            public string Noun => IsService ? "booking" : "order";

            public static Details From(ShopOrder order, string siteName) => new(siteName, order.Number, order.Method, order.LocationName, ShopEmails.When(order),
                order.CustomerName, order.CustomerEmail, order.CustomerPhone, AddressOf(order), order.RecipientName, order.RecipientPhone, order.CardMessage,
                order.Instructions,
                [.. order.Lines.OrderBy(l => l.SortOrder).Select(l => new Line(l.Name, l.Options, AddOns(l.AddOnsJson), l.Quantity, l.TotalCents, l.NoteLabel, l.Note) { Waits = ShopEmails.Waits(l, order) })],
                order.SubtotalCents, order.DiscountCents, order.DiscountCode, order.FeeCents, order.TaxCents, order.TipCents, order.TotalCents, order.TrackingCarrier,
                order.TrackingNumber)
            {
                ServiceAt = order.ServiceAt, DepositCents = order.DepositCents, ReadyFrom = ShopEmails.ReadyFrom(order), Offers = order.Offers(),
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

        /// <summary>"March 3": the day an order that waits for something is ready from. Null once it is ready, or when there is nothing to wait for.</summary>
        public static string? ReadyFrom(ShopOrder order) =>
            order.ReadyFrom is { } day && order.ReadyAt == null ? ShopPromises.Say(day, DateOnly.FromDateTime(order.CreatedAt.UtcDateTime)) : null;

        public static string? Waits(ShopOrderLine line, ShopOrder order) => order.ReadyAt == null && line.ToSend() > 0
            ? ShopPromises.Words(line.ReadyFrom, line.Preorder, DateOnly.FromDateTime(order.CreatedAt.UtcDateTime)) : null;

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
            if (o.ReadyFrom != null) { yield return ("Ready from", o.ReadyFrom); }
            if (o.Address != null) { yield return (o.IsService ? "Address" : o.Method == ShopMethods.Shipping ? "Ship to" : "Deliver to", o.Address); }
            if (o.RecipientName != null) { yield return ("For", o.RecipientPhone == null ? o.RecipientName : $"{o.RecipientName}, {o.RecipientPhone}"); }
            if (forShop && o.CardMessage != null) { yield return ("Card message", o.CardMessage); }
            if (forShop && o.Instructions != null) { yield return ("Instructions", o.Instructions); }
        }

        private static IEnumerable<(string Label, string Value)> Sums(Details o)
        {
            yield return (o.IsService ? "Price" : "Items", Money(o.SubtotalCents));
            var offers = o.Offers.Select(x => x.Name).DefaultIfEmpty(o.DiscountCode).Where(x => x != null).ToList();
            if (o.DiscountCents > 0) { yield return (offers.Count == 0 ? "Discount" : $"Discount ({string.Join(", ", offers)})", $"-{Money(o.DiscountCents)}"); }
            if (o.FeeCents == 0 && o.DiscountCents == 0 && o.Offers.Count > 0) { yield return (o.Method == ShopMethods.Shipping ? "Shipping" : "Delivery", $"Free ({string.Join(", ", offers)})"); }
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
            var waits = l.Waits == null ? "" : $"\n    {l.Waits}";
            return $"{l.Quantity} x {what}{extras}: {Money(l.TotalCents)}{waits}{note}";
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
                + (l.Waits == null ? "" : $"<br><strong>{Encode(l.Waits)}</strong>")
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
            if (o.ReadyFrom != null)
            {
                next = $"Something in it isn't ready yet, so your order is ready from {o.ReadyFrom}, all together. {next}";
            }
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

                {Text(o, false)}{o.Notes.Text(note, o.SiteName)}{ReturnsWords(o.Returns)}
                {LinkText(link, see)}
                If anything needs changing, just reply to this email.

                {o.SiteName}
                """;
            var html = $"""
                <h2 style="{H}">Thank you, {Encode(o.CustomerName)}</h2>
                <p style="{P}">{lead} {next}</p>
                {Html(o, false)}{o.Notes.Html(note, o.SiteName)}{ReturnsHtml(o.Returns)}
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

        /// <summary>
        /// The day something they paid for is ready from has moved: the new day, and that they can cancel for all
        /// their money back. A shop that sells ahead of what it has must offer that, so the way to do it is always here.
        /// </summary>
        /// <param name="was">The day they were given before</param>
        /// <param name="order">As it now stands: until the shop starts on it, its own page has the button to cancel</param>
        public static OutgoingEmail CustomerDayMoved(Details o, Guid orderId, string item, DateOnly? was, DateOnly day, ShopOrder order, string? link, BookingSettings settings)
        {
            var from = DateOnly.FromDateTime(order.CreatedAt.UtcDateTime);
            var ready = order.ReadyFrom ?? day;
            var later = was is not { } before || ready >= before;
            var body = $"{item}, in your order #{o.Number}, is now ready from {ShopPromises.Say(day, from)}{(ready != day ? $", and your whole order from {ShopPromises.Say(ready, from)}" : "")}."
                + (later ? " We're sorry for the wait." : " That is sooner than we told you.");
            // The time they chose may be before it is there. Only the two of them can agree another.
            var zone = TimeZoneInfo.TryFindSystemTimeZoneById(order.TimeZone, out var found) ? found : TimeZoneInfo.Utc;
            var time = order.WindowStart is { } start && DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, zone).DateTime) < ready
                ? $" The time you chose ({o.When}) is before then, so please reply to this email and we'll agree another." : "";
            var cancel = link != null && order.Status == ShopOrderStatuses.New && order.InvoiceId == null
                ? "If you'd rather not wait, you can cancel for a full refund: open your order below and choose Cancel, or just reply to this email."
                : "If you'd rather not wait, reply to this email and we'll cancel it for a full refund.";
            var text = $"""
                Hi {o.CustomerName},

                {body}{time}

                {cancel}
                {LinkText(link, "See your order")}
                {o.SiteName}
                """;
            var html = $"""
                <h2 style="{H}">A new date for your order</h2>
                <p style="{P}">{Encode(body)}{Encode(time)}</p>
                <p style="{P}">{Encode(cancel)}</p>
                {Link(link, "See your order")}
                <p style="{P}">{Encode(o.SiteName)}</p>
                """;
            return ToCustomer(o, $"A new date for your order #{o.Number}", html, text, settings, $"day-{day:yyyyMMdd}-{orderId.ToString("N")[..8]}", orderId);
        }

        /// <summary>What has begun to run low since the shop was last told</summary>
        /// <param name="places">The shop has several locations, so each line says which</param>
        public static OutgoingEmail OwnerLowStock(string siteName, IReadOnlyList<ShopLowLine> lines, bool places, DateOnly today, string to, BookingSettings settings)
        {
            static string Left(int left) => left > 0 ? $"{left} left" : left == 0 ? "none left" : $"{-left} short";
            string Name(ShopLowLine l) => $"{l.Name}{(l.Options == null ? "" : $" ({l.Options})")}{(places ? $", {l.Location}" : "")}";
            var shown = lines.Take(TellShopLowStockCommandHandler.MaxListed).ToList();
            var rest = lines.Count > shown.Count ? $"And {lines.Count - shown.Count} more." : "";
            var lead = lines.Count == 1 ? "This is running low:" : $"{lines.Count} things are running low:";
            const string foot = "All of what is low is in the admin app, under Orders, Stock. You're told once a day at most, and only of something new.";
            var text = $"{lead}\n\n{string.Join("\n", shown.Select(l => $"{Name(l)}: {Left(l.Left)}"))}\n{rest}\n\n{foot}";
            var html = $"<h2 style=\"{H}\">Running low at {Encode(siteName)}</h2><p style=\"{P}\">{lead}</p><table cellpadding=\"6\" style=\"{P}\">"
                + string.Concat(shown.Select(l => $"<tr><td>{Encode(Name(l))}</td><td align=\"right\"><strong>{Left(l.Left)}</strong></td></tr>"))
                + $"</table><p style=\"{P}\">{rest}</p><p style=\"{P}\">{foot}</p>";
            return new(to, lines.Count == 1 ? $"Running low: {shown[0].Name}" : $"Running low: {lines.Count} things", html, text, From: BookingEmails.FromAddress(settings));
        }

        /// <summary>A thing somebody asked to be told of is back. The only email they get about it.</summary>
        /// <param name="stop">Stops the others they asked for; null when this was the only one</param>
        public static OutgoingEmail BackInStock(string siteName, string item, string? options, string link, string? stop, string to, Guid watchId, BookingSettings settings)
        {
            var name = $"{item}{(string.IsNullOrEmpty(options) ? "" : $" ({options})")}";
            const string soon = "Others asked about it too, so it may sell out again.";
            const string why = "You asked us to tell you when this was back. It's the only email you'll get about it, and we've deleted your address from that list.";
            const string others = "You're still waiting to hear about something else from us.";
            var text = $"{name} is back.\n\nSee it here: {link}\n\n{soon}\n\n{why}{(stop == null ? "" : $"\n\n{others} Don't email me about that: {stop}")}\n\n{siteName}";
            var html = $"<h2 style=\"{H}\">It's back</h2><p style=\"{P}\">{Encode(name)} can be ordered again. {soon}</p>{Link(link, "See it in the shop")}<p style=\"{P}\">{why}</p>"
                + $"{(stop == null ? "" : $"<p style=\"{P}\">{others} <a href=\"{Encode(stop)}\">Don't email me about that</a></p>")}<p style=\"{P}\">{Encode(siteName)}</p>";
            return new(to, $"{name} is back", html, text, ReplyTo: NullIfEmpty(settings.ContactEmailAddress), From: BookingEmails.FromAddress(settings)) { IdempotencyKey = $"shop-back-{watchId:N}" };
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

        private static string Listed(IEnumerable<ShopParcelLineModel> lines) =>
            string.Join("\n", lines.Select(l => $"{l.Quantity} x {l.Name}{(l.Options == null ? "" : $" ({l.Options})")}"));

        private static string ListedHtml(IEnumerable<ShopParcelLineModel> lines) => $"<table cellpadding=\"6\" style=\"{P}\">"
            + string.Concat(lines.Select(l => $"<tr><td valign=\"top\">{l.Quantity} &times;</td><td>{Encode(l.Name)}"
                + (l.Options == null ? "" : $"<br><span style=\"color: #555555;\">{Encode(l.Options)}</span>") + "</td></tr>")) + "</table>";

        /// <summary>One parcel of an order that goes out in several: what is in it, how to follow it, and what is still to come. No prices, as it may be a gift.</summary>
        public static OutgoingEmail CustomerParcel(Details o, Guid orderId, ShopParcel parcel, IReadOnlyList<ShopParcelLineModel> toCome, string? link, BookingSettings settings)
        {
            var tracking = ShopLinks.Tracking(parcel.Carrier, parcel.TrackingNumber);
            var carrier = parcel.Carrier != null && ShopLinks.CarrierNames.TryGetValue(parcel.Carrier, out var name) ? name : null;
            var last = toCome.Count == 0;
            var heading = last ? "The last of your order has been sent" : "Part of your order has been sent";
            var body = $"{(last ? "The last of your order" : "Part of your order")} has been sent{(carrier == null ? "" : $" with {carrier}")}."
                + (parcel.TrackingNumber == null ? "" : $" Its tracking number is {parcel.TrackingNumber}.");
            IReadOnlyList<ShopParcelLineModel> things = [.. parcel.Lines.Select(l => new ShopParcelLineModel(l.Name, l.Options, l.Quantity))];
            const string rest = "Still to come. We'll email you when it has been sent:";
            var text = $"""
                Hi {o.CustomerName},

                {body}

                In this parcel:
                {Listed(things)}
                {(last ? "" : $"\n{rest}\n{Listed(toCome)}\n")}
                {LinkText(tracking, "Follow your parcel")}{LinkText(link, "See your order")}
                {o.SiteName}
                """;
            var html = $"""
                <h2 style="{H}">{heading}, {Encode(o.CustomerName)}</h2>
                <p style="{P}">{Encode(body)}</p>
                <p style="{P}">In this parcel:</p>
                {ListedHtml(things)}
                {(last ? "" : $"<p style=\"{P}\">{rest}</p>{ListedHtml(toCome)}")}
                {Link(tracking, "Follow your parcel")}
                {Link(link, "See your order")}
                <p style="{P}">{Encode(o.SiteName)}</p>
                """;
            return ToCustomer(o, $"{(last ? "The last of your order" : "Part of your order")} #{o.Number} has been sent", html, text, settings, $"parcel-{parcel.ShopParcelId:N}", orderId);
        }

        private static string ReturnsWords(string? words) => string.IsNullOrWhiteSpace(words) ? "" : $"\n\nReturns\n{words}";

        private static string ReturnsHtml(string? words) => string.IsNullOrWhiteSpace(words) ? "" : $"<p style=\"{P} white-space: pre-wrap;\"><strong>Returns</strong><br>{Encode(words)}</p>";

        public static OutgoingEmail CustomerReturnStarted(Details o, Guid orderId, ShopReturnCase returned, string? words, string? link, BookingSettings settings)
        {
            var things = ShopReturns.Things(returned);
            var body = $"We've started a return for your order #{o.Number}.";
            var next = returned.Wants == ShopReturnWants.Money ? "Once we have it back and have looked at it, we'll refund your card." : "Once we have it back and have looked at it, we'll sort out the exchange.";
            var text = $"Hi {o.CustomerName},\n\n{body} You're sending back:\n{Listed(things)}\n\n{next}{ReturnsWords(words)}\n{LinkText(link, "See your order")}\n"
                + $"If you have a question, just reply to this email.\n\n{o.SiteName}";
            var html = $"<h2 style=\"{H}\">Your return</h2><p style=\"{P}\">{Encode(body)} You're sending back:</p>{ListedHtml(things)}<p style=\"{P}\">{Encode(next)}</p>{ReturnsHtml(words)}"
                + $"{Link(link, "See your order")}<p style=\"{P}\">If you have a question, just reply to this email.</p><p style=\"{P}\">{Encode(o.SiteName)}</p>";
            return ToCustomer(o, $"Your return for order #{o.Number}", html, text, settings, $"return-{returned.ShopReturnCaseId:N}", orderId);
        }

        /// <summary>The money for a return, and what was kept back and why</summary>
        public static OutgoingEmail CustomerReturnRefunded(Details o, Guid orderId, ShopReturnCase returned, string? link, BookingSettings settings)
        {
            var body = returned.RefundedCents > 0
                ? $"{Money(returned.RefundedCents)} for your return from order #{o.Number} is going back to the card you paid with. It usually arrives within 5 to 10 working days."
                : $"Your return from order #{o.Number} is finished.";
            var kept = returned.KeptCents > 0 ? $"{Money(returned.KeptCents)} was kept back: {returned.KeptWhy}" : "";
            var text = $"Hi {o.CustomerName},\n\n{body}{(kept.Length == 0 ? "" : $"\n\n{kept}")}\n{LinkText(link, "See your order")}\nIf you have a question, just reply to this email.\n\n{o.SiteName}";
            var html = $"<h2 style=\"{H}\">Your return</h2><p style=\"{P}\">{Encode(body)}</p>{(kept.Length == 0 ? "" : $"<p style=\"{P}\">{Encode(kept)}</p>")}{Link(link, "See your order")}"
                + $"<p style=\"{P}\">If you have a question, just reply to this email.</p><p style=\"{P}\">{Encode(o.SiteName)}</p>";
            return ToCustomer(o, $"Your return for order #{o.Number}: {(returned.RefundedCents > 0 ? "your refund" : "finished")}", html, text, settings, $"return-money-{returned.ShopReturnCaseId:N}", orderId);
        }

        public static OutgoingEmail CustomerAnother(Details o, Guid orderId, ShopReturnCase returned, string? link, BookingSettings settings)
        {
            var things = ShopReturns.Things(returned);
            var body = $"We're getting another ready for you from order #{o.Number}, at no charge. We'll email you when it's {o.Method switch
            {
                ShopMethods.Pickup => "ready to collect",
                ShopMethods.Delivery => "on its way",
                _ => "been sent",
            }}.".Replace("when it's been sent", "when it has been sent", StringComparison.Ordinal);
            var text = $"Hi {o.CustomerName},\n\n{body}\n\n{Listed(things)}\n{LinkText(link, "See your order")}\nIf you have a question, just reply to this email.\n\n{o.SiteName}";
            var html = $"<h2 style=\"{H}\">Another is on its way to you</h2><p style=\"{P}\">{Encode(body)}</p>{ListedHtml(things)}{Link(link, "See your order")}"
                + $"<p style=\"{P}\">If you have a question, just reply to this email.</p><p style=\"{P}\">{Encode(o.SiteName)}</p>";
            return ToCustomer(o, $"Your exchange for order #{o.Number}", html, text, settings, $"another-{returned.ShopReturnCaseId:N}", orderId);
        }

        /// <summary>When a waiting change is let go, on the order's own clock: "Friday, January 1, 9:50 AM"</summary>
        public static string Until(ShopOrder order, ShopOrderChange change)
        {
            var zone = TimeZoneInfo.TryFindSystemTimeZoneById(order.TimeZone, out var found) ? found : TimeZoneInfo.Utc;
            return TimeZoneInfo.ConvertTime(change.HoldEndsAt ?? change.RequestedAt, zone).ToString("dddd, MMMM d, h:mm tt", Culture);
        }

        /// <summary>A change they have talked about costs more: what it is, and where to pay. Nothing is changed until they have.</summary>
        public static OutgoingEmail CustomerChangeToPay(Details o, Guid orderId, ShopOrderChange change, IReadOnlyList<ShopParcelLineModel> outs, IReadOnlyList<ShopParcelLineModel> ins,
            string until, string? link, BookingSettings settings)
        {
            var body = $"We've put together the change to your order #{o.Number}. It comes to {Money(change.DifferenceCents)} more, so your new total would be {Money(o.TotalCents + change.DifferenceCents)}.";
            var next = $"Your order stays as it is until you pay the difference. We'll hold this for you until {until}.";
            var why = string.IsNullOrWhiteSpace(change.Reason) ? "" : change.Reason;
            var text = $"""
                Hi {o.CustomerName},

                {body}
                {(why.Length == 0 ? "" : $"\n{why}\n")}{(ins.Count == 0 ? "" : $"\nAdded:\n{Listed(ins)}\n")}{(outs.Count == 0 ? "" : $"\nTaken out:\n{Listed(outs)}\n")}
                {next}
                {LinkText(link, "See the change and pay")}
                If this isn't what you wanted, just reply to this email.

                {o.SiteName}
                """;
            var html = $"""
                <h2 style="{H}">A change to your order</h2>
                <p style="{P}">{Encode(body)}</p>
                {(why.Length == 0 ? "" : $"<p style=\"{P} white-space: pre-wrap;\">{Encode(why)}</p>")}
                {(ins.Count == 0 ? "" : $"<p style=\"{P}\"><strong>Added</strong></p>{ListedHtml(ins)}")}
                {(outs.Count == 0 ? "" : $"<p style=\"{P}\"><strong>Taken out</strong></p>{ListedHtml(outs)}")}
                <p style="{P}">{Encode(next)}</p>
                {Link(link, "See the change and pay")}
                <p style="{P}">If this isn't what you wanted, just reply to this email.</p>
                <p style="{P}">{Encode(o.SiteName)}</p>
                """;
            return ToCustomer(o, $"A change to your order #{o.Number}: {Money(change.DifferenceCents)} to pay", html, text, settings, $"change-{change.ShopOrderChangeId:N}", orderId);
        }

        /// <summary>The order as it is after a change</summary>
        public static OutgoingEmail CustomerChanged(Details o, Guid orderId, ShopOrderChange change, long refundedCents, string? link, BookingSettings settings)
        {
            var body = $"Your order #{o.Number} has been changed. This is what it is now."
                + (refundedCents > 0 ? $" {Money(refundedCents)} is going back to the card you paid with. It usually arrives within 5 to 10 working days."
                    : ShopPayments.Asks(change) ? $" Thank you: the difference of {Money(change.DifferenceCents)} is paid." : "");
            var text = $"""
                Hi {o.CustomerName},

                {body}

                {Text(o, false)}
                {LinkText(link, "See your order")}
                If something isn't right, just reply to this email.

                {o.SiteName}
                """;
            var html = $"""
                <h2 style="{H}">Your order has been changed</h2>
                <p style="{P}">{Encode(body)}</p>
                {Html(o, false)}
                {Link(link, "See your order")}
                <p style="{P}">If something isn't right, just reply to this email.</p>
                <p style="{P}">{Encode(o.SiteName)}</p>
                """;
            return ToCustomer(o, $"Your order #{o.Number} has been changed", html, text, settings, $"changed-{change.ShopOrderChangeId:N}", orderId);
        }

        /// <summary>Its time, or where it goes, was changed by the shop</summary>
        public static OutgoingEmail CustomerDetailsChanged(Details o, Guid orderId, string what, string body, string key, string? link, BookingSettings settings)
        {
            var text = $"Hi {o.CustomerName},\n\n{body}\n{LinkText(link, "See your order")}\nIf that isn't right, just reply to this email.\n\n{o.SiteName}";
            var html = $"<h2 style=\"{H}\">{Encode(what)}</h2><p style=\"{P}\">{Encode(body)}</p>{Link(link, "See your order")}"
                + $"<p style=\"{P}\">If that isn't right, just reply to this email.</p><p style=\"{P}\">{Encode(o.SiteName)}</p>";
            return ToCustomer(o, $"{what} for your order #{o.Number}", html, text, settings, key, orderId);
        }

        public static OutgoingEmail OwnerChangePaid(Details o, Guid orderId, ShopOrderChange change, string to, BookingSettings settings)
        {
            var body = $"{o.CustomerName} paid the difference of {Money(change.DifferenceCents)}, so order #{o.Number} is changed. This is what it is now.";
            return ToShop(to, $"Order #{o.Number} is changed: the difference was paid", $"<h2 style=\"{H}\">The difference was paid</h2><p style=\"{P}\">{Encode(body)}</p>{Html(o, true)}",
                $"{body}\n\n{Text(o, true)}", settings, $"change-paid-{change.ShopOrderChangeId:N}", orderId, o.CustomerEmail);
        }

        public static OutgoingEmail OwnerChangeNotPaid(Details o, Guid orderId, ShopOrderChange change, string to, BookingSettings settings)
        {
            var body = $"{o.CustomerName} didn't pay the difference of {Money(change.DifferenceCents)} in time, so order #{o.Number} stays as it was. What the change held is back on sale. "
                + "You can make the change again from the order in the admin app.";
            return ToShop(to, $"The change to order #{o.Number} wasn't paid for", $"<h2 style=\"{H}\">A change wasn't paid for</h2><p style=\"{P}\">{Encode(body)}</p>", body, settings,
                $"change-unpaid-{change.ShopOrderChangeId:N}", orderId, o.CustomerEmail);
        }

        public static OutgoingEmail CustomerLateChange(Details o, Guid orderId, Guid paymentId, long cents, string? link, BookingSettings settings)
        {
            var body = $"Your payment of {Money(cents)} arrived after the change to your order #{o.Number} was called off, so it is going back to your card. Your order is as it was. "
                + "The money usually arrives within 5 to 10 working days.";
            return ToCustomer(o, $"Your payment for order #{o.Number} is going back to you",
                $"<h2 style=\"{H}\">Your payment is going back to you</h2><p style=\"{P}\">{Encode(body)}</p>{Link(link, "See your order")}<p style=\"{P}\">{Encode(o.SiteName)}</p>",
                $"Hi {o.CustomerName},\n\n{body}\n{LinkText(link, "See your order")}\n{o.SiteName}", settings, $"late-{paymentId:N}", orderId);
        }

        public static OutgoingEmail OwnerLateChange(Details o, Guid orderId, Guid paymentId, long cents, bool returned, string to, BookingSettings settings)
        {
            var body = $"{o.CustomerName} paid {Money(cents)} for a change to order #{o.Number} that could no longer be made. "
                + (returned ? "It was sent back to their card, and the order is as it was." : "It couldn't be sent back by itself: refund that amount from the order in the admin app.");
            return ToShop(to, $"A late payment for order #{o.Number}{(returned ? " was sent back" : " needs a look")}", $"<h2 style=\"{H}\">A late payment</h2><p style=\"{P}\">{Encode(body)}</p>",
                body, settings, $"late-{paymentId:N}", orderId, o.CustomerEmail);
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
