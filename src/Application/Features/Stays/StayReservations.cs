using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Newtonsoft.Json.Linq;

namespace Elysian.Application.Features.Stays
{
    /// <param name="Kind">One of <see cref="StayChargeKinds"/></param>
    /// <param name="Cents">Less than zero for money given back or let go</param>
    public sealed record StayChargeModel(Guid Id, string Kind, string Label, long Cents, DateTimeOffset At);

    /// <param name="Kind">One of <see cref="StayPaymentKinds"/></param>
    /// <param name="Cents">All of it, the security deposit too</param>
    public sealed record StayPaidModel(string Kind, long Cents, long SecurityDepositCents, DateTimeOffset PaidAt, long RefundedCents);

    /// <param name="Before">How the stay was</param>
    public sealed record StayChangedModel(string Before, DateTimeOffset At, long PaidCents, string? Note);

    /// <summary>How a guest gets in, as their host sees it</summary>
    /// <param name="OwnCode">This stay's own code; null when it uses the property's</param>
    /// <param name="CodesFrom">When the guest is shown the codes, in words</param>
    /// <param name="Showing">The guest can see them now</param>
    /// <param name="WaitsForPayment">They can't, because the stay isn't paid for</param>
    public sealed record StayGettingInModel(string? OwnCode, bool PropertyHasCode, bool HasDirections, string? CodesFrom, bool Showing, bool WaitsForPayment)
    {
        public override string ToString() => nameof(StayGettingInModel);
    }

    /// <summary>One stay with everything about it, for its own page</summary>
    /// <param name="EarlierStays">How many times this guest has stayed here before, by their email address</param>
    /// <param name="GiveBackCents">The most that can go back to the card while the stay stands, its security deposit left alone</param>
    /// <param name="Quote">Null on a stay at a price of the owner's own</param>
    public sealed record StayReservationModel(StayBookingModel Booking, DateOnly Today, string? CoverSrc, IReadOnlyList<StayMessageModel> Messages, IReadOnlyList<StayChargeModel> Charges,
        IReadOnlyList<StayPaidModel> Payments, StayChangeModel? Change, IReadOnlyList<StayChangedModel> Changes, int EarlierStays, StayGettingInModel? GettingIn, long GiveBackCents,
        bool CanTakePayments, string? CleanStatus, string? CleanerName, int? ReviewStars, IReadOnlyList<string> SavedReplies)
    {
        public override string ToString() => $"{nameof(StayReservationModel)} {{ Reference = {Booking.Reference} }}";
    }

    public static class StayReservationLookups
    {
        public static async Task<IReadOnlyList<StayChargeModel>> StayChargesAsync(this ElysianContext context, Guid bookingId, CancellationToken cancellationToken) =>
            [.. (await context.StayCharges.AsNoTracking().Where(c => c.StayBookingId == bookingId).OrderBy(c => c.CreatedAt).ToListAsync(cancellationToken))
                .Select(c => new StayChargeModel(c.StayChargeId, c.Kind, c.Label, c.Cents, c.CreatedAt))];

        /// <summary>A stay as lists and actions show it, read again</summary>
        public static async Task<StayBookingModel> StayBookingModelAsync(this ElysianContext context, Guid id, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            var booking = await context.StayBookings.AsNoTracking().FirstOrDefaultAsync(b => b.StayBookingId == id, cancellationToken) ?? throw new NotFoundException(StayBookings.NotFound);
            var property = await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == booking.StayPropertyId, cancellationToken);
            var today = property?.Today(timeProvider) ?? DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
            return (await context.WithOpenWorkAsync(await context.WithAgreementsAsync(await context.WithConflictsAsync([booking.ToModel(today)], cancellationToken), cancellationToken), cancellationToken))[0];
        }

