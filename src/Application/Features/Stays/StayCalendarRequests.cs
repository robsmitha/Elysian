using System.Security.Cryptography;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Studio;
using Elysian.Application.Features.Testimonials;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Application.Features.Sites;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Elysian.Application.Features.Stays
{
    /// <param name="CheckOut">The day the guest leaves; another guest can arrive that day</param>
    /// <param name="Quote">The price as it was worked out, or null for a stay entered at a price of the owner's own</param>
    /// <param name="IsTest">A test booking, made through the site's test link while its payments were in sandbox: no stay is booked and no money moved</param>
    /// <param name="Agreement">Where its rental agreement stands; null where the site has no such part, and where nothing asked</param>
    /// <param name="ReturnedCents">What was given back while the stay stands. Still in <paramref name="PaidCents"/>, and no longer paid towards it.</param>
    /// <param name="ArrivingAt">When the guest says they will be there: "16:30"</param>
    /// <param name="Unread">Messages from the guest nobody has opened</param>
    /// <param name="ChangeStatus">"asked" when the guest wants it changed, "waiting" while a change waits for their payment; null for neither</param>
    public sealed record StayBookingModel(Guid Id, string Reference, Guid PropertyId, string PropertyName, DateOnly CheckIn, DateOnly CheckOut, int Nights, int Guests,
        string GuestName, string? GuestEmail, string? GuestPhone, string? GuestNote, string? OwnerNote, string Status, string Source, long TotalCents, string Currency,
        StayQuote? Quote, DateTimeOffset CreatedAt, DateTimeOffset? CancelledAt, string? CancelReason, DateTimeOffset? HoldEndsAt = null, long PaidCents = 0,
        DateTimeOffset? PaidAt = null, string? PaidMethod = null, long? RefundedCents = null, DateTimeOffset? RefundedAt = null, long OwedCents = 0,
        long RefundableCents = 0, long DueNowCents = 0, DateOnly? BalanceDueOn = null, DateTimeOffset? BalanceOverdueAt = null, DateTimeOffset? BalanceRemindedAt = null,
        DateTimeOffset? ApprovedAt = null, string? ConfirmMode = null, long SecurityDepositCents = 0, long DepositPaidCents = 0, DateOnly? DepositReturnOn = null,
        DateTimeOffset? DepositReturnedAt = null, long DepositKeptCents = 0, string? DepositKeptNote = null, string? CancelPolicy = null,
        IReadOnlyList<string>? CancelTerms = null, long? TermsRefundCents = null, string? CancelledBy = null, DateTimeOffset? DepositNeedsOwnerAt = null,
        string? ConflictsWith = null, bool IsTest = false, StayAgreementState? Agreement = null, int Children = 0, int Pets = 0, long ReturnedCents = 0,
        string? ArrivingAt = null, DateTimeOffset? ArrivalToldAt = null, DateTimeOffset? ReviewAskedAt = null, DateTimeOffset? ChangedAt = null, int Unread = 0,
        string? ChangeStatus = null)
    {
        // A guest's details stay out of logs
        public override string ToString() => $"{nameof(StayBookingModel)} {{ Reference = {Reference}, Status = {Status} }}";
    }

    /// <param name="End">The day it opens again</param>
    /// <param name="Source">"owner" for dates the owner closed, "feed" for a reservation read from another site's calendar</param>
    /// <param name="Note">The owner's note; on a block from another calendar, what that site calls the reservation, which is somebody else's words</param>
    /// <param name="FeedName">The owner's name for the calendar it came from</param>
    /// <param name="ConflictAt">Set while a stay booked here has some of the same nights</param>
    public sealed record StayBlockModel(Guid Id, Guid PropertyId, DateOnly Start, DateOnly End, int Nights, string? Note, string Source, Guid? FeedId = null,
        string? FeedName = null, DateTimeOffset? ConflictAt = null);

    /// <summary>What has a property's nights between two dates</summary>
    /// <param name="Today">Today's date where the property is</param>
    /// <param name="Bookings">Stays that have any night in the range. Cancelled ones have none, and are left out.</param>
    public sealed record StayCalendarModel(Guid PropertyId, string PropertyName, DateOnly From, DateOnly To, DateOnly Today,
        IReadOnlyList<StayBookingModel> Bookings, IReadOnlyList<StayBlockModel> Blocks);

    /// <param name="Range">"upcoming" or "past"</param>
    /// <param name="Tests">How many test bookings the site holds, in any range: the page offers to remove them while there are any</param>
    public sealed record StayBookingListModel(string Range, IReadOnlyList<StayBookingModel> Items, int Tests = 0);

    public static class StayBookings
    {
        public const string NotFound = "That stay isn't here any more.";
        public const string BlockNotFound = "Those closed dates aren't here any more.";
        public const string AlreadyCancelled = "This stay has already been cancelled.";
        public const string NeverPaid = "This guest never paid, so their dates were already released. There is nothing to cancel.";
        public const string AlreadyPaid = "This stay is already paid for.";
        public const string Declined = "This request was declined, so its dates were already released. There is nothing to cancel.";
        public const string AnswerInstead = "This is a request waiting for your answer. Decline it instead, and the guest is told.";
        public const string RefundTooMuch = "That is more than can be returned to the guest's card.";
        public const string NoDeposit = "This stay has no security deposit being held.";
        public const string DepositSettled = "This stay's security deposit has already been settled.";
        public const string KeepTooMuch = "That is more than the security deposit.";
        public const string CancelledByGuest = "Cancelled by the guest.";
        public const string NotConfirmed = "Only a confirmed stay can be marked as paid.";
        public const string Changed = "This stay was changed a moment ago. Reload the page and try again.";

        /// <summary>The most a list shows at once: a year of full weekends is far fewer</summary>
        public const int MaxListed = 500;

        // No 0, O, 1 or I: read over the phone, they are each other
        private const string ReferenceLetters = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

        public static string NewReference() => "S" + RandomNumberGenerator.GetString(ReferenceLetters, 7);

        /// <param name="today">Today where the property is. Given, the model says what the stay's own terms would give back if it were cancelled now.</param>
        public static StayBookingModel ToModel(this StayBooking booking, DateOnly? today = null) => new(booking.StayBookingId, booking.Reference, booking.StayPropertyId, booking.PropertyName,
            booking.CheckIn, booking.CheckOut, booking.CheckOut.DayNumber - booking.CheckIn.DayNumber, booking.Guests, booking.GuestName, booking.GuestEmail,
            booking.GuestPhone, booking.GuestNote, booking.OwnerNote, booking.Status, booking.Source, booking.TotalCents, booking.Currency,
            StayPricingRead.Quote(booking.QuoteJson), booking.CreatedAt, booking.CancelledAt, booking.CancelReason, booking.HoldEndsAt, booking.PaidCents,
            booking.PaidAt, booking.PaidMethod, booking.RefundedCents, booking.RefundedAt, booking.OwedCents(), booking.RefundableCents(), booking.DueNowCents,
            booking.BalanceDueOn, booking.BalanceOverdueAt, booking.BalanceRemindedAt, booking.ApprovedAt, booking.ConfirmMode, booking.SecurityDepositCents,
            booking.DepositPaidCents, booking.DepositReturnOn, booking.DepositReturnedAt, booking.DepositKeptCents, booking.DepositKeptNote, booking.CancelPolicy,
            StayCancelTerms.Read(booking.CancelTermsJson) is { } tiers ? StayCancelTerms.Describe(tiers) : null,
            today is { } day && booking.Status == StayBookingStatuses.Confirmed && StayCancelTerms.Read(booking.CancelTermsJson) is { } terms
                ? StayCancelTerms.RefundCents(terms, booking, day) : null,
            booking.CancelledBy, booking.DepositNeedsOwnerAt, IsTest: booking.IsTest, Children: booking.Children, Pets: booking.Pets, ReturnedCents: booking.ReturnedCents,
            ArrivingAt: booking.ArrivingAt is { } at ? PublishedStayProperties.Clock(at) : null, ArrivalToldAt: booking.ArrivalToldAt, ReviewAskedAt: booking.ReviewAskedAt,
            ChangedAt: booking.ChangedAt);

        /// <summary>What has been paid towards the stay and not given back while it stands</summary>
        public static long NetPaidCents(this StayBooking booking) => booking.PaidCents - booking.ReturnedCents;

        /// <summary>What can go back to the card without touching a security deposit still being held, or what was kept of one</summary>
        public static long SpareRefundableCents(this StayBooking booking) =>
            Math.Max(0, booking.RefundableCents() - (booking.DepositReturnedAt == null ? booking.DepositPaidCents : booking.DepositKeptCents));

        /// <summary>What is still to pay, whatever the stay's state: the rest of its price, and a security deposit not yet taken</summary>
        public static long DueCents(this StayBooking booking) =>
            Math.Max(0, booking.TotalCents - booking.NetPaidCents()) + Math.Max(0, booking.SecurityDepositCents - booking.DepositPaidCents);

        /// <summary>What is still to pay on a stay that has its nights; 0 on one that is over or called off</summary>
        public static long OwedCents(this StayBooking booking) => StayBookingStatuses.HasNights.Contains(booking.Status) ? booking.DueCents() : 0;

        /// <summary>
        /// What can still be given back to the guest's card: what was paid by card towards the stay and as a
        /// security deposit, less what has gone back already
        /// </summary>
        public static long RefundableCents(this StayBooking booking) =>
            Math.Max(0, booking.PaidCents - booking.OtherPaidCents + booking.DepositPaidCents - (booking.RefundedCents ?? 0));

        public static StayBlockModel ToModel(this StayBlock block, string? feedName = null) =>
            new(block.StayBlockId, block.StayPropertyId, block.Start, block.End, block.End.DayNumber - block.Start.DayNumber, block.Note, block.Source, block.StayFeedId,
                block.StayFeedId == null ? null : feedName ?? StayFeeds.OtherCalendar, block.ConflictAt);

        public static async Task<StayBooking> StayBookingAsync(this ElysianContext context, Guid id, CancellationToken cancellationToken) =>
            await context.StayBookings.FirstOrDefaultAsync(b => b.StayBookingId == id, cancellationToken) ?? throw new NotFoundException(NotFound);
    }

    /// <summary>
    /// A property's calendar: the stays and closed dates with any night between two dates. Left out, the
    /// range is this month and the eleven after it.
    /// </summary>
    /// <param name="To">The day after the last night wanted</param>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetStayCalendarQuery(Guid PropertyId, DateOnly? From = null, DateOnly? To = null) : IRequest<StayCalendarModel>;

    public class GetStayCalendarQueryHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<GetStayCalendarQuery, StayCalendarModel>
    {
        public const int MaxDays = 800;

        public async Task<StayCalendarModel> Handle(GetStayCalendarQuery request, CancellationToken cancellationToken)
        {
            var property = await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == request.PropertyId, cancellationToken)
                ?? throw new NotFoundException(StayProperties.NotFound);
            var today = property.Today(timeProvider);
            var from = request.From ?? new DateOnly(today.Year, today.Month, 1);
            var to = request.To ?? from.AddMonths(12);
            if (to <= from || to.DayNumber - from.DayNumber > MaxDays)
            {
                to = from.AddDays(MaxDays);
            }

            var bookings = await context.StayBookings.AsNoTracking()
                .Where(b => b.StayPropertyId == property.StayPropertyId && StayBookingStatuses.HasNights.Contains(b.Status) && b.CheckIn < to && b.CheckOut > from)
                .OrderBy(b => b.CheckIn)
                .ToListAsync(cancellationToken);
            var blocks = await context.StayBlocks.AsNoTracking()
                .Where(b => b.StayPropertyId == property.StayPropertyId && b.Start < to && b.End > from)
                .OrderBy(b => b.Start)
                .ToListAsync(cancellationToken);

            var feeds = blocks.Any(b => b.StayFeedId != null)
                ? await context.StayFeeds.AsNoTracking().Where(f => f.StayPropertyId == property.StayPropertyId).ToDictionaryAsync(f => f.StayFeedId, f => f.Name, cancellationToken)
                : [];
            return new StayCalendarModel(property.StayPropertyId, property.Name, from, to, today,
                await context.WithConflictsAsync([.. bookings.Select(b => b.ToModel())], cancellationToken),
                [.. blocks.Select(b => b.ToModel(b.StayFeedId is { } id && feeds.TryGetValue(id, out var name) ? name : null))]);
        }
    }

    /// <summary>
    /// Closes a property from one day up to another: nobody can book those nights. Refused when a stay or
    /// another block already has any of them.
    /// </summary>
    /// <param name="End">The day it opens again; a guest can arrive that day</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record CreateStayBlockCommand(Guid PropertyId, DateOnly Start, DateOnly End, string? Note) : IRequest<StayBlockModel>;

    public class CreateStayBlockCommandValidator : AbstractValidator<CreateStayBlockCommand>
    {
        public CreateStayBlockCommandValidator()
        {
            RuleFor(v => v.End)
                .Must((v, end) => end > v.Start).WithMessage("Choose a day to open again that is after the first closed night.")
                .Must((v, end) => end.DayNumber - v.Start.DayNumber <= StayBlock.MaxNights).WithMessage("Dates can be closed for up to two years at a time.");
            RuleFor(v => v.Note)
                .Must(n => (SiteTestimonials.CleanLine(n)?.Length ?? 0) <= StayBlock.MaxNoteLength).WithMessage($"A note must be {StayBlock.MaxNoteLength} characters or fewer.");
        }
    }

    public class CreateStayBlockCommandHandler(ElysianContext context) : IRequestHandler<CreateStayBlockCommand, StayBlockModel>
    {
        public async Task<StayBlockModel> Handle(CreateStayBlockCommand request, CancellationToken cancellationToken)
        {
            var property = await context.StayPropertyAsync(request.PropertyId, cancellationToken);
            var block = new StayBlock
            {
                StayBlockId = Guid.NewGuid(),
                StayPropertyId = property.StayPropertyId,
                Start = request.Start,
                End = request.End,
                Note = SiteTestimonials.CleanLine(request.Note),
                Source = StayBlockSources.Owner,
            };
            context.StayBlocks.Add(block);
            await context.TakeNightsAsync(property.StayPropertyId, block.Start, block.End, null, block.StayBlockId, cancellationToken, StayNights.NotFree, overGaps: true);
            await context.SaveNightsAsync(cancellationToken, StayNights.NotFree);
            return block.ToModel();
        }
    }

    /// <summary>Opens closed dates again</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DeleteStayBlockCommand(Guid Id) : IRequest;

    public class DeleteStayBlockCommandHandler(ElysianContext context) : IRequestHandler<DeleteStayBlockCommand>
    {
        public async Task Handle(DeleteStayBlockCommand request, CancellationToken cancellationToken)
        {
            var block = await context.StayBlocks.FirstOrDefaultAsync(b => b.StayBlockId == request.Id, cancellationToken)
                ?? throw new NotFoundException(StayBookings.BlockNotFound);
            if (block.Source == StayBlockSources.Feed)
            {
                // It would only come back the next time that calendar is read
                throw new ConflictException(StayFeeds.FromFeed);
            }
            await context.FreeBlockNightsAsync(block.StayBlockId, cancellationToken);
            block.IsDeleted = true;
            await context.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// A stay the owner enters themselves: taken by phone, or for family. It takes its nights exactly as a
    /// guest's booking does. The rules made for guests (notice, shortest stay, which days) don't apply to the
    /// owner; the price is worked out from the property's rates unless the owner gives one.
    /// </summary>
    /// <param name="HoldDays">Hold the dates this many days for the guest to pay by card; left out, the stay is confirmed as it is</param>
    /// <param name="Message">The owner's words to the guest, with the link to pay</param>
    /// <param name="TotalCents">What was agreed, in cents; left out, the property's own price for those nights, or nothing when it has no rates</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record CreateOwnerStayBookingCommand(Guid PropertyId, DateOnly CheckIn, DateOnly CheckOut, int Guests, string? GuestName, string? GuestEmail,
        string? GuestPhone, string? Note, long? TotalCents = null, int Children = 0, int Pets = 0, int? HoldDays = null, string? Message = null) : IRequest<StayBookingModel>;

    public class CreateOwnerStayBookingCommandValidator : AbstractValidator<CreateOwnerStayBookingCommand>
    {
        public CreateOwnerStayBookingCommandValidator()
        {
            RuleFor(v => v.CheckOut)
                .Must((v, checkOut) => checkOut > v.CheckIn).WithMessage("Choose a check-out date after the check-in date.")
                .Must((v, checkOut) => checkOut.DayNumber - v.CheckIn.DayNumber <= StayBooking.MaxNights).WithMessage($"A stay can be up to {StayBooking.MaxNights} nights.");
            RuleFor(v => v.Guests).InclusiveBetween(1, StayProperty.MaxGuestsLimit).WithMessage($"Guests must be between 1 and {StayProperty.MaxGuestsLimit}.");
            RuleFor(v => v.GuestName)
                .Must(n => SiteTestimonials.CleanLine(n) != null).WithMessage("Say who is staying.")
                .Must(n => (SiteTestimonials.CleanLine(n)?.Length ?? 0) <= 120).WithMessage("A name must be 120 characters or fewer.");
            RuleFor(v => v.GuestEmail).EmailAddress().MaximumLength(254).When(v => !string.IsNullOrWhiteSpace(v.GuestEmail)).WithMessage("That email address doesn't look right.");
            RuleFor(v => v.Children).Must((v, n) => n >= 0 && n < Math.Max(1, v.Guests)).WithMessage("At least one guest has to be an adult.");
            RuleFor(v => v.Pets).InclusiveBetween(0, StayRules.MostPets).WithMessage($"Pets must be between 0 and {StayRules.MostPets}.");
            RuleFor(v => v.HoldDays).Must(d => d is null or (>= 1 and <= 7)).WithMessage("Dates can be held for one to seven days.")
                .Must((v, d) => d == null || !string.IsNullOrWhiteSpace(v.GuestEmail)).WithMessage("They need an email address: that is where the link to pay goes.");
            RuleFor(v => v.Message).Must(n => (StayProperties.CleanText(n)?.Length ?? 0) <= 1000).WithMessage("Your message must be 1,000 characters or fewer.");
            RuleFor(v => v.GuestPhone).Must(p => (SiteTestimonials.CleanLine(p)?.Length ?? 0) <= 40).WithMessage("A phone number must be 40 characters or fewer.");
            RuleFor(v => v.Note).Must(n => (StayProperties.CleanText(n)?.Length ?? 0) <= StayBooking.MaxNoteLength).WithMessage($"A note must be {StayBooking.MaxNoteLength:N0} characters or fewer.");
            RuleFor(v => v.TotalCents).Must(c => c == null || c is >= 0 and <= 100_000_000).WithMessage("The total must be between $0 and $1,000,000.");
        }
    }

    /// <param name="payments">Left out on a host that takes no payments: dates can then not be held for a guest to pay</param>
    public class CreateOwnerStayBookingCommandHandler(ElysianContext context, TimeProvider timeProvider, ILogger<CreateOwnerStayBookingCommandHandler>? logger = null,
        StayPayments? payments = null, ITenantSettings<StaySettings>? settings = null) : IRequestHandler<CreateOwnerStayBookingCommand, StayBookingModel>
    {
        public const string NoCard = "To hold dates for somebody to pay, your site has to be able to take card payments. Connect them first, or add the stay as confirmed.";
        public const string NoPrice = "Give the stay a price, so there is something for them to pay.";
        public const string Began = "Those dates have begun already, so they can't be held for somebody to pay.";

        public async Task<StayBookingModel> Handle(CreateOwnerStayBookingCommand request, CancellationToken cancellationToken)
        {
            var property = await context.StayPropertyAsync(request.PropertyId, cancellationToken);
            var seasons = (await context.StayRates.AsNoTracking().Where(r => r.StayPropertyId == property.StayPropertyId).ToListAsync(cancellationToken))
                .Select(r => r.ToSeason()).ToList();
            // The owner's own price stands alone; without one the property's rates say what the stay costs
            var quote = request.TotalCents == null
                ? StayQuoteCalculator.Quote(await context.PricingNowAsync(property, timeProvider, cancellationToken), seasons, request.CheckIn, request.CheckOut, request.Guests,
                    property.Today(timeProvider), forOwner: true, ask: new StayAsk(request.Pets)).Quote
                : null;
            var total = request.TotalCents ?? quote?.TotalCents ?? 0;
            var (now, today) = (timeProvider.GetUtcNow(), property.Today(timeProvider));
            var terms = settings?.Value ?? new StaySettings();
            var plan = StayPayPlan.For(terms, total, request.CheckIn, today, property.SecurityDepositCents);
            if (request.HoldDays != null)
            {
                if (request.CheckIn < today)
                {
                    throw new ConflictException(Began);
                }
                if (payments == null || !await payments.CanBookAsync(test: false, cancellationToken) || await context.PrimaryUrlAsync(cancellationToken) == null)
                {
                    throw new ConflictException(NoCard);
                }
                if (!StayPayments.Payable(plan.DueNowCents))
                {
                    throw new ConflictException(NoPrice);
                }
            }

            var booking = new StayBooking
            {
                StayBookingId = Guid.NewGuid(),
                Reference = StayBookings.NewReference(),
                StayPropertyId = property.StayPropertyId,
                PropertyName = property.Name,
                PropertySlug = property.Slug,
                CheckIn = request.CheckIn,
                CheckOut = request.CheckOut,
                Guests = request.Guests,
                Children = request.Children,
                Pets = request.Pets,
                GuestName = SiteTestimonials.CleanLine(request.GuestName)!,
                GuestEmail = string.IsNullOrWhiteSpace(request.GuestEmail) ? null : request.GuestEmail.Trim().ToLowerInvariant(),
                GuestPhone = SiteTestimonials.CleanLine(request.GuestPhone),
                OwnerNote = StayProperties.CleanText(request.Note),
                Status = StayBookingStatuses.Confirmed,
                Source = StayBookingSources.Owner,
                QuoteJson = quote == null ? null : StayPricingRead.QuoteJson(quote),
                TotalCents = total,
                Currency = StayQuoteCalculator.Currency,
            };
            if (request.HoldDays is { } hold)
            {
                // As a request the owner has said yes to: the dates are theirs until they pay or the time runs out
                (booking.Status, booking.ApprovedAt, booking.HoldEndsAt) = (StayBookingStatuses.Approved, now, now.AddDays(hold));
                (booking.ConfirmMode, booking.DueNowCents, booking.BalanceDueOn) = (StayConfirmModes.Request, plan.StayNowCents, plan.LaterDueOn);
                booking.SecurityDepositCents = plan.SecurityDepositCents;
                booking.DepositReturnOn = plan.SecurityDepositCents > 0
                    ? request.CheckOut.AddDays(Math.Clamp(terms.DepositReturnDays, StaySettings.MinDepositReturnDays, StaySettings.MaxDepositReturnDays)) : null;
                booking.CancelPolicy = StayCancelPolicies.Normalize(terms.CancelPolicy);
                booking.CancelTermsJson = StayCancelTerms.ToJson(StayCancelTerms.For(terms.CancelPolicy));
            }
            context.StayBookings.Add(booking);
            await context.TakeNightsAsync(property.StayPropertyId, booking.CheckIn, booking.CheckOut, booking.StayBookingId, null, cancellationToken, StayNights.NotFree,
                gapNights: Math.Clamp(property.GapNights, 0, StayDetails.MostGapNights), overGaps: true);
            await context.SaveNightsAsync(cancellationToken, StayNights.NotFree);
            await context.TrySeeGuestAsync(booking, timeProvider.GetUtcNow(), logger ?? NullLogger<CreateOwnerStayBookingCommandHandler>.Instance, cancellationToken);
            if (request.HoldDays is { } days && payments != null)
            {
                var message = StayProperties.CleanText(request.Message);
                var until = StayArrivals.When(TimeZoneInfo.ConvertTime(booking.HoldEndsAt!.Value, property.Zone()).DateTime);
                if (!await payments.TellAsync(booking, (stay, link) => StayEmails.GuestOffered(stay, link!, plan.DueNowCents, until, message, payments.MailSettings), null, cancellationToken))
                {
                    logger?.LogWarning("The email offering stay {Reference} didn't leave; its owner can send the link again", booking.Reference);
                }
            }
            return booking.ToModel();
        }
    }

    /// <summary>
    /// Calls a stay off and gives its nights back. The stay is kept, marked cancelled, and a guest with an
    /// email address is told.
    /// </summary>
    /// <param name="Reason">The owner's own words, which the guest is sent</param>
    /// <param name="Refund">Give money back to the guest's card. Nothing is cancelled unless the refund is made.</param>
    /// <param name="RefundCents">How much; left out, everything that can go back. The owner can always give back more than the stay's terms say.</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record CancelStayBookingCommand(Guid Id, string? Reason = null, bool Refund = false, long? RefundCents = null) : IRequest<StayBookingModel>;

    public class CancelStayBookingCommandValidator : AbstractValidator<CancelStayBookingCommand>
    {
        public CancelStayBookingCommandValidator()
        {
            RuleFor(v => v.Reason).Must(r => (SiteTestimonials.CleanLine(r)?.Length ?? 0) <= 500).WithMessage("A reason must be 500 characters or fewer.");
            RuleFor(v => v.RefundCents).Must(c => c is null or > 0).WithMessage("Say how much to give back, or choose not to refund.");
        }
    }

    /// <param name="payments">Left out on a host that takes no payments: there is then nothing to close or give back</param>
    public class CancelStayBookingCommandHandler(ElysianContext context, TimeProvider timeProvider, StayPayments? payments = null, ILogger<CancelStayBookingCommandHandler>? logger = null)
        : IRequestHandler<CancelStayBookingCommand, StayBookingModel>
    {
        public async Task<StayBookingModel> Handle(CancelStayBookingCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayBookingAsync(request.Id, cancellationToken);
            if (booking.Status == StayBookingStatuses.Cancelled)
            {
                throw new ConflictException(StayBookings.AlreadyCancelled);
            }
            if (booking.Status == StayBookingStatuses.Expired)
            {
                throw new ConflictException(StayBookings.NeverPaid);
            }
            if (booking.Status == StayBookingStatuses.Declined)
            {
                throw new ConflictException(StayBookings.Declined);
            }
            if (booking.Status == StayBookingStatuses.Requested)
            {
                throw new ConflictException(StayBookings.AnswerInstead);
            }

            // A guest may be on a page paying towards it this moment. It is closed first, and if they had just
            // paid, the owner looks again: cancelling a stay with that payment on it is a different decision.
            var was = booking.Status;
            if (payments != null && await payments.ClosePendingAsync(booking, cancellationToken))
            {
                throw new ConflictException(was == StayBookingStatuses.Confirmed ? StayPayments.BalancePaidJustNow : StayPayments.PaidJustNow);
            }

            // The money goes back before anything is called off: if Stripe won't, nothing has changed
            long refunded = 0;
            var owed = booking.RefundableCents();
            if (request.Refund && request.RefundCents > owed)
            {
                throw new CustomValidationException([new FluentValidation.Results.ValidationFailure(nameof(request.RefundCents), StayBookings.RefundTooMuch)]);
            }
            if (request.Refund && owed > 0)
            {
                refunded = payments == null ? 0 : await payments.RefundAsync(booking, request.RefundCents, StayRefundReasons.Cancellation, cancellationToken);
                if (refunded == 0)
                {
                    throw new ConflictException(StayPayments.RefundFailed);
                }
            }

            // Someone who was only ever on Stripe's page is told by that page; everyone else is told by email
            var tell = booking.Status != StayBookingStatuses.Held;
            booking.HoldEndsAt = null;
            booking.Status = StayBookingStatuses.Cancelled;
            booking.CancelledAt = timeProvider.GetUtcNow();
            booking.CancelReason = SiteTestimonials.CleanLine(request.Reason);
            booking.CancelledBy = StayCancelledBy.Owner;
            await context.FreeBookingNightsAsync(booking.StayBookingId, cancellationToken);
            await context.DropChangesAsync(booking, booking.CancelledAt.Value, cancellationToken);
            try
            {
                // The status is checked as it is saved, so the nights are given back once however many ask at once
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                throw new ConflictException(StayBookings.Changed);
            }

            await context.WithdrawAgreementAsync(booking, timeProvider.GetUtcNow(), logger, cancellationToken);
            if (tell && payments != null)
            {
                await payments.TellCancelledAsync(booking, refunded, cancellationToken);
            }
            return booking.ToModel();
        }
    }

    /// <summary>
    /// The owner says what was left on a stay was paid some other way (cash, a cheque, a transfer): it is
    /// recorded as paid in full. Only for a confirmed stay with something still to pay. What was recorded
    /// this way is never given back through Stripe: there is no card to give it back to.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record MarkStayBookingPaidCommand(Guid Id) : IRequest<StayBookingModel>;

    /// <param name="payments">Left out on a host that takes no payments: there is then no page a guest could be paying on</param>
    public class MarkStayBookingPaidCommandHandler(ElysianContext context, TimeProvider timeProvider, StayPayments? payments = null)
        : IRequestHandler<MarkStayBookingPaidCommand, StayBookingModel>
    {
        public async Task<StayBookingModel> Handle(MarkStayBookingPaidCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayBookingAsync(request.Id, cancellationToken);
            if (booking.Status != StayBookingStatuses.Confirmed)
            {
                throw new ConflictException(StayBookings.NotConfirmed);
            }
            if (booking.DueCents() <= 0)
            {
                throw new ConflictException(StayBookings.AlreadyPaid);
            }

            // A page the guest could pay the same money on is closed first, so it can't be paid twice
            if (payments != null && await payments.ClosePendingAsync(booking, cancellationToken))
            {
                throw new ConflictException(StayPayments.BalancePaidJustNow);
            }

            var rest = Math.Max(0, booking.TotalCents - booking.NetPaidCents());
            booking.OtherPaidCents += rest;
            booking.PaidCents += rest;
            // A security deposit taken some other way is the owner's to hold and to give back: nothing more is asked for here
            booking.SecurityDepositCents = booking.DepositPaidCents;
            booking.PaidAt ??= timeProvider.GetUtcNow();
            booking.PaidMethod ??= StayPaidMethods.Other;
            booking.BalanceOverdueAt = null;
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                throw new ConflictException(StayBookings.Changed);
            }
            return booking.ToModel();
        }
    }

    /// <summary>The owner's own note on a stay. The guest never sees it.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SetStayBookingNoteCommand(Guid Id, string? Note) : IRequest<StayBookingModel>;

    public class SetStayBookingNoteCommandValidator : AbstractValidator<SetStayBookingNoteCommand>
    {
        public SetStayBookingNoteCommandValidator() =>
            RuleFor(v => v.Note).Must(n => (StayProperties.CleanText(n)?.Length ?? 0) <= StayBooking.MaxNoteLength).WithMessage($"A note must be {StayBooking.MaxNoteLength:N0} characters or fewer.");
    }

    public class SetStayBookingNoteCommandHandler(ElysianContext context) : IRequestHandler<SetStayBookingNoteCommand, StayBookingModel>
    {
        public async Task<StayBookingModel> Handle(SetStayBookingNoteCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayBookingAsync(request.Id, cancellationToken);
            booking.OwnerNote = StayProperties.CleanText(request.Note);
            await context.SaveChangesAsync(cancellationToken);
            return booking.ToModel();
        }
    }

    /// <summary>
    /// Every property's stays with who is staying, soonest first; or "past" for the ones that have ended or
    /// were cancelled, latest first. A stay whose guest never paid is in neither: it never happened.
    /// Holds guests' contact details, so a host never caches it.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetStayBookingsQuery(string? Range = null) : IRequest<StayBookingListModel>;

    public class GetStayBookingsQueryHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<GetStayBookingsQuery, StayBookingListModel>
    {
        public const string Upcoming = "upcoming";
        public const string Past = "past";

        public async Task<StayBookingListModel> Handle(GetStayBookingsQuery request, CancellationToken cancellationToken)
        {
            // A stay is past once its last morning has gone everywhere: a day's grace covers every time zone
            var today = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime).AddDays(-1);
            var past = string.Equals(request.Range, Past, StringComparison.OrdinalIgnoreCase);
            var query = context.StayBookings.AsNoTracking();
            var bookings = past
                ? await query.Where(b => (b.CheckOut < today && b.Status == StayBookingStatuses.Confirmed) || b.Status == StayBookingStatuses.Cancelled
                        || b.Status == StayBookingStatuses.Declined)
                    .OrderByDescending(b => b.CheckIn).Take(StayBookings.MaxListed).ToListAsync(cancellationToken)
                : await query.Where(b => b.CheckOut >= today && StayBookingStatuses.HasNights.Contains(b.Status))
                    .OrderBy(b => b.CheckIn).Take(StayBookings.MaxListed).ToListAsync(cancellationToken);
            return new StayBookingListModel(past ? Past : Upcoming, await context.WithOpenWorkAsync(await context.WithAgreementsAsync(
                    await context.WithConflictsAsync([.. bookings.Select(b => b.ToModel())], cancellationToken), cancellationToken), cancellationToken),
                await context.StayBookings.CountAsync(b => b.IsTest, cancellationToken));
        }
    }

    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetStayBookingQuery(Guid Id) : IRequest<StayBookingModel>;

    /// <param name="timeProvider">Given, the stay also says what its own cancellation terms would give back today</param>
    public class GetStayBookingQueryHandler(ElysianContext context, TimeProvider? timeProvider = null) : IRequestHandler<GetStayBookingQuery, StayBookingModel>
    {
        public async Task<StayBookingModel> Handle(GetStayBookingQuery request, CancellationToken cancellationToken)
        {
            var booking = await context.StayBookings.AsNoTracking().FirstOrDefaultAsync(b => b.StayBookingId == request.Id, cancellationToken)
                ?? throw new NotFoundException(StayBookings.NotFound);
            if (timeProvider == null)
            {
                return (await context.WithOpenWorkAsync(await context.WithAgreementsAsync(await context.WithConflictsAsync([booking.ToModel()], cancellationToken), cancellationToken), cancellationToken))[0];
            }

            var property = await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == booking.StayPropertyId, cancellationToken);
            return (await context.WithOpenWorkAsync(await context.WithAgreementsAsync(await context.WithConflictsAsync(
                [booking.ToModel(property?.Today(timeProvider) ?? DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime))], cancellationToken), cancellationToken), cancellationToken))[0];
        }
    }
}
