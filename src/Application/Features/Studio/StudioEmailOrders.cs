using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Studio
{
    /// <summary>
    /// The emails about what a shop sold: after an order is completed, and before and after an appointment,
    /// each at ten in the morning on its location's own clock. An order waits for the shop to say it was
    /// collected or delivered, which only the shop knows; an appointment is over when its time is.
    /// </summary>
    public static partial class StudioEmailReasons
    {
        /// <summary>When one step's email about one order goes, or null when that order gets none from it</summary>
        private static DateTimeOffset? TimeFor(EmailStep step, ShopOrder order)
        {
            var zone = StudioEmailTimes.Find(order.TimeZone) ?? TimeZoneInfo.Utc;
            if (step.EnabledAt is not { } on)
            {
                return null;
            }
            switch (step.Trigger)
            {
                case EmailTriggers.OrderAfter:
                    return order.Method != ShopMethods.Service && order.Status == ShopOrderStatuses.Completed && order.CompletedAt is { } completed && completed >= on
                        ? After(completed) : null;
                case EmailTriggers.AppointmentBefore:
                {
                    if (order.Method != ShopMethods.Service || order.WindowStart is not { } start)
                    {
                        return null;
                    }
                    // Not one booked after its day had gone: its confirmation has only just arrived, and the day
                    // before has a reminder of its own
                    var due = StudioEmailTimes.MorningOf(StudioEmailTimes.DayOf(start, zone).AddDays(-step.Days), zone);
                    return due >= on && due >= (order.PaidAt ?? order.CreatedAt) ? due : null;
                }
                case EmailTriggers.AppointmentAfter:
                    return order.Method == ShopMethods.Service && (order.WindowEnd ?? order.WindowStart) is { } end && end >= on ? After(end) : null;
                default:
                    return null;
            }

            DateTimeOffset After(DateTimeOffset at) =>
                StudioEmailTimes.Later(StudioEmailTimes.MorningOf(StudioEmailTimes.DayOf(at, zone).AddDays(step.Days), zone), at);
        }

        /// <summary>Paid for, real, and not paid back in full</summary>
        private static bool Stands(ShopOrder order) =>
            ShopOrderStatuses.Paid.Contains(order.Status) && !order.IsTest && !string.IsNullOrWhiteSpace(order.CustomerEmail)
            && !(order.PaidCents > 0 && order.RefundedCents >= order.PaidCents);

        public static async Task<List<StudioEmail>> OrderRowsAsync(ElysianContext context, IReadOnlyList<EmailStep> steps, DateTimeOffset now,
            Func<EmailStep, string, DateTimeOffset, string, string, StudioEmail> row, CancellationToken cancellationToken)
        {
            var wanted = new List<StudioEmail>();
            var about = steps.Where(s => EmailTriggers.Orders.Contains(s.Trigger)).ToList();
            if (about.Count == 0)
            {
                return wanted;
            }

            var longest = about.Where(s => s.Trigger != EmailTriggers.AppointmentBefore).Select(s => s.Days).DefaultIfEmpty(0).Max();
            var from = now.AddDays(-longest - 3);
            var paid = ShopOrderStatuses.Paid;
            var orders = await context.ShopOrders.AsNoTracking()
                .Where(o => paid.Contains(o.Status) && !o.IsTest
                    && (o.Method == ShopMethods.Service ? o.WindowStart >= from : o.Status == ShopOrderStatuses.Completed && o.CompletedAt >= from))
                .ToListAsync(cancellationToken);
            foreach (var order in orders.Where(Stands))
            {
                foreach (var step in about)
                {
                    if (TimeFor(step, order) is not { } due || due < now.AddDays(-2) || (step.Trigger == EmailTriggers.AppointmentBefore && order.WindowStart <= now)
                        // Written once it is over, as a session's is: until then it may still be called off
                        || (step.Trigger == EmailTriggers.AppointmentAfter && (order.WindowEnd ?? order.WindowStart) > now))
                    {
                        continue;
                    }
                    var email = row(step, $"o:{order.ShopOrderId:N}", due, order.CustomerEmail, order.CustomerName);
                    email.RefId = order.ShopOrderId;
                    wanted.Add(email);
                }
            }
            return wanted;
        }

        private static async Task<EmailReason> CheckOrderAsync(ElysianContext context, StudioEmail row, EmailStep step, DateTimeOffset now, Dictionary<string, string> values,
            CancellationToken cancellationToken)
        {
            var order = await context.ShopOrders.AsNoTracking().Include(o => o.Lines).FirstOrDefaultAsync(o => o.ShopOrderId == row.RefId, cancellationToken);
            if (order == null || !Stands(order) || TimeFor(step, order) is not { } due)
            {
                return new EmailReason(Skip: StudioEmailSweep.ReasonGone);
            }
            if (due > now.AddMinutes(5))
            {
                // The appointment moved, the order was reopened and finished again, or the step's days changed
                return new EmailReason(MovedTo: due);
            }
            if (row.Trigger == EmailTriggers.AppointmentBefore ? order.WindowStart <= now : now - due > TimeSpan.FromDays(3))
            {
                return new EmailReason(Skip: StudioEmailSweep.TooLate);
            }

            if (order.Method == ShopMethods.Service)
            {
                values.WithAppointment(order.Lines.OrderBy(l => l.SortOrder).FirstOrDefault()?.Name ?? "appointment",
                    order.ServiceAt == ShopServicePlaces.Customer ? "your address" : order.LocationName,
                    order.WindowStart!.Value, StudioEmailTimes.Find(order.TimeZone) ?? TimeZoneInfo.Utc);
            }
            values[StudioEmails.OrderNumber] = order.Number.ToString(System.Globalization.CultureInfo.InvariantCulture);
            values[StudioEmails.LocationName] = order.Method == ShopMethods.Service ? values[StudioEmails.LocationName] : order.LocationName;
            return new EmailReason(values);
        }
    }
}