        /// <summary>Stays with what waits on their owner: messages nobody has opened, and a change asked for or being paid for</summary>
        public static async Task<IReadOnlyList<StayBookingModel>> WithOpenWorkAsync(this ElysianContext context, IReadOnlyList<StayBookingModel> stays, CancellationToken cancellationToken)
        {
            var ids = stays.Select(s => s.Id).ToList();
            if (ids.Count == 0)
            {
                return stays;
            }
            var unread = (await context.StayMessages.AsNoTracking().Where(m => ids.Contains(m.StayBookingId) && m.FromGuest && m.ReadAt == null)
                .GroupBy(m => m.StayBookingId).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(cancellationToken)).ToDictionary(g => g.Key, g => g.Count);
            var changes = (await context.StayChanges.AsNoTracking().Where(c => ids.Contains(c.StayBookingId) && (c.Status == StayChangeStatuses.Asked || c.Status == StayChangeStatuses.Waiting))
                .Select(c => new { c.StayBookingId, c.Status }).ToListAsync(cancellationToken)).ToLookup(c => c.StayBookingId, c => c.Status);
            return [.. stays.Select(s => s with { Unread = unread.GetValueOrDefault(s.Id), ChangeStatus = changes[s.Id].OrderDescending().FirstOrDefault() })];
        }
    }

    /// <summary>Reads one stay with everything about it</summary>
    public class StayReservations(ElysianContext context, StayPayments payments, IPhotoStorage photoStorage, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        ITenantSettings<StaySettings> settings, TimeProvider timeProvider)
    {
        public async Task<StayReservationModel> ModelAsync(StayBooking booking, CancellationToken cancellationToken)
        {
            var id = booking.StayBookingId;
            var property = await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == booking.StayPropertyId, cancellationToken);
            var today = property?.Today(timeProvider) ?? DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
            var cover = property == null ? null
                : (await context.StayPhotosAsync(photoStorage, multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!, [property.StayPropertyId], cancellationToken))[property.StayPropertyId].FirstOrDefault();
            var paid = await context.StayPayments.AsNoTracking().Where(p => p.StayBookingId == id && p.Status == StayPaymentStatuses.Paid).OrderBy(p => p.PaidAt).ToListAsync(cancellationToken);
            var changes = await context.StayChanges.AsNoTracking().Where(c => c.StayBookingId == id && c.Status == StayChangeStatuses.Made).OrderByDescending(c => c.SettledAt).ToListAsync(cancellationToken);
            var earlier = booking.GuestEmail == null ? 0 : await context.StayBookings.CountAsync(b => b.StayBookingId != id && b.GuestEmail == booking.GuestEmail && !b.IsTest
                && b.Status == StayBookingStatuses.Confirmed && b.CheckOut <= booking.CheckIn, cancellationToken);
            var clean = await context.StayCleans.AsNoTracking().Where(c => c.StayBookingId == id).Select(c => new
            {
                c.Status, Name = context.StayCleaners.Where(x => x.StayCleanerId == c.StayCleanerId).Select(x => x.Name).FirstOrDefault(),
            }).FirstOrDefaultAsync(cancellationToken);
            var stars = await context.StayReviews.AsNoTracking().Where(r => r.StayBookingId == id).Select(r => r.Stars).FirstOrDefaultAsync(cancellationToken);
            var paidUp = StayArrivals.PaidUp(booking);
            return new StayReservationModel(await context.StayBookingModelAsync(id, timeProvider, cancellationToken), today,
                cover is { SrcBase: not null, Widths.Count: > 0 } ? $"{cover.SrcBase}/{cover.Widths[0]}.webp" : null,
                await context.StayMessagesAsync(id, cancellationToken), await context.StayChargesAsync(id, cancellationToken),
                [.. paid.Select(p => new StayPaidModel(p.Kind, p.AmountCents, p.SecurityDepositCents, p.PaidAt ?? p.CreatedAt, p.RefundedCents ?? 0))],
                await context.OpenChangeAsync(id, cancellationToken), [.. changes.Select(c => new StayChangedModel(c.Before, c.SettledAt ?? c.CreatedAt, c.PayCents, c.Note))], earlier,
                property == null || booking.Status != StayBookingStatuses.Confirmed ? null : new StayGettingInModel(booking.DoorCode, property.DoorCode != null, property.CheckInInstructions != null,
                    StayArrivals.When(StayArrivals.OpensAt(booking, property)), paidUp && StayArrivals.CodesOpen(booking, property, timeProvider), !paidUp),
                booking.Status == StayBookingStatuses.Confirmed ? Math.Min(booking.SpareRefundableCents(), Math.Max(0, booking.NetPaidCents())) : 0,
                await payments.CanBookAsync(booking.IsTest, cancellationToken), clean?.Status, clean?.Name, stars, settings.Value.SavedReplies ?? []);
        }
    }

    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetStayReservationQuery(Guid Id) : IRequest<StayReservationModel>;

    public class GetStayReservationQueryHandler(ElysianContext context, StayReservations reservations) : IRequestHandler<GetStayReservationQuery, StayReservationModel>
    {
        public async Task<StayReservationModel> Handle(GetStayReservationQuery request, CancellationToken cancellationToken) =>
            await reservations.ModelAsync(await context.StayBookingAsync(request.Id, cancellationToken), cancellationToken);
    }

    // ---- Money after a stay is booked

    public static class StayMoney
    {
        public const string NotNow = "Only a confirmed stay can be asked for more or given some back.";
        public const string NothingBack = "Nothing on this stay was paid by card, so there is no card to give it back to.";
        public const string BackTooMuch = "That is more than can go back to the guest's card while the stay stands.";
        public const string BackSince = "Some money has gone back to this guest since you opened this. Look at the stay again before you send more.";
        public const string TooMany = "This stay has a lot of extra lines already.";
        public const string PaidLine = "That has been paid for. Give it back instead.";
        public const string NoLine = "That line isn't there any more.";

        /// <summary>A confirmed stay with no page open to pay on and no change waiting: its money can be changed</summary>
        internal static async Task<StayBooking> ReadyAsync(ElysianContext context, StayPayments payments, Guid id, CancellationToken cancellationToken)
        {
            var booking = await context.StayBookingAsync(id, cancellationToken);
            if (booking.Status != StayBookingStatuses.Confirmed)
            {
                throw new ConflictException(NotNow);
            }
            // The page a guest may have open asks for the old amount
            if (await payments.ClosePendingAsync(booking, cancellationToken))
            {
                throw new ConflictException(StayPayments.BalancePaidJustNow);
            }
            if (await context.StayChanges.AnyAsync(c => c.StayBookingId == id && c.Status == StayChangeStatuses.Waiting, cancellationToken))
            {
                throw new ConflictException(StayChanges.AlreadyWaiting);
            }
            return booking;
        }

        internal static async Task SaveStayAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                throw new ConflictException(StayBookings.Changed);
            }
        }

        internal static void Label<T>(IRuleBuilderInitial<T, string?> rule, string needed) => rule
            .Must(l => SiteTestimonials.CleanLine(l) != null).WithMessage(needed)
            .Must(l => (SiteTestimonials.CleanLine(l)?.Length ?? 0) <= StayCharge.MaxLabelLength).WithMessage($"Keep it to {StayCharge.MaxLabelLength} characters or fewer.");
    }

    /// <summary>Adds something to a stay's price: the guest is sent a link to pay it. It never keeps the door code from them.</summary>
    /// <param name="Label">What it is for. The guest sees it.</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record AskStayPaymentCommand(Guid Id, string? Label, long Cents, bool Tell = true) : IRequest<StayReservationModel>;

    public class AskStayPaymentCommandValidator : AbstractValidator<AskStayPaymentCommand>
    {
        public AskStayPaymentCommandValidator()
        {
            StayMoney.Label(RuleFor(v => v.Label), "Say what it is for. The guest sees this.");
            RuleFor(v => v.Cents).InclusiveBetween(100, StayPricingRules.MaxFeeCents).WithMessage("An amount must be between $1 and $10,000.");
        }
    }

    public class AskStayPaymentCommandHandler(ElysianContext context, StayPayments payments, StayReservations reservations) : IRequestHandler<AskStayPaymentCommand, StayReservationModel>
    {
        public async Task<StayReservationModel> Handle(AskStayPaymentCommand request, CancellationToken cancellationToken)
        {
            var booking = await StayMoney.ReadyAsync(context, payments, request.Id, cancellationToken);
            if (await context.StayCharges.CountAsync(c => c.StayBookingId == booking.StayBookingId, cancellationToken) >= StayCharge.MaxPerStay)
            {
                throw new ConflictException(StayMoney.TooMany);
            }
            var label = SiteTestimonials.CleanLine(request.Label)!;
            context.StayCharges.Add(new StayCharge { StayChargeId = Guid.NewGuid(), StayBookingId = booking.StayBookingId, Kind = StayChargeKinds.Extra, Label = label, Cents = request.Cents });
            booking.TotalCents += request.Cents;
            booking.LaterCents += request.Cents;
            await context.SaveStayAsync(cancellationToken);
            if (request.Tell && booking.GuestEmail != null && await payments.CanBookAsync(booking.IsTest, cancellationToken) && await context.PrimaryUrlAsync(cancellationToken) != null)
            {
                await payments.TellAsync(booking, (stay, link) => StayEmails.GuestAskedToPay(stay, link!, label, request.Cents, payments.MailSettings), null, cancellationToken);
            }
            return await reservations.ModelAsync(booking, cancellationToken);
        }
    }

    /// <summary>Takes back something the guest was asked for and hasn't paid</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record RemoveStayChargeCommand(Guid Id, Guid ChargeId) : IRequest<StayReservationModel>;

    public class RemoveStayChargeCommandHandler(ElysianContext context, StayPayments payments, StayReservations reservations) : IRequestHandler<RemoveStayChargeCommand, StayReservationModel>
    {
        public async Task<StayReservationModel> Handle(RemoveStayChargeCommand request, CancellationToken cancellationToken)
        {
            var booking = await StayMoney.ReadyAsync(context, payments, request.Id, cancellationToken);
            var line = await context.StayCharges.FirstOrDefaultAsync(c => c.StayChargeId == request.ChargeId && c.StayBookingId == booking.StayBookingId && c.Kind == StayChargeKinds.Extra, cancellationToken)
                ?? throw new NotFoundException(StayMoney.NoLine);
            if (booking.TotalCents - booking.NetPaidCents() < line.Cents)
            {
                throw new ConflictException(StayMoney.PaidLine);
            }
            context.StayCharges.Remove(line);
            booking.TotalCents -= line.Cents;
            booking.LaterCents = Math.Max(0, booking.LaterCents - line.Cents);
            await context.SaveStayAsync(cancellationToken);
            return await reservations.ModelAsync(booking, cancellationToken);
        }
    }

    /// <summary>Gives a guest some of their money back while the stay stands. It goes to their card, never out of the security deposit, and the stay's price is less by as much.</summary>
    /// <param name="Label">Why. The guest is sent it.</param>
    /// <param name="ShownRefundedCents">What had gone back to the card in all when the owner was looking. When more has since, nothing is sent: it may be this very refund, pressed again.</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record GiveBackStayCommand(Guid Id, string? Label, long Cents, long? ShownRefundedCents = null) : IRequest<StayReservationModel>;

    public class GiveBackStayCommandValidator : AbstractValidator<GiveBackStayCommand>
    {
        public GiveBackStayCommandValidator()
        {
            StayMoney.Label(RuleFor(v => v.Label), "Say what it is for. The guest is sent this.");
            RuleFor(v => v.Cents).GreaterThan(0).WithMessage("Say how much to give back.");
        }
    }

    public class GiveBackStayCommandHandler(ElysianContext context, StayPayments payments, StayReservations reservations) : IRequestHandler<GiveBackStayCommand, StayReservationModel>
    {
        public async Task<StayReservationModel> Handle(GiveBackStayCommand request, CancellationToken cancellationToken)
        {
            var booking = await StayMoney.ReadyAsync(context, payments, request.Id, cancellationToken);
            if (request.ShownRefundedCents is { } shown && shown != (booking.RefundedCents ?? 0))
            {
                throw new ConflictException(StayMoney.BackSince);
            }
            var most = Math.Min(booking.SpareRefundableCents(), Math.Max(0, booking.NetPaidCents()));
            if (most <= 0)
            {
                throw new ConflictException(StayMoney.NothingBack);
            }
            if (request.Cents > most)
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.Cents), StayMoney.BackTooMuch)]);
            }
            var label = SiteTestimonials.CleanLine(request.Label)!;
            void GiveBack(StayBooking stay, long cents)
            {
                context.StayCharges.Add(new StayCharge { StayChargeId = Guid.NewGuid(), StayBookingId = stay.StayBookingId, Kind = StayChargeKinds.Refund, Label = label, Cents = -cents });
                stay.TotalCents = Math.Max(0, stay.TotalCents - cents);
                stay.ReturnedCents += cents;
            }
            var back = await payments.RefundAndSaveAsync(booking, request.Cents, StayRefundReasons.Goodwill, async sent =>
            {
                if (sent <= 0)
                {
                    throw new ConflictException(StayPayments.RefundFailed);
                }
                GiveBack(booking, sent);
                await context.SaveStayAsync(cancellationToken);
            }, GiveBack, cancellationToken, keepDeposit: true);
            await payments.TellAsync(booking, (stay, link) => StayEmails.GuestGivenBack(stay, link, label, back, payments.MailSettings), null, cancellationToken);
            return await reservations.ModelAsync(booking, cancellationToken);
        }
    }

    /// <summary>Emails the guest their confirmation again, as the stay stands now</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SendStayReceiptCommand(Guid Id) : IRequest;

    public class SendStayReceiptCommandHandler(ElysianContext context, StayPayments payments) : IRequestHandler<SendStayReceiptCommand>
    {
        public async Task Handle(SendStayReceiptCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayBookingAsync(request.Id, cancellationToken);
            if (booking.Status != StayBookingStatuses.Confirmed)
            {
                throw new ConflictException(StayBookings.NotConfirmed);
            }
            if (booking.GuestEmail == null)
            {
                throw new ConflictException(StayRequests.NoEmail);
            }
            if (!await payments.TellAsync(booking, (stay, link) => StayEmails.GuestConfirmed(stay, link, payments.MailSettings), null, cancellationToken))
            {
                throw new ConflictException(SendStayPaymentLinkCommandHandler.NotSent);
            }
        }
    }

    // ---- Replies kept for later

    /// <summary>Answers an owner writes often, to start a message from</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveStayRepliesCommand(IReadOnlyList<string>? Replies) : IRequest<IReadOnlyList<string>>;

    public class SaveStayRepliesCommandValidator : AbstractValidator<SaveStayRepliesCommand>
    {
        public SaveStayRepliesCommandValidator() => RuleFor(v => v.Replies)
            .Must(r => (r?.Count ?? 0) <= StaySettings.MostReplies).WithMessage($"Up to {StaySettings.MostReplies} replies can be kept.")
            .Must(r => r == null || r.All(x => (StayProperties.CleanText(x)?.Length ?? 0) <= 1000)).WithMessage("A reply must be 1,000 characters or fewer.");
    }

    public class SaveStayRepliesCommandHandler(ElysianContext context, IMemoryCache cache, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor)
        : IRequestHandler<SaveStayRepliesCommand, IReadOnlyList<string>>
    {
        public async Task<IReadOnlyList<string>> Handle(SaveStayRepliesCommand request, CancellationToken cancellationToken)
        {
            List<string> replies = [.. (request.Replies ?? []).Select(StayProperties.CleanText).Where(r => r != null).Select(r => r!)];
            await BookingSettingsWriter.WriteSectionAsync(context, cache, multiTenantContextAccessor, StaySettings.SectionName,
                new Dictionary<string, JToken> { [nameof(StaySettings.SavedReplies)] = new JArray(replies) },
                "This site's settings for stays can't be read, so nothing was changed.", cancellationToken);
            return replies;
        }
    }
}
