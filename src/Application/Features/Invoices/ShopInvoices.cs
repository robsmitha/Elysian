using System.Globalization;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Shop;
using Elysian.Application.Features.Studio;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using FluentValidation.Results;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Invoices
{
    /// <summary>What a shop's invoice says besides its lines and its payments, as it is typed</summary>
    /// <param name="TaxRate">A percentage: 6.5 is 6.5%. The form fills it in from the location; the shop has the last word.</param>
    /// <param name="DiscountCents">Taken off the goods, before tax</param>
    /// <param name="DeliveryCents">A charge for delivering it, or 0</param>
    /// <param name="DeliveryTaxed">Whether that charge is taxed</param>
    /// <param name="LocationId">The location it is from</param>
    /// <param name="When">The day it is for; null when it is for none</param>
    public sealed record ShopInvoiceTerms(decimal TaxRate = 0, long DiscountCents = 0, long DeliveryCents = 0, bool DeliveryTaxed = false, Guid? LocationId = null,
        ShopInvoiceWhen? When = null);

    /// <param name="Method">"pickup" or "delivery"</param>
    /// <param name="Day">yyyy-MM-dd, on the location's own calendar</param>
    /// <param name="From">HH:mm, on the location's own clock</param>
    /// <param name="To">HH:mm, later the same day</param>
    public sealed record ShopInvoiceWhen(string? Method, string? Day, string? From, string? To, string? AddressLine1 = null, string? AddressLine2 = null,
        string? City = null, string? Region = null, string? PostalCode = null)
    {
        // An address is a customer's
        public override string ToString() => nameof(ShopInvoiceWhen);
    }

    /// <param name="TaxRate">What its orders are taxed at, which is where a new invoice starts</param>
    public sealed record ShopInvoiceLocation(Guid Id, string Name, decimal TaxRate);

    /// <summary>The shop's half of an invoice, as its owner sees it. Null on a photographer's.</summary>
    /// <param name="WhenText">The day and time in words: "Saturday, May 3, 2:00 PM to 3:00 PM"</param>
    /// <param name="Locations">While it is a draft: the locations it can be from</param>
    /// <param name="HasOrdering">The site has Ordering, which taking a card needs</param>
    public sealed record ShopInvoiceModel(decimal TaxRate, long DiscountCents, long DeliveryCents, bool DeliveryTaxed, Guid? LocationId, string? LocationName, ShopInvoiceWhen? When,
        string? WhenText, IReadOnlyList<ShopInvoiceLocation>? Locations, bool HasOrdering)
    {
        /// <summary>Its order on the desk, a cancelled one too; null while it has none</summary>
        public InvoiceOrderModel? Order { get; init; }

        /// <summary>It can be put on the order desk now: it is out, is for a day, the site has a desk, and it isn't there already</summary>
        public bool CanPutOnDesk { get; init; }
    }

    /// <summary>The shop's half of an invoice, as its customer sees it</summary>
    /// <param name="Method">"pickup" or "delivery", when it is for a day</param>
    /// <param name="Address">Where it is delivered to</param>
    public sealed record ClientShopInvoiceModel(decimal TaxRate, long DiscountCents, long DeliveryCents, string? Method = null, string? When = null, string? LocationName = null, string? Address = null);

    /// <summary>What an invoice comes to. <paramref name="Subtotal"/> is the lines alone; <paramref name="Fee"/> is the platform's share, taken out of the total and never added to it.</summary>
    public sealed record InvoiceSums(long Subtotal, long Discount, long Delivery, long Tax, long Total, long Fee);

    /// <summary>
    /// A shop's invoice. It is added up exactly as its cart is (<see cref="ShopQuoteCalculator"/>), so a cake
    /// costs the same either way. An invoice is a shop's when it has a <see cref="Invoice.TaxRate"/>, and
    /// nothing else decides which sum is used: an old invoice always adds up to what it did.
    /// </summary>
    public static class ShopInvoices
    {
        public const decimal MaxTaxRate = 25m;
        public const long MaxChargeCents = 10_000_000;

        public const string NoLocation = "That location isn't here any more. Choose another.";
        public const string NoPlace = "Say which location it is for.";
        public const string BadTimes = "Give the day, and a time from and to that are later one than the other.";
        public const string NoAddress = "Say where it is to be delivered: the street, the city, the state and the ZIP code.";
        public const string DiscountTooMuch = "The discount is more than what is on the lines.";

        public static bool IsShops(this Invoice invoice) => invoice.TaxRate != null;

        /// <summary>
        /// One of our own sentences about an invoice, as this kind of site says it: a shop has customers where a
        /// photographer has clients. Never given anything a person typed.
        /// </summary>
        public static string InvoiceWords(this ElysianContext context, string sentence) => context.PlatformKey() != PlatformNames.Shop ? sentence : sentence
            .Replace("Client", "Customer", StringComparison.Ordinal).Replace("client", "customer", StringComparison.Ordinal);

        public static InvoiceSums SumsOf(this Invoice invoice) => SumsOf(Invoices.LinesOf(invoice), invoice);

        public static InvoiceSums SumsOf(IReadOnlyList<InvoiceLineModel> lines, Invoice invoice)
        {
            if (invoice.TaxRate is not { } rate)
            {
                var subtotal = Invoices.TotalOf(lines);
                var tax = Invoices.TaxOf(subtotal, invoice.TaxBasisPoints);
                return new InvoiceSums(subtotal, 0, 0, tax, subtotal + tax, 0);
            }
            var sums = ShopQuoteCalculator.Sum([.. lines.Select(l => new ShopPricedLine(l.UnitAmount, l.Quantity, l.Taxed != false))],
                new ShopSumTerms(rate, invoice.DeliveryCents, invoice.DeliveryTaxed,
                    invoice.DiscountCents > 0 ? new ShopDiscountTerms(ShopDiscountKinds.Amount, invoice.DiscountCents) : null, PlatformFeeBps: invoice.PlatformFeeBps));
            return new InvoiceSums(sums.SubtotalCents, sums.DiscountCents, sums.FeeCents, sums.TaxCents, sums.TotalCents, sums.PlatformFeeCents);
        }

        /// <summary>
        /// The platform's share of one payment: its part of the invoice's fee, by how much of the total it is.
        /// Worked out on what has been asked for up to and including it, so the parts add up to the fee exactly.
        /// </summary>
        public static long FeeFor(this Invoice invoice, IReadOnlyList<InvoicePayment> payments, InvoicePayment payment)
        {
            var fee = invoice.SumsOf().Fee;
            if (fee <= 0)
            {
                return 0;
            }
            var before = payments.Where(p => p.Position < payment.Position).Sum(p => p.Amount);
            return ShopQuoteCalculator.Share(fee, before + payment.Amount, invoice.Total) - ShopQuoteCalculator.Share(fee, before, invoice.Total);
        }

        /// <summary>What is wrong with the shop's half as typed, or null</summary>
        public static (string Field, string Message)? Problem(ShopInvoiceTerms? terms)
        {
            if (terms == null)
            {
                return null;
            }
            if (terms.TaxRate is < 0 or > MaxTaxRate || decimal.Round(terms.TaxRate, 3) != terms.TaxRate)
            {
                return ("Shop.TaxRate", "Enter a tax rate from 0 to 25 percent, with up to three decimals.");
            }
            if (terms.DiscountCents is < 0 or > MaxChargeCents)
            {
                return ("Shop.DiscountCents", $"A discount is from $0 to {StudioEmails.Money(MaxChargeCents)}.");
            }
            if (terms.DeliveryCents is < 0 or > MaxChargeCents)
            {
                return ("Shop.DeliveryCents", $"A delivery charge is from $0 to {StudioEmails.Money(MaxChargeCents)}.");
            }
            if (terms.When is not { } when)
            {
                return null;
            }
            if (when.Method is not (ShopMethods.Pickup or ShopMethods.Delivery))
            {
                return ("Shop.When.Method", "Choose pickup or delivery.");
            }
            if (terms.LocationId == null)
            {
                return ("Shop.LocationId", NoPlace);
            }
            if (Invoices.ParseDay(when.Day) == null || ParseTime(when.From) is not { } from || ParseTime(when.To) is not { } to || to <= from)
            {
                return ("Shop.When.Day", BadTimes);
            }
            if (when.Method == ShopMethods.Delivery)
            {
                if (Line(when.AddressLine1) == null || Line(when.City) == null || Line(when.Region) == null || Line(when.PostalCode) == null)
                {
                    return ("Shop.When.AddressLine1", NoAddress);
                }
                if (Line(when.AddressLine1)!.Length > 120 || Line(when.AddressLine2)?.Length > 120 || Line(when.City)!.Length > 80 || Line(when.Region)!.Length > 80 || Line(when.PostalCode)!.Length > 16)
                {
                    return ("Shop.When.AddressLine1", "That address is too long.");
                }
            }
            return null;
        }

        private static TimeOnly? ParseTime(string? value) => TimeOnly.TryParseExact(value, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;

        private static string? Line(string? value) => string.IsNullOrWhiteSpace(value) ? null : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        /// <summary>
        /// What a new invoice starts from on a shop's site: its first location and what that one charges in tax.
        /// Does nothing on any other site.
        /// </summary>
        internal static async Task StartAsync(ElysianContext context, Invoice invoice, CancellationToken cancellationToken)
        {
            if (context.PlatformKey() != PlatformNames.Shop)
            {
                return;
            }
            var first = (await LocationsAsync(context, cancellationToken)).FirstOrDefault();
            invoice.TaxRate = first?.TaxRate ?? 0;
            invoice.BusinessLocationId = first?.Id;
            invoice.LocationName = first?.Name;
            invoice.DeliveryTaxed = (await context.ShopSettingAsync(cancellationToken)).TaxDeliveryFee;
        }

        /// <summary>Writes the shop's half of a draft. Only on an invoice that has one; nothing is saved here.</summary>
        internal static async Task ApplyAsync(ElysianContext context, Invoice invoice, ShopInvoiceTerms terms, IReadOnlyList<InvoiceLineModel> lines, CancellationToken cancellationToken)
        {
            if (terms.DiscountCents > Invoices.TotalOf(lines))
            {
                throw Refused("Shop.DiscountCents", DiscountTooMuch);
            }
            // Only this site's: the tenant filter leaves out everyone else's
            var location = terms.LocationId is { } id
                ? await context.BusinessLocations.AsNoTracking().FirstOrDefaultAsync(l => l.BusinessLocationId == id, cancellationToken) ?? throw Refused("Shop.LocationId", NoLocation)
                : null;
            invoice.TaxRate = terms.TaxRate;
            invoice.DiscountCents = terms.DiscountCents;
            invoice.DeliveryCents = terms.DeliveryCents;
            invoice.DeliveryTaxed = terms.DeliveryTaxed;
            (invoice.BusinessLocationId, invoice.LocationName, invoice.TimeZone) = (location?.BusinessLocationId, location?.Name, location?.TimeZone);

            var when = terms.When;
            var delivered = when?.Method == ShopMethods.Delivery;
            invoice.Method = when?.Method;
            invoice.ReadyFrom = when == null || location == null ? null : Moment(when.Day, when.From, location.TimeZone);
            invoice.ReadyTo = when == null || location == null ? null : Moment(when.Day, when.To, location.TimeZone);
            if (when != null && invoice.ReadyTo <= invoice.ReadyFrom)
            {
                // Two times on either side of an hour the clocks skip
                throw Refused("Shop.When.Day", BadTimes);
            }
            (invoice.AddressLine1, invoice.AddressLine2, invoice.City, invoice.Region, invoice.PostalCode) = delivered
                ? (Line(when!.AddressLine1), Line(when.AddressLine2), Line(when.City), Line(when.Region), Line(when.PostalCode)) : (null, null, null, null, null);
        }

        private static CustomValidationException Refused(string field, string message) => new([new ValidationFailure(field, message)]);

        private static DateTimeOffset Moment(string? day, string? time, string zone) =>
            StudioEmailTimes.Moment(Invoices.ParseDay(day)!.Value, ParseTime(time)!.Value, StudioEmailTimes.Find(zone) ?? TimeZoneInfo.Utc);

        /// <summary>The site's locations, the ones shown on it first, each with what its orders are taxed at</summary>
        internal static async Task<List<ShopInvoiceLocation>> LocationsAsync(ElysianContext context, CancellationToken cancellationToken)
        {
            var places = await context.BusinessLocations.AsNoTracking().OrderBy(l => l.IsHidden).ThenBy(l => l.SortOrder).ThenBy(l => l.CreatedAt)
                .Select(l => new { l.BusinessLocationId, l.Name }).ToListAsync(cancellationToken);
            var rates = await context.ShopLocations.AsNoTracking().ToDictionaryAsync(l => l.BusinessLocationId, l => l.TaxRate, cancellationToken);
            return [.. places.Select(p => new ShopInvoiceLocation(p.BusinessLocationId, p.Name, rates.GetValueOrDefault(p.BusinessLocationId)))];
        }

        /// <summary>Whether the site has Ordering right now, which taking a card on an invoice needs</summary>
        internal static Task<bool> HasOrderingAsync(ElysianContext context, CancellationToken cancellationToken) =>
            context.TenantModules.AnyAsync(m => m.ModuleKey == ModuleNames.Shop && (m.Status == TenantModuleStatus.Active || m.Status == TenantModuleStatus.Trial), cancellationToken);

        internal static async Task<ShopInvoiceModel?> ToShopModelAsync(this ElysianContext context, Invoice invoice, CancellationToken cancellationToken)
        {
            if (invoice.TaxRate is not { } rate)
            {
                return null;
            }
            ShopInvoiceWhen? when = null;
            if (invoice is { Method: not null, ReadyFrom: { } from, ReadyTo: { } to })
            {
                var zone = StudioEmailTimes.Find(invoice.TimeZone) ?? TimeZoneInfo.Utc;
                var (start, end) = (TimeZoneInfo.ConvertTime(from, zone), TimeZoneInfo.ConvertTime(to, zone));
                when = new ShopInvoiceWhen(invoice.Method, Invoices.Day(DateOnly.FromDateTime(start.DateTime)), start.ToString("HH:mm", CultureInfo.InvariantCulture),
                    end.ToString("HH:mm", CultureInfo.InvariantCulture), invoice.AddressLine1, invoice.AddressLine2, invoice.City, invoice.Region, invoice.PostalCode);
            }
            var ordering = await HasOrderingAsync(context, cancellationToken);
            var order = await context.ShopOrders.AsNoTracking().Where(o => o.InvoiceId == invoice.InvoiceId)
                .Select(o => new InvoiceOrderModel(o.ShopOrderId, o.Number, o.Status)).FirstOrDefaultAsync(cancellationToken);
            return new ShopInvoiceModel(rate, invoice.DiscountCents, invoice.DeliveryCents, invoice.DeliveryTaxed, invoice.BusinessLocationId, invoice.LocationName, when, WhenOf(invoice),
                invoice.Status == InvoiceStatuses.Draft ? await LocationsAsync(context, cancellationToken) : null, ordering)
            {
                Order = order, CanPutOnDesk = ordering && InvoiceOrders.CanBeOrdered(invoice) && order is null or { Status: ShopOrderStatuses.Cancelled },
            };
        }

        internal static ClientShopInvoiceModel? ToClientShopModel(this Invoice invoice) => invoice.TaxRate is not { } rate ? null
            : new ClientShopInvoiceModel(rate, invoice.DiscountCents, invoice.DeliveryCents, invoice.ReadyFrom == null ? null : invoice.Method, WhenOf(invoice),
                invoice.ReadyFrom == null ? null : invoice.LocationName, AddressOf(invoice));

        /// <summary>The day and time it is for, in words, on its location's clock; null when it is for none</summary>
        public static string? WhenOf(Invoice invoice) => invoice.ReadyFrom == null ? null
            : ShopEmails.When(new ShopOrder { WindowStart = invoice.ReadyFrom, WindowEnd = invoice.ReadyTo, TimeZone = invoice.TimeZone ?? "UTC" });

        public static string? AddressOf(Invoice invoice) => ShopEmails.AddressOf(new ShopOrder
        {
            AddressLine1 = invoice.AddressLine1, AddressLine2 = invoice.AddressLine2, City = invoice.City, Region = invoice.Region, PostalCode = invoice.PostalCode,
        });

        /// <summary>The line the invoice's own email has about the day it is for, or nothing</summary>
        internal static string WhenLine(Invoice invoice) => WhenOf(invoice) is not { } when ? string.Empty
            : invoice.Method == ShopMethods.Delivery ? $"\n\nIt is for delivery on {when}, to {AddressOf(invoice)}."
            : $"\n\nIt is for pickup at {invoice.LocationName} on {when}.";
    }
}
