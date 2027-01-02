using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Contact;
using System.Text.RegularExpressions;
using Elysian.Application.Features.Booking.Models;
using Elysian.Application.Features.Payments;
using Elysian.Application.Interfaces;
using Elysian.Application.Features.Studio;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Booking.Commands
{
    /// <summary>
    /// Public booking of a session. The requested start must be one the availability rules offer right now
    /// (re-checked against the calendar here), so a time sent by the client is never trusted on its own.
    /// Creates a tentative calendar event, then emails the client and the photographer.
    ///
    /// On a site that takes a deposit to book, the time is held instead and the client is sent to Stripe to
    /// pay (<see cref="BookingStatus.PaymentRequired"/>); nobody is emailed until the deposit is paid. If the
    /// deposit can't be taken for any reason of the site's or Stripe's, the booking goes through as a request,
    /// as it always has: a client is never turned away because of the photographer's payment set-up.
    ///
    /// On a site where the photographer approves first, the booking is a request exactly as before; only the
    /// words change, to say that a link to pay the deposit follows the approval.
    /// Anonymous by design: protected by a honeypot (<see cref="Website"/>) and human verification (<see cref="TurnstileToken"/>).
    /// Hosts should also rate limit the endpoint per client.
    /// </summary>
    /// <param name="TimeZone">Client's IANA time zone, used only to show times in their emails</param>
    /// <param name="ReferralSource">How the client heard about the business, e.g. "Instagram" or "Other: a wedding fair". Optional.</param>
    /// <param name="SocialHandle">The client's Instagram or Facebook, e.g. "@janedoe", so the photographer can see a real person booked. Optional.</param>
    public record CreateBookingCommand(
        DateTimeOffset? Start,
        string? Name,
        string? Email,
        string? Phone,
        string? Message,
        bool PoliciesAccepted,
        string? TimeZone,
        string? TurnstileToken,
        string? Website,
        string? ReferralSource = null,
        string? SocialHandle = null,
        bool Subscribe = false) : IRequest<CreateBookingResult>
    {
        /// <summary>
        /// Session slug from the route. Set by the host.
        /// </summary>
        [JsonIgnore]
        public string Slug { get; init; } = string.Empty;

        /// <summary>
        /// Caller's IP, passed to the verification provider. Set by the host, never read from the request body.
        /// </summary>
        [JsonIgnore]
        public string? RemoteIp { get; init; }

        /// <summary>
        /// The site's own host, as the visitor reached it ("www.example.com"): where they are sent back to
        /// after paying a deposit. Set by the host from what the edge reports, never read from the request body.
        /// </summary>
        [JsonIgnore]
        public string? SiteHost { get; init; }

        /// <summary>
        /// The key of the site's test link, when the visitor's browser holds one. Set by the
        /// host from a header, never read from the request body. Never log it.
        /// </summary>
        [JsonIgnore]
        public string? PreviewKey { get; init; }

        /// <summary>
        /// Honeypot: hidden from people, so anything filled in here came from a bot
        /// </summary>
        public bool IsBot => !string.IsNullOrWhiteSpace(Website);

        // Keeps client details and the single-use token out of request logging
        public override string ToString() => $"{nameof(CreateBookingCommand)} {{ Slug = {Slug}, Start = {Start:O}, IsBot = {IsBot} }}";
    }

    public class CreateBookingCommandValidator : AbstractValidator<CreateBookingCommand>
    {
        public CreateBookingCommandValidator()
        {
            // Bots get a quiet success from the handler rather than a list of what to fix
            When(v => !v.IsBot, () =>
            {
                RuleFor(v => v.Start)
                    .NotNull().WithMessage("Please choose a time.");

                RuleFor(v => v.Name)
                    .NotEmpty().WithMessage("Please enter your name.")
                    .MaximumLength(100).WithMessage("Name must be 100 characters or fewer.");

                RuleFor(v => v.Email)
                    .NotEmpty().WithMessage("Please enter your email.")
                    .EmailAddress().WithMessage("Please enter a valid email address.")
                    .MaximumLength(320).WithMessage("Email must be 320 characters or fewer.");

                RuleFor(v => v.Phone)
                    .MaximumLength(30).WithMessage("Phone must be 30 characters or fewer.")
                    .Matches(@"^[0-9+()\-.\s]{7,30}$").WithMessage("Please enter a valid phone number.")
                    .When(v => !string.IsNullOrWhiteSpace(v.Phone));

                RuleFor(v => v.Message)
                    .MaximumLength(5000).WithMessage("Message must be 5000 characters or fewer.");

                RuleFor(v => v.ReferralSource)
                    .MaximumLength(200).WithMessage("How you heard about us must be 200 characters or fewer.");

                RuleFor(v => v.SocialHandle)
                    .MaximumLength(SocialHandles.MaxLength).WithMessage(SocialHandles.TooLongMessage);

                RuleFor(v => v.PoliciesAccepted)
                    .Equal(true).WithMessage("Please confirm you've read and agree to the Payment and Gallery Policies.");

                RuleFor(v => v.TimeZone)
                    .MaximumLength(64);

                RuleFor(v => v.TurnstileToken)
                    .NotEmpty().WithMessage("Please complete the verification.");
            });
        }
    }

    public partial class CreateBookingCommandHandler(ElysianContext context, BookingAvailabilityService availabilityService,
        IGoogleCalendarService calendarService, IHumanVerificationService humanVerificationService, BookingMailer mailer,
        Deposits deposits, BookingPayments payments, PaymentConnections connections, IPaymentGateway gateway,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider,
        ILogger<CreateBookingCommandHandler> logger, MailingList.MailingListInvites? invites = null)
        : IRequestHandler<CreateBookingCommand, CreateBookingResult>
    {
        /// <summary>
        /// Marks events created here, so they can be told apart from the photographer's own
        /// </summary>
        public const string SourceProperty = "elysianBooking";

        /// <summary>
        /// Starts the title of a booking the photographer hasn't confirmed yet
        /// </summary>
        public const string PendingPrefix = BookingEvents.PendingPrefix;

        /// <summary>The address a client comes back to after paying, and after going back without paying</summary>
        public const string PaidParameter = BookingLinks.PaidParameter;
        public const string CancelledParameter = BookingLinks.CancelledParameter;

        /// <summary>The address of a booking's own page, for the client who just made it</summary>
        public const string BookingParameter = "booking";

        /// <summary>
        /// What is being booked, once the request has been checked
        /// </summary>
        private sealed record Asked(BookingSessions.SessionRow Row, DateTimeOffset Start, string Name, string Email, string? Phone,
            string? Message, string? Referral, TimeZoneInfo? ClientTimeZone, string? Social)
        {
            public int Duration => Row.Session.DurationMinutes;
        }

        public async Task<CreateBookingResult> Handle(CreateBookingCommand request, CancellationToken cancellationToken)
        {
            var result = await BookAsync(request, cancellationToken);
            // The box ticked on the form: they are emailed a button to confirm, whatever became of the time they asked for
            // Never for a test booking: the mailing list is real, and so is everyone on it
            if (request.Subscribe && !request.IsBot && invites != null && result.Status is not (BookingStatus.Conflict or BookingStatus.Unavailable)
                && !deposits.Tests(request.PreviewKey))
            {
                await invites.AskQuietlyAsync(request.Email, request.Name, MailingList.MailingListInvites.FromBooking, cancellationToken);
            }
            return result;
        }

        private async Task<CreateBookingResult> BookAsync(CreateBookingCommand request, CancellationToken cancellationToken)
        {
            if (request.IsBot)
            {
                logger.LogInformation("Booking submission dropped by honeypot");
                return new CreateBookingResult(BookingStatus.Booked);
            }

            var row = await context.FindSessionAsync(request.Slug, cancellationToken);
            if (row == null || !row.Session.CanBeBooked())
            {
                throw new NotFoundException();
            }

            if (!await humanVerificationService.VerifyAsync(request.TurnstileToken!, request.RemoteIp, cancellationToken))
            {
                throw new CustomValidationException([
                    new ValidationFailure(nameof(request.TurnstileToken),
                        "We couldn't verify you're human. Please complete the verification again and resubmit.")
                ]);
            }

            var rules = availabilityService.Rules;
            var asked = new Asked(row,
                request.Start!.Value,
                request.Name!.Trim(),
                request.Email!.Trim(),
                string.IsNullOrWhiteSpace(request.Phone) ? null : request.Phone.Trim(),
                string.IsNullOrWhiteSpace(request.Message) ? null : request.Message.Trim(),
                string.IsNullOrWhiteSpace(request.ReferralSource) ? null : request.ReferralSource.Trim(),
                !string.IsNullOrWhiteSpace(request.TimeZone)
                    && TimeZoneInfo.TryFindSystemTimeZoneById(request.TimeZone.Trim(), out var zone) ? zone : null,
                SocialHandles.Clean(request.SocialHandle));
            var start = asked.Start;
            var date = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(start, rules.TimeZone).DateTime);

            // Whether a deposit is paid to book. Null on every site that doesn't take one: nothing below
            // this line then differs from a plain request.
            // A site whose payments are in sandbox takes deposits only from a visitor who opened its test
            // link, and then in the sandbox: the booking is a test booking from here on, and says so everywhere
            var test = deposits.Tests(request.PreviewKey);
            var plan = await PlanDepositAsync(row, test, cancellationToken);
            var returnTo = plan == null ? null : BookingLinks.SessionPage(request.SiteHost, mailer.Settings.SessionPagePath, row.Product.SerialNumber);
            var depositNotTaken = false;
            if (plan != null && returnTo == null)
            {
                logger.LogError("A deposit is due for {Slug}, but the site's address isn't known, so it can't be taken", row.Product.SerialNumber);
                plan = null;
                depositNotTaken = true;
            }

            // On a site where the photographer approves first: the deposit the client will be asked for then
            var approvalCents = plan == null && !depositNotTaken ? await ApprovalDepositAsync(row, test, cancellationToken) : null;

            if (plan != null)
            {
                // The same client, the same time, still on Stripe's page (they came back and sent the form
                // again): they get the page they already have, not "that time is taken"
                var resumed = await ResumeAsync(await FindLiveHoldAsync(asked, cancellationToken), asked, cancellationToken);
                if (resumed != null)
                {
                    return resumed;
                }
            }

            SessionBooking? hold = null;
            CheckoutPage? checkout = null;
            SessionBooking? record = null;
            string? token = null;
            try
            {
                // Re-check right before booking: the time must still be one the rules offer, with nothing on the calendar since
                var slots = await availabilityService.GetSlotsAsync(availabilityService.RulesFor(row.Product.ProductId), asked.Duration, date, date, cancellationToken);
                if (!slots.TryGetValue(date, out var times) || !times.Contains(start))
                {
                    logger.LogInformation("Booking conflict: {Slug} at {Start:O} is no longer offered", row.Product.SerialNumber, start);
                    return new CreateBookingResult(BookingStatus.Conflict);
                }

                var eventId = await RequestEventIdAsync(asked, cancellationToken);
                if (plan != null)
                {
                    var started = await StartDepositAsync(asked, plan, returnTo!,
                        BookingLinks.ConfirmationPage(request.SiteHost, mailer.Settings.ConfirmationPagePath), cancellationToken);
                    if (started.Answer != null)
                    {
                        return started.Answer;
                    }

                    (hold, checkout) = (started.Hold, started.Checkout);
                    depositNotTaken = checkout == null;
                    // A hold's record names its own event. One that became a request keeps it.
                    eventId = hold?.CalendarEventId ?? eventId;
                }

                var status = checkout != null
                    ? BookingEvents.HoldStatus(plan!.AmountCents, hold!.HoldEndsAt!.Value, rules.TimeZone)
                    : approvalCents is int approval ? BookingEvents.ApprovalStatus(approval)
                    : BookingEvents.RequestedStatus;
                var created = await calendarService.CreateEventAsync(new NewCalendarEvent(
                    eventId,
                    BookingEvents.PendingTitle(row.Product.Name, asked.Name, test),
                    BookingEvents.Description(row.Product.Name, asked.Duration, row.Product.Price, row.Product.IsPriceFrom(), status,
                        asked.Name, asked.Email, asked.Phone, asked.Referral, asked.Message,
                        BookingEvents.ClientLocalTime(start, asked.ClientTimeZone, rules.TimeZone), asked.Social, test),
                    start,
                    start.AddMinutes(asked.Duration),
                    rules.TimeZone.Id,
                    Tentative: true,
                    new Dictionary<string, string>
                    {
                        [SourceProperty] = "true",
                        ["sessionSlug"] = row.Product.SerialNumber,
                        ["productId"] = row.Product.ProductId.ToString(),
                    }), cancellationToken);

                if (checkout != null)
                {
                    await MarkHeldAsync(hold!, cancellationToken);
                    logger.LogInformation("Holding {Slug} at {Start:O} for a deposit", row.Product.SerialNumber, start);
                    return new CreateBookingResult(BookingStatus.PaymentRequired,
                        Payment: new BookingPaymentModel(checkout.Url, plan!.AmountCents, hold!.HoldEndsAt!.Value));
                }

                // Either way the event is on the calendar now, so the record is made either way: a repeated
                // submission finds the one the first made, or makes it if the first couldn't
                token = BookingLinkTokens.New();
                record = await RecordAsync(new NewSessionBooking(eventId, row.Product.ProductId, row.Product.SerialNumber, row.Product.Name,
                    asked.Duration, row.Product.Price, row.Product.IsPriceFrom(), start, asked.Name, asked.Email, asked.Phone, asked.Message,
                    asked.Referral, asked.ClientTimeZone?.Id, BookingLinkTokens.Hash(token), SocialHandle: asked.Social, IsTest: test), cancellationToken);
                // The key to the booking's page goes only to whoever's submission made its record. A repeat
                // of a booking already answered gets none: the first answer's key must keep working.
                token = await KeyAsync(record, token, cancellationToken);

                if (!created)
                {
                    logger.LogInformation("Booking for {Slug} at {Start:O} was already created; repeated submission ignored", row.Product.SerialNumber, start);
                    return Booked(row, start, asked.Name, asked.Email, record, token);
                }
            }
            catch (CalendarAuthorizationException ex)
            {
                logger.LogError("Booking unavailable: {Failure}. {Message}", ex.Failure, ex.Message);
                await AbandonAsync(hold, checkout, cancellationToken);
                return new CreateBookingResult(BookingStatus.Unavailable);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Booking unavailable: Google Calendar couldn't be read or updated");
                await AbandonAsync(hold, checkout, cancellationToken);
                return new CreateBookingResult(BookingStatus.Unavailable);
            }

            logger.LogInformation("Booked {Slug} at {Start:O} (tentative)", row.Product.SerialNumber, start);
            await SendEmailsAsync(asked, depositNotTaken, approvalCents, record, test, cancellationToken);

            return Booked(row, start, asked.Name, asked.Email, record, token);
        }

        // ---- A deposit to book

        /// <summary>
        /// Anything that goes wrong finding out whether a deposit is due means none is taken: the booking is a request
        /// </summary>
        private async Task<DepositPlan?> PlanDepositAsync(BookingSessions.SessionRow row, bool test, CancellationToken cancellationToken)
        {
            try
            {
                return await deposits.PlanAsync(row.Product.Price, row.Product.IsPriceFrom(), row.Session.DepositCents, test, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Whether a deposit is due couldn't be worked out; booking {Slug} as a request", row.Product.SerialNumber);
                return null;
            }
        }

        /// <summary>
        /// The deposit a client is sent a link for once the photographer approves; null on a site that
        /// doesn't work that way, or can't take it right now. Only changes what the emails and the calendar
        /// event say, so anything that goes wrong reading it is "none".
        /// </summary>
        private async Task<int?> ApprovalDepositAsync(BookingSessions.SessionRow row, bool test, CancellationToken cancellationToken)
        {
            try
            {
                return deposits.ModeFor(test) == Infrastructure.Settings.BookingDepositModes.AfterApproval
                    ? (await deposits.PlanForApprovalAsync(row.Product.Price, row.Product.IsPriceFrom(), row.Session.DepositCents, test, cancellationToken))?.AmountCents
                    : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Whether a deposit follows approval couldn't be worked out for {Slug}", row.Product.SerialNumber);
                return null;
            }
        }

        private async Task<SessionBooking?> FindLiveHoldAsync(Asked asked, CancellationToken cancellationToken)
        {
            try
            {
                return await context.SessionBookings
                    .Where(b => b.ProductId == asked.Row.Product.ProductId && b.Start == asked.Start && b.ClientEmail == asked.Email
                        && b.Status == SessionBookingStatuses.PendingPayment)
                    .OrderByDescending(b => b.CreatedAt)
                    .FirstOrDefaultAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Holds couldn't be read while booking {Slug}", asked.Row.Product.SerialNumber);
                return null;
            }
        }

        /// <summary>
        /// The answer for a client who already holds this time: back to the page they were paying on, or
        /// "booked" if they have in fact paid. Null when there is no such hold any more, so the booking goes
        /// ahead from the start.
        /// </summary>
        private async Task<CreateBookingResult?> ResumeAsync(SessionBooking? held, Asked asked, CancellationToken cancellationToken)
        {
            if (held == null)
            {
                return null;
            }

            CheckoutState? state;
            try
            {
                state = await payments.SettleAsync(held, release: false, cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogWarning(ex, "Stripe couldn't be asked about a hold while booking {Slug}", asked.Row.Product.SerialNumber);
                return null;
            }

            if (held.Status == SessionBookingStatuses.Confirmed)
            {
                return Booked(asked.Row, asked.Start, asked.Name, asked.Email, held, null);
            }

            return held.Status == SessionBookingStatuses.PendingPayment && state is { Status: CheckoutStatus.Open, Url: not null }
                && held is { DepositCents: not null, HoldEndsAt: not null }
                ? new CreateBookingResult(BookingStatus.PaymentRequired,
                    Payment: new BookingPaymentModel(state.Url, held.DepositCents.Value, held.HoldEndsAt.Value))
                : null;
        }

        /// <param name="Hold">The booking's record. Null when it couldn't be written at all.</param>
        /// <param name="Checkout">Stripe's page for the deposit. Null when the deposit can't be taken: the booking goes ahead as a request.</param>
        /// <param name="Answer">Set when there is nothing more to do: the same booking was being made at the same moment</param>
        private sealed record StartedDeposit(SessionBooking? Hold, CheckoutPage? Checkout, CreateBookingResult? Answer = null);

        /// <summary>
        /// The record first, then Stripe's page. The record is written before any money can move, so a payment
        /// can never arrive for a booking nothing here knows about.
        /// </summary>
        /// <param name="returnTo">The session's own page on the site</param>
        /// <param name="paidTo">The site's page that shows a booking, when it has one</param>
        private async Task<StartedDeposit> StartDepositAsync(Asked asked, DepositPlan plan, string returnTo, string? paidTo, CancellationToken cancellationToken)
        {
            var product = asked.Row.Product;
            var token = BookingLinkTokens.New();
            SessionBooking hold;
            try
            {
                // The same client can hold the same time again after an earlier hold ran out, and a calendar
                // never gives back the id of an event that was removed: each attempt has its own
                var earlier = await context.SessionBookings
                    .CountAsync(b => b.ProductId == product.ProductId && b.Start == asked.Start && b.ClientEmail == asked.Email, cancellationToken);

                hold = BookingRecords.NewRecord(new NewSessionBooking(HoldEventId(product.ProductId, asked.Start, asked.Email, earlier),
                    product.ProductId, product.SerialNumber, product.Name, asked.Duration, product.Price, product.IsPriceFrom(), asked.Start,
                    asked.Name, asked.Email, asked.Phone, asked.Message, asked.Referral, asked.ClientTimeZone?.Id, SocialHandle: asked.Social));
                hold.Status = SessionBookingStatuses.PendingPayment;
                hold.DepositCents = plan.AmountCents;
                hold.HoldEndsAt = timeProvider.GetUtcNow().AddMinutes(BookingPayments.HoldMinutes);
                hold.LinkTokenHash = BookingLinkTokens.Hash(token);
                // A test deposit is only ever planned for a visitor holding the site's test key
                hold.IsTest = plan.Test;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "A hold couldn't be prepared for {Slug} at {Start:O}; booking it as a request", product.SerialNumber, asked.Start);
                return new StartedDeposit(null, null);
            }

            context.SessionBookings.Add(hold);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                context.Entry(hold).State = EntityState.Detached;

                if (ex is DbUpdateException)
                {
                    // The form sent twice at the same moment: the other one's hold is the hold
                    var twin = await context.SessionBookings.FirstOrDefaultAsync(b => b.CalendarEventId == hold.CalendarEventId, cancellationToken);
                    if (twin != null)
                    {
                        return new StartedDeposit(null, null, await ResumeTwinAsync(twin, asked, cancellationToken));
                    }
                }

                logger.LogError(ex, "A hold couldn't be saved for {Slug} at {Start:O}; booking it as a request", product.SerialNumber, asked.Start);
                return new StartedDeposit(null, null);
            }

            CheckoutPage checkout;
            try
            {
                checkout = await Door(plan.Test).CreateCheckoutAsync(new NewCheckout(plan.Account.StripeAccountId, hold.SessionBookingId,
                    connections.Tenant.Identifier!, plan.AmountCents, $"Deposit: {product.Name}",
                    $"{BookingEmails.FormatWhen(asked.Start, asked.ClientTimeZone ?? availabilityService.Rules.TimeZone)}. Paying this deposit confirms your session.",
                    // Paid: to the booking's own page. Gone back without paying: to the session, to choose again.
                    asked.Email, $"{paidTo ?? returnTo}?{PaidParameter}={token}", $"{returnTo}?{CancelledParameter}={token}", hold.HoldEndsAt!.Value,
                    Test: plan.Test),
                    cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogError(ex, "Stripe wouldn't start a deposit for {Slug} at {Start:O}; booking it as a request", product.SerialNumber, asked.Start);
                // The practice account is nobody's own: there is nothing of the site's to read again
                if (!plan.Test)
                {
                    await RefreshAccountAsync(plan.Account, cancellationToken);
                }
                return new StartedDeposit(await DemoteAsync(hold, cancellationToken), null);
            }

            var payment = new BookingPayment
            {
                BookingPaymentId = Guid.NewGuid(),
                SessionBookingId = hold.SessionBookingId,
                AmountCents = plan.AmountCents,
                Currency = StripePaymentGateway.Currency,
                IsLive = Door(plan.Test).IsLive,
                IsTest = plan.Test,
                StripeAccountId = plan.Account.StripeAccountId,
                CheckoutSessionId = checkout.Id,
                Status = BookingPaymentStatuses.Pending,
                ExpiresAt = hold.HoldEndsAt!.Value,
            };
            context.BookingPayments.Add(payment);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                context.Entry(payment).State = EntityState.Detached;
                logger.LogError(ex, "A deposit's record couldn't be saved for {Slug} at {Start:O}; booking it as a request", product.SerialNumber, asked.Start);

                // Nothing here would know of a payment made on that page, so it must not be payable
                await CloseCheckoutAsync(plan.Account.StripeAccountId, checkout.Id, plan.Test, cancellationToken);
                return new StartedDeposit(await DemoteAsync(hold, cancellationToken), null);
            }

            return new StartedDeposit(hold, checkout);
        }

        /// <summary>
        /// The other submission is a moment ahead and may not have Stripe's page yet: wait briefly for it
        /// </summary>
        private async Task<CreateBookingResult> ResumeTwinAsync(SessionBooking twin, Asked asked, CancellationToken cancellationToken)
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (attempt > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken);
                    await context.Entry(twin).ReloadAsync(cancellationToken);
                }

                var resumed = await ResumeAsync(twin, asked, cancellationToken);
                if (resumed != null)
                {
                    return resumed;
                }
            }

            return new CreateBookingResult(BookingStatus.Conflict);
        }

        /// <summary>
        /// A hold whose deposit can't be taken becomes a plain request. Null when even that can't be saved:
        /// the request is then recorded afresh, and the stray hold lets itself go (it names an event that
        /// was never made).
        /// </summary>
        private async Task<SessionBooking?> DemoteAsync(SessionBooking hold, CancellationToken cancellationToken)
        {
            hold.Status = SessionBookingStatuses.Requested;
            hold.DepositCents = null;
            hold.HoldEndsAt = null;
            hold.LinkTokenHash = null;
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return hold;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                context.Entry(hold).State = EntityState.Detached;
                logger.LogError(ex, "A hold couldn't be turned back into a request for {Slug} at {Start:O}", hold.SessionSlug, hold.Start);
                return null;
            }
        }

        /// <summary>
        /// The hold's event is on the calendar. Not being able to note that changes nothing for the client.
        /// </summary>
        private async Task MarkHeldAsync(SessionBooking hold, CancellationToken cancellationToken)
        {
            try
            {
                hold.CalendarSyncedAt = timeProvider.GetUtcNow();
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "A hold's calendar event couldn't be noted for {Slug} at {Start:O}", hold.SessionSlug, hold.Start);
            }
        }

        /// <summary>
        /// The calendar couldn't take the hold, so there is no booking: close Stripe's page before the client
        /// is told, and let the hold go
        /// </summary>
        private async Task AbandonAsync(SessionBooking? hold, CheckoutPage? checkout, CancellationToken cancellationToken)
        {
            if (hold == null || checkout == null)
            {
                return;
            }

            try
            {
                await payments.SettleAsync(hold, release: true, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Still open at Stripe for now. The sweep closes it when the hold runs out, and confirms the
                // booking instead if it was paid.
                logger.LogError(ex, "A hold that couldn't be put on the calendar couldn't be let go either ({Slug} at {Start:O})", hold.SessionSlug, hold.Start);
            }
        }

        /// <summary>The door a deposit goes through: the sandbox for a test, the platform's own key for everything else</summary>
        private IPaymentGateway Door(bool test) => test ? connections.Gateway(true) : gateway;

        private async Task CloseCheckoutAsync(string accountId, string checkoutId, bool test, CancellationToken cancellationToken)
        {
            try
            {
                await Door(test).ExpireCheckoutAsync(accountId, checkoutId, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogCritical(ex, "A checkout with no record here couldn't be closed and can still be paid until it expires");
            }
        }

        /// <summary>
        /// Stripe refused a charge, so what is known about the account is out of date: read it again, so the
        /// next booking doesn't try and the owner sees it on the Integrations page
        /// </summary>
        private async Task RefreshAccountAsync(PaymentAccount account, CancellationToken cancellationToken)
        {
            try
            {
                await connections.RefreshAsync(account, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The payment account couldn't be read after Stripe refused a deposit");
            }
        }

        // ---- A request

        /// <summary>
        /// The time is already held on the calendar and the emails are about to go, so a record that can't be
        /// written is logged and never fails the booking. Nothing about the client is logged.
        /// </summary>
        private async Task<SessionBooking?> RecordAsync(NewSessionBooking booking, CancellationToken cancellationToken)
        {
            try
            {
                var record = await context.RecordSessionBookingAsync(booking, cancellationToken);
                // Whoever booked is someone the photographer now deals with. Never fails the booking.
                // A test booking is the owner trying things out: it makes nobody a client.
                if (!booking.IsTest)
                {
                    await context.TrySeeContactAsync(new Studio.SeenContact(booking.ClientName, booking.ClientEmail, booking.ClientPhone,
                        StudioContactSources.Booking, IsClient: true, timeProvider.GetUtcNow()), logger, cancellationToken);
                }
                return record;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "The booking of {Slug} at {Start:O} is on the calendar, but its record couldn't be saved",
                    booking.SessionSlug, booking.Start);
                return null;
            }
        }

        /// <summary>
        /// The key to the booking's page, when this submission may have it: its record carries this token's
        /// hash because this submission made it, or carries none yet (a hold that became a request) and is
        /// given this one now. Null otherwise.
        /// </summary>
        private async Task<string?> KeyAsync(SessionBooking? record, string token, CancellationToken cancellationToken)
        {
            if (record == null)
            {
                return null;
            }

            var hash = BookingLinkTokens.Hash(token);
            if (record.LinkTokenHash == hash)
            {
                return token;
            }

            if (record.LinkTokenHash != null || record.Status != SessionBookingStatuses.Requested)
            {
                return null;
            }

            try
            {
                record.LinkTokenHash = hash;
                await context.SaveChangesAsync(cancellationToken);
                return token;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "A booking's link couldn't be saved for {Slug} at {Start:O}", record.SessionSlug, record.Start);
                return null;
            }
        }

        private static CreateBookingResult Booked(BookingSessions.SessionRow row, DateTimeOffset start, string name, string email,
            SessionBooking? record, string? token) =>
            new(BookingStatus.Booked, new BookingConfirmationModel(
                row.Product.SerialNumber,
                row.Product.Name,
                start,
                start.AddMinutes(row.Session.DurationMinutes),
                row.Session.DurationMinutes,
                row.Product.Price,
                row.Product.IsPriceFrom(),
                row.Session.Location,
                name,
                email,
                token,
                record == null ? null : BookingReferences.For(record.SessionBookingId)));

        /// <summary>
        /// Same booking, same id: Google rejects the second insert, so a double submission can't create two events.
        /// Hex digits are valid in Google's base32hex event ids.
        /// </summary>
        private string EventId(int productId, DateTimeOffset start, string email) => Hashed(BookingKey(productId, start, email));

        /// <summary>
        /// The id for this request's event. The same client can ask for the same time again after their first
        /// booking of it was declined or cancelled, and a calendar never gives back the id of an event that
        /// was removed: with the old one nothing would be put on the calendar, and they would be told they
        /// were booked. The same request sent twice still gets the same id.
        /// </summary>
        private async Task<string> RequestEventIdAsync(Asked asked, CancellationToken cancellationToken)
        {
            var productId = asked.Row.Product.ProductId;
            var ended = await context.SessionBookings.AsNoTracking()
                .Where(b => b.ProductId == productId && b.Start == asked.Start && b.ClientEmail == asked.Email
                    && SessionBookingStatuses.Ended.Contains(b.Status))
                .Select(b => b.CalendarEventId)
                .ToListAsync(cancellationToken);

            var id = EventId(productId, asked.Start, asked.Email);
            for (var again = 1; ended.Contains(id); again++)
            {
                id = Hashed($"{BookingKey(productId, asked.Start, asked.Email)}|again|{again}");
            }
            return id;
        }

        /// <summary>
        /// A hold's event: never the id a request for the same time would have, and a new one each time the
        /// same client holds the same time again
        /// </summary>
        private string HoldEventId(int productId, DateTimeOffset start, string email, int attempt) =>
            Hashed($"{BookingKey(productId, start, email)}|hold|{attempt}");

        private string BookingKey(int productId, DateTimeOffset start, string email)
        {
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo?.Identifier;
            return $"{tenant}|{productId}|{start.UtcDateTime:O}|{email.ToLowerInvariant()}";
        }

        private static string Hashed(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))).ToLowerInvariant();

        /// <param name="depositNotTaken">A deposit should have been taken online and couldn't be: the photographer is told</param>
        /// <param name="approvalCents">The deposit the client is sent a link for once the photographer approves</param>
        private Task SendEmailsAsync(Asked asked, bool depositNotTaken, int? approvalCents, SessionBooking? record, bool test, CancellationToken cancellationToken)
        {
            var row = asked.Row;
            var booking = mailer.Settings;
            var ownerTimeZone = availabilityService.Rules.TimeZone;
            var details = new BookingEmails.Details(row.Product.Name, row.Session.DurationMinutes, row.Product.Price, row.Product.IsPriceFrom(),
                row.Session.Location, asked.Start, asked.Name, asked.Email, asked.Phone, asked.Message, asked.Referral,
                record == null ? null : BookingReferences.For(record.SessionBookingId), asked.Social);

            return mailer.SendAsync(row.Product.SerialNumber, asked.Start,
                () => BookingEmails.ToClient(details, asked.ClientTimeZone ?? ownerTimeZone, booking, approvalCents),
                owner => BookingEmails.ToOwner(details, ownerTimeZone, asked.ClientTimeZone?.Id, owner, booking,
                    depositNotTaken ? BookingEmails.DepositNotTaken : null, approvalCents),
                cancellationToken, record?.IsTest == true || test ? TestMarks.BookingLine : null);
        }
    }
}
