using Elysian.Application.Exceptions;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Sites;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Stays
{
    /// <summary>What can be done about a difference in price when a stay is changed</summary>
    public static class StayChangeWays
    {
        /// <summary>The guest pays the difference first; the stay changes when they have</summary>
        public const string PayFirst = "pay-first";

        /// <summary>Changed at once. More is owed, or less is.</summary>
        public const string Now = "now";

        /// <summary>Changed at once, and the guest isn't asked for the difference</summary>
        public const string Free = "free";

        /// <summary>Changed at once, and what was paid beyond the new price goes back to the card</summary>
        public const string Refund = "refund";

        /// <summary>Changed at once at the old price: nothing goes back</summary>
        public const string Keep = "keep";

        /// <summary>Changed at once, and the owner has given the difference back themselves</summary>
        public const string ByHand = "by-hand";
    }

    /// <summary>What changing a stay would come to. Nothing is changed or held by asking.</summary>
    /// <param name="Problem">Why it can't be done, or null</param>
    /// <param name="Quote">The price of the stay as it would be; null on one whose price was the owner's own</param>
    /// <param name="DifferenceCents">Less than zero when it would cost less</param>
    /// <param name="Ways">What the owner can choose, the usual one first</param>
    /// <param name="BackCents">What would go back to the card, on a change that costs less</param>
    /// <param name="RestCents">What the guest would still be owed after that, because it wasn't paid by card: the owner's to return</param>
    public sealed record StayChangePreviewModel(string? Problem, StayQuote? Quote, long TotalCents, long DifferenceCents, IReadOnlyList<string> Ways, long BackCents, string Before, string After, long RestCents = 0);

    /// <summary>A change that waits: for the guest's payment, or for the owner's answer</summary>
    public sealed record StayChangeModel(Guid Id, string Status, bool AskedByGuest, Guid PropertyId, string PropertyName, DateOnly CheckIn, DateOnly CheckOut, int Guests, int Children, int Pets,
        string After, long PayCents, string? Note, DateTimeOffset? ExpiresAt, DateTimeOffset CreatedAt)
    {
        public override string ToString() => $"{nameof(StayChangeModel)} {{ Id = {Id}, Status = {Status} }}";
    }

    /// <summary>
    /// Changing a stay's dates, guests or property after it is booked. Nights already booked keep the price they
    /// were booked at. A change the guest pays for first holds its new nights, and is made the moment Stripe
    /// says it was paid; every other kind is made at once, with its nights and its price in one save.
    /// </summary>
    public class StayChanges(ElysianContext context, StayPayments payments, TimeProvider timeProvider, ILogger<StayChanges> logger)
    {
        public const int HoldHours = 24;

        public const string NotNow = "Only a stay that is booked, or waiting for its guest to pay, can be changed.";
        public const string SameThing = "Nothing is different yet.";
        public const string Over = "A stay that has ended can't be changed.";
        public const string AlreadyWaiting = "A change to this stay is waiting for its guest to pay. Call it off first.";
        public const string PriceMoved = "The price of this change is different now. Look at it again before you make it.";
        public const string NoWay = "Choose what to do about the difference in price.";
        public const string ChangeGone = "That change isn't waiting any more. Reload the page to see how the stay stands.";
        public const string NothingWaiting = "There is no change waiting on this stay.";

        private sealed record Plan(StayProperty Property, StayQuote? Quote, long Total, long Difference, long Back, long Rest, IReadOnlyList<string> Ways, string? Problem);

        /// <summary>"Monday, January 4 to Friday, January 8, 2 guests and 1 pet, at The Lake Cabin"</summary>
        public static string Words(string propertyName, DateOnly checkIn, DateOnly checkOut, int guests, int pets) =>
            $"{StayEmails.Range(checkIn, checkOut)}, {StayEmails.Count(guests, "guest", "guests")}{(pets > 0 ? $" and {StayEmails.Count(pets, "pet", "pets")}" : "")}, at {propertyName}";

        private static string Words(StayBooking booking) => Words(booking.PropertyName, booking.CheckIn, booking.CheckOut, booking.Guests, booking.Pets);

        private async Task<Plan> PlanAsync(StayBooking booking, Guid propertyId, DateOnly checkIn, DateOnly checkOut, int guests, int children, int pets, long? agreedCents, CancellationToken cancellationToken)
        {
            var property = await context.StayPropertyAsync(propertyId, cancellationToken);
            var today = property.Today(timeProvider);
            string? problem = null;
            if (booking.Status is not (StayBookingStatuses.Confirmed or StayBookingStatuses.Approved or StayBookingStatuses.Requested))
            {
                problem = NotNow;
            }
            else if (booking.CheckOut < today || checkOut <= today)
            {
                problem = Over;
            }
            else if (propertyId == booking.StayPropertyId && (checkIn, checkOut, guests, children, pets) == (booking.CheckIn, booking.CheckOut, booking.Guests, booking.Children, booking.Pets) && agreedCents == null)
            {
                problem = SameThing;
            }

            var charges = await context.StayCharges.Where(c => c.StayBookingId == booking.StayBookingId).SumAsync(c => c.Cents, cancellationToken);
            var total = booking.TotalCents;
            StayQuote? quote = null;
            if (agreedCents is { } agreed)
            {
                total = agreed;
            }
            else if (StayPricingRead.Quote(booking.QuoteJson) is { } old)
            {
                var pricing = await context.PricingNowAsync(property, timeProvider, cancellationToken);
                // The cleaning fee and the prices of the nights they have are what they agreed to, at the same place
                var same = property.StayPropertyId == booking.StayPropertyId;
                var result = StayQuoteCalculator.Quote(same ? pricing with { CleaningCents = old.CleaningCents } : pricing, await context.SeasonsAsync(property.StayPropertyId, cancellationToken),
                    checkIn, checkOut, guests, today, forOwner: true, new StayAsk(pets, old.Extras, old.Code is { } code ? new StayCodeTerms(code.Name, code.Percent, code.Percent == null ? code.Cents : null) : null,
                        same ? old.PerNight.ToDictionary(n => n.Night) : null, DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(booking.CreatedAt, property.Zone()).DateTime)));
                quote = result.Quote;
                problem ??= result.Message;
                total = quote == null ? total : quote.TotalCents + charges;
            }
            total = Math.Max(0, total);

            if (problem == null && await InTheWayAsync(booking, property, checkIn, checkOut, cancellationToken))
            {
                problem = StayNights.NotFree;
            }

            var difference = total - booking.TotalCents;
            var over = Math.Max(0, booking.NetPaidCents() - total);
            var back = Math.Min(over, booking.SpareRefundableCents());
            List<string> ways = [];
            if (difference > 0)
            {
                if (booking.Status == StayBookingStatuses.Confirmed && booking.DueCents() == 0 && booking.GuestEmail != null && StayPayments.Payable(difference)
                    && await payments.CanBookAsync(booking.IsTest, cancellationToken) && await context.PrimaryUrlAsync(cancellationToken) != null)
                {
                    ways.Add(StayChangeWays.PayFirst);
                }
                ways.AddRange([StayChangeWays.Now, StayChangeWays.Free]);
            }
            else if (difference < 0 && over > 0)
            {
                if (back > 0)
                {
                    ways.Add(StayChangeWays.Refund);
                }
                ways.AddRange([StayChangeWays.Keep, StayChangeWays.ByHand]);
            }
            else
            {
                ways.Add(StayChangeWays.Now);
                if (difference < 0)
                {
                    ways.Add(StayChangeWays.Keep);
                }
            }
            return new Plan(property, quote, total, difference, back, over - back, ways, problem);
        }

        /// <summary>Whether somebody else has one of the nights. One only being kept free can be taken: this is the owner's choice.</summary>
        private Task<bool> InTheWayAsync(StayBooking booking, StayProperty property, DateOnly checkIn, DateOnly checkOut, CancellationToken cancellationToken) =>
            context.StayNights.AnyAsync(n => n.StayPropertyId == property.StayPropertyId && n.Night >= checkIn && n.Night < checkOut && !n.IsGap
                && n.StayBookingId != booking.StayBookingId, cancellationToken);

        public async Task<StayChangePreviewModel> PreviewAsync(StayBooking booking, Guid propertyId, DateOnly checkIn, DateOnly checkOut, int guests, int? children, int pets, long? agreedCents, CancellationToken cancellationToken)
        {
            var plan = await PlanAsync(booking, propertyId, checkIn, checkOut, guests, children ?? booking.Children, pets, agreedCents, cancellationToken);
            return new StayChangePreviewModel(plan.Problem, plan.Quote, plan.Total, plan.Difference, plan.Ways, plan.Back, Words(booking), Words(plan.Property.Name, checkIn, checkOut, guests, pets), plan.Rest);
        }

        public async Task ChangeAsync(StayBooking booking, ChangeStayCommand wanted, CancellationToken cancellationToken)
        {
            // A page the guest could pay on was made for the stay as it is
            if (await payments.ClosePendingAsync(booking, cancellationToken))
            {
                throw new ConflictException(StayPayments.BalancePaidJustNow);
            }
            var before = await context.StayChanges.Where(c => c.StayBookingId == booking.StayBookingId && (c.Status == StayChangeStatuses.Waiting || c.Status == StayChangeStatuses.Asked)).ToListAsync(cancellationToken);
            if (before.Any(c => c.Status == StayChangeStatuses.Waiting))
            {
                throw new ConflictException(AlreadyWaiting);
            }

            var plan = await PlanAsync(booking, wanted.PropertyId, wanted.CheckIn, wanted.CheckOut, wanted.Guests, wanted.Children, wanted.Pets, wanted.TotalCents, cancellationToken);
            if (plan.Problem != null)
            {
                throw new ConflictException(plan.Problem);
            }
            if (wanted.DifferenceCents != plan.Difference)
            {
                throw new ConflictException(PriceMoved);
            }
            var way = plan.Difference == 0 ? StayChangeWays.Now : wanted.Way;
            if (way == null || !plan.Ways.Contains(way))
            {
                throw new ConflictException(NoWay);
            }

            var now = timeProvider.GetUtcNow();
            // The one the guest asked for is answered by this
            before.ForEach(c => (c.Status, c.SettledAt) = (StayChangeStatuses.Gone, now));
            var note = StayProperties.CleanText(wanted.Note);
            var change = new StayChange
            {
                StayChangeId = Guid.NewGuid(), StayBookingId = booking.StayBookingId, Status = StayChangeStatuses.Made, AskedByGuest = before.Count > 0,
                StayPropertyId = plan.Property.StayPropertyId, CheckIn = wanted.CheckIn, CheckOut = wanted.CheckOut,
                Adults = wanted.Guests - wanted.Children, Children = wanted.Children, Pets = wanted.Pets, Before = Words(booking), Note = note,
                QuoteJson = plan.Quote == null ? null : StayPricingRead.QuoteJson(plan.Quote), SettledAt = now,
            };
            context.StayChanges.Add(change);

            if (way == StayChangeWays.PayFirst)
            {
                (change.Status, change.SettledAt, change.PayCents, change.ExpiresAt) = (StayChangeStatuses.Waiting, null, plan.Difference, now.AddHours(HoldHours));
                await MoveNightsAsync(booking, plan.Property, change, cancellationToken);
                await SaveAsync(cancellationToken);
                var until = StayArrivals.When(TimeZoneInfo.ConvertTime(change.ExpiresAt!.Value, plan.Property.Zone()).DateTime);
                await payments.TellAsync(booking, (stay, link) => StayEmails.GuestChangeToPay(stay, link!, Words(plan.Property.Name, change.CheckIn, change.CheckOut, wanted.Guests, wanted.Pets),
                    change.PayCents, until, note, payments.MailSettings), null, cancellationToken);
                return;
            }

            // What the price comes to, and what each line of it is called. The total is always the quote and the lines after it.
            var (was, total) = (booking.TotalCents, plan.Total);
            var paidInFull = booking.DueCents() == 0;
            void Line(string kind, string label, long cents) => context.StayCharges.Add(new StayCharge
            {
                StayChargeId = Guid.NewGuid(), StayBookingId = booking.StayBookingId, Kind = kind, Label = label, Cents = cents,
            });
            if (way is StayChangeWays.Free or StayChangeWays.Keep)
            {
                // With a price of the owner's own there is no sum for a line to put right: the total is simply what it was
                if (plan.Quote != null)
                {
                    Line(StayChargeKinds.Agreed, way == StayChangeWays.Free ? "Difference not charged" : "Not refundable when the stay changed", -plan.Difference);
                }
                total = was;
            }

            async Task MakeAsync()
            {
                await MoveNightsAsync(booking, plan.Property, null, cancellationToken, change);
                Apply(booking, plan.Property, change, total, timeProvider);
                await SaveAsync(cancellationToken);
            }

            string? money = null;
            if (way == StayChangeWays.Refund)
            {
                // Together or not at all: if Stripe won't send it, or the nights are gone, nothing has changed
                var back = await payments.RefundAndSaveAsync(booking, plan.Back, StayRefundReasons.Change, async _ =>
                {
                    booking.ReturnedCents += Math.Max(0, booking.NetPaidCents() - total);
                    await MakeAsync();
                }, (stay, sent) => stay.ReturnedCents += sent, cancellationToken, keepDeposit: true);
                money = $"It costs less now, so {StayEmails.Money(back)} is being returned to the card you paid with. It usually arrives within 5 to 10 business days."
                    + (plan.Rest > 0 ? $" Your host returns the other {StayEmails.Money(plan.Rest)} the way you paid it." : "");
            }
            else if (way == StayChangeWays.ByHand)
            {
                booking.ReturnedCents += Math.Max(0, booking.NetPaidCents() - total);
            }
            else if (way == StayChangeWays.Now && plan.Difference > 0)
            {
                if (paidInFull)
                {
                    booking.LaterCents += plan.Difference;
                }
                money = $"It costs {StayEmails.Money(plan.Difference)} more, which is still to pay.";
            }
            else if (way == StayChangeWays.Now && plan.Difference < 0)
            {
                money = $"It costs {StayEmails.Money(-plan.Difference)} less, so there is less left to pay.";
            }

            if (way != StayChangeWays.Refund)
            {
                await MakeAsync();
            }
            await AfterAsync(booking, plan.Property, cancellationToken);
            if (wanted.Tell)
            {
                await payments.TellAsync(booking, (stay, link) => StayEmails.GuestChanged(stay, link, change.Before, money, note, payments.MailSettings), null, cancellationToken);
            }
        }

        /// <summary>
        /// The nights of a stay as it will be. Held for a change (<paramref name="held"/> given), the ones it
        /// has stay its own as well; made at once, the ones it no longer needs go back in the same save.
        /// </summary>
        private async Task MoveNightsAsync(StayBooking booking, StayProperty property, StayChange? held, CancellationToken cancellationToken, StayChange? made = null)
        {
            var change = held ?? made!;
            var gap = Math.Clamp(property.GapNights, 0, StayDetails.MostGapNights);
            var until = change.CheckOut.AddDays(gap);
            var own = await context.StayNights.Where(n => n.StayBookingId == booking.StayBookingId).ToListAsync(cancellationToken);
            var there = (await context.StayNights.Where(n => n.StayPropertyId == property.StayPropertyId && n.Night >= change.CheckIn && n.Night < until).ToListAsync(cancellationToken)).ToDictionary(n => n.Night);
            foreach (var night in StayNights.Between(change.CheckIn, until))
            {
                var isGap = night >= change.CheckOut;
                if (there.TryGetValue(night, out var row))
                {
                    var mine = row.StayBookingId == booking.StayBookingId;
                    if (isGap ? !mine : mine && !row.IsGap)
                    {
                        // Somebody else's, where it would only be kept free; or one the stay has already
                        continue;
                    }
                    if (!isGap && !mine && !row.IsGap)
                    {
                        throw new ConflictException(StayNights.NotFree);
                    }
                    if (isGap && mine && row.IsGap)
                    {
                        continue;
                    }
                    if (held != null && mine && isGap)
                    {
                        // Until the change is paid for they still sleep there
                        continue;
                    }
                    context.StayNights.Remove(row);
                }
                context.StayNights.Add(new StayNight
                {
                    StayPropertyId = property.StayPropertyId, Night = night, StayBookingId = booking.StayBookingId, StayChangeId = held?.StayChangeId, IsGap = isGap,
                });
            }
            if (held == null)
            {
                context.StayNights.RemoveRange(own.Where(n => n.StayPropertyId != property.StayPropertyId || n.Night < change.CheckIn || n.Night >= until));
            }
        }

        private static void Apply(StayBooking booking, StayProperty property, StayChange change, long total, TimeProvider timeProvider)
        {
            var (inBy, outBy) = (change.CheckIn.DayNumber - booking.CheckIn.DayNumber, change.CheckOut.DayNumber - booking.CheckOut.DayNumber);
            if (booking.StayPropertyId != property.StayPropertyId)
            {
                // The code opens the other place's door, and what the guest was told was how to find that one
                (booking.DoorCode, booking.ArrivalToldAt) = (null, null);
            }
            (booking.StayPropertyId, booking.PropertyName, booking.PropertySlug) = (property.StayPropertyId, property.Name, property.Slug);
            (booking.CheckIn, booking.CheckOut, booking.Guests, booking.Children, booking.Pets) = (change.CheckIn, change.CheckOut, change.Adults + change.Children, change.Children, change.Pets);
            // Null when the price is the owner's own, whatever it comes to: the old sum is for other dates
            booking.QuoteJson = change.QuoteJson;
            if (booking.PaidCents == 0 && booking.DueNowCents > 0 && booking.TotalCents > 0)
            {
                // The first part keeps its share of the whole
                booking.DueNowCents = Math.Min(total, (booking.DueNowCents * total + booking.TotalCents / 2) / booking.TotalCents);
            }
            booking.TotalCents = total;
            var today = property.Today(timeProvider);
            if (booking.BalanceDueOn is { } due && due.AddDays(inBy) is var dueOn)
            {
                booking.BalanceDueOn = dueOn < today ? today : dueOn;
                booking.BalanceOverdueAt = null;
                booking.BalanceRemindedAt = null;
            }
            booking.DepositReturnOn = booking.DepositReturnOn?.AddDays(outBy);
            if (inBy != 0)
            {
                // Told again nearer the new day
                booking.ArrivalToldAt = null;
            }
            booking.ChangedAt = timeProvider.GetUtcNow();
        }

        /// <summary>
        /// Makes a change that was just paid for. Tracked and not saved: <see cref="StayPayments"/> saves it
        /// with the payment, so a stay is never paid for and unchanged. False when it can't be made any more.
        /// </summary>
        internal static async Task<bool> MakePaidAsync(ElysianContext context, StayBooking booking, Guid changeId, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            var change = await context.StayChanges.FirstOrDefaultAsync(c => c.StayChangeId == changeId, cancellationToken);
            var property = change == null ? null : await context.StayProperties.FirstOrDefaultAsync(p => p.StayPropertyId == change.StayPropertyId, cancellationToken);
            if (change is not { Status: StayChangeStatuses.Waiting } || property == null || booking.Status != StayBookingStatuses.Confirmed)
            {
                return false;
            }

            var nights = await context.StayNights.Where(n => n.StayBookingId == booking.StayBookingId).ToListAsync(cancellationToken);
            foreach (var night in nights)
            {
                if (night.StayChangeId == change.StayChangeId)
                {
                    night.StayChangeId = null;
                }
                else if (night.StayPropertyId != change.StayPropertyId || night.Night < change.CheckIn || night.Night >= change.CheckOut)
                {
                    context.StayNights.Remove(night);
                }
            }
            Apply(booking, property, change, booking.TotalCents + change.PayCents, timeProvider);
            (change.Status, change.SettledAt) = (StayChangeStatuses.Made, timeProvider.GetUtcNow());
            return true;
        }

        /// <summary>What follows a change that is saved: the nights kept free, and an agreement nobody has signed sent again with the new dates</summary>
        internal async Task AfterAsync(StayBooking booking, StayProperty property, CancellationToken cancellationToken) =>
            await AfterAsync(context, booking, property, timeProvider, logger, cancellationToken);

        internal static async Task AfterAsync(ElysianContext context, StayBooking booking, StayProperty property, TimeProvider timeProvider, ILogger logger, CancellationToken cancellationToken)
        {
            await context.LayGapsAsync(property, timeProvider, cancellationToken);
            // Withdrawn at the moment of the change: that is how the job that sends them knows to send another
            await context.WithdrawAgreementAsync(booking, booking.ChangedAt!.Value, logger, cancellationToken);
        }

        /// <summary>Lets a waiting change go: called off, or its time ran out. Its pages are closed first; true when it turned out to have been paid.</summary>
        public async Task<bool> LetGoAsync(StayBooking booking, StayChange change, bool ranOut, CancellationToken cancellationToken)
        {
            if (await payments.ClosePendingAsync(booking, cancellationToken))
            {
                return true;
            }
            if (change.Status != StayChangeStatuses.Waiting)
            {
                return change.Status == StayChangeStatuses.Made;
            }
            await context.DropChangeAsync(change, timeProvider.GetUtcNow(), cancellationToken);
            await SaveAsync(cancellationToken);
            foreach (var id in new[] { booking.StayPropertyId, change.StayPropertyId }.Distinct())
            {
                if (await context.StayProperties.FirstOrDefaultAsync(p => p.StayPropertyId == id, cancellationToken) is { } property)
                {
                    await context.LayGapsAsync(property, timeProvider, cancellationToken);
                }
            }
            if (ranOut)
            {
                await payments.TellAsync(booking, (stay, link) => StayEmails.GuestChangeGone(stay, link, payments.MailSettings), null, cancellationToken);
            }
            return false;
        }

        /// <summary>Ends the waiting changes whose time to be paid has run out</summary>
        public async Task<int> ExpireAsync(CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var over = await context.StayChanges.Where(c => c.Status == StayChangeStatuses.Waiting && c.ExpiresAt <= now).Take(100).ToListAsync(cancellationToken);
            var ended = 0;
            foreach (var change in over)
            {
                if (await context.StayBookings.FirstOrDefaultAsync(b => b.StayBookingId == change.StayBookingId, cancellationToken) is not { } booking)
                {
                    continue;
                }
                try
                {
                    ended += await LetGoAsync(booking, change, ranOut: true, cancellationToken) ? 0 : 1;
                }
                catch (ConflictException ex)
                {
                    // Stripe couldn't be asked: its nights stay held until it can
                    logger.LogWarning("The change to stay {Reference} couldn't be let go yet: {Reason}", booking.Reference, ex.Message);
                }
            }
            return ended;
        }

        private async Task SaveAsync(CancellationToken cancellationToken)
        {
            try
            {
                await context.SaveNightsAsync(cancellationToken, StayNights.NotFree);
            }
            catch (DbUpdateConcurrencyException)
            {
                throw new ConflictException(StayBookings.Changed);
            }
        }
    }

    public static class StayChangeLookups
    {
        /// <summary>Lets a change go with the nights held for it. Tracked, not saved.</summary>
        public static async Task DropChangeAsync(this ElysianContext context, StayChange change, DateTimeOffset now, CancellationToken cancellationToken)
        {
            context.StayNights.RemoveRange(await context.StayNights.Where(n => n.StayChangeId == change.StayChangeId).ToListAsync(cancellationToken));
            (change.Status, change.SettledAt) = (StayChangeStatuses.Gone, now);
        }

        /// <summary>A stay was called off: nothing about changing it matters any more. Tracked, not saved.</summary>
        public static async Task DropChangesAsync(this ElysianContext context, StayBooking booking, DateTimeOffset now, CancellationToken cancellationToken)
        {
            foreach (var change in await context.StayChanges.Where(c => c.StayBookingId == booking.StayBookingId && (c.Status == StayChangeStatuses.Waiting || c.Status == StayChangeStatuses.Asked)).ToListAsync(cancellationToken))
            {
                (change.Status, change.SettledAt) = (StayChangeStatuses.Gone, now);
            }
        }

        /// <summary>The change a stay is waiting on, for the owner's page and the guest's</summary>
        public static async Task<StayChangeModel?> OpenChangeAsync(this ElysianContext context, Guid bookingId, CancellationToken cancellationToken)
        {
            var change = await context.StayChanges.AsNoTracking().Where(c => c.StayBookingId == bookingId && (c.Status == StayChangeStatuses.Waiting || c.Status == StayChangeStatuses.Asked))
                .OrderByDescending(c => c.Status).FirstOrDefaultAsync(cancellationToken);
            if (change == null)
            {
                return null;
            }
            var name = await context.StayProperties.AsNoTracking().Where(p => p.StayPropertyId == change.StayPropertyId).Select(p => p.Name).FirstOrDefaultAsync(cancellationToken) ?? string.Empty;
            var guests = change.Adults + change.Children;
            return new StayChangeModel(change.StayChangeId, change.Status, change.AskedByGuest, change.StayPropertyId, name, change.CheckIn, change.CheckOut, guests, change.Children, change.Pets,
                StayChanges.Words(name, change.CheckIn, change.CheckOut, guests, change.Pets), change.PayCents, change.Note, change.ExpiresAt, change.CreatedAt);
        }
    }

    // ---- What the owner does

    /// <param name="TotalCents">A price of the owner's own for the whole stay; left out, it is worked out</param>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record PreviewStayChangeQuery(Guid Id, Guid PropertyId, DateOnly CheckIn, DateOnly CheckOut, int Guests, int Pets = 0, long? TotalCents = null, int? Children = null) : IRequest<StayChangePreviewModel>;

    public class PreviewStayChangeQueryValidator : AbstractValidator<PreviewStayChangeQuery>
    {
        public PreviewStayChangeQueryValidator()
        {
            RuleFor(v => v.CheckOut)
                .Must((v, checkOut) => checkOut > v.CheckIn).WithMessage("Choose a check-out date after the check-in date.")
                .Must((v, checkOut) => checkOut.DayNumber - v.CheckIn.DayNumber <= StayBooking.MaxNights).WithMessage($"A stay can be up to {StayBooking.MaxNights} nights.");
            RuleFor(v => v.Guests).InclusiveBetween(1, StayProperty.MaxGuestsLimit).WithMessage($"Guests must be between 1 and {StayProperty.MaxGuestsLimit}.");
            RuleFor(v => v.Pets).InclusiveBetween(0, StayRules.MostPets).WithMessage($"Pets must be between 0 and {StayRules.MostPets}.");
            RuleFor(v => v.TotalCents).Must(c => c is null or (>= 0 and <= 100_000_000)).WithMessage("The total must be between $0 and $1,000,000.");
        }
    }

    public class PreviewStayChangeQueryHandler(ElysianContext context, StayChanges changes) : IRequestHandler<PreviewStayChangeQuery, StayChangePreviewModel>
    {
        public async Task<StayChangePreviewModel> Handle(PreviewStayChangeQuery request, CancellationToken cancellationToken) =>
            await changes.PreviewAsync(await context.StayBookingAsync(request.Id, cancellationToken), request.PropertyId, request.CheckIn, request.CheckOut, request.Guests, request.Children, request.Pets,
                request.TotalCents, cancellationToken);
    }

    /// <summary>Changes a stay, or starts a change its guest pays for first</summary>
    /// <param name="DifferenceCents">The difference the owner was shown. When it is no longer that, nothing is changed.</param>
    /// <param name="Way">One of <see cref="StayChangeWays"/>; not needed when the price is the same</param>
    /// <param name="Note">The owner's own words, which the guest is sent</param>
    /// <param name="Tell">Email the guest. A change they pay for first always does.</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record ChangeStayCommand(Guid Id, Guid PropertyId, DateOnly CheckIn, DateOnly CheckOut, int Guests, int Children = 0, int Pets = 0, long? TotalCents = null,
        long DifferenceCents = 0, string? Way = null, string? Note = null, bool Tell = true) : IRequest<StayBookingModel>;

    public class ChangeStayCommandValidator : AbstractValidator<ChangeStayCommand>
    {
        public ChangeStayCommandValidator()
        {
            RuleFor(v => v.CheckOut)
                .Must((v, checkOut) => checkOut > v.CheckIn).WithMessage("Choose a check-out date after the check-in date.")
                .Must((v, checkOut) => checkOut.DayNumber - v.CheckIn.DayNumber <= StayBooking.MaxNights).WithMessage($"A stay can be up to {StayBooking.MaxNights} nights.");
            RuleFor(v => v.Guests).InclusiveBetween(1, StayProperty.MaxGuestsLimit).WithMessage($"Guests must be between 1 and {StayProperty.MaxGuestsLimit}.");
            RuleFor(v => v.Children).Must((v, n) => n >= 0 && n < v.Guests).WithMessage("At least one guest has to be an adult.");
            RuleFor(v => v.Pets).InclusiveBetween(0, StayRules.MostPets).WithMessage($"Pets must be between 0 and {StayRules.MostPets}.");
            RuleFor(v => v.TotalCents).Must(c => c is null or (>= 0 and <= 100_000_000)).WithMessage("The total must be between $0 and $1,000,000.");
            StayPropertyRules.Text(RuleFor(v => v.Note), StayChange.MaxNoteLength, "A note");
        }
    }

    public class ChangeStayCommandHandler(ElysianContext context, StayChanges changes, TimeProvider timeProvider) : IRequestHandler<ChangeStayCommand, StayBookingModel>
    {
        public async Task<StayBookingModel> Handle(ChangeStayCommand request, CancellationToken cancellationToken)
        {
            await changes.ChangeAsync(await context.StayBookingAsync(request.Id, cancellationToken), request, cancellationToken);
            return await context.StayBookingModelAsync(request.Id, timeProvider, cancellationToken);
        }
    }

    /// <summary>Calls off a change that waits for its guest to pay, or says no to one a guest asked for</summary>
    /// <param name="Reason">For a guest who asked: the owner's own words, which they are sent</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DropStayChangeCommand(Guid Id, string? Reason = null) : IRequest<StayBookingModel>;

    public class DropStayChangeCommandHandler(ElysianContext context, StayChanges changes, StayPayments payments, TimeProvider timeProvider) : IRequestHandler<DropStayChangeCommand, StayBookingModel>
    {
        public async Task<StayBookingModel> Handle(DropStayChangeCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayBookingAsync(request.Id, cancellationToken);
            var change = await context.StayChanges.Where(c => c.StayBookingId == booking.StayBookingId && (c.Status == StayChangeStatuses.Waiting || c.Status == StayChangeStatuses.Asked))
                .OrderByDescending(c => c.Status).FirstOrDefaultAsync(cancellationToken) ?? throw new ConflictException(StayChanges.NothingWaiting);
            if (change.Status == StayChangeStatuses.Waiting)
            {
                if (await changes.LetGoAsync(booking, change, ranOut: false, cancellationToken))
                {
                    throw new ConflictException(StayPayments.BalancePaidJustNow);
                }
            }
            else
            {
                (change.Status, change.SettledAt) = (StayChangeStatuses.Declined, timeProvider.GetUtcNow());
                await context.SaveChangesAsync(cancellationToken);
                var reason = StayProperties.CleanText(request.Reason) is { } words ? words[..Math.Min(words.Length, StayChange.MaxNoteLength)] : null;
                await payments.TellAsync(booking, (stay, link) => StayEmails.GuestChangeDeclined(stay, link, reason, payments.MailSettings), null, cancellationToken);
            }
            return await context.StayBookingModelAsync(booking.StayBookingId, timeProvider, cancellationToken);
        }
    }

    // ---- What a guest does

    /// <summary>
    /// Public, anonymous: a guest with the key to their booking asks for other dates or another number of
    /// guests. Nothing is changed or held: the owner is told and answers. A second request replaces the first.
    /// </summary>
    public record AskStayChangeCommand(string? Token, DateOnly? CheckIn, DateOnly? CheckOut, int Guests, int Children = 0, int Pets = 0, string? Note = null) : IRequest<StayGuestBookingModel>
    {
        // The key and the guest's words stay out of request logging
        public override string ToString() => nameof(AskStayChangeCommand);
    }

    public class AskStayChangeCommandValidator : AbstractValidator<AskStayChangeCommand>
    {
        public AskStayChangeCommandValidator()
        {
            RuleFor(v => v.CheckIn).NotNull().WithMessage("Choose the day you arrive.");
            RuleFor(v => v.CheckOut).NotNull().WithMessage("Choose the day you leave.")
                .Must((v, day) => day == null || v.CheckIn == null || (day > v.CheckIn && day.Value.DayNumber - v.CheckIn.Value.DayNumber <= StayBooking.MaxNights)).WithMessage("Choose a check-out date after your check-in date.");
            RuleFor(v => v.Guests).InclusiveBetween(1, StayProperty.MaxGuestsLimit).WithMessage("Say how many guests are coming.");
            RuleFor(v => v.Children).Must((v, n) => n >= 0 && n < v.Guests).WithMessage("At least one guest has to be an adult.");
            RuleFor(v => v.Pets).InclusiveBetween(0, StayRules.MostPets).WithMessage($"Pets must be between 0 and {StayRules.MostPets}.");
            StayPropertyRules.Text(RuleFor(v => v.Note), StayChange.MaxNoteLength, "A note");
        }
    }

    public class AskStayChangeCommandHandler(ElysianContext context, StayPayments payments, TimeProvider timeProvider) : IRequestHandler<AskStayChangeCommand, StayGuestBookingModel>
    {
        public const string NotFree = "Those dates aren't free. Please choose others.";
        public const string CantAsk = "This stay can't be changed from here. Please get in touch with your host.";
        public const string Waiting = "A change is already waiting for you to pay. Pay it, or ask your host about it first.";
        public const string Same = "Those are the dates and guests you have already.";

        public async Task<StayGuestBookingModel> Handle(AskStayChangeCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayByTokenAsync(request.Token, cancellationToken);
            var property = await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == booking.StayPropertyId, cancellationToken);
            if (property == null || !StayGuests.CanAskChange(booking, property.Today(timeProvider)))
            {
                throw new ConflictException(CantAsk);
            }
            var (checkIn, checkOut) = (request.CheckIn!.Value, request.CheckOut!.Value);
            if ((checkIn, checkOut, request.Guests, request.Children, request.Pets) == (booking.CheckIn, booking.CheckOut, booking.Guests, booking.Children, booking.Pets))
            {
                throw new ConflictException(Same);
            }
            if (request.Guests > property.MaxGuests)
            {
                throw new ConflictException(property.MaxGuests == 1 ? "This place sleeps one guest." : $"This place sleeps up to {property.MaxGuests} guests.");
            }
            if (checkOut <= property.Today(timeProvider) || await context.StayNights.AnyAsync(n => n.StayPropertyId == property.StayPropertyId && n.Night >= checkIn && n.Night < checkOut && n.StayBookingId != booking.StayBookingId, cancellationToken))
            {
                throw new ConflictException(NotFree);
            }

            var now = timeProvider.GetUtcNow();
            var before = await context.StayChanges.Where(c => c.StayBookingId == booking.StayBookingId && (c.Status == StayChangeStatuses.Waiting || c.Status == StayChangeStatuses.Asked)).ToListAsync(cancellationToken);
            if (before.Any(c => c.Status == StayChangeStatuses.Waiting))
            {
                throw new ConflictException(Waiting);
            }
            // The one they asked for before is changed to this, so there is never more than one to answer
            var change = before.FirstOrDefault();
            if (change == null)
            {
                change = new StayChange { StayChangeId = Guid.NewGuid(), StayBookingId = booking.StayBookingId, Status = StayChangeStatuses.Asked, AskedByGuest = true };
                context.StayChanges.Add(change);
            }
            (change.StayPropertyId, change.CheckIn, change.CheckOut, change.Adults, change.Children, change.Pets, change.Note) =
                (booking.StayPropertyId, checkIn, checkOut, request.Guests - request.Children, request.Children, request.Pets, StayProperties.CleanText(request.Note));
            change.Before = StayChanges.Words(booking.PropertyName, booking.CheckIn, booking.CheckOut, booking.Guests, booking.Pets);
            change.ExpiresAt = null;
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                throw new ConflictException(StayBookings.Changed);
            }

            await payments.TellAsync(booking, null, (stay, to) => StayEmails.OwnerChangeAsked(stay, StayChanges.Words(booking.PropertyName, checkIn, checkOut, request.Guests, request.Pets), change.Note, to, payments.MailSettings), cancellationToken);
            return await payments.GuestModelAsync(booking, null, cancellationToken);
        }
    }
}
