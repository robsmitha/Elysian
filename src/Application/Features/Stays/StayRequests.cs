using Elysian.Application.Exceptions;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Sites;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Stays
{
    /// <summary>
    /// The steps of a stay that waits for someone: the owner's answer to a request, then the approved guest's
    /// payment. Its nights are kept the whole time, so nobody else can book them, and given back the moment
    /// it ends any way but confirmed. Every step saves first and emails afterwards: an email that can't be
    /// sent never undoes what was decided.
    /// </summary>
    public class StayRequests(ElysianContext context, StayPayments payments, TimeProvider timeProvider, ILogger<StayRequests> logger)
    {
        public StayPayments Payments => payments;

        public const string NotWaiting = "This request has already been answered.";
        public const string WithdrawnByGuest = "Withdrawn by the guest.";
        public const string NothingToPay = "There is nothing to pay on this booking right now.";
        public const string CantPayOnline = "We can't take a payment online right now. Please get in touch and we'll sort it out together.";
        public const string NoEmail = "This stay has no email address for the guest, so there is nowhere to send a link.";
        public const string NothingOwed = "This stay is paid for, so there is nothing to send a link for.";
        public const string NotPayableHere = "This site can't take a card payment right now, so a link to pay wouldn't work. Check Payments under Integrations.";

        /// <summary>Today's date where a stay's property is; by the clock in London if the property is gone</summary>
        public async Task<DateOnly> TodayAsync(StayBooking booking, CancellationToken cancellationToken)
        {
            var property = await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == booking.StayPropertyId, cancellationToken);
            return property?.Today(timeProvider) ?? DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);
        }

        /// <summary>
        /// The owner says yes. Where the site can take a card payment, the guest is emailed a link and has
        /// <see cref="StaySettings.PayHours"/> hours to pay; where it can't, the stay is confirmed as it is and
        /// the owner arranges payment themselves, as they would for a stay they entered.
        /// </summary>
        public async Task ApproveAsync(StayBooking booking, CancellationToken cancellationToken)
        {
            if (booking.Status != StayBookingStatuses.Requested)
            {
                throw new ConflictException(NotWaiting);
            }

            var now = timeProvider.GetUtcNow();
            var due = StayPayPlan.DueFrom(booking, await TodayAsync(booking, cancellationToken));
            var online = due is { } owed && StayPayments.Payable(owed.Cents) && booking.GuestEmail != null
                && await payments.CanBookAsync(booking.IsTest, cancellationToken) && await context.PrimaryUrlAsync(cancellationToken) != null;

            booking.ApprovedAt = now;
            if (online)
            {
                booking.Status = StayBookingStatuses.Approved;
                booking.HoldEndsAt = now.AddHours(StaySettings.PayHours);
            }
            else
            {
                booking.Status = StayBookingStatuses.Confirmed;
                booking.ConfirmedAt = now;
                booking.HoldEndsAt = null;
            }
            await SaveAsync(cancellationToken);

            if (online)
            {
                await payments.TellAsync(booking, (stay, link) => StayEmails.GuestApproved(stay, link!, due!.Value.Cents, payments.MailSettings), null, cancellationToken);
            }
            else
            {
                await payments.SeeGuestAsync(booking, cancellationToken);
                await payments.TellAsync(booking, (stay, link) => StayEmails.GuestConfirmed(stay, link, payments.MailSettings), null, cancellationToken);
            }
        }

        /// <summary>The owner says no, or (<paramref name="unanswered"/>) never said anything in time. The nights open again and the guest is told.</summary>
        /// <param name="reason">The owner's own words, which the guest is sent</param>
        public async Task DeclineAsync(StayBooking booking, string? reason, bool unanswered, CancellationToken cancellationToken)
        {
            if (booking.Status != StayBookingStatuses.Requested)
            {
                throw new ConflictException(NotWaiting);
            }

            booking.Status = StayBookingStatuses.Declined;
            booking.CancelledAt = timeProvider.GetUtcNow();
            booking.CancelReason = reason;
            booking.HoldEndsAt = null;
            await context.FreeBookingNightsAsync(booking.StayBookingId, cancellationToken);
            await SaveAsync(cancellationToken);

            await payments.TellAsync(booking, (stay, _) => StayEmails.GuestDeclined(stay, reason, payments.MailSettings),
                unanswered ? (stay, to) => StayEmails.OwnerEnded(stay, StayEmails.RequestRanOutHeading, StayEmails.RequestRanOut, to, payments.MailSettings) : null,
                cancellationToken);
        }

        /// <summary>
        /// An approved guest never paid. Only called once every page they could have paid on is closed
        /// (<see cref="StayPayments.ClosePendingAsync"/>), so nothing can be paid for dates that are gone.
        /// </summary>
        public async Task ExpireApprovalAsync(StayBooking booking, CancellationToken cancellationToken)
        {
            if (booking.Status != StayBookingStatuses.Approved)
            {
                return;
            }

            booking.Status = StayBookingStatuses.Expired;
            booking.HoldEndsAt = null;
            await context.FreeBookingNightsAsync(booking.StayBookingId, cancellationToken);
            await SaveAsync(cancellationToken);

            var site = await context.PrimaryUrlAsync(cancellationToken);
            await payments.TellAsync(booking, (stay, _) => StayEmails.GuestPaymentRanOut(stay, site, payments.MailSettings),
                (stay, to) => StayEmails.OwnerEnded(stay, StayEmails.PaymentRanOutHeading, StayEmails.PaymentRanOut, to, payments.MailSettings), cancellationToken);
        }

        /// <summary>The guest changes their mind before paying anything. For an approved stay, only once its pages are closed.</summary>
        public async Task WithdrawAsync(StayBooking booking, CancellationToken cancellationToken)
        {
            if (booking.Status is not (StayBookingStatuses.Requested or StayBookingStatuses.Approved))
            {
                return;
            }

            booking.Status = StayBookingStatuses.Cancelled;
            booking.CancelledAt = timeProvider.GetUtcNow();
            booking.CancelReason = WithdrawnByGuest;
            booking.HoldEndsAt = null;
            await context.FreeBookingNightsAsync(booking.StayBookingId, cancellationToken);
            await SaveAsync(cancellationToken);

            await payments.TellAsync(booking, null,
                (stay, to) => StayEmails.OwnerEnded(stay, StayEmails.WithdrawnHeading, StayEmails.Withdrawn, to, payments.MailSettings), cancellationToken);
        }

        /// <summary>
        /// Where a guest pays what is owed now: the page they already have open, or a new one. Null when a
        /// payment of theirs was found to have just gone through: they are shown the stay as it now stands,
        /// and never led straight on to pay the next part. Throws <see cref="ConflictException"/> with words
        /// for the guest when there is nothing to pay or the site can't take a payment.
        /// </summary>
        public async Task<string?> PayUrlAsync(StayBooking booking, CancellationToken cancellationToken)
        {
            // Stripe first: a page paid a moment ago must not be followed by a second one
            var (paidBefore, statusBefore) = (booking.PaidCents, booking.Status);
            string? open;
            try
            {
                open = await payments.SettleAsync(booking, cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogWarning(ex, "Stripe couldn't be asked about stay {Reference}", booking.Reference);
                throw new ConflictException(StayGuests.PaymentNotStarted);
            }
            if (open != null)
            {
                return open;
            }
            if (booking.PaidCents != paidBefore || booking.Status != statusBefore)
            {
                return null;
            }

            var today = await TodayAsync(booking, cancellationToken);
            var change = booking.Status == StayBookingStatuses.Confirmed
                ? await context.StayChanges.FirstOrDefaultAsync(c => c.StayBookingId == booking.StayBookingId && c.Status == StayChangeStatuses.Waiting, cancellationToken) : null;
            if (change == null && (!CanPay(booking) || StayPayPlan.DueFrom(booking, today) is null))
            {
                throw new ConflictException(NothingToPay);
            }

            PaymentAccount? account;
            try
            {
                account = await payments.AccountAsync(booking.IsTest, cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Whether stays can be paid for online couldn't be read");
                account = null;
            }
            var site = await context.PrimaryUrlAsync(cancellationToken);
            if (account == null || site == null)
            {
                throw new ConflictException(CantPayOnline);
            }

            // A change waiting to be paid for is only ever started on a stay with nothing else to pay
            return await (change != null ? payments.StartChangeAsync(booking, change, account, site, cancellationToken) : payments.StartAsync(booking, account, site, today, cancellationToken))
                ?? throw new ConflictException(StayGuests.PaymentNotStarted);
        }

        /// <summary>Whether a stay is one a guest can pay towards from their own page: approved and waiting, or confirmed with something left</summary>
        public static bool CanPay(StayBooking booking) =>
            booking.DueCents() > 0 && booking.Status is (StayBookingStatuses.Approved or StayBookingStatuses.Confirmed);

        /// <summary>
        /// Emails the guest a link to pay what is left, now. For the owner's button, and for the reminders.
        /// Throws <see cref="ConflictException"/> saying why when there is nobody to send it to or nothing it could do.
        /// </summary>
        /// <param name="overdue">Worded as a payment that is late</param>
        public async Task<bool> SendPayLinkAsync(StayBooking booking, bool overdue, bool tellOwner, CancellationToken cancellationToken)
        {
            if (booking.GuestEmail == null)
            {
                throw new ConflictException(NoEmail);
            }
            if (!CanPay(booking))
            {
                throw new ConflictException(NothingOwed);
            }
            if (!await payments.CanBookAsync(booking.IsTest, cancellationToken) || await context.PrimaryUrlAsync(cancellationToken) == null)
            {
                throw new ConflictException(NotPayableHere);
            }

            var due = StayPayPlan.DueFrom(booking, await TodayAsync(booking, cancellationToken))!.Value;
            return await payments.TellAsync(booking,
                (stay, link) => booking.Status == StayBookingStatuses.Approved
                    ? StayEmails.GuestApproved(stay, link!, due.Cents, payments.MailSettings)
                    : StayEmails.GuestBalanceDue(stay, link!, overdue, payments.MailSettings),
                tellOwner ? (stay, to) => StayEmails.OwnerBalanceOverdue(stay, to, payments.MailSettings) : null, cancellationToken);
        }

        private async Task SaveAsync(CancellationToken cancellationToken)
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
    }

    // ---- The owner's answer

    /// <summary>The owner accepts a guest's request. The answer comes back as the stay now stands: waiting for payment, or confirmed.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record ApproveStayBookingCommand(Guid Id) : IRequest<StayBookingModel>;

    public class ApproveStayBookingCommandHandler(ElysianContext context, StayRequests requests) : IRequestHandler<ApproveStayBookingCommand, StayBookingModel>
    {
        public async Task<StayBookingModel> Handle(ApproveStayBookingCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayBookingAsync(request.Id, cancellationToken);
            await requests.ApproveAsync(booking, cancellationToken);
            return booking.ToModel();
        }
    }

    /// <param name="Reason">The owner's own words, which the guest is sent</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DeclineStayBookingCommand(Guid Id, string? Reason = null) : IRequest<StayBookingModel>;

    public class DeclineStayBookingCommandValidator : AbstractValidator<DeclineStayBookingCommand>
    {
        public DeclineStayBookingCommandValidator()
        {
            RuleFor(v => v.Reason).Must(r => (StayProperties.CleanText(r)?.Length ?? 0) <= 500).WithMessage("A reason must be 500 characters or fewer.");
        }
    }

    public class DeclineStayBookingCommandHandler(ElysianContext context, StayRequests requests) : IRequestHandler<DeclineStayBookingCommand, StayBookingModel>
    {
        public async Task<StayBookingModel> Handle(DeclineStayBookingCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayBookingAsync(request.Id, cancellationToken);
            await requests.DeclineAsync(booking, StayProperties.CleanText(request.Reason), unanswered: false, cancellationToken);
            return booking.ToModel();
        }
    }

    /// <summary>
    /// Emails the guest a link to pay what is left on a stay, now: an approved guest who hasn't paid, or the
    /// rest of a stay paid in two parts. Also how a stay the owner entered can be paid by card.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SendStayPaymentLinkCommand(Guid Id) : IRequest<StayBookingModel>;

    public class SendStayPaymentLinkCommandHandler(ElysianContext context, StayRequests requests, TimeProvider timeProvider) : IRequestHandler<SendStayPaymentLinkCommand, StayBookingModel>
    {
        public const string NotSent = "The email couldn't be sent just now. Try again in a moment.";

        public async Task<StayBookingModel> Handle(SendStayPaymentLinkCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayBookingAsync(request.Id, cancellationToken);
            if (!await requests.SendPayLinkAsync(booking, overdue: booking.BalanceOverdueAt != null, tellOwner: false, cancellationToken))
            {
                throw new ConflictException(NotSent);
            }

            booking.BalanceRemindedAt = timeProvider.GetUtcNow();
            await context.SaveChangesAsync(cancellationToken);
            return booking.ToModel();
        }
    }

    // ---- The guest pays from their own page

    /// <summary>
    /// Public, anonymous: a guest with the key to their booking pays what is owed now. The amount is never
    /// theirs to say: it is the first part, the rest, or everything, as the stay's own terms have it.
    /// </summary>
    public record StartStayPaymentCommand(string? Token) : IRequest<StayGuestBookingModel>
    {
        // The key stays out of request logging
        public override string ToString() => nameof(StartStayPaymentCommand);
    }

    public class StartStayPaymentCommandHandler(ElysianContext context, StayRequests requests, TimeProvider timeProvider) : IRequestHandler<StartStayPaymentCommand, StayGuestBookingModel>
    {
        public async Task<StayGuestBookingModel> Handle(StartStayPaymentCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayByTokenAsync(request.Token, cancellationToken);
            var url = await requests.PayUrlAsync(booking, cancellationToken);
            return await context.ToGuestModelAsync(booking, url, timeProvider, cancellationToken);
        }
    }

    // ---- The rest of a stay paid in two parts

    /// <summary>
    /// For each stays site, every hour: a guest whose second payment is a few days off is emailed the link
    /// to pay it, once; and one whose day has passed unpaid is emailed again, once, and the owner is told.
    /// Nothing is ever cancelled here: what happens to an unpaid stay is the owner's to decide. Sent by the
    /// host's tenant-jobs queue, never from a route, so it carries no [Authorize]. Safe to run twice: each
    /// email is marked as sent before it goes.
    /// </summary>
    public record RunStaySweepCommand : IRequest<string>;

    /// <param name="after">The rest of the hour's work: how to get in, changes nobody paid for, cleans, reviews</param>
    public class RunStaySweepCommandHandler(ElysianContext context, StayRequests requests, TimeProvider timeProvider, ILogger<RunStaySweepCommandHandler> logger,
        StaySweeps? after = null) : IRequestHandler<RunStaySweepCommand, string>
    {
        public async Task<string> Handle(RunStaySweepCommand request, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            // A day's slack either side of the dates, since "today" is the property's and not the clock's here
            var horizon = DateOnly.FromDateTime(now.UtcDateTime).AddDays(StaySettings.BalanceReminderDays + 1);
            var open = await context.StayBookings
                .Where(b => b.Status == StayBookingStatuses.Confirmed && b.BalanceDueOn != null && b.BalanceDueOn <= horizon && b.PaidCents - b.ReturnedCents < b.TotalCents
                    && (b.BalanceRemindedAt == null || b.BalanceOverdueAt == null))
                .OrderBy(b => b.BalanceDueOn).Take(200).ToListAsync(cancellationToken);

            var (reminded, overdue) = (0, 0);
            foreach (var booking in open)
            {
                var today = await requests.TodayAsync(booking, cancellationToken);
                var dueOn = booking.BalanceDueOn!.Value;
                // A stay that has ended is not chased by a machine
                if (booking.CheckOut < today)
                {
                    continue;
                }

                var late = today > dueOn && booking.BalanceOverdueAt == null;
                var soon = !late && booking.BalanceRemindedAt == null && today >= dueOn.AddDays(-StaySettings.BalanceReminderDays) && today <= dueOn;
                if (!late && !soon)
                {
                    continue;
                }

                // Marked first, so a run that is cut short and run again doesn't email twice
                if (late)
                {
                    booking.BalanceOverdueAt = now;
                    booking.BalanceRemindedAt ??= now;
                }
                else
                {
                    booking.BalanceRemindedAt = now;
                }
                try
                {
                    await context.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    // Changed this very moment (paid, or cancelled): the next run looks again
                    await context.Entry(booking).ReloadAsync(cancellationToken);
                    continue;
                }

                try
                {
                    await requests.SendPayLinkAsync(booking, overdue: late, tellOwner: late, cancellationToken);
                }
                catch (ConflictException ex)
                {
                    // Nobody to email, or the site can't take a payment: the owner still sees it as overdue in the admin app
                    logger.LogWarning("The link to pay the rest of stay {Reference} wasn't sent: {Reason}", booking.Reference, ex.Message);
                }
                if (late) overdue++; else reminded++;
            }
            // Security deposits whose day has come. Each goes back once, however often this runs.
            var due = await context.StayBookings
                .Where(b => b.Status == StayBookingStatuses.Confirmed && b.DepositPaidCents > 0 && b.DepositReturnedAt == null && b.DepositNeedsOwnerAt == null && b.DepositReturnOn != null
                    && b.DepositReturnOn <= horizon)
                .OrderBy(b => b.DepositReturnOn).Take(100).ToListAsync(cancellationToken);
            var returned = 0;
            foreach (var booking in due)
            {
                if (await requests.TodayAsync(booking, cancellationToken) < booking.DepositReturnOn!.Value)
                {
                    continue;
                }
                try
                {
                    if (await requests.Payments.ReturnDepositAsync(booking, byOwner: false, cancellationToken))
                    {
                        returned++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // One stay's trouble doesn't hold up the others; it is tried again next hour
                    logger.LogError(ex, "The security deposit for stay {Reference} couldn't be settled", booking.Reference);
                }
            }
            var said = returned == 0 ? $"{reminded} reminded, {overdue} found overdue" : $"{reminded} reminded, {overdue} found overdue, {returned} deposits returned";
            foreach (var (what, part) in after == null ? [] : after.Parts)
            {
                try
                {
                    if (await part(cancellationToken) is > 0 and var count)
                    {
                        said += $", {count} {what}";
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // One part's trouble doesn't hold up the others; it is tried again next hour
                    logger.LogError(ex, "Part of a stays site's hourly work failed: {Part}", what);
                }
            }
            return said;
        }
    }
}
