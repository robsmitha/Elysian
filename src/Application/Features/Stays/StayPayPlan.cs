using Elysian.Domain.Data;
using Elysian.Infrastructure.Settings;

namespace Elysian.Application.Features.Stays
{
    /// <summary>When a stay is paid for: everything now, or a part now and the rest on a day before the guest arrives</summary>
    /// <param name="DueNowCents">What the first payment is, with the security deposit when it is the only payment</param>
    /// <param name="LaterCents">What is left for the second, with the security deposit; 0 when there is none</param>
    /// <param name="LaterDueOn">The day the rest is due, where the property is; null when there is no second payment</param>
    /// <param name="SecurityDepositCents">The security deposit inside those amounts: always in the last payment</param>
    public sealed record StayPayPlan(long DueNowCents, long LaterCents, DateOnly? LaterDueOn, long SecurityDepositCents = 0)
    {
        /// <summary>What the first payment is towards the stay itself</summary>
        public long StayNowCents => LaterDueOn == null ? DueNowCents - SecurityDepositCents : DueNowCents;

        /// <summary>
        /// A pure function of the site's settings, the total and the dates. A stay is paid in two parts only
        /// when the site is set that way, the day the rest would be due is still ahead, and each part is an
        /// amount a card can be charged. Otherwise everything is paid at once.
        /// </summary>
        /// <param name="today">Today's date where the property is</param>
        /// <param name="securityDepositCents">Taken with the last payment, on top of the stay's price</param>
        public static StayPayPlan For(StaySettings settings, long totalCents, DateOnly checkIn, DateOnly today, long securityDepositCents = 0)
        {
            var deposit = Math.Max(0, securityDepositCents);
            var all = new StayPayPlan(totalCents + deposit, 0, null, deposit);
            if (StayPaySchedules.Normalize(settings.PaySchedule) != StayPaySchedules.Split)
            {
                return all;
            }

            var percent = Math.Clamp(settings.DepositPercent, StaySettings.MinDepositPercent, StaySettings.MaxDepositPercent);
            var days = Math.Clamp(settings.BalanceDaysBefore, StaySettings.MinBalanceDays, StaySettings.MaxBalanceDays);
            var dueOn = checkIn.AddDays(-days);
            if (dueOn <= today)
            {
                // Booked inside the window: there is no later to pay the rest in
                return all;
            }

            // Whole cents, a half rounded up, so the two parts always add up to the total exactly
            var now = (totalCents * percent + 50) / 100;
            var later = totalCents - now;
            return StayPayments.Payable(now) && StayPayments.Payable(later + deposit) ? new StayPayPlan(now, later + deposit, dueOn, deposit) : all;
        }

        /// <summary>
        /// What a guest pays if they pay this moment, and which kind of payment it is: the first part, the
        /// rest, or everything. The security deposit rides on whichever payment is the last. Null when
        /// nothing is owed.
        /// </summary>
        /// <returns>The whole amount to charge, its kind, and how much of it is the security deposit</returns>
        public static (long Cents, string Kind, long SecurityDepositCents)? DueFrom(StayBooking booking, DateOnly today)
        {
            var owed = Math.Max(0, booking.TotalCents - booking.NetPaidCents());
            var deposit = Math.Max(0, booking.SecurityDepositCents - booking.DepositPaidCents);
            if (owed + deposit <= 0)
            {
                return null;
            }
            if (booking.PaidCents > 0)
            {
                return (owed + deposit, StayPaymentKinds.Balance, deposit);
            }
            // The day the rest was due has come before the first payment was made: everything at once
            return booking.BalanceDueOn is { } dueOn && today < dueOn && booking.DueNowCents > 0 && booking.DueNowCents < booking.TotalCents
                ? (booking.DueNowCents, StayPaymentKinds.Deposit, 0)
                : (owed + deposit, StayPaymentKinds.Full, deposit);
        }
    }
}
