using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Sites;
using Elysian.Domain.Platforms;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Studio
{
    /// <summary>The reminders about a payment that is coming due or late</summary>
    public static partial class StudioEmailReasons
    {
        /// <summary>A payment's day has no time of its own: a reminder counts from noon UTC and is held to the site's sending hours</summary>
        private static DateTimeOffset MomentOf(DateOnly day) => new(day.ToDateTime(new TimeOnly(12, 0)), TimeSpan.Zero);

        private static async Task<List<StudioEmail>> PaymentRowsAsync(ElysianContext context, IReadOnlyList<EmailStep> steps, DateTimeOffset now,
            Func<EmailStep, string, DateTimeOffset, string, string, StudioEmail> row, CancellationToken cancellationToken)
        {
            var wanted = new List<StudioEmail>();
            var about = steps.Where(s => s.Trigger is EmailTriggers.PaymentDue or EmailTriggers.PaymentLate).ToList();
            if (about.Count == 0)
            {
                return wanted;
            }
            // Every unpaid payment of an invoice that is with its client
            var unpaid = await (from payment in context.InvoicePayments.AsNoTracking()
                                join invoice in context.Invoices.AsNoTracking() on payment.InvoiceId equals invoice.InvoiceId
                                // A test invoice is never chased: nothing is owed on it
                                where invoice.Status == InvoiceStatuses.Sent && payment.PaidAt == null && !invoice.IsTest
                                select new { payment, invoice }).ToListAsync(cancellationToken);
            foreach (var step in about)
            {
                foreach (var item in unpaid)
                {
                    var dueAt = MomentOf(item.payment.DueOn).AddDays(step.Trigger == EmailTriggers.PaymentDue ? -step.Days : step.Days);
                    // Only a reminder whose moment comes after both the step was turned on and the invoice went out
                    if (dueAt < step.EnabledAt || dueAt < item.invoice.SentAt || dueAt < now.AddDays(-2))
                    {
                        continue;
                    }
                    var email = row(step, $"p:{item.payment.PaymentId:N}", dueAt, item.invoice.ClientEmail!, item.invoice.ClientName!);
                    email.RefId = item.payment.PaymentId;
                    email.ContactId = item.invoice.ContactId;
                    wanted.Add(email);
                }
            }
            return wanted;
        }

        private static async Task<EmailReason> CheckPaymentAsync(ElysianContext context, StudioEmail row, EmailStep step, DateTimeOffset now,
            Dictionary<string, string> values, TimeZoneInfo zone, CancellationToken cancellationToken)
        {
            var payment = await context.InvoicePayments.AsNoTracking().FirstOrDefaultAsync(p => p.PaymentId == row.RefId, cancellationToken);
            var invoice = payment == null ? null : await context.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.InvoiceId == payment.InvoiceId, cancellationToken);
            // Paid, withdrawn or gone since the reminder was planned
            if (payment == null || invoice == null || payment.PaidAt != null || invoice.Status != InvoiceStatuses.Sent)
            {
                return new EmailReason(Skip: StudioEmailSweep.ReasonGone);
            }
            if (now - row.DueAt > TimeSpan.FromDays(3))
            {
                return new EmailReason(Skip: StudioEmailSweep.TooLate);
            }
            values[StudioEmails.DocumentName] = invoice.Title;
            values[StudioEmails.Amount] = StudioEmails.Money(payment.Amount);
            values[StudioEmails.DueDate] = StudioEmails.Day(payment.DueOn);
            return new EmailReason(values, Button: async ct =>
            {
                // A link can't be rebuilt from what is kept, so a reminder carries a new one
                var site = await context.PrimaryUrlAsync(ct);
                return site == null ? null
                    : new EmailButton("See the invoice", $"{site}{context.PagePath(StudioPartNames.Invoices)}#{context.NewLink(ClientLinkKinds.Invoice, invoice.InvoiceId, now.AddDays(Invoice.DaysLinkWorks))}");
            });
        }
    }
}
