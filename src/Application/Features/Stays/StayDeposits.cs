using Elysian.Application.Exceptions;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Payments;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Stays
{
    /// <summary>
    /// The owner says how much of a stay's security deposit they are keeping, and why. Nothing moves yet: when
    /// the deposit goes back, on its day or when the owner returns it, this much stays behind and the guest is
    /// sent the owner's words. Can be changed, or set back to nothing, until then.
    /// </summary>
    /// <param name="AmountCents">0 to keep nothing</param>
    /// <param name="Note">The owner's own words, which the guest is sent. Needed whenever anything is kept.</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record KeepStayDepositCommand(Guid Id, long AmountCents, string? Note = null) : IRequest<StayBookingModel>;

    public class KeepStayDepositCommandValidator : AbstractValidator<KeepStayDepositCommand>
    {
        public const string NoteNeeded = "Say what it is for. The guest is sent this.";

        public KeepStayDepositCommandValidator()
        {
            RuleFor(v => v.AmountCents).GreaterThanOrEqualTo(0).WithMessage("An amount can't be less than nothing.");
            RuleFor(v => v.Note)
                .Must((v, n) => v.AmountCents <= 0 || StayProperties.CleanText(n) != null).WithMessage(NoteNeeded)
                .Must(n => (StayProperties.CleanText(n)?.Length ?? 0) <= 500).WithMessage("A note must be 500 characters or fewer.");
        }
    }

    public class KeepStayDepositCommandHandler(ElysianContext context) : IRequestHandler<KeepStayDepositCommand, StayBookingModel>
    {
        public async Task<StayBookingModel> Handle(KeepStayDepositCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayBookingAsync(request.Id, cancellationToken);
            if (booking.Status != StayBookingStatuses.Confirmed || booking.DepositPaidCents <= 0)
            {
                throw new ConflictException(StayBookings.NoDeposit);
            }
            if (booking.DepositReturnedAt != null || await context.StayRefunds.AnyAsync(r => r.StayBookingId == booking.StayBookingId
                    && r.Reason == StayRefundReasons.Deposit && r.Status != StayRefundStatuses.Failed, cancellationToken))
            {
                // Settled, or on its way back this moment: what goes back was fixed when it was written down
                throw new ConflictException(StayBookings.DepositSettled);
            }
            if (request.AmountCents > booking.DepositPaidCents)
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.AmountCents), StayBookings.KeepTooMuch)]);
            }

            booking.DepositKeptCents = request.AmountCents;
            booking.DepositKeptNote = request.AmountCents > 0 ? StayProperties.CleanText(request.Note) : null;
            await context.SaveChangesAsync(cancellationToken);
            return booking.ToModel();
        }
    }

    /// <summary>
    /// Gives a stay's security deposit back now, less whatever the owner said they are keeping, without
    /// waiting for its day. The guest is told. It can't be sent twice.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record ReturnStayDepositCommand(Guid Id) : IRequest<StayBookingModel>;

    public class ReturnStayDepositCommandHandler(ElysianContext context, StayPayments payments) : IRequestHandler<ReturnStayDepositCommand, StayBookingModel>
    {
        public const string NotNow = "The deposit couldn't be returned just now. It will be tried again by itself within the hour.";

        public async Task<StayBookingModel> Handle(ReturnStayDepositCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayBookingAsync(request.Id, cancellationToken);
            if (booking.Status != StayBookingStatuses.Confirmed || booking.DepositPaidCents <= 0)
            {
                throw new ConflictException(StayBookings.NoDeposit);
            }
            if (booking.DepositReturnedAt != null)
            {
                throw new ConflictException(StayBookings.DepositSettled);
            }
            if (!await payments.ReturnDepositAsync(booking, byOwner: true, cancellationToken) && booking.DepositReturnedAt == null)
            {
                throw new ConflictException(NotNow);
            }
            return booking.ToModel();
        }
    }

    /// <summary>
    /// Public, anonymous: a guest with the key to their booking calls it off. A request, answered or not, is
    /// simply withdrawn. A confirmed stay is cancelled by the terms it was booked under: what those give back
    /// goes to the guest's card first, with any security deposit, and only then are the nights freed. The
    /// amount is never the caller's to say. Once the day of check-in has come, on a stay with no terms of its
    /// own (one the owner entered), or on one with money paid outside the site (which can't be sent back from
    /// here), the guest is asked to get in touch instead.
    /// </summary>
    public record CancelOwnStayBookingCommand(string? Token) : IRequest<StayGuestBookingModel>
    {
        // The key stays out of request logging
        public override string ToString() => nameof(CancelOwnStayBookingCommand);
    }

    public class CancelOwnStayBookingCommandHandler(ElysianContext context, StayPayments payments, StayRequests requests, TimeProvider timeProvider,
        ILogger<CancelOwnStayBookingCommandHandler> logger) : IRequestHandler<CancelOwnStayBookingCommand, StayGuestBookingModel>
    {
        public const string AskHost = "This stay can't be cancelled here. Please get in touch with your host.";
        public const string Begun = "This stay has already begun, so it can't be cancelled here. Please get in touch with your host.";
        public const string NothingToCancel = "This booking is no longer open, so there is nothing to cancel.";
        public const string NotNow = "Your stay couldn't be cancelled just now, so nothing was changed. Please try again in a moment, or get in touch with your host.";

        public async Task<StayGuestBookingModel> Handle(CancelOwnStayBookingCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayByTokenAsync(request.Token, cancellationToken);
            switch (booking.Status)
            {
                case StayBookingStatuses.Held:
                    if (!await payments.ClosePendingAsync(booking, cancellationToken))
                    {
                        await payments.ReleaseAsync(booking, cancellationToken);
                    }
                    return await context.ToGuestModelAsync(booking, null, timeProvider, cancellationToken);
                case StayBookingStatuses.Requested:
                    await requests.WithdrawAsync(booking, cancellationToken);
                    return await context.ToGuestModelAsync(booking, null, timeProvider, cancellationToken);
                case StayBookingStatuses.Approved:
                    if (!await payments.ClosePendingAsync(booking, cancellationToken))
                    {
                        await requests.WithdrawAsync(booking, cancellationToken);
                        return await context.ToGuestModelAsync(booking, null, timeProvider, cancellationToken);
                    }
                    // They had paid after all: it is a confirmed stay now, and is cancelled as one
                    break;
                case StayBookingStatuses.Confirmed:
                    // A page for the rest of the payment is closed first, so nothing is paid towards a stay being called off
                    await payments.ClosePendingAsync(booking, cancellationToken);
                    break;
                default:
                    throw new ConflictException(NothingToCancel);
            }

            var today = await requests.TodayAsync(booking, cancellationToken);
            if (StayCancelTerms.Read(booking.CancelTermsJson) is not { } terms)
            {
                throw new ConflictException(AskHost);
            }
            // Money the host took themselves (a transfer, cash) can't be sent back from here, so the terms'
            // refund couldn't be kept: the host cancels it, and returns what is owed the way it was paid
            if (booking.OtherPaidCents > 0)
            {
                throw new ConflictException(AskHost);
            }
            if (today >= booking.CheckIn)
            {
                throw new ConflictException(Begun);
            }

            // The money goes back before anything is called off: if Stripe won't, nothing has changed
            var back = StayCancelTerms.RefundCents(terms, booking, today);
            long refunded = 0;
            if (back > 0)
            {
                try
                {
                    refunded = await payments.RefundAsync(booking, back, StayRefundReasons.Cancellation, cancellationToken);
                }
                catch (ConflictException)
                {
                    // Said in words for a guest: the owner's version talks about their Stripe dashboard
                    throw new ConflictException(NotNow);
                }
            }

            booking.Status = StayBookingStatuses.Cancelled;
            booking.HoldEndsAt = null;
            booking.CancelledAt = timeProvider.GetUtcNow();
            booking.CancelReason = StayBookings.CancelledByGuest;
            booking.CancelledBy = StayCancelledBy.Guest;
            await context.FreeBookingNightsAsync(booking.StayBookingId, cancellationToken);
            await context.DropChangesAsync(booking, booking.CancelledAt.Value, cancellationToken);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Changed in the same moment (the owner cancelled it too). A refund that went out is found by the
                // refund check, which brings the stay level with Stripe.
                logger.LogWarning("Stay {Reference} changed while its guest was cancelling it", booking.Reference);
                throw new ConflictException(StayBookings.Changed);
            }

            await context.WithdrawAgreementAsync(booking, timeProvider.GetUtcNow(), logger, cancellationToken);
            await payments.TellGuestCancelledAsync(booking, refunded, cancellationToken);
            return await context.ToGuestModelAsync(booking, null, timeProvider, cancellationToken);
        }
    }
}
