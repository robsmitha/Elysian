using Elysian.Application.Features.Contracts;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Studio
{
    /// <summary>
    /// The emails about a stay: before check-in, before checkout and after it, each at ten in the morning on
    /// the property's own clock. Only for a stay that is confirmed and real. Dates read from another site's
    /// calendar are blocks with no guest, so nobody is written to about them.
    ///
    /// Planning and sending ask the same question of the same code, so what is planned is what goes.
    /// </summary>
    public static partial class StudioEmailReasons
    {
        public const string PropertyHasItsOwn = "This property has an email of its own for this.";

        /// <summary>Shown beside an email that is waiting; the second also says its owner has been told, so they are told once</summary>
        public const string Held = "Waiting for their agreement to be signed.";
        public const string HeldAndTold = "Waiting for their agreement to be signed. You have been told.";

        /// <summary>How long an email held for a signature waits before it is looked at again: the next sweep</summary>
        private static readonly TimeSpan LookAgain = TimeSpan.FromMinutes(10);

        /// <summary>When one step's email about one stay goes, or null when that stay gets none from it</summary>
        /// <param name="Late">Its ordinary day had gone by the time the stay was booked (or, for checkout, before the guest arrived)</param>
        private sealed record StayTime(DateTimeOffset Due, bool Late);

        private static StayTime? TimeFor(EmailStep step, StayBooking booking, StayProperty? property)
        {
            var zone = StudioEmailTimes.Find(property?.TimeZone) ?? TimeZoneInfo.Utc;
            var arrives = StudioEmailTimes.Moment(booking.CheckIn, property?.CheckInTime ?? new TimeOnly(15, 0), zone);
            var leaves = StudioEmailTimes.Moment(booking.CheckOut, property?.CheckOutTime ?? new TimeOnly(11, 0), zone);
            var booked = booking.ConfirmedAt ?? booking.CreatedAt;
            if (step.EnabledAt is not { } on)
            {
                return null;
            }

            if (step.Trigger == EmailTriggers.StayAfter)
            {
                var after = StudioEmailTimes.Later(StudioEmailTimes.MorningOf(booking.CheckOut.AddDays(step.Days), zone), leaves);
                // Nothing for a stay that was over before the step was on, or before it was written down here
                return leaves >= on && leaves >= booked ? new StayTime(after, false) : null;
            }

            var day = step.Trigger == EmailTriggers.StayBefore ? booking.CheckIn : booking.CheckOut;
            var ordinary = StudioEmailTimes.MorningOf(day.AddDays(-step.Days), zone);
            // Directions matter most to a guest who books the night before, so a late one goes at once. A
            // checkout email is held until the guest has arrived.
            var earliest = step.Trigger == EmailTriggers.StayBefore ? booked : StudioEmailTimes.Later(booked, arrives);
            var due = StudioEmailTimes.Later(ordinary, earliest);
            var over = step.Trigger == EmailTriggers.StayBefore ? arrives : leaves;
            return due >= on && due < over ? new StayTime(due, ordinary < earliest) : null;
        }

        /// <summary>
        /// The steps of one trigger a stay is written to by. A property's own take the place of the general
        /// ones: two sets of directions is a guest at the wrong door. And of several whose day had already
        /// gone, only the one nearest to the day goes, not all of them at once.
        /// </summary>
        private static IEnumerable<(EmailStep Step, DateTimeOffset Due)> StepsFor(IEnumerable<EmailStep> ofOneTrigger, StayBooking booking, StayProperty? property)
        {
            var timed = ofOneTrigger
                .Where(s => s.StayPropertyId == null || s.StayPropertyId == booking.StayPropertyId)
                .Select(s => (Step: s, Time: TimeFor(s, booking, property)))
                .Where(s => s.Time != null)
                .ToList();
            if (timed.Any(s => s.Step.StayPropertyId != null))
            {
                timed = [.. timed.Where(s => s.Step.StayPropertyId != null)];
            }
            var nearest = timed.Where(s => s.Time!.Late).OrderBy(s => s.Step.Days).ThenBy(s => s.Step.StepId).Select(s => (Guid?)s.Step.StepId).FirstOrDefault();
            return timed.Where(s => !s.Time!.Late || s.Step.StepId == nearest).Select(s => (s.Step, s.Time!.Due));
        }

        /// <summary>Confirmed, real, with someone to write to, and not paid back in full</summary>
        private static bool Stands(StayBooking booking) =>
            booking.Status == StayBookingStatuses.Confirmed && !booking.IsTest && !string.IsNullOrWhiteSpace(booking.GuestEmail)
            && !(booking.PaidCents > 0 && booking.RefundedCents >= booking.PaidCents);

        public static async Task<List<StudioEmail>> StayRowsAsync(ElysianContext context, IReadOnlyList<EmailStep> steps, DateTimeOffset now,
            Func<EmailStep, string, DateTimeOffset, string, string, StudioEmail> row, CancellationToken cancellationToken)
        {
            var wanted = new List<StudioEmail>();
            var about = steps.Where(s => EmailTriggers.Stays.Contains(s.Trigger)).ToList();
            if (about.Count == 0)
            {
                return wanted;
            }

            var longest = about.Where(s => s.Trigger == EmailTriggers.StayAfter).Select(s => s.Days).DefaultIfEmpty(0).Max();
            var from = DateOnly.FromDateTime(now.UtcDateTime).AddDays(-longest - 3);
            var bookings = (await context.StayBookings.AsNoTracking()
                .Where(b => b.Status == StayBookingStatuses.Confirmed && !b.IsTest && b.GuestEmail != null && b.CheckOut >= from)
                .ToListAsync(cancellationToken)).Where(Stands).ToList();
            var ids = bookings.Select(b => b.StayPropertyId).Distinct().ToList();
            var properties = await context.StayProperties.AsNoTracking().Where(p => ids.Contains(p.StayPropertyId)).ToDictionaryAsync(p => p.StayPropertyId, cancellationToken);

            foreach (var booking in bookings)
            {
                foreach (var trigger in about.GroupBy(s => s.Trigger))
                {
                    foreach (var (step, due) in StepsFor(trigger, booking, properties.GetValueOrDefault(booking.StayPropertyId)))
                    {
                        // Its moment went by while nothing was running: too old to send now
                        if (due < now.AddDays(-2))
                        {
                            continue;
                        }
                        var email = row(step, $"s:{booking.StayBookingId:N}", due, booking.GuestEmail!, booking.GuestName);
                        email.RefId = booking.StayBookingId;
                        wanted.Add(email);
                    }
                }
            }
            return wanted;
        }

        private static async Task<EmailReason> CheckStayAsync(ElysianContext context, StudioEmail row, EmailStep step, DateTimeOffset now, Dictionary<string, string> values,
            bool holdArrival, CancellationToken cancellationToken)
        {
            var booking = await context.StayBookings.AsNoTracking().FirstOrDefaultAsync(b => b.StayBookingId == row.RefId, cancellationToken);
            if (booking == null || !Stands(booking) || (step.StayPropertyId != null && step.StayPropertyId != booking.StayPropertyId))
            {
                return new EmailReason(Skip: StudioEmailSweep.ReasonGone);
            }

            var property = await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == booking.StayPropertyId, cancellationToken);
            if (TimeFor(step, booking, property) is not { } time)
            {
                return new EmailReason(Skip: StudioEmailSweep.TooLate);
            }
            // The property was given an email of its own after this one was planned
            if (step.StayPropertyId == null)
            {
                var own = await context.EmailSteps.AsNoTracking()
                    .Where(s => s.Enabled && s.Trigger == step.Trigger && s.StayPropertyId == booking.StayPropertyId).ToListAsync(cancellationToken);
                if (own.Any(s => TimeFor(s, booking, property) != null))
                {
                    return new EmailReason(Skip: PropertyHasItsOwn);
                }
            }
            if (time.Due > now.AddMinutes(5))
            {
                return new EmailReason(MovedTo: time.Due);
            }

            var zone = StudioEmailTimes.Find(property?.TimeZone) ?? TimeZoneInfo.Utc;
            var over = row.Trigger switch
            {
                EmailTriggers.StayBefore => StudioEmailTimes.Moment(booking.CheckIn, property?.CheckInTime ?? new TimeOnly(15, 0), zone),
                EmailTriggers.StayCheckout => StudioEmailTimes.Moment(booking.CheckOut, property?.CheckOutTime ?? new TimeOnly(11, 0), zone),
                _ => time.Due.AddDays(3),
            };
            if (now >= over)
            {
                return new EmailReason(Skip: StudioEmailSweep.TooLate);
            }
            if (holdArrival && row.Trigger == EmailTriggers.StayBefore && await context.AwaitsSignatureAsync(booking, cancellationToken))
            {
                // Two days before they arrive, or as soon as it is held when that is nearer, the owner hears of it
                return new EmailReason(MovedTo: now + LookAgain, Note: row.Note == HeldAndTold ? HeldAndTold : Held,
                    HeldStay: row.Note != HeldAndTold && now >= over.AddDays(-2) ? booking : null);
            }
            return new EmailReason(values.WithStay(booking.PropertyName, booking.CheckIn, booking.CheckOut, property?.CheckInTime, property?.CheckOutTime));
        }
    }
}
