using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Sites;
using Elysian.Domain.Platforms;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Studio
{
    /// <summary>The reminders about a contract or a payment: which are wanted, and whether one still holds</summary>
    public static partial class StudioEmailReasons
    {
        public static async Task<List<StudioEmail>> DocumentRowsAsync(ElysianContext context, IReadOnlyList<EmailStep> steps, DateTimeOffset now,
            Func<EmailStep, string, DateTimeOffset, string, string, StudioEmail> row, CancellationToken cancellationToken)
        {
            var wanted = new List<StudioEmail>();
            var unsigned = steps.Where(s => s.Trigger == EmailTriggers.ContractUnsigned).ToList();
            if (unsigned.Count > 0)
            {
                var contracts = await context.Contracts.AsNoTracking()
                    .Where(c => !c.IsTest && (c.Status == ContractStatuses.Sent || c.Status == ContractStatuses.Viewed) && c.SentAt != null)
                    .ToListAsync(cancellationToken);
                foreach (var step in unsigned)
                {
                    // Only a contract sent after the step was turned on, and only while its reminder's day is near
                    wanted.AddRange(contracts.Where(c => c.SentAt >= step.EnabledAt && c.SentAt.Value.AddDays(step.Days) >= now.AddDays(-2)).Select(c =>
                    {
                        var email = row(step, $"c:{c.ContractId:N}", c.SentAt!.Value.AddDays(step.Days), c.ClientEmail!, c.ClientName!);
                        email.RefId = c.ContractId;
                        email.ContactId = c.ContactId;
                        return email;
                    }));
                }
            }
            wanted.AddRange(await PaymentRowsAsync(context, steps, now, row, cancellationToken));
            return wanted;
        }

        private static async Task<EmailReason> CheckDocumentAsync(ElysianContext context, StudioEmail row, EmailStep step, DateTimeOffset now,
            Dictionary<string, string> values, TimeZoneInfo zone, CancellationToken cancellationToken)
        {
            if (row.Trigger != EmailTriggers.ContractUnsigned)
            {
                return await CheckPaymentAsync(context, row, step, now, values, zone, cancellationToken);
            }
            var contract = await context.Contracts.AsNoTracking().FirstOrDefaultAsync(c => c.ContractId == row.RefId, cancellationToken);
            if (contract == null || contract.Status is not (ContractStatuses.Sent or ContractStatuses.Viewed))
            {
                return new EmailReason(Skip: StudioEmailSweep.ReasonGone);
            }
            if (now - row.DueAt > TimeSpan.FromDays(3))
            {
                return new EmailReason(Skip: StudioEmailSweep.TooLate);
            }
            if (contract.StayBookingId is { } stayId)
            {
                var stay = await context.StayBookings.AsNoTracking().FirstOrDefaultAsync(b => b.StayBookingId == stayId, cancellationToken);
                if (stay == null || stay.Status != StayBookingStatuses.Confirmed || stay.CheckOut < DateOnly.FromDateTime(now.UtcDateTime))
                {
                    return new EmailReason(Skip: StudioEmailSweep.ReasonGone);
                }
                var place = await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == stay.StayPropertyId, cancellationToken);
                values.WithStay(stay.PropertyName, stay.CheckIn, stay.CheckOut, place?.CheckInTime, place?.CheckOutTime);
            }
            values[StudioEmails.DocumentName] = contract.Title;
            return new EmailReason(values, Button: async ct =>
            {
                // A link can't be rebuilt from what is kept, so a reminder carries a new one
                var site = await context.PrimaryUrlAsync(ct);
                return site == null ? null
                    : new EmailButton("Read and sign", $"{site}{context.PagePath(StudioPartNames.Contracts)}#{context.NewLink(ClientLinkKinds.Contract, contract.ContractId, now.AddDays(Contract.DaysToSign))}");
            });
        }
    }
}
