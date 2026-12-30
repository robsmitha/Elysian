using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Studio;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Invoices
{
    /// <param name="UnitAmount">The price of one, in cents</param>
    /// <param name="Taxed">On a shop's invoice, whether the line is taxed. One that doesn't say is, as every line of a photographer's is.</param>
    public sealed record InvoiceLineModel(string Description, int Quantity, long UnitAmount,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] bool? Taxed = null);

    /// <param name="DueOn">The day it is due, as yyyy-MM-dd</param>
    /// <param name="Amount">In cents</param>
    /// <param name="Refunded">How much of a payment made by card was since given back in Stripe, in cents</param>
    /// <param name="Dispute">Stripe's word for where a dispute of it stands: "needs_response", "won", "lost". Null when its payer's bank never questioned it.</param>
    public sealed record InvoicePaymentModel(Guid PaymentId, string DueOn, long Amount, DateTimeOffset? PaidAt, string? Method, string? Note, long Refunded = 0, string? Dispute = null);

    /// <param name="Paid">How much of it has been recorded as paid, in cents</param>
    /// <param name="NextDueOn">When the earliest unpaid payment is due, as yyyy-MM-dd</param>
    /// <param name="IsTest">A test invoice: numbered apart ("Test 1"), sent only to the owner, and paid with a test card</param>
    public sealed record InvoiceSummaryModel(Guid InvoiceId, int Number, string Title, string Status, Guid ContactId, string ClientName, string ClientEmail,
        long Total, long Paid, string? NextDueOn, DateTimeOffset? SentAt, DateTimeOffset ModifiedAt, bool IsTest = false);

    /// <param name="Refunded">How much of what was paid by card was since given back in Stripe, in cents</param>
    /// <param name="Deposit">
    /// What the client paid as a deposit when booking the session this invoice is for, in cents, when it
    /// can be counted on this invoice: null when there is none, or another invoice already counts it
    /// </param>
    public sealed record InvoiceModel(Guid InvoiceId, int Number, string Title, string Status, Guid ContactId, string ClientName, string ClientEmail, Guid? BookingId,
        string? Notes, IReadOnlyList<InvoiceLineModel> Lines, IReadOnlyList<InvoicePaymentModel> Payments, long Total, long Paid,
        DateTimeOffset? SentAt, DateTimeOffset? ViewedAt, DateTimeOffset? PaidAt, DateTimeOffset? VoidedAt, DateTimeOffset ModifiedAt, bool CanSend,
        long Subtotal = 0, int TaxBasisPoints = 0, long Tax = 0, string? SessionOn = null, string? SessionName = null,
        string OnlinePayments = InvoiceOnlineModes.Off, long Refunded = 0, long? Deposit = null, bool IsTest = false,
        ShopInvoiceModel? Shop = null);

    /// <param name="Outstanding">What is with clients and not yet paid, in cents. Test invoices are never counted.</param>
    /// <param name="CanTest">A test invoice can be made right now: the site's payments are in sandbox, and the sandbox is set up</param>
    public sealed record InvoicesModel(IReadOnlyList<InvoiceSummaryModel> Items, long Outstanding, bool CanSend, bool CanTest = false);

    /// <summary>One payment as the client sees it: no note, no method</summary>
    public sealed record ClientInvoicePaymentModel(string DueOn, long Amount, bool Paid, long Refunded = 0, bool Deposit = false);

    /// <summary>An invoice as the client's page shows it. Nothing here but what the client is party to.</summary>
    public sealed record ClientInvoiceModel(string SiteName, int Number, string Title, string Status, string ClientName, string? Notes,
        IReadOnlyList<InvoiceLineModel> Lines, IReadOnlyList<ClientInvoicePaymentModel> Payments, long Total, long Paid, DateTimeOffset? SentAt,
        long Subtotal = 0, int TaxBasisPoints = 0, long Tax = 0, bool PayOnline = false, long PayAmount = 0, bool PayTest = false, bool IsTest = false,
        ClientShopInvoiceModel? Shop = null);

    /// <summary>A line or a payment as it is sent in to be saved</summary>
    public sealed record InvoiceLineInput(string? Description, int Quantity, long UnitAmount, bool? Taxed = null);
    /// <param name="Deposit">
    /// True for the deposit paid at booking. Its amount and day come from the booking, never from what is sent in.
    /// </param>
    public sealed record InvoicePaymentInput(string? DueOn, long Amount, bool Deposit = false);

    /// <summary>A deposit a client paid when booking, as far as it is still with the photographer</summary>
    public sealed record BookingDeposit(long Amount, DateTimeOffset PaidAt);

    public sealed record InvoicePaymentsFileModel(string FileName, string Text);

    /// <summary>
    /// Invoices: what the lines add up to, what a plan must add up to before it can go out, and where an
    /// invoice stands once payments are recorded. Money is whole cents throughout; nothing here divides.
    /// No I/O except the queries at the foot.
    /// </summary>
    public static class Invoices
    {
        public const string NotFound = "This invoice isn't here any more.";
        public const string DayFormat = "yyyy-MM-dd";

        public static string Day(DateOnly day) => day.ToString(DayFormat, CultureInfo.InvariantCulture);

        public static DateOnly? ParseDay(string? value) =>
            DateOnly.TryParseExact(value, DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) ? day : null;

        public static long TotalOf(IEnumerable<InvoiceLineModel> lines) => lines.Sum(l => l.Quantity * l.UnitAmount);

        /// <summary>The tax on a subtotal at a rate in hundredths of a percent, to the nearest cent (a half goes up)</summary>
        public static long TaxOf(long subtotal, int basisPoints) =>
            basisPoints <= 0 ? 0 : (long)Math.Round(subtotal * (decimal)basisPoints / 10000m, MidpointRounding.AwayFromZero);

        public static IReadOnlyList<InvoiceLineModel> LinesOf(Invoice invoice)
        {
            try
            {
                return JsonSerializer.Deserialize<List<InvoiceLineModel>>(invoice.LinesJson) ?? [];
            }
            catch (JsonException)
            {
                return [];
            }
        }

        /// <summary>What is wrong with the lines, or null. A draft may have none.</summary>
        public static string? LinesProblem(IReadOnlyList<InvoiceLineInput>? lines)
        {
            if (lines == null)
            {
                return null;
            }
            if (lines.Count > Invoice.MaxLines)
            {
                return $"An invoice can have up to {Invoice.MaxLines} lines.";
            }
            foreach (var line in lines)
            {
                var description = line.Description?.Trim() ?? string.Empty;
                if (description.Length is 0 or > Invoice.MaxLineLength)
                {
                    return $"Say what each line is for, in up to {Invoice.MaxLineLength} characters.";
                }
                if (line.Quantity is < 1 or > Invoice.MaxQuantity)
                {
                    return $"A line's quantity is from 1 to {Invoice.MaxQuantity}.";
                }
                if (line.UnitAmount is < 0 or > Invoice.MaxUnitAmount)
                {
                    return $"A line's price is from $0 to {StudioEmails.Money(Invoice.MaxUnitAmount)}.";
                }
            }
            return null;
        }

        /// <summary>What is wrong with the plan as typed, or null. Whether it adds up is asked when it is sent.</summary>
        public static string? PaymentsProblem(IReadOnlyList<InvoicePaymentInput>? payments)
        {
            if (payments == null)
            {
                return null;
            }
            if (payments.Count > Invoice.MaxPayments)
            {
                return $"A payment plan can have up to {Invoice.MaxPayments} payments.";
            }
            if (payments.Count(p => p.Deposit) > 1)
            {
                return "A deposit is counted once.";
            }
            // The deposit's day and amount are the booking's, so nothing typed for it is looked at
            var typed = payments.Where(p => !p.Deposit).ToList();
            if (typed.Any(p => ParseDay(p.DueOn) == null))
            {
                return "Give each payment the day it is due.";
            }
            return typed.Any(p => p.Amount <= 0) ? "Each payment is for more than $0." : null;
        }

        /// <summary>What stops an invoice going out, or null</summary>
        public static string? SendProblem(long total, IReadOnlyList<InvoicePayment> payments)
        {
            if (total <= 0)
            {
                return "Add at least one line with a price, so there is something to pay.";
            }
            if (payments.Count == 0)
            {
                return "Say when it is due.";
            }
            var planned = payments.Sum(p => p.Amount);
            return planned == total ? null
                : $"The payments add up to {StudioEmails.Money(planned)} and the invoice is for {StudioEmails.Money(total)}. They have to match.";
        }

        public static long PaidOf(IEnumerable<InvoicePayment> payments) => payments.Where(p => p.PaidAt != null).Sum(p => p.Amount);

        public static InvoicePaymentModel ToModel(this InvoicePayment payment, long refunded = 0) =>
            new(payment.PaymentId, Day(payment.DueOn), payment.Amount, payment.PaidAt, payment.Method, payment.Note, refunded);

        /// <summary>What was given back in Stripe of each payment made by card, in cents, by payment</summary>
        public static async Task<Dictionary<Guid, long>> RefundsAsync(this ElysianContext context, Guid invoiceId, CancellationToken cancellationToken) =>
            (await context.InvoiceCheckouts.AsNoTracking()
                .Where(c => c.InvoiceId == invoiceId && c.Status == InvoiceCheckoutStatuses.Paid && c.RefundedCents != null)
                .Select(c => new { c.PaymentId, c.RefundedCents }).ToListAsync(cancellationToken))
            .GroupBy(c => c.PaymentId).ToDictionary(g => g.Key, g => g.Sum(c => c.RefundedCents ?? 0));

        /// <summary>
        /// The deposit paid for a booking, online or straight to the photographer, less what was given back
        /// of it. Null when the booking asked for none, isn't confirmed, or all of it was refunded.
        /// </summary>
        public static async Task<BookingDeposit?> DepositAsync(this ElysianContext context, Guid? bookingId, CancellationToken cancellationToken)
        {
            if (bookingId is not { } id)
            {
                return null;
            }
            var booking = await context.SessionBookings.AsNoTracking()
                // A test booking's deposit was never money: no invoice counts it
                .FirstOrDefaultAsync(b => b.SessionBookingId == id && !b.IsTest && b.Status == SessionBookingStatuses.Confirmed, cancellationToken);
            if (booking?.DepositCents is not { } cents || cents <= 0)
            {
                return null;
            }
            if (booking.PaidOutsideAt is { } outside)
            {
                return new BookingDeposit(cents, outside);
            }
            var paid = await context.BookingPayments.AsNoTracking()
                .Where(p => p.SessionBookingId == id && p.Status == BookingPaymentStatuses.Paid)
                .OrderByDescending(p => p.PaidAt).FirstOrDefaultAsync(cancellationToken);
            var kept = paid == null ? 0 : paid.AmountCents - (paid.RefundedCents ?? 0);
            return kept > 0 ? new BookingDeposit(kept, paid!.PaidAt ?? booking.CreatedAt) : null;
        }

        /// <summary>Whether another invoice for the same session already counts its deposit. A withdrawn one doesn't.</summary>
        public static async Task<bool> DepositCountedElsewhereAsync(this ElysianContext context, Invoice invoice, CancellationToken cancellationToken) =>
            invoice.BookingId != null && await (
                from other in context.Invoices
                join payment in context.InvoicePayments on other.InvoiceId equals payment.InvoiceId
                where other.BookingId == invoice.BookingId && other.InvoiceId != invoice.InvoiceId && other.Status != InvoiceStatuses.Void
                    && payment.Method == InvoicePaymentMethods.Deposit
                select payment.PaymentId).AnyAsync(cancellationToken);

        public static InvoiceSummaryModel ToSummary(this Invoice invoice, StudioContact? contact, IReadOnlyList<InvoicePayment> payments) =>
            new(invoice.InvoiceId, invoice.Number, invoice.Title, invoice.Status, invoice.ContactId, invoice.ClientName ?? contact?.Name ?? string.Empty,
                invoice.ClientEmail ?? contact?.Email ?? string.Empty, invoice.Total, PaidOf(payments),
                payments.Where(p => p.PaidAt == null).OrderBy(p => p.DueOn).Select(p => Day(p.DueOn)).FirstOrDefault(), invoice.SentAt, invoice.ModifiedAt, invoice.IsTest);

        public static async Task<Invoice> InvoiceAsync(this ElysianContext context, Guid invoiceId, CancellationToken cancellationToken) =>
            await context.Invoices.FirstOrDefaultAsync(i => i.InvoiceId == invoiceId, cancellationToken) ?? throw new NotFoundException(NotFound);

        public static async Task<List<InvoicePayment>> PaymentsAsync(this ElysianContext context, Guid invoiceId, CancellationToken cancellationToken) =>
            await context.InvoicePayments.Where(p => p.InvoiceId == invoiceId).OrderBy(p => p.Position).ToListAsync(cancellationToken);

        public static async Task<bool> CanSendAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            await context.TenantDomains.AnyAsync(d => d.Status == TenantDomainStatuses.Active, cancellationToken);

        /// <param name="zone">The site's own time zone, for the day of the session the invoice is for</param>
        public static async Task<InvoiceModel> ToInvoiceModelAsync(this ElysianContext context, Invoice invoice, CancellationToken cancellationToken, TimeZoneInfo? zone = null)
        {
            // The session it is for, so a payment can be asked for so many days before it. One that was declined, cancelled or ran out has no day to count from.
            var session = invoice.BookingId is { } bookingId
                ? await context.SessionBookings.AsNoTracking()
                    .Where(b => b.SessionBookingId == bookingId && !SessionBookingStatuses.Ended.Contains(b.Status))
                    .Select(b => new { b.Start, b.SessionName }).FirstOrDefaultAsync(cancellationToken)
                : null;
            var contact = await context.StudioContacts.AsNoTracking().FirstOrDefaultAsync(c => c.ContactId == invoice.ContactId, cancellationToken);
            var payments = await context.PaymentsAsync(invoice.InvoiceId, cancellationToken);
            var refunds = await context.RefundsAsync(invoice.InvoiceId, cancellationToken);
            var disputes = (await context.InvoiceCheckouts.AsNoTracking().Where(c => c.InvoiceId == invoice.InvoiceId && c.StripeDisputeId != null)
                .Select(c => new { c.PaymentId, c.DisputeStatus }).ToListAsync(cancellationToken)).ToLookup(c => c.PaymentId, c => c.DisputeStatus);
            var sums = invoice.SumsOf();
            // Offered while it can still be put in the plan (a draft), and shown for as long as the plan holds it
            var deposit = invoice.Status == InvoiceStatuses.Draft && !await context.DepositCountedElsewhereAsync(invoice, cancellationToken)
                ? await context.DepositAsync(invoice.BookingId, cancellationToken) : null;
            return new InvoiceModel(invoice.InvoiceId, invoice.Number, invoice.Title, invoice.Status, invoice.ContactId, invoice.ClientName ?? contact?.Name ?? string.Empty,
                invoice.ClientEmail ?? contact?.Email ?? string.Empty, invoice.BookingId, invoice.Notes, LinesOf(invoice),
                [.. payments.Select(p => p.ToModel(refunds.GetValueOrDefault(p.PaymentId)) with { Dispute = disputes[p.PaymentId].FirstOrDefault() })],
                invoice.Total, PaidOf(payments), invoice.SentAt, invoice.ViewedAt, invoice.PaidAt, invoice.VoidedAt, invoice.ModifiedAt,
                await context.CanSendAsync(cancellationToken),
                sums.Subtotal, invoice.TaxBasisPoints, sums.Tax,
                session == null ? null : Day(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(session.Start, zone ?? TimeZoneInfo.Utc).Date)), session?.SessionName,
                Refunded: refunds.Values.Sum(), Deposit: deposit?.Amount, IsTest: invoice.IsTest,
                Shop: await context.ToShopModelAsync(invoice, cancellationToken));
        }

        public static async Task<InvoicesModel> ToInvoicesModelAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            // Test invoices first, while there are any: they are what the owner is looking at, and they go when the site goes live
            var invoices = await context.Invoices.AsNoTracking().OrderByDescending(i => i.IsTest).ThenByDescending(i => i.Number).Take(500).ToListAsync(cancellationToken);
            var ids = invoices.Select(i => i.InvoiceId).ToList();
            var payments = (await context.InvoicePayments.AsNoTracking().Where(p => ids.Contains(p.InvoiceId)).ToListAsync(cancellationToken)).ToLookup(p => p.InvoiceId);
            var contactIds = invoices.Select(i => i.ContactId).Distinct().ToList();
            var contacts = await context.StudioContacts.AsNoTracking().Where(c => contactIds.Contains(c.ContactId)).ToDictionaryAsync(c => c.ContactId, cancellationToken);
            var items = invoices.Select(i => i.ToSummary(contacts.GetValueOrDefault(i.ContactId), [.. payments[i.InvoiceId]])).ToList();
            return new InvoicesModel(items, items.Where(i => i.Status == InvoiceStatuses.Sent && !i.IsTest).Sum(i => i.Total - i.Paid), await context.CanSendAsync(cancellationToken));
        }
    }
}
