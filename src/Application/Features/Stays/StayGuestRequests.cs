using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Stays
{
    /// <summary>A guest's own booking, as their page shows it. Nothing of the owner's notes is in it.</summary>
    /// <param name="Status">One of <see cref="StayBookingStatuses"/></param>
    /// <param name="PayUrl">Where to pay, while a page at Stripe is open for this stay</param>
    /// <param name="HoldEndsAt">When what the stay is waiting for runs out: the guest's payment (held, approved) or the owner's answer (requested)</param>
    /// <param name="CheckInTime">"15:00"; null when the place is no longer there</param>
    /// <param name="OwedCents">What is still to pay, while the stay is alive; 0 otherwise</param>
    /// <param name="DueNowCents">What paying now would charge: the first part, the rest, or everything. 0 when there is nothing to pay from this page.</param>
    /// <param name="BalanceDueOn">The day the rest is due, on a stay paid in two parts</param>
    /// <param name="CanPay">The page may offer a button to pay: the stay is approved and waiting, or confirmed with something left</param>
    /// <param name="SecurityDepositCents">A security deposit on top of the total: taken with the last payment, given back after the stay. 0 for none.</param>
    /// <param name="DepositPaidCents">How much of it has been paid. Never part of <paramref name="PaidCents"/>.</param>
    /// <param name="DepositReturnOn">The day it goes back by</param>
    /// <param name="DepositReturnedAt">When it was settled: given back, less anything kept</param>
    /// <param name="DepositKeptNote">The host's words about what was kept, once it is settled</param>
    /// <param name="CancelTerms">The cancellation terms this stay was booked under, in sentences; null when it has none of its own</param>
    /// <param name="CanCancel">The guest can call it off from this page right now</param>
    /// <param name="CancelRefundCents">What would go back to their card if they did, security deposit included</param>
    /// <param name="CancelledBy">"guest" or "owner" on a cancelled stay</param>
    /// <param name="Address">Where the place is, a line each, once the stay is confirmed and until it is over. Null otherwise: the site's pages give the town, never the door.</param>
    /// <param name="ArrivalInstructions">The host's words on getting in (a door code, where the key is): only once nothing is owed, and only until check-out day</param>
    /// <param name="IsTest">A test booking, made through the site's test link: no stay is booked and no money moves. The page says so.</param>
    /// <param name="Place">What they need while they are there, once the stay is confirmed and paid for, and until the day they leave</param>
    /// <param name="Change">A change that waits: for them to pay, or for the host to answer</param>
    /// <param name="Agreement">Their rental agreement, once it has been sent: to read and sign, or as they signed it. Only where the page is read, not where it is changed.</param>
    public sealed record StayGuestBookingModel(string Status, string Reference, string PropertyName, string PropertySlug, DateOnly CheckIn, DateOnly CheckOut,
        int Nights, int Guests, long TotalCents, long PaidCents, long? RefundedCents, string Currency, string? PayUrl, DateTimeOffset? HoldEndsAt,
        string? CheckInTime, string? CheckOutTime, string GuestName, long OwedCents = 0, long DueNowCents = 0, DateOnly? BalanceDueOn = null, bool CanPay = false,
        long SecurityDepositCents = 0, long DepositPaidCents = 0, DateOnly? DepositReturnOn = null, DateTimeOffset? DepositReturnedAt = null, long DepositKeptCents = 0,
        string? DepositKeptNote = null, IReadOnlyList<string>? CancelTerms = null, bool CanCancel = false, long CancelRefundCents = 0, string? CancelledBy = null,
        IReadOnlyList<string>? Address = null, string? ArrivalInstructions = null, bool PayOnline = true, bool IsTest = false, StayGuestAgreementModel? Agreement = null,
        int Children = 0, int Pets = 0, long ReturnedCents = 0, StayGuestPlaceModel? Place = null, StayChangeModel? Change = null, bool CanAskChange = false,
        IReadOnlyList<StayMessageModel>? Messages = null, bool CanWrite = false, bool CanReview = false, IReadOnlyList<StayChargeModel>? Charges = null,
        IReadOnlyList<string>? Rules = null, string? HouseRules = null, StayQuote? Quote = null)
    {
        // A guest's name and where they pay stay out of logs
        public override string ToString() => $"{nameof(StayGuestBookingModel)} {{ Reference = {Reference}, Status = {Status} }}";
    }

    public static class StayBookingOutcomes
    {
        /// <summary>The dates are held: the guest pays at <see cref="StayBookingStartModel.PayUrl"/></summary>
        public const string Pay = "pay";

        /// <summary>Someone else has one of those nights</summary>
        public const string Taken = "taken";

        /// <summary>The dates break one of the property's rules; the message says which</summary>
        public const string Problem = "problem";

        /// <summary>The site can't take a booking online right now</summary>
        public const string Unavailable = "unavailable";

        /// <summary>The same request again, for a stay that is already paid for</summary>
        public const string Confirmed = "confirmed";

        /// <summary>The dates are kept while the owner answers. Nothing is charged; the guest hears back by email.</summary>
        public const string Requested = "requested";

        /// <summary>What a bot is told</summary>
        public const string Received = "received";
    }

    /// <param name="Outcome">One of <see cref="StayBookingOutcomes"/></param>
    /// <param name="Message">Words for the guest, when there is something to say</param>
    /// <param name="Problem">One of <see cref="StayQuoteProblems"/> when the outcome is a problem with the dates</param>
    /// <param name="Token">The guest's key to this booking, for their browser to keep. Given once.</param>
    public sealed record StayBookingStartModel(string Outcome, string? Message = null, string? Problem = null, string? Token = null, string? PayUrl = null,
        StayGuestBookingModel? Booking = null)
    {
        public override string ToString() => $"{nameof(StayBookingStartModel)} {{ Outcome = {Outcome} }}";
    }

    public static partial class StayGuests
    {
        public const string NotOnline = "Online booking isn't available right now. Please get in touch and we'll arrange your stay together.";
        public const string PaymentNotStarted = "We couldn't start your payment just now, and your card was not charged. Please try again in a moment.";
        public const string RanOut = "The time to pay for those dates ran out, so they were released. Please choose your dates again.";
        public const string PriceMoved = "The price of this stay changed while you were booking. Please look at it again.";
        public const string Closed = "That request is no longer open. Please choose your dates again.";
        public const string NotHuman = "We couldn't verify you're human. Please complete the verification again and resubmit.";

        [GeneratedRegex("^[A-Za-z0-9-]{16,64}$")]
        public static partial Regex RequestId();

        /// <summary>The stay a key opens. A key that is no key, or opens nothing on this site, finds nothing: the two are never told apart.</summary>
        public static async Task<StayBooking> StayByTokenAsync(this ElysianContext context, string? token, CancellationToken cancellationToken)
        {
            if (!BookingLinkTokens.IsWellFormed(token))
            {
                throw new NotFoundException();
            }

            var hash = BookingLinkTokens.Hash(token!);
            var id = await context.StayBookingLinks.AsNoTracking().Where(l => l.TokenHash == hash).Select(l => (Guid?)l.StayBookingId).FirstOrDefaultAsync(cancellationToken)
                ?? throw new NotFoundException();
            return await context.StayBookings.FirstOrDefaultAsync(b => b.StayBookingId == id, cancellationToken) ?? throw new NotFoundException();
        }

        /// <summary>
        /// A new key to a stay's own page, for a browser or an email. Added, not saved: the caller saves it with
        /// whatever it is for. Keys given out before keep working, so an older email's link still opens.
        /// </summary>
        public static string NewStayLink(this ElysianContext context, StayBooking booking, TimeProvider timeProvider)
        {
            var token = BookingLinkTokens.New();
            context.StayBookingLinks.Add(new StayBookingLink
            {
                StayBookingLinkId = Guid.NewGuid(),
                StayBookingId = booking.StayBookingId,
                TokenHash = BookingLinkTokens.Hash(token),
                CreatedAt = timeProvider.GetUtcNow(),
            });
            return token;
        }

        /// <param name="online">
        /// False when the site can't take a card payment right now. The page then offers no button to pay with,
        /// and where money is still owed the host arranges it themselves: what is owed here is the stay's
        /// price alone, and a security deposit is named but neither counted, taken nor given back by the site.
        /// <see cref="StayPayments.GuestModelAsync"/> finds out; the default is for a stay that owes nothing or is over.
        /// </param>
        public static async Task<StayGuestBookingModel> ToGuestModelAsync(this ElysianContext context, StayBooking booking, string? payUrl, TimeProvider timeProvider,
            CancellationToken cancellationToken, bool online = true)
        {
            var property = await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == booking.StayPropertyId, cancellationToken);
            var alive = StayBookingStatuses.HasNights.Contains(booking.Status);
            var hostArranges = alive && !online && booking.DueCents() > 0;
            var owed = !alive ? 0 : hostArranges ? Math.Max(0, booking.TotalCents - booking.NetPaidCents()) : booking.DueCents();
            var today = property?.Today(timeProvider) ?? DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
            var canPay = online && StayRequests.CanPay(booking);
            var terms = StayCancelTerms.Read(booking.CancelTermsJson);
            // A request is withdrawn rather than cancelled; a stay with no terms of its own, or one that has begun, is the host's to cancel
            // Nor one with money paid outside the site: the site can only give back what a card paid, so it can't keep the terms' promise
            var canCancel = booking.Status == StayBookingStatuses.Confirmed && terms != null && today < booking.CheckIn && booking.OtherPaidCents == 0;
            // What the first press of the button charges, shown before it is pressed: a held stay's page is for exactly this
            var dueNow = !hostArranges && (booking.Status == StayBookingStatuses.Held || StayRequests.CanPay(booking)) ? StayPayPlan.DueFrom(booking, today)?.Cents ?? 0 : 0;
            // Where the door is, for a guest whose stay is confirmed, until they have left. How to get in
            // waits until nothing is owed: a door code is not handed over ahead of the money.
            var arriving = property != null && booking.Status == StayBookingStatuses.Confirmed && today <= booking.CheckOut;
            var address = arriving ? AddressLines(property!) : null;
            var paidUp = arriving && StayArrivals.PaidUp(booking, hostArranges);
            var change = alive ? await context.OpenChangeAsync(booking.StayBookingId, cancellationToken) : null;
            return new StayGuestBookingModel(booking.Status, booking.Reference, booking.PropertyName, booking.PropertySlug, booking.CheckIn, booking.CheckOut,
                booking.CheckOut.DayNumber - booking.CheckIn.DayNumber, booking.Guests, booking.TotalCents, booking.PaidCents, booking.RefundedCents, booking.Currency,
                alive && (owed > 0 || change?.Status == StayChangeStatuses.Waiting) ? payUrl : null, StayBookingStatuses.Waiting.Contains(booking.Status) ? booking.HoldEndsAt : null,
                property?.CheckInTime.ToString("HH:mm", CultureInfo.InvariantCulture), property?.CheckOutTime.ToString("HH:mm", CultureInfo.InvariantCulture),
                booking.GuestName, owed, dueNow, owed > 0 && !hostArranges ? booking.BalanceDueOn : null, canPay, booking.SecurityDepositCents, booking.DepositPaidCents,
                hostArranges && booking.DepositPaidCents == 0 ? null : booking.DepositReturnOn, booking.DepositReturnedAt, booking.DepositReturnedAt != null ? booking.DepositKeptCents : 0,
                booking.DepositReturnedAt != null ? booking.DepositKeptNote : null, terms == null ? null : StayCancelTerms.Describe(terms), canCancel,
                canCancel ? StayCancelTerms.RefundCents(terms!, booking, today) : 0, booking.CancelledBy,
                address is { Count: > 0 } ? address : null, paidUp ? property!.CheckInInstructions : null, !hostArranges, booking.IsTest,
                Children: booking.Children, Pets: booking.Pets, ReturnedCents: booking.ReturnedCents,
                Place: arriving ? StayArrivals.PlaceFor(booking, property!, paidUp, timeProvider) : null, Change: change,
                CanAskChange: change?.Status != StayChangeStatuses.Waiting && property != null && CanAskChange(booking, today),
                Messages: await context.StayMessagesAsync(booking.StayBookingId, cancellationToken), CanWrite: StayMessages.CanWrite(booking, today),
                CanReview: await context.CanReviewAsync(booking, today, cancellationToken), Charges: await context.StayChargesAsync(booking.StayBookingId, cancellationToken),
                Rules: arriving && property!.RuleLines() is { Count: > 0 } rules ? rules : null, HouseRules: arriving ? property!.HouseRules : null,
                Quote: StayPricingRead.Quote(booking.QuoteJson));
        }

        /// <summary>Whether a guest can ask for other dates or guests from their page: a confirmed stay that hasn't begun</summary>
        public static bool CanAskChange(StayBooking booking, DateOnly today) => booking.Status == StayBookingStatuses.Confirmed && today < booking.CheckIn;

        /// <summary>Stored as "US" (properties are in the United States for now); a guest is shown the words</summary>
        private static string? CountryName(string? country) => string.Equals(country?.Trim(), "US", StringComparison.OrdinalIgnoreCase) ? "United States" : country;

        /// <summary>A property's address as it is written on an envelope: "12 Shore Road", "Unit 2", "Lakeside, NY 12345", "United States"</summary>
        public static IReadOnlyList<string> AddressLines(StayProperty property)
        {
            var region = string.Join(" ", new[] { property.Region, property.PostalCode }.Where(part => !string.IsNullOrWhiteSpace(part)));
            var town = string.Join(", ", new[] { property.City, region }.Where(part => !string.IsNullOrWhiteSpace(part)));
            return [.. new[] { property.AddressLine1, property.AddressLine2, town, CountryName(property.Country) }.Where(line => !string.IsNullOrWhiteSpace(line)).Select(line => line!.Trim())];
        }
    }

    /// <summary>
    /// Public, anonymous: a guest books a stay and is sent to pay for it. The price is worked out here from the
    /// property's own rates; nothing a browser sends but the dates, the number of guests and who they are is
    /// used. The nights are taken at once and held while the guest pays, so nobody else can book them in the
    /// meantime, and given back if they never do.
    ///
    /// Protected by a honeypot (<see cref="Website"/>) and human verification (<see cref="TurnstileToken"/>).
    /// Hosts should also rate limit the endpoint per client.
    /// </summary>
    /// <param name="ClientRequestId">
    /// Made up by the guest's browser for one press of the button. The same request arriving twice is the
    /// same stay, never a second one.
    /// </param>
    /// <param name="Guests">Everyone, children too</param>
    /// <param name="Extras">The ids of the extras they chose; one that is no longer offered stops the booking</param>
    /// <param name="ShownCents">The total their page showed. When it comes to something else now, nothing is booked and they are told.</param>
    public record CreateStayBookingCommand(DateOnly? CheckIn, DateOnly? CheckOut, int Guests, string? Name, string? Email, string? Phone, string? Message,
        string? ClientRequestId, string? TurnstileToken, string? Website, int Children = 0, int Pets = 0, IReadOnlyList<Guid>? Extras = null, string? Code = null,
        long? ShownCents = null) : IRequest<StayBookingStartModel>
    {
        /// <summary>The property's address on the site, from the route. Set by the host.</summary>
        [JsonIgnore]
        public string Slug { get; init; } = string.Empty;

        /// <summary>Caller's IP, passed to the verification provider. Set by the host, never read from the request body.</summary>
        [JsonIgnore]
        public string? RemoteIp { get; init; }

        /// <summary>
        /// The key of the site's test link, when the visitor's browser holds one. Set by the host from a
        /// header, never read from the request body. Never log it.
        /// </summary>
        [JsonIgnore]
        public string? TestKey { get; init; }

        /// <summary>Honeypot: hidden from people, so anything filled in here came from a bot</summary>
        public bool IsBot => !string.IsNullOrWhiteSpace(Website);

        // Keeps the guest's details, the test key and the single-use token out of request logging
        public override string ToString() => $"{nameof(CreateStayBookingCommand)} {{ Slug = {Slug}, CheckIn = {CheckIn:O}, CheckOut = {CheckOut:O}, IsBot = {IsBot} }}";
    }

    public class CreateStayBookingCommandValidator : AbstractValidator<CreateStayBookingCommand>
    {
        public CreateStayBookingCommandValidator()
        {
            // Bots get a quiet success from the handler rather than a list of what to fix
            When(v => !v.IsBot, () =>
            {
                RuleFor(v => v.CheckIn).NotNull().WithMessage("Choose the day you arrive.");
                RuleFor(v => v.CheckOut).NotNull().WithMessage("Choose the day you leave.");
                RuleFor(v => v.Guests).InclusiveBetween(1, StayProperty.MaxGuestsLimit).WithMessage("Say how many guests are coming.");
                RuleFor(v => v.Children).Must((v, n) => n >= 0 && n < Math.Max(1, v.Guests)).WithMessage("At least one guest has to be an adult.");
                RuleFor(v => v.Pets).InclusiveBetween(0, StayRules.MostPets).WithMessage($"Pets must be between 0 and {StayRules.MostPets}.");
                RuleFor(v => v.Extras).Must(e => (e?.Count ?? 0) <= StayExtra.MaxPerSite).WithMessage("That is more extras than there are.");
                RuleFor(v => v.Name)
                    .Must(n => SiteTestimonials.CleanLine(n) != null).WithMessage("Please tell us your name.")
                    .Must(n => (SiteTestimonials.CleanLine(n)?.Length ?? 0) <= 120).WithMessage("A name must be 120 characters or fewer.");
                RuleFor(v => v.Email)
                    .NotEmpty().WithMessage("Please give an email address, so your confirmation can reach you.")
                    .EmailAddress().WithMessage("That email address doesn't look right.")
                    .MaximumLength(254).WithMessage("That email address is too long.");
                RuleFor(v => v.Phone).Must(p => (SiteTestimonials.CleanLine(p)?.Length ?? 0) <= 40).WithMessage("A phone number must be 40 characters or fewer.");
                RuleFor(v => v.Message).Must(m => (StayProperties.CleanText(m)?.Length ?? 0) <= StayBooking.MaxNoteLength)
                    .WithMessage($"A note must be {StayBooking.MaxNoteLength:N0} characters or fewer.");
                RuleFor(v => v.ClientRequestId).Must(id => id != null && StayGuests.RequestId().IsMatch(id)).WithMessage("Something went wrong sending your booking. Please reload the page and try again.");
                RuleFor(v => v.TurnstileToken).NotEmpty().WithMessage("Please complete the verification.").MaximumLength(2048);
            });
        }
    }

    public class CreateStayBookingCommandHandler(ElysianContext context, StayPayments payments, IHumanVerificationService humanVerificationService,
        ITenantSettings<StaySettings> settings, TimeProvider timeProvider, ILogger<CreateStayBookingCommandHandler> logger)
        : IRequestHandler<CreateStayBookingCommand, StayBookingStartModel>
    {
        public async Task<StayBookingStartModel> Handle(CreateStayBookingCommand request, CancellationToken cancellationToken)
        {
            if (request.IsBot)
            {
                logger.LogInformation("Stay booking dropped by honeypot");
                return new StayBookingStartModel(StayBookingOutcomes.Received);
            }

            var property = await context.ListedStayAsync(request.Slug, cancellationToken);

            // The same press of the button, arriving again: its human check was spent the first time and passed
            if (await FindAsync(request.ClientRequestId!, cancellationToken) is { } before)
            {
                // The first answer never reached them, and they corrected their details before pressing again:
                // while nothing has been paid or sent, the stay takes what they typed last. Its dates and its
                // price are never changed this way.
                if (before.Status == StayBookingStatuses.Held)
                {
                    before.GuestName = SiteTestimonials.CleanLine(request.Name)!;
                    before.GuestEmail = request.Email!.Trim().ToLowerInvariant();
                    before.GuestPhone = SiteTestimonials.CleanLine(request.Phone);
                    before.GuestNote = StayProperties.CleanText(request.Message);
                }
                return await AgainAsync(before, cancellationToken);
            }

            if (!await humanVerificationService.VerifyAsync(request.TurnstileToken!, request.RemoteIp, cancellationToken))
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.TurnstileToken), StayGuests.NotHuman)]);
            }

            // A site with no address has nowhere for a guest to come back to, or for an email's link to lead
            var site = await context.PrimaryUrlAsync(cancellationToken);
            if (site == null)
            {
                return new StayBookingStartModel(StayBookingOutcomes.Unavailable, StayGuests.NotOnline);
            }

            var today = property.Today(timeProvider);
            var (checkIn, checkOut) = (request.CheckIn!.Value, request.CheckOut!.Value);
            var extras = await context.PickExtrasAsync(property.StayPropertyId, request.Extras, cancellationToken);
            if ((extras?.Count ?? 0) != (request.Extras?.Distinct().Count() ?? 0))
            {
                return new StayBookingStartModel(StayBookingOutcomes.Problem, StayGuests.PriceMoved, StayQuoteProblems.Price);
            }
            var (code, codeProblem) = await context.CodeForAsync(request.Code, property.StayPropertyId, checkIn, checkOut, today, cancellationToken);
            if (codeProblem != null)
            {
                return new StayBookingStartModel(StayBookingOutcomes.Problem, codeProblem, StayQuoteProblems.Code);
            }
            var quoted = StayQuoteCalculator.Quote(await context.PricingNowAsync(property, timeProvider, cancellationToken), await context.SeasonsAsync(property.StayPropertyId, cancellationToken),
                checkIn, checkOut, request.Guests, today, ask: new StayAsk(request.Pets, extras, code?.ToTerms()));
            if (quoted.Quote is not { } quote)
            {
                return new StayBookingStartModel(StayBookingOutcomes.Problem, quoted.Message, quoted.Problem);
            }
            if (request.ShownCents is { } shown && shown != quote.TotalCents)
            {
                return new StayBookingStartModel(StayBookingOutcomes.Problem, StayGuests.PriceMoved, StayQuoteProblems.Price);
            }

            // A guest pays at once when the site is set that way and can take the payment. Otherwise they ask
            // and the owner answers: a site whose Stripe account isn't ready still takes bookings, as requests.
            var plan = StayPayPlan.For(settings.Value, quote.TotalCents, checkIn, today, property.SecurityDepositCents);
            // A site whose payments are in sandbox takes a card only from a visitor who opened its test link,
            // and then in the sandbox: the stay is a test from here on, and says so everywhere. Decided once, here.
            var test = payments.Tests(request.TestKey);
            var account = StayConfirmModes.Normalize(settings.Value.ConfirmMode) == StayConfirmModes.Instant ? await AccountAsync(test, cancellationToken) : null;
            // A pet the owner wants to be asked about is asked about: nothing is charged until they say yes
            var askFirst = request.Pets > 0 && property.Rules().Pets is null or StayRules.Ask;
            var instant = account != null && StayPayments.Payable(plan.DueNowCents) && !askFirst;
            var now = timeProvider.GetUtcNow();

            var booking = new StayBooking
            {
                StayBookingId = Guid.NewGuid(),
                Reference = StayBookings.NewReference(),
                StayPropertyId = property.StayPropertyId,
                PropertyName = property.Name,
                PropertySlug = property.Slug,
                CheckIn = checkIn,
                CheckOut = checkOut,
                Guests = request.Guests,
                Children = request.Children,
                Pets = request.Pets,
                StayCodeId = code?.StayCodeId,
                GuestName = SiteTestimonials.CleanLine(request.Name)!,
                GuestEmail = request.Email!.Trim().ToLowerInvariant(),
                GuestPhone = SiteTestimonials.CleanLine(request.Phone),
                GuestNote = StayProperties.CleanText(request.Message),
                Status = instant ? StayBookingStatuses.Held : StayBookingStatuses.Requested,
                Source = StayBookingSources.Site,
                QuoteJson = StayPricingRead.QuoteJson(quote),
                TotalCents = quote.TotalCents,
                Currency = quote.Currency,
                HoldEndsAt = instant ? now.AddMinutes(StayPayments.HoldMinutes) : now.AddHours(StaySettings.AnswerHours),
                ConfirmMode = instant ? StayConfirmModes.Instant : StayConfirmModes.Request,
                DueNowCents = plan.StayNowCents,
                BalanceDueOn = plan.LaterDueOn,
                SecurityDepositCents = plan.SecurityDepositCents,
                DepositReturnOn = plan.SecurityDepositCents > 0
                    ? checkOut.AddDays(Math.Clamp(settings.Value.DepositReturnDays, StaySettings.MinDepositReturnDays, StaySettings.MaxDepositReturnDays)) : null,
                CancelPolicy = StayCancelPolicies.Normalize(settings.Value.CancelPolicy),
                CancelTermsJson = StayCancelTerms.ToJson(StayCancelTerms.For(settings.Value.CancelPolicy)),
                ClientRequestId = request.ClientRequestId,
                IsTest = test,
            };

            context.StayBookings.Add(booking);
            // The key the guest's browser keeps while they are away paying. Saved with the stay or not at all.
            var token = context.NewStayLink(booking, timeProvider);
            try
            {
                await using var transaction = code?.MostUses != null && context.Database.IsRelational() ? await context.Database.BeginTransactionAsync(cancellationToken) : null;
                if (transaction != null && !await context.TakeUseAsync(code!, cancellationToken))
                {
                    Forget();
                    return new StayBookingStartModel(StayBookingOutcomes.Problem, StayOffers.CodeOver, StayQuoteProblems.Code);
                }
                await context.TakeNightsAsync(property.StayPropertyId, checkIn, checkOut, booking.StayBookingId, null, cancellationToken,
                    gapNights: Math.Clamp(property.GapNights, 0, StayDetails.MostGapNights));
                await context.SaveNightsAsync(cancellationToken);
                if (transaction != null)
                {
                    await transaction.CommitAsync(cancellationToken);
                }
            }
            catch (ConflictException taken)
            {
                Forget();
                // Taken by this very press of the button, arriving twice at the same moment: those are the guest's own nights
                if (await FindAsync(request.ClientRequestId!, cancellationToken) is { } mine)
                {
                    return await AgainAsync(mine, cancellationToken);
                }
                return new StayBookingStartModel(StayBookingOutcomes.Taken, taken.Message, StayQuoteProblems.Taken);
            }
            catch (DbUpdateException)
            {
                Forget();
                // The same press of the button twice at the same moment: the other one's stay is the stay
                if (await FindAsync(request.ClientRequestId!, cancellationToken) is { } other)
                {
                    return await AgainAsync(other, cancellationToken);
                }
                throw;
            }

            if (!instant)
            {
                await payments.SeeGuestAsync(booking, cancellationToken);
                await payments.TellAsync(booking, (stay, link) => StayEmails.GuestRequested(stay, link, payments.MailSettings),
                    (stay, to) => StayEmails.OwnerRequested(stay, to, payments.MailSettings), cancellationToken);
                return new StayBookingStartModel(StayBookingOutcomes.Requested, Token: token, Booking: await payments.GuestModelAsync(booking, null, cancellationToken));
            }

            var url = await payments.StartAsync(booking, account!, site, today, cancellationToken);
            if (url == null)
            {
                // No page to pay on: the dates go straight back, and the guest can try again
                await payments.ReleaseAsync(booking, cancellationToken);
                return new StayBookingStartModel(StayBookingOutcomes.Unavailable, StayGuests.PaymentNotStarted);
            }

            return new StayBookingStartModel(StayBookingOutcomes.Pay, Token: token, PayUrl: url,
                Booking: await context.ToGuestModelAsync(booking, url, timeProvider, cancellationToken));
        }

        private Task<StayBooking?> FindAsync(string clientRequestId, CancellationToken cancellationToken) =>
            context.StayBookings.FirstOrDefaultAsync(b => b.ClientRequestId == clientRequestId, cancellationToken);

        /// <summary>Drops what a refused save left behind, so nothing of it is saved by anything later in the request</summary>
        private void Forget()
        {
            foreach (var entry in context.ChangeTracker.Entries().Where(e => e.State == EntityState.Added).ToList())
            {
                entry.State = EntityState.Detached;
            }
        }

        private async Task<PaymentAccount?> AccountAsync(bool test, CancellationToken cancellationToken)
        {
            try
            {
                return await payments.AccountAsync(test, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Whether stays can be paid for online couldn't be read");
                return null;
            }
        }

        /// <summary>
        /// What the same request is told the second time. The first answer may never have arrived, so the
        /// browser is given another key to the stay; if the first did arrive, the key in it works too.
        /// </summary>
        private async Task<StayBookingStartModel> AgainAsync(StayBooking booking, CancellationToken cancellationToken)
        {
            string? url = null;
            if (booking.Status == StayBookingStatuses.Held)
            {
                try
                {
                    url = await payments.SettleAsync(booking, cancellationToken);
                }
                catch (PaymentGatewayException ex)
                {
                    logger.LogWarning(ex, "Stripe couldn't be asked about stay {Reference}", booking.Reference);
                }
            }

            if (!StayBookingStatuses.HasNights.Contains(booking.Status))
            {
                return new StayBookingStartModel(StayBookingOutcomes.Unavailable, booking.Status == StayBookingStatuses.Expired ? StayGuests.RanOut : StayGuests.Closed);
            }
            if (booking.Status == StayBookingStatuses.Held && url == null)
            {
                return new StayBookingStartModel(StayBookingOutcomes.Unavailable, StayGuests.PaymentNotStarted);
            }

            var token = context.NewStayLink(booking, timeProvider);
            await context.SaveChangesAsync(cancellationToken);
            var outcome = booking.Status switch
            {
                StayBookingStatuses.Held => StayBookingOutcomes.Pay,
                StayBookingStatuses.Confirmed => StayBookingOutcomes.Confirmed,
                _ => StayBookingOutcomes.Requested,
            };
            return new StayBookingStartModel(outcome, Token: token, PayUrl: outcome == StayBookingOutcomes.Pay ? url : null,
                Booking: await payments.GuestModelAsync(booking, url, cancellationToken));
        }
    }

    /// <summary>
    /// Public, anonymous: a guest's booking as it stands, for whoever holds its key. Asked when they come back
    /// from paying, so it asks Stripe first: the page never has to wait for an event to know they paid.
    /// </summary>
    public record GetStayBookingStatusQuery(string? Token) : IRequest<StayGuestBookingModel>
    {
        // The key stays out of request logging
        public override string ToString() => nameof(GetStayBookingStatusQuery);
    }

    public class GetStayBookingStatusQueryHandler(ElysianContext context, StayPayments payments, TimeProvider timeProvider, ILogger<GetStayBookingStatusQueryHandler> logger)
        : IRequestHandler<GetStayBookingStatusQuery, StayGuestBookingModel>
    {
        public async Task<StayGuestBookingModel> Handle(GetStayBookingStatusQuery request, CancellationToken cancellationToken)
        {
            var booking = await context.StayByTokenAsync(request.Token, cancellationToken);
            string? url = null;
            // Wherever a page at Stripe could be open: a stay being paid for, an approved one, one with the rest still to pay
            if (StayBookingStatuses.HasNights.Contains(booking.Status) && booking.Status != StayBookingStatuses.Requested)
            {
                try
                {
                    url = await payments.SettleAsync(booking, cancellationToken);
                }
                catch (PaymentGatewayException ex)
                {
                    // As it stood, as far as anything here knows; the page asks again
                    logger.LogWarning(ex, "Stripe couldn't be asked about stay {Reference}", booking.Reference);
                }
            }
            // A button to pay is offered only where pressing it could work
            return await payments.GuestModelAsync(booking, url, cancellationToken) with
            {
                Agreement = await context.GuestAgreementAsync(booking, timeProvider.GetUtcNow(), cancellationToken),
            };
        }
    }

    /// <summary>
    /// Public, anonymous: a guest who went back without paying lets their held dates go, so someone else can
    /// have them at once; or withdraws a request, answered or not, before paying anything. If they had paid
    /// after all, the stay is confirmed instead and says so. A confirmed stay is never touched by this.
    /// </summary>
    public record ReleaseStayBookingCommand(string? Token) : IRequest<StayGuestBookingModel>
    {
        public override string ToString() => nameof(ReleaseStayBookingCommand);
    }

    /// <param name="requests">Left out on a host with no requests: only held dates are let go</param>
    public class ReleaseStayBookingCommandHandler(ElysianContext context, StayPayments payments, TimeProvider timeProvider, StayRequests? requests = null)
        : IRequestHandler<ReleaseStayBookingCommand, StayGuestBookingModel>
    {
        public async Task<StayGuestBookingModel> Handle(ReleaseStayBookingCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayByTokenAsync(request.Token, cancellationToken);
            if (booking.Status == StayBookingStatuses.Held)
            {
                if (!await payments.ClosePendingAsync(booking, cancellationToken))
                {
                    await payments.ReleaseAsync(booking, cancellationToken);
                }
            }
            else if (requests != null && booking.Status == StayBookingStatuses.Requested)
            {
                await requests.WithdrawAsync(booking, cancellationToken);
            }
            else if (requests != null && booking.Status == StayBookingStatuses.Approved && !await payments.ClosePendingAsync(booking, cancellationToken))
            {
                await requests.WithdrawAsync(booking, cancellationToken);
            }
            return await context.ToGuestModelAsync(booking, null, timeProvider, cancellationToken);
        }
    }
}
