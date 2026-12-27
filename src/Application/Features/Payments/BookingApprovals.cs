using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Payments
{
    /// <summary>
    /// What became of a booking the photographer just acted on
    /// </summary>
    /// <param name="Status">Where the booking stands now: one of <see cref="SessionBookingStatuses"/></param>
    /// <param name="ClientTold">
    /// False when the client's email couldn't be sent. The booking is changed all the same; the photographer
    /// is told, so they can send the link again or write to the client themselves.
    /// </param>
    /// <param name="PaidInTheMeantime">
    /// The client paid online in the moment the photographer was declining it or marking it as paid: the
    /// payment stands, and the booking is confirmed as paid online
    /// </param>
    /// <param name="CalendarUpdated">
    /// False when the calendar couldn't be changed just now. It is tried again by itself for two days. Only
    /// said of a cancelled booking, where the photographer may look at their calendar straight away.
    /// </param>
    /// <param name="Refunded">The deposit was given back as part of this</param>
    public record BookingActionResult(string Status, bool ClientTold = true, bool PaidInTheMeantime = false,
        bool CalendarUpdated = true, bool Refunded = false);

    /// <summary>
    /// What approving, declining, marking as paid and cancelling share: finding the booking, saving a change of status that
    /// nothing else has made first, and the words for refusing
    /// </summary>
    public class BookingApprovals(ElysianContext context, BookingPayments payments, BookingMailer mailer, TimeProvider timeProvider,
        ILogger<BookingApprovals> logger)
    {
        public BookingPayments Payments => payments;
        public BookingMailer Mailer => mailer;
        public DateTimeOffset Now => timeProvider.GetUtcNow();

        /// <summary>A request, or one already approved and waiting for its deposit: the only ones a photographer acts on</summary>
        public async Task<SessionBooking> FindOpenAsync(Guid id, string doing, CancellationToken cancellationToken)
        {
            var booking = await context.SessionBookings.FirstOrDefaultAsync(b => b.SessionBookingId == id, cancellationToken)
                ?? throw new NotFoundException();

            if (booking.Status is not (SessionBookingStatuses.Requested or SessionBookingStatuses.AwaitingDeposit))
            {
                throw Invalid(booking.Status switch
                {
                    SessionBookingStatuses.Confirmed => $"This booking is already confirmed, so it can't be {doing}.",
                    SessionBookingStatuses.PendingPayment => $"The client is paying the deposit right now, so it can't be {doing}. It settles by itself within the half hour.",
                    _ => $"This booking is no longer open, so it can't be {doing}.",
                });
            }

            return booking;
        }

        /// <summary>
        /// A booking the photographer can cancel: one that is confirmed here, or a request they confirmed by
        /// hand in their calendar, which is how a site that takes no deposits online works
        /// </summary>
        public async Task<SessionBooking> FindConfirmedAsync(Guid id, CancellationToken cancellationToken)
        {
            var booking = await context.SessionBookings.FirstOrDefaultAsync(b => b.SessionBookingId == id, cancellationToken)
                ?? throw new NotFoundException();

            if (booking.Status is not (SessionBookingStatuses.Confirmed or SessionBookingStatuses.Requested))
            {
                throw Invalid(booking.Status switch
                {
                    SessionBookingStatuses.AwaitingDeposit => "This booking is still waiting for its deposit. Decline it instead.",
                    SessionBookingStatuses.PendingPayment => "The client is paying the deposit right now, so it can't be cancelled. It settles by itself within the half hour.",
                    SessionBookingStatuses.Cancelled => "This booking is already cancelled.",
                    _ => "This booking is no longer open, so it can't be cancelled.",
                });
            }

            return booking;
        }

        /// <summary>Gives a deposit back, or says in plain words that it couldn't be and nothing was changed</summary>
        public async Task RefundAsync(BookingPayment payment, CancellationToken cancellationToken)
        {
            try
            {
                await payments.RefundAsync(payment, cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogError(ex, "A deposit couldn't be given back");
                throw Invalid("Stripe couldn't refund the deposit, so the booking wasn't cancelled. Try again in a few minutes. "
                    + "If it keeps happening, refund it in your Stripe dashboard, then cancel the booking here.");
            }
        }

        /// <summary>
        /// Closes any page the client could still pay on, before the photographer ends the booking another
        /// way. True when it turned out to be paid: the booking is then confirmed, and there is nothing left to do.
        /// </summary>
        public async Task<bool> SettleFirstAsync(SessionBooking booking, CancellationToken cancellationToken)
        {
            try
            {
                await payments.SettleAsync(booking, release: true, cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogWarning(ex, "Stripe couldn't be asked to close a deposit's page");
                throw Invalid("Stripe couldn't be reached to close the page the client pays on, so nothing was changed. Try again in a minute.");
            }

            return booking.Status == SessionBookingStatuses.Confirmed;
        }

        /// <summary>
        /// Saves a change of status. Refused when something else changed the booking first (the status is
        /// checked by the database on every update).
        /// </summary>
        public async Task SaveAsync(SessionBooking booking, CancellationToken cancellationToken)
        {
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                await context.Entry(booking).ReloadAsync(cancellationToken);
                throw Invalid("This booking has just changed. Reload the page and look again.");
            }
        }

        /// <summary>
        /// After the status is saved: closes a page the client opened in the same moment. True when it was
        /// paid, and the booking is now confirmed as paid online.
        /// </summary>
        public async Task<bool> CloseAfterAsync(SessionBooking booking, CancellationToken cancellationToken)
        {
            try
            {
                return await payments.ClosePendingAsync(booking, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Only possible if the client pressed Pay in the same second and Stripe then couldn't be reached
                logger.LogCritical(ex, "A page to pay on may still be open for a booking that was just ended ({Slug} at {Start:O}, {Status})",
                    booking.SessionSlug, booking.Start, booking.Status);
                return false;
            }
        }

        public static CustomValidationException Invalid(string message) => new([new ValidationFailure("Booking", message)]);
    }

    /// <summary>
    /// The photographer approves a request: the client is emailed a link to the session's page on the site,
    /// where they pay the deposit, and paying confirms the session. The time stays held meanwhile.
    ///
    /// On a booking already approved it sends a new link (the old one stops working), for a client who lost
    /// the email. The deposit is the one that applied when it was first approved.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record ApproveBookingCommand(Guid Id) : IRequest<BookingActionResult>;

    public class ApproveBookingCommandHandler(ElysianContext context, BookingApprovals approvals, Deposits deposits,
        ILogger<ApproveBookingCommandHandler> logger) : IRequestHandler<ApproveBookingCommand, BookingActionResult>
    {
        public async Task<BookingActionResult> Handle(ApproveBookingCommand request, CancellationToken cancellationToken)
        {
            var booking = await approvals.FindOpenAsync(request.Id, "approved", cancellationToken);
            var now = approvals.Now;
            if (booking.Start <= now)
            {
                throw BookingApprovals.Invalid("This session's time has passed, so a link to pay can't be sent.");
            }

            var again = booking.Status == SessionBookingStatuses.AwaitingDeposit;
            // The old link is about to stop working, so a page opened from it is closed first. If it was paid, that's that.
            if (again && await approvals.SettleFirstAsync(booking, cancellationToken))
            {
                return new BookingActionResult(booking.Status, PaidInTheMeantime: true);
            }

            var sessionDeposit = await context.ProductSessions.AsNoTracking()
                .Where(s => s.ProductId == booking.ProductId)
                .Select(s => s.DepositCents)
                .FirstOrDefaultAsync(cancellationToken);
            var plan = await deposits.PlanForApprovalAsync(BookingPayments.Dollars(booking.PriceCents), booking.IsPriceFrom, sessionDeposit, booking.IsTest, cancellationToken)
                ?? throw BookingApprovals.Invalid("A link to pay can't be sent: online deposits are switched off, or your Stripe account can't take payments right now. Look at Integrations > Payments.");

            var host = await context.TenantDomains.AsNoTracking()
                .Where(d => d.IsPrimary && d.Status == TenantDomainStatuses.Active)
                .Select(d => d.Host)
                .FirstOrDefaultAsync(cancellationToken);
            var page = BookingLinks.BookingPage(host, approvals.Mailer.Settings, booking.SessionSlug)
                ?? throw BookingApprovals.Invalid("A link to pay can't be sent: this site has no address of its own yet.");

            var amount = again && booking.DepositCents is int asked ? asked : plan.AmountCents;
            var token = BookingLinkTokens.New();
            booking.Status = SessionBookingStatuses.AwaitingDeposit;
            booking.DepositCents = amount;
            booking.ApprovedAt ??= now;
            booking.LinkTokenHash = BookingLinkTokens.Hash(token);
            booking.CalendarSyncedAt = null;
            await approvals.SaveAsync(booking, cancellationToken);

            logger.LogInformation("Approved {Slug} at {Start:O}; the client is sent a link to pay", booking.SessionSlug, booking.Start);
            await approvals.Payments.SyncCalendarAsync(booking, cancellationToken);

            var details = await approvals.Payments.DetailsAsync(booking, cancellationToken);
            var told = await approvals.Mailer.TellClientAsync(booking.SessionSlug, booking.Start,
                () => BookingEmails.ToClientApproved(details, amount, $"{page}?{BookingLinks.PayParameter}={token}",
                    approvals.Payments.EmailZone(booking), approvals.Mailer.Settings),
                cancellationToken, BookingPayments.TestLine(booking));

            return new BookingActionResult(booking.Status, told);
        }
    }

    /// <summary>
    /// The photographer turns a request down, before or after approving it. Any page the client could pay on
    /// is closed first; the time is then let go and the client is told, in the photographer's words if they
    /// wrote any. If the client paid in that same moment, the payment stands and the booking is confirmed instead.
    /// </summary>
    /// <param name="Note">Sent to the client as written. Optional.</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DeclineBookingCommand(Guid Id, string? Note = null) : IRequest<BookingActionResult>
    {
        // The note is the photographer's words to a client
        public override string ToString() => $"{nameof(DeclineBookingCommand)} {{ Id = {Id} }}";
    }

    public class DeclineBookingCommandValidator : AbstractValidator<DeclineBookingCommand>
    {
        public const int MaxNote = 1000;

        public DeclineBookingCommandValidator()
        {
            RuleFor(v => v.Note).MaximumLength(MaxNote).WithMessage("Keep the note to 1,000 characters or fewer.");
        }
    }

    public class DeclineBookingCommandHandler(BookingApprovals approvals, ILogger<DeclineBookingCommandHandler> logger)
        : IRequestHandler<DeclineBookingCommand, BookingActionResult>
    {
        public async Task<BookingActionResult> Handle(DeclineBookingCommand request, CancellationToken cancellationToken)
        {
            var booking = await approvals.FindOpenAsync(request.Id, "declined", cancellationToken);
            if (await approvals.SettleFirstAsync(booking, cancellationToken))
            {
                return new BookingActionResult(booking.Status, PaidInTheMeantime: true);
            }

            booking.Status = SessionBookingStatuses.Declined;
            booking.LinkTokenHash = null;
            booking.HoldEndsAt = null;
            booking.CalendarSyncedAt = null;
            await approvals.SaveAsync(booking, cancellationToken);

            if (await approvals.CloseAfterAsync(booking, cancellationToken))
            {
                return new BookingActionResult(booking.Status, PaidInTheMeantime: true);
            }

            logger.LogInformation("Declined {Slug} at {Start:O}", booking.SessionSlug, booking.Start);
            await approvals.Payments.SyncCalendarAsync(booking, cancellationToken);

            var details = await approvals.Payments.DetailsAsync(booking, cancellationToken);
            var told = await approvals.Mailer.TellClientAsync(booking.SessionSlug, booking.Start,
                () => BookingEmails.ToClientDeclined(details, request.Note, approvals.Payments.EmailZone(booking), approvals.Mailer.Settings),
                cancellationToken, BookingPayments.TestLine(booking));

            return new BookingActionResult(booking.Status, told);
        }
    }

    /// <summary>
    /// The photographer says the deposit reached them some other way (cash, a transfer): the booking is
    /// confirmed without Stripe, its calendar event too, and the client is told. Any page the client could
    /// still pay on is closed first, so the deposit can't be taken twice; if it was paid online in that same
    /// moment, that payment is what confirms the booking.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record MarkBookingPaidCommand(Guid Id) : IRequest<BookingActionResult>;

    public class MarkBookingPaidCommandHandler(BookingApprovals approvals, ILogger<MarkBookingPaidCommandHandler> logger)
        : IRequestHandler<MarkBookingPaidCommand, BookingActionResult>
    {
        public async Task<BookingActionResult> Handle(MarkBookingPaidCommand request, CancellationToken cancellationToken)
        {
            var booking = await approvals.FindOpenAsync(request.Id, "marked as paid", cancellationToken);
            if (await approvals.SettleFirstAsync(booking, cancellationToken))
            {
                return new BookingActionResult(booking.Status, PaidInTheMeantime: true);
            }

            booking.Status = SessionBookingStatuses.Confirmed;
            booking.PaidOutsideAt = approvals.Now;
            booking.HoldEndsAt = null;
            booking.CalendarSyncedAt = null;
            await approvals.SaveAsync(booking, cancellationToken);

            if (await approvals.CloseAfterAsync(booking, cancellationToken))
            {
                return new BookingActionResult(booking.Status, PaidInTheMeantime: true);
            }

            logger.LogInformation("Marked as paid outside: {Slug} at {Start:O} is confirmed", booking.SessionSlug, booking.Start);
            await approvals.Payments.SyncCalendarAsync(booking, cancellationToken);

            var details = await approvals.Payments.DetailsAsync(booking, cancellationToken);
            var told = await approvals.Mailer.TellClientAsync(booking.SessionSlug, booking.Start,
                () => BookingEmails.ToClientConfirmed(details, approvals.Payments.EmailZone(booking), approvals.Mailer.Settings),
                cancellationToken, BookingPayments.TestLine(booking));

            return new BookingActionResult(booking.Status, told);
        }
    }

    /// <summary>
    /// The photographer cancels a booking that was confirmed: its calendar event is removed, which opens the
    /// time again, and the client is told, in the photographer's words if they wrote any.
    ///
    /// A deposit paid online can be given back with it. That comes first: if Stripe can't do it nothing else
    /// is changed, so a client is never told of a refund that wasn't made. Asking again after a failure is
    /// safe, because only what is left of a payment is ever given back.
    /// </summary>
    /// <param name="RefundDeposit">Give back what is left of a deposit paid online. Nothing to give back is not a failure.</param>
    /// <param name="Note">Sent to the client as written. Optional.</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record CancelBookingCommand(Guid Id, bool RefundDeposit = false, string? Note = null) : IRequest<BookingActionResult>
    {
        // The note is the photographer's words to a client
        public override string ToString() => $"{nameof(CancelBookingCommand)} {{ Id = {Id}, RefundDeposit = {RefundDeposit} }}";
    }

    public class CancelBookingCommandValidator : AbstractValidator<CancelBookingCommand>
    {
        public CancelBookingCommandValidator()
        {
            RuleFor(v => v.Note).MaximumLength(DeclineBookingCommandValidator.MaxNote).WithMessage("Keep the note to 1,000 characters or fewer.");
        }
    }

    public class CancelBookingCommandHandler(BookingApprovals approvals, ILogger<CancelBookingCommandHandler> logger)
        : IRequestHandler<CancelBookingCommand, BookingActionResult>
    {
        public async Task<BookingActionResult> Handle(CancelBookingCommand request, CancellationToken cancellationToken)
        {
            var booking = await approvals.FindConfirmedAsync(request.Id, cancellationToken);

            var payment = await approvals.Payments.PaidOnlineAsync(booking, cancellationToken);
            var left = payment == null ? 0 : payment.AmountCents - (payment.RefundedCents ?? 0);
            var refunding = request.RefundDeposit && left > 0;
            if (refunding)
            {
                await approvals.RefundAsync(payment!, cancellationToken);
            }

            // Read before its event is removed: the client is told of the time they were expecting
            var start = await approvals.Payments.StartNowAsync(booking, cancellationToken);

            booking.Status = SessionBookingStatuses.Cancelled;
            booking.LinkTokenHash = null;
            booking.HoldEndsAt = null;
            booking.CalendarSyncedAt = null;
            await approvals.SaveAsync(booking, cancellationToken);

            logger.LogInformation("Cancelled {Slug} at {Start:O}; deposit refunded: {Refunded}", booking.SessionSlug, start, refunding);
            var offCalendar = await approvals.Payments.SyncCalendarAsync(booking, cancellationToken);

            var details = await approvals.Payments.DetailsAsync(booking, cancellationToken) with { Start = start };
            var told = await approvals.Mailer.TellClientAsync(booking.SessionSlug, start,
                () => BookingEmails.ToClientCancelled(details, refunding ? left : null, request.Note, approvals.Payments.EmailZone(booking), approvals.Mailer.Settings),
                cancellationToken, BookingPayments.TestLine(booking));

            return new BookingActionResult(booking.Status, told, CalendarUpdated: offCalendar, Refunded: refunding);
        }
    }
}
