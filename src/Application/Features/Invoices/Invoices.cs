using System.Globalization;
using System.Text.Json;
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
    public sealed record InvoiceLineModel(string Description, int Quantity, long UnitAmount);

    /// <param name="DueOn">The day it is due, as yyyy-MM-dd</param>
    /// <param name="Amount">In cents</param>
    public sealed record InvoicePaymentModel(Guid PaymentId, string DueOn, long Amount, DateTimeOffset? PaidAt, string? Method, string? Note);

    /// <param name="Paid">How much of it has been recorded as paid, in cents</param>
    /// <param name="NextDueOn">When the earliest unpaid payment is due, as yyyy-MM-dd</param>
    public sealed record InvoiceSummaryModel(Guid InvoiceId, int Number, string Title, string Status, Guid ContactId, string ClientName, string ClientEmail,
        long Total, long Paid, string? NextDueOn, DateTimeOffset? SentAt, DateTimeOffset ModifiedAt);

    public sealed record InvoiceModel(Guid InvoiceId, int Number, string Title, string Status, Guid ContactId, string ClientName, string ClientEmail, Guid? BookingId,
        string? Notes, IReadOnlyList<InvoiceLineModel> Lines, IReadOnlyList<InvoicePaymentModel> Payments, long Total, long Paid,
        DateTimeOffset? SentAt, DateTimeOffset? ViewedAt, DateTimeOffset? PaidAt, DateTimeOffset? VoidedAt, DateTimeOffset ModifiedAt, bool CanSend,
        long Subtotal = 0, int TaxBasisPoints = 0, long Tax = 0, string? SessionOn = null, string? SessionName = null,
        string OnlinePayments = InvoiceOnlineModes.Off);

    /// <param name="Outstanding">What is with clients and not yet paid, in cents</param>
    public sealed record InvoicesModel(IReadOnlyList<InvoiceSummaryModel> Items, long Outstanding, bool CanSend);

    /// <summary>One payment as the client sees it: no note, no method</summary>
    public sealed record ClientInvoicePaymentModel(string DueOn, long Amount, bool Paid);

    /// <summary>An invoice as the client's page shows it. Nothing here but what the client is party to.</summary>
    public sealed record ClientInvoiceModel(string SiteName, int Number, string Title, string Status, string ClientName, string? Notes,
        IReadOnlyList<InvoiceLineModel> Lines, IReadOnlyList<ClientInvoicePaymentModel> Payments, long Total, long Paid, DateTimeOffset? SentAt,
        long Subtotal = 0, int TaxBasisPoints = 0, long Tax = 0, bool PayOnline = false, long PayAmount = 0, bool PayTest = false);

    /// <summary>A line or a payment as it is sent in to be saved</summary>
    public sealed record InvoiceLineInput(string? Description, int Quantity, long UnitAmount);
    public sealed record InvoicePaymentInput(string? DueOn, long Amount);

    /// <summary>
    /// Invoices: what the lines add up to, what a plan must add up to before it can go out, and where an
    /// invoice stands once payments are recorded. Money is whole cents throughout; nothing here divides.
    /// No I/O except the queries at the foot.
    /// </summary>
    public static class Invoices
    {
        public const string PagePath = "/client/invoice";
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
            if (payments.Any(p => ParseDay(p.DueOn) == null))
            {
                return "Give each payment the day it is due.";
            }
            return payments.Any(p => p.Amount <= 0) ? "Each payment is for more than $0." : null;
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

        public static InvoicePaymentModel ToModel(this InvoicePayment payment) =>
            new(payment.PaymentId, Day(payment.DueOn), payment.Amount, payment.PaidAt, payment.Method, payment.Note);

        public static InvoiceSummaryModel ToSummary(this Invoice invoice, StudioContact? contact, IReadOnlyList<InvoicePayment> payments) =>
            new(invoice.InvoiceId, invoice.Number, invoice.Title, invoice.Status, invoice.ContactId, invoice.ClientName ?? contact?.Name ?? string.Empty,
                invoice.ClientEmail ?? contact?.Email ?? string.Empty, invoice.Total, PaidOf(payments),
                payments.Where(p => p.PaidAt == null).OrderBy(p => p.DueOn).Select(p => Day(p.DueOn)).FirstOrDefault(), invoice.SentAt, invoice.ModifiedAt);

        public static async Task<Invoice> InvoiceAsync(this ElysianContext context, Guid invoiceId, CancellationToken cancellationToken) =>
            await context.Invoices.FirstOrDefaultAsync(i => i.InvoiceId == invoiceId, cancellationToken) ?? throw new NotFoundException(NotFound);

        public static async Task<List<InvoicePayment>> PaymentsAsync(this ElysianContext context, Guid invoiceId, CancellationToken cancellationToken) =>
            await context.InvoicePayments.Where(p => p.InvoiceId == invoiceId).OrderBy(p => p.Position).ToListAsync(cancellationToken);

        public static async Task<bool> CanSendAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            await context.TenantDomains.AnyAsync(d => d.Status == TenantDomainStatuses.Active, cancellationToken);

        /// <param name="zone">The site's own time zone, for the day of the session the invoice is for</param>
        public static async Task<InvoiceModel> ToInvoiceModelAsync(this ElysianContext context, Invoice invoice, CancellationToken cancellationToken, TimeZoneInfo? zone = null)
        {
            // The session it is for, so a payment can be asked for so many days before it. One that was declined or ran out has no day to count from.
            var session = invoice.BookingId is { } bookingId
                ? await context.SessionBookings.AsNoTracking()
                    .Where(b => b.SessionBookingId == bookingId && b.Status != SessionBookingStatuses.Declined && b.Status != SessionBookingStatuses.Expired)
                    .Select(b => new { b.Start, b.SessionName }).FirstOrDefaultAsync(cancellationToken)
                : null;
            var contact = await context.StudioContacts.AsNoTracking().FirstOrDefaultAsync(c => c.ContactId == invoice.ContactId, cancellationToken);
            var payments = await context.PaymentsAsync(invoice.InvoiceId, cancellationToken);
            return new InvoiceModel(invoice.InvoiceId, invoice.Number, invoice.Title, invoice.Status, invoice.ContactId, invoice.ClientName ?? contact?.Name ?? string.Empty,
                invoice.ClientEmail ?? contact?.Email ?? string.Empty, invoice.BookingId, invoice.Notes, LinesOf(invoice), [.. payments.Select(p => p.ToModel())],
                invoice.Total, PaidOf(payments), invoice.SentAt, invoice.ViewedAt, invoice.PaidAt, invoice.VoidedAt, invoice.ModifiedAt,
                await context.CanSendAsync(cancellationToken),
                invoice.Total - TaxOf(TotalOf(LinesOf(invoice)), invoice.TaxBasisPoints), invoice.TaxBasisPoints, TaxOf(TotalOf(LinesOf(invoice)), invoice.TaxBasisPoints),
                session == null ? null : Day(DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(session.Start, zone ?? TimeZoneInfo.Utc).Date)), session?.SessionName);
        }

        public static async Task<InvoicesModel> ToInvoicesModelAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            var invoices = await context.Invoices.AsNoTracking().OrderByDescending(i => i.Number).Take(500).ToListAsync(cancellationToken);
            var ids = invoices.Select(i => i.InvoiceId).ToList();
            var payments = (await context.InvoicePayments.AsNoTracking().Where(p => ids.Contains(p.InvoiceId)).ToListAsync(cancellationToken)).ToLookup(p => p.InvoiceId);
            var contactIds = invoices.Select(i => i.ContactId).Distinct().ToList();
            var contacts = await context.StudioContacts.AsNoTracking().Where(c => contactIds.Contains(c.ContactId)).ToDictionaryAsync(c => c.ContactId, cancellationToken);
            var items = invoices.Select(i => i.ToSummary(contacts.GetValueOrDefault(i.ContactId), [.. payments[i.InvoiceId]])).ToList();
            return new InvoicesModel(items, items.Where(i => i.Status == InvoiceStatuses.Sent).Sum(i => i.Total - i.Paid), await context.CanSendAsync(cancellationToken));
        }
    }
}
