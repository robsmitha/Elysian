using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Payments
{
    /// <summary>
    /// The token in the address a client is sent back to after paying. Whoever holds it can see that one
    /// booking and let go of its hold, and nothing else. Only its hash is stored.
    /// </summary>
    public static partial class BookingLinkTokens
    {
        public static string New() =>
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public static string Hash(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

        public static bool IsWellFormed(string? token) => token != null && Shape().IsMatch(token);

        [GeneratedRegex("^[A-Za-z0-9_-]{43}$")]
        private static partial Regex Shape();
    }

    /// <summary>
    /// Where a booking stands, as its client is told
    /// </summary>
    public static class PublicBookingStates
    {
        /// <summary>The deposit is paid and the session is theirs</summary>
        public const string Confirmed = "Confirmed";

        /// <summary>The time is held and the deposit isn't paid yet</summary>
        public const string AwaitingPayment = "AwaitingPayment";

        /// <summary>The deposit was never paid and the time was let go. No money was taken.</summary>
        public const string Released = "Released";

        /// <summary>A request: the photographer will be in touch about the deposit</summary>
        public const string Requested = "Requested";
    }

    /// <summary>
    /// A booking, for the client who made it, found by the token in their address
    /// </summary>
    /// <param name="State">One of <see cref="PublicBookingStates"/></param>
    /// <param name="PaymentUrl">Where to pay, while the deposit is still awaited and can still be paid</param>
    public record BookingStatusModel(string State, string Slug, string Title, DateTimeOffset Start, DateTimeOffset End, int DurationMinutes,
        string Name, string Email, int? DepositCents, string? PaymentUrl, DateTimeOffset? HoldEndsAt)
    {
        // Keeps client details out of logging
        public override string ToString() => $"{nameof(BookingStatusModel)} {{ State = {State}, Slug = {Slug} }}";
    }

    /// <summary>
    /// Settles a booking's deposit: asks Stripe whether it was paid, and makes the booking, its calendar event
    /// and its emails follow. Stripe's answer is the only one believed, so it doesn't matter who asks first
    /// (Stripe's own event, the client's page, or the sweep) or how many times.
    /// </summary>
    public class BookingPayments(ElysianContext context, IPaymentGateway gateway, PaymentConnections connections,
        IGoogleCalendarService calendarService, BookingMailer mailer, BookingAvailabilityService availabilityService,
        TimeProvider timeProvider, ILogger<BookingPayments> logger)
    {
        /// <summary>
        /// How long a time is held for an unpaid deposit. Stripe won't make a checkout that lasts less than
        /// half an hour; the extra minute is for the two clocks not agreeing.
        /// </summary>
        public const int HoldMinutes = 31;

        public async Task<SessionBooking?> FindByTokenAsync(string? token, CancellationToken cancellationToken)
        {
            if (!BookingLinkTokens.IsWellFormed(token))
            {
                return null;
            }

            var hash = BookingLinkTokens.Hash(token!);
            return await context.SessionBookings.FirstOrDefaultAsync(b => b.LinkTokenHash == hash, cancellationToken);
        }

        /// <summary>
        /// Brings a held booking up to date with Stripe. Paid: the booking is confirmed, its calendar event
        /// too, and both emails go out, once. Never paid and out of time (or <paramref name="release"/>): the
        /// checkout is closed first, so it can't be paid afterwards, and the time is let go. Anything else is
        /// left alone.
        /// </summary>
        /// <param name="release">Let the hold go now if it isn't paid: the client went back without paying</param>
        /// <returns>What Stripe said, or null when it wasn't asked</returns>
        /// <exception cref="PaymentGatewayException">Stripe couldn't be asked; nothing was changed</exception>
        public async Task<CheckoutState?> SettleAsync(SessionBooking booking, bool release, CancellationToken cancellationToken)
        {
            if (booking.Status != SessionBookingStatuses.PendingPayment)
            {
                return null;
            }

            var now = timeProvider.GetUtcNow();
            var over = release || now >= (booking.HoldEndsAt ?? booking.CreatedAt.AddMinutes(HoldMinutes));

            var payment = await context.BookingPayments
                .Where(p => p.SessionBookingId == booking.SessionBookingId && p.Status == BookingPaymentStatuses.Pending)
                .OrderByDescending(p => p.CreatedAt)
                .FirstOrDefaultAsync(cancellationToken);

            if (payment == null)
            {
                // Either something else settled it a moment ago, and what this request holds is out of date...
                await context.Entry(booking).ReloadAsync(cancellationToken);
                if (booking.Status != SessionBookingStatuses.PendingPayment)
                {
                    return null;
                }

                // ...or it is held and its checkout was never made (the request that was making it died): nothing can be paid
                if (over)
                {
                    await ExpireAsync(booking, null, cancellationToken);
                }
                return null;
            }

            // Made with the other kind of key (sandbox or live): not this deployment's to settle
            if (payment.IsLive != gateway.IsLive)
            {
                return null;
            }

            var account = await connections.FindAccountAsync(cancellationToken);
            if (account == null)
            {
                logger.LogError("A deposit for {Slug} at {Start:O} can't be settled: the site has no payment account", booking.SessionSlug, booking.Start);
                return null;
            }

            var state = await gateway.GetCheckoutAsync(account.StripeAccountId, payment.CheckoutSessionId, cancellationToken);
            if (state.Status == CheckoutStatus.Open && over)
            {
                // Closed at Stripe before anything is let go here. If it was paid in this very moment Stripe
                // says so, and the booking is confirmed instead.
                state = await gateway.ExpireCheckoutAsync(account.StripeAccountId, payment.CheckoutSessionId, cancellationToken);
            }

            switch (state.Status)
            {
                case CheckoutStatus.Paid:
                    await ConfirmAsync(booking, payment, state, now, cancellationToken);
                    break;
                case CheckoutStatus.Expired:
                    await ExpireAsync(booking, payment, cancellationToken);
                    break;
            }

            return state;
        }

        private async Task ConfirmAsync(SessionBooking booking, BookingPayment payment, CheckoutState state, DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            booking.Status = SessionBookingStatuses.Confirmed;
            booking.CalendarSyncedAt = null;
            payment.Status = BookingPaymentStatuses.Paid;
            payment.PaidAt = now;
            payment.PaymentId = state.PaymentId;

            if (!await TrySaveAsync(booking, payment, cancellationToken))
            {
                return;
            }

            logger.LogInformation("Deposit paid: {Slug} at {Start:O} is confirmed", booking.SessionSlug, booking.Start);

            // The record is what makes it confirmed. The calendar and the emails follow, and neither failing undoes it.
            var onCalendar = await SyncCalendarAsync(booking, cancellationToken);
            await SendPaidEmailsAsync(booking, payment, onCalendar, cancellationToken);
        }

        private async Task ExpireAsync(SessionBooking booking, BookingPayment? payment, CancellationToken cancellationToken)
        {
            booking.Status = SessionBookingStatuses.Expired;
            booking.CalendarSyncedAt = null;
            if (payment != null)
            {
                payment.Status = BookingPaymentStatuses.Expired;
            }

            if (!await TrySaveAsync(booking, payment, cancellationToken))
            {
                return;
            }

            logger.LogInformation("Unpaid hold let go: {Slug} at {Start:O}", booking.SessionSlug, booking.Start);
            await SyncCalendarAsync(booking, cancellationToken);
        }

        /// <summary>
        /// Saves a change of status. False when something else changed the booking first (the status is
        /// checked by the database on every update): the booking is then read again, and whoever got there
        /// first is the one that sends the emails.
        /// </summary>
        private async Task<bool> TrySaveAsync(SessionBooking booking, BookingPayment? payment, CancellationToken cancellationToken)
        {
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                await context.Entry(booking).ReloadAsync(cancellationToken);
                if (payment != null)
                {
                    await context.Entry(payment).ReloadAsync(cancellationToken);
                }
                return false;
            }
        }

        /// <summary>
        /// Makes the calendar event match a booking that was paid for (confirmed, with the deposit in it) or
        /// let go (removed). False when the calendar couldn't be changed; the booking is left marked as
        /// needing it, and the sweep tries again.
        /// </summary>
        public async Task<bool> SyncCalendarAsync(SessionBooking booking, CancellationToken cancellationToken)
        {
            try
            {
                if (booking.Status == SessionBookingStatuses.Confirmed)
                {
                    var payment = await context.BookingPayments.AsNoTracking()
                        .Where(p => p.SessionBookingId == booking.SessionBookingId && p.Status == BookingPaymentStatuses.Paid)
                        .OrderByDescending(p => p.PaidAt)
                        .FirstOrDefaultAsync(cancellationToken);
                    var zone = availabilityService.Rules.TimeZone;
                    var status = BookingEvents.PaidStatus(payment?.AmountCents ?? booking.DepositCents ?? 0,
                        payment?.PaidAt ?? timeProvider.GetUtcNow(), zone);

                    var found = await calendarService.UpdateEventAsync(booking.CalendarEventId, new CalendarEventChange(
                        BookingEvents.ConfirmedTitle(booking.SessionName, booking.ClientName),
                        BookingEvents.Description(booking.SessionName, booking.DurationMinutes, Dollars(booking.PriceCents), booking.IsPriceFrom,
                            status, booking.ClientName, booking.ClientEmail, booking.ClientPhone, booking.ReferralSource, booking.Message,
                            BookingEvents.ClientLocalTime(booking.Start, ClientZone(booking), zone)),
                        Tentative: false), cancellationToken);
                    if (!found)
                    {
                        logger.LogWarning("The calendar event of a paid booking ({Slug} at {Start:O}) is no longer there", booking.SessionSlug, booking.Start);
                    }
                }
                else if (booking.Status == SessionBookingStatuses.Expired)
                {
                    await calendarService.DeleteEventAsync(booking.CalendarEventId, cancellationToken);
                }
                else
                {
                    return true;
                }

                booking.CalendarSyncedAt = timeProvider.GetUtcNow();
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "The calendar couldn't be updated for {Slug} at {Start:O} ({Status}); it will be tried again",
                    booking.SessionSlug, booking.Start, booking.Status);
                return false;
            }
        }

        private async Task SendPaidEmailsAsync(SessionBooking booking, BookingPayment payment, bool onCalendar, CancellationToken cancellationToken)
        {
            // The session as it is now, for where it takes place. It may have been renamed or removed since.
            string? location = null;
            try
            {
                location = (await context.FindSessionAsync(booking.SessionSlug, cancellationToken))?.Session.Location;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The session of a paid booking couldn't be read for its emails");
            }

            var details = new BookingEmails.Details(booking.SessionName, booking.DurationMinutes, Dollars(booking.PriceCents), booking.IsPriceFrom,
                location, booking.Start, booking.ClientName, booking.ClientEmail, booking.ClientPhone, booking.Message, booking.ReferralSource);
            var ownerZone = availabilityService.Rules.TimeZone;

            await mailer.SendAsync(booking.SessionSlug, booking.Start,
                () => BookingEmails.ToClientPaid(details, payment.AmountCents, ClientZone(booking) ?? ownerZone, mailer.Settings),
                owner => BookingEmails.ToOwnerPaid(details, payment.AmountCents, ownerZone, booking.ClientTimeZone, owner, mailer.Settings, onCalendar),
                cancellationToken);
        }

        public static BookingStatusModel Model(SessionBooking booking, CheckoutState? state)
        {
            var publicState = booking.Status switch
            {
                SessionBookingStatuses.Confirmed => PublicBookingStates.Confirmed,
                SessionBookingStatuses.PendingPayment => PublicBookingStates.AwaitingPayment,
                SessionBookingStatuses.Expired => PublicBookingStates.Released,
                _ => PublicBookingStates.Requested,
            };
            var awaiting = publicState == PublicBookingStates.AwaitingPayment;

            return new BookingStatusModel(publicState, booking.SessionSlug, booking.SessionName, booking.Start, booking.End, booking.DurationMinutes,
                booking.ClientName, booking.ClientEmail, booking.DepositCents,
                awaiting && state?.Status == CheckoutStatus.Open ? state.Url : null,
                awaiting ? booking.HoldEndsAt : null);
        }

        private static decimal? Dollars(int? cents) => cents is int value ? value / 100m : null;

        private static TimeZoneInfo? ClientZone(SessionBooking booking) =>
            !string.IsNullOrWhiteSpace(booking.ClientTimeZone) && TimeZoneInfo.TryFindSystemTimeZoneById(booking.ClientTimeZone, out var zone) ? zone : null;
    }

    /// <summary>
    /// Where a booking stands, for the page the client lands on after Stripe. Public: the token is the key.
    /// It asks Stripe first, so a client who has just paid sees it confirmed without waiting for Stripe's
    /// own event to arrive. 404 for a token that matches nothing.
    /// </summary>
    public record GetBookingStatusQuery(string? Token) : IRequest<BookingStatusModel>
    {
        public override string ToString() => nameof(GetBookingStatusQuery);
    }

    public class GetBookingStatusQueryHandler(BookingPayments payments, ILogger<GetBookingStatusQueryHandler> logger)
        : IRequestHandler<GetBookingStatusQuery, BookingStatusModel>
    {
        public async Task<BookingStatusModel> Handle(GetBookingStatusQuery request, CancellationToken cancellationToken)
        {
            var booking = await payments.FindByTokenAsync(request.Token, cancellationToken) ?? throw new NotFoundException();

            CheckoutState? state = null;
            try
            {
                state = await payments.SettleAsync(booking, release: false, cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                // What is known is still shown; the page asks again, and the sweep settles it regardless
                logger.LogWarning(ex, "Stripe couldn't be asked about a deposit");
            }

            return BookingPayments.Model(booking, state);
        }
    }

    /// <summary>
    /// The client went back from Stripe without paying: let the time go now and don't keep it for the full
    /// half hour. Public: the token is the key. If the deposit was in fact paid, the booking is confirmed
    /// instead and that is what comes back.
    /// </summary>
    public record ReleaseBookingHoldCommand(string? Token) : IRequest<BookingStatusModel>
    {
        public override string ToString() => nameof(ReleaseBookingHoldCommand);
    }

    public class ReleaseBookingHoldCommandHandler(BookingPayments payments, ILogger<ReleaseBookingHoldCommandHandler> logger)
        : IRequestHandler<ReleaseBookingHoldCommand, BookingStatusModel>
    {
        public async Task<BookingStatusModel> Handle(ReleaseBookingHoldCommand request, CancellationToken cancellationToken)
        {
            var booking = await payments.FindByTokenAsync(request.Token, cancellationToken) ?? throw new NotFoundException();

            CheckoutState? state = null;
            try
            {
                state = await payments.SettleAsync(booking, release: true, cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                // Still held: it runs out by itself
                logger.LogWarning(ex, "A hold couldn't be let go just now because Stripe couldn't be asked");
            }

            return BookingPayments.Model(booking, state);
        }
    }

    /// <summary>
    /// The site's part of the sweep, and what runs when Stripe says something happened on the site's account:
    /// every held booking is brought up to date with Stripe, and any calendar event that couldn't be changed
    /// earlier is tried again. Safe to run at any time, any number of times.
    /// </summary>
    public record SettleBookingPaymentsCommand : IRequest<string>;

    public class SettleBookingPaymentsCommandHandler(ElysianContext context, BookingPayments payments, TimeProvider timeProvider,
        ILogger<SettleBookingPaymentsCommandHandler> logger) : IRequestHandler<SettleBookingPaymentsCommand, string>
    {
        public const int MaxHolds = 100;

        /// <summary>How long a calendar event that couldn't be changed is tried again for</summary>
        public const int CalendarRetryDays = 2;

        public async Task<string> Handle(SettleBookingPaymentsCommand request, CancellationToken cancellationToken)
        {
            var holds = await context.SessionBookings
                .Where(b => b.Status == SessionBookingStatuses.PendingPayment)
                .OrderBy(b => b.CreatedAt)
                .Take(MaxHolds)
                .ToListAsync(cancellationToken);

            var failed = 0;
            foreach (var hold in holds)
            {
                try
                {
                    await payments.SettleAsync(hold, release: false, cancellationToken);
                }
                catch (PaymentGatewayException ex)
                {
                    failed++;
                    logger.LogWarning(ex, "Stripe couldn't be asked about the deposit for {Slug} at {Start:O}", hold.SessionSlug, hold.Start);
                }
            }

            var since = timeProvider.GetUtcNow().AddDays(-CalendarRetryDays);
            var settled = holds.Select(h => h.SessionBookingId).ToHashSet();
            var behind = (await context.SessionBookings
                .Where(b => (b.Status == SessionBookingStatuses.Confirmed || b.Status == SessionBookingStatuses.Expired)
                    && b.CalendarSyncedAt == null && b.HoldEndsAt != null && b.ModifiedAt >= since)
                .Take(MaxHolds)
                .ToListAsync(cancellationToken))
                // One settled a moment ago has just had its try
                .Where(b => !settled.Contains(b.SessionBookingId))
                .ToList();

            foreach (var booking in behind)
            {
                await payments.SyncCalendarAsync(booking, cancellationToken);
            }

            return $"{holds.Count} held, {failed} couldn't be checked, {behind.Count} calendar event(s) retried";
        }
    }

    /// <summary>
    /// The daily look at the site's payment account. Stripe can pause an account at any time; when it does,
    /// bookings fall back to requests, and the owner is told the same day.
    /// </summary>
    public record CheckPaymentAccountCommand : IRequest<string>;

    public class CheckPaymentAccountCommandHandler(PaymentConnections connections, BookingMailer mailer,
        ILogger<CheckPaymentAccountCommandHandler> logger) : IRequestHandler<CheckPaymentAccountCommand, string>
    {
        public async Task<string> Handle(CheckPaymentAccountCommand request, CancellationToken cancellationToken)
        {
            if (!connections.Available)
            {
                return "Payments aren't offered to this site";
            }

            var account = await connections.FindAccountAsync(cancellationToken);
            if (account is not { DisconnectedAt: null })
            {
                return "Not connected";
            }

            var could = account.CanTakePayments;
            // Stripe unreachable: thrown, so the queue tries again
            await connections.RefreshAsync(account, cancellationToken);

            if (could && !account.CanTakePayments)
            {
                logger.LogWarning("Stripe has stopped taking payments for {Tenant}", connections.Tenant.Identifier);
                var takesDeposits = string.Equals(mailer.Settings.DepositMode, BookingDepositModes.Required, StringComparison.OrdinalIgnoreCase);
                var told = takesDeposits && await mailer.TellOwnerAsync(to => BookingEmails.PaymentsNeedAttention(to, mailer.Settings), cancellationToken);
                return told ? "Paused by Stripe; the owner was told" : "Paused by Stripe";
            }

            return account.CanTakePayments ? "Ready" : "Not ready";
        }
    }
}
