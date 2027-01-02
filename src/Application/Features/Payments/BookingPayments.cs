using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Interfaces;
using Elysian.Application.Features.Studio;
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
    /// The address of a session's page on the tenant's own site: where a client comes back to after paying,
    /// and where the link they are emailed to pay at leads
    /// </summary>
    public static partial class BookingLinks
    {
        /// <summary>The address a client comes back to after paying, and after going back without paying</summary>
        public const string PaidParameter = "paid";
        public const string CancelledParameter = "cancelled";

        /// <summary>The address a client is emailed to pay an approved booking's deposit at</summary>
        public const string PayParameter = "pay";

        /// <summary>
        /// Carries the key of the site's payments preview link. Not "preview": that is a site's draft.
        /// Must match the sites' own scripts.
        /// </summary>
        public const string PreviewParameter = "paypreview";

        /// <summary>The page that lists a site's sessions, where a preview link leads</summary>
        public const string ListPath = "/booking";

        /// <summary>
        /// "https://www.example.com/booking/confirmed": the site's page that shows a booking, or null when
        /// the site has none set, or the host or the path isn't a plain one
        /// </summary>
        /// <param name="pagePath"><see cref="BookingSettings.ConfirmationPagePath"/></param>
        public static string? ConfirmationPage(string? siteHost, string? pagePath) =>
            pagePath != null && pagePath.Contains('{') ? null : SessionPage(siteHost, pagePath, string.Empty);

        /// <summary>
        /// Where a client is sent to see a booking or to pay for it: the site's page for that when it has
        /// one, else the session's own page
        /// </summary>
        public static string? BookingPage(string? siteHost, BookingSettings settings, string slug) =>
            ConfirmationPage(siteHost, settings.ConfirmationPagePath) ?? SessionPage(siteHost, settings.SessionPagePath, slug);

        /// <summary>
        /// "https://www.example.com/booking/family-session", or null when the host isn't a plain host name or
        /// the path isn't a plain path
        /// </summary>
        /// <param name="pagePath"><see cref="BookingSettings.SessionPagePath"/></param>
        public static string? SessionPage(string? siteHost, string? pagePath, string slug)
        {
            var host = siteHost?.Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(host) || !Host().IsMatch(host))
            {
                return null;
            }

            var path = pagePath?.Trim();
            if (string.IsNullOrEmpty(path) || !path.StartsWith('/') || path.StartsWith("//", StringComparison.Ordinal) || path.Contains('?') || path.Contains('#'))
            {
                return null;
            }

            return $"{Elysian.Domain.Platforms.TenantHosts.Url(host)}{path.Replace("{slug}", Uri.EscapeDataString(slug), StringComparison.Ordinal)}";
        }

        [GeneratedRegex(@"^(?=.{1,253}$)[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?(?:\.[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?)+$")]
        private static partial Regex Host();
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

        /// <summary>The photographer approved it, and the deposit is theirs to pay now. The time stays held.</summary>
        public const string AwaitingDeposit = "AwaitingDeposit";

        /// <summary>The photographer turned it down. No money was taken.</summary>
        public const string Declined = "Declined";
    }

    /// <summary>
    /// A booking, for the client who made it, found by the token in their address
    /// </summary>
    /// <param name="State">One of <see cref="PublicBookingStates"/></param>
    /// <param name="PaymentUrl">Where to pay, while the deposit is still awaited and can still be paid</param>
    /// <param name="PriceCents">The session's price when it was booked; null when it had none</param>
    /// <param name="IsPriceFrom">The price was a starting point ("$400+")</param>
    /// <param name="Reference">A short name for the booking, e.g. "4F7K-2M9Q"</param>
    /// <param name="DepositPaidOnline">The deposit was paid by card on Stripe's page (not straight to the photographer)</param>
    /// <param name="IsTest">A test booking, made through the site's test link: nothing is booked and no money moves. The page says so.</param>
    public record BookingStatusModel(string State, string Slug, string Title, DateTimeOffset Start, DateTimeOffset End, int DurationMinutes,
        string Name, string Email, int? DepositCents, string? PaymentUrl, DateTimeOffset? HoldEndsAt,
        int? PriceCents = null, bool IsPriceFrom = false, string? Reference = null, bool DepositPaidOnline = false, bool IsTest = false)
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

        /// <summary>
        /// How long the page an approved client pays on stays open. Nothing is let go when it closes: the
        /// client's link makes another.
        /// </summary>
        public const int PayMinutes = 60;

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
        /// Brings a booking whose deposit is being paid up to date with Stripe. Paid: the booking is
        /// confirmed, its calendar event too, and both emails go out, once. Never paid and out of time (or
        /// <paramref name="release"/>): the checkout is closed first, so it can't be paid afterwards. A time
        /// held to book is then let go; a booking the photographer approved stays as it is, waiting, and the
        /// client's link makes a new page to pay on. Anything else is left alone.
        /// </summary>
        /// <param name="release">Close what is open now if it isn't paid: the client went back without paying, or the photographer is ending it</param>
        /// <returns>What Stripe said, or null when it wasn't asked</returns>
        /// <exception cref="PaymentGatewayException">Stripe couldn't be asked; nothing was changed</exception>
        public async Task<CheckoutState?> SettleAsync(SessionBooking booking, bool release, CancellationToken cancellationToken)
        {
            var held = booking.Status == SessionBookingStatuses.PendingPayment;
            if (!held && booking.Status != SessionBookingStatuses.AwaitingDeposit)
            {
                return null;
            }

            var now = timeProvider.GetUtcNow();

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
                if (release || now >= HoldEnd(booking))
                {
                    await ExpireAsync(booking, null, cancellationToken);
                }
                return null;
            }

            // A hold runs out with the booking. The page an approved client pays on runs out by itself.
            var over = release || now >= (held ? HoldEnd(booking) : payment.ExpiresAt);

            // Made with the other kind of key (sandbox or live), or a test with no sandbox to ask: not this deployment's to settle
            if (Door(payment) is not { } door)
            {
                return null;
            }

            var account = await connections.AccountAsync(payment.IsTest, cancellationToken);
            if (account == null)
            {
                logger.LogError("A deposit for {Slug} at {Start:O} can't be settled: the site has no payment account", booking.SessionSlug, booking.Start);
                return null;
            }

            var state = await door.GetCheckoutAsync(payment.StripeAccountId ?? account.StripeAccountId, payment.CheckoutSessionId, cancellationToken);
            if (state.Status == CheckoutStatus.Open && over)
            {
                // Closed at Stripe before anything is let go here. If it was paid in this very moment Stripe
                // says so, and the booking is confirmed instead.
                state = await door.ExpireCheckoutAsync(payment.StripeAccountId ?? account.StripeAccountId, payment.CheckoutSessionId, cancellationToken);
            }

            switch (state.Status)
            {
                case CheckoutStatus.Paid:
                    await ConfirmAsync(booking, payment, state, now, cancellationToken);
                    break;
                case CheckoutStatus.Expired when held:
                    await ExpireAsync(booking, payment, cancellationToken);
                    break;
                case CheckoutStatus.Expired:
                    // Approved and still waiting: only the page is gone
                    payment.Status = BookingPaymentStatuses.Expired;
                    booking.HoldEndsAt = null;
                    await TrySaveAsync(booking, payment, cancellationToken);
                    break;
            }

            return state;
        }

        private static DateTimeOffset HoldEnd(SessionBooking booking) => booking.HoldEndsAt ?? booking.CreatedAt.AddMinutes(HoldMinutes);

        /// <summary>
        /// The door a payment was made through, by its own record: the sandbox for a test payment, the
        /// platform's own key for any other. Null when that door isn't there now, or runs on the other kind
        /// of key: the payment is then left exactly as it is.
        /// </summary>
        private IPaymentGateway? Door(BookingPayment payment) =>
            payment.IsTest ? connections.GatewayFor(true, payment.IsLive) : gateway.IsConfigured && payment.IsLive == gateway.IsLive ? gateway : null;

        /// <summary>
        /// Closes every page this booking can still be paid on, after the photographer has ended it another
        /// way (declined it, or said the deposit was paid outside). If one turns out to have been paid in
        /// that moment, the payment wins: the booking is confirmed as paid online, both emails go out, and
        /// true comes back.
        /// </summary>
        /// <exception cref="PaymentGatewayException">Stripe couldn't be asked; a page may still be open</exception>
        public async Task<bool> ClosePendingAsync(SessionBooking booking, CancellationToken cancellationToken)
        {
            var pending = await context.BookingPayments
                .Where(p => p.SessionBookingId == booking.SessionBookingId && p.Status == BookingPaymentStatuses.Pending)
                .ToListAsync(cancellationToken);
            pending = pending.Where(p => Door(p) != null).ToList();
            if (pending.Count == 0)
            {
                return false;
            }

            // A booking's payments are all of one kind: a test booking is only ever paid in the sandbox
            var account = await connections.AccountAsync(pending[0].IsTest, cancellationToken);
            if (account == null)
            {
                return false;
            }

            foreach (var payment in pending)
            {
                var state = await Door(payment)!.ExpireCheckoutAsync(payment.StripeAccountId ?? account.StripeAccountId, payment.CheckoutSessionId, cancellationToken);
                if (state.Status == CheckoutStatus.Paid)
                {
                    booking.PaidOutsideAt = null;
                    await ConfirmAsync(booking, payment, state, timeProvider.GetUtcNow(), cancellationToken);
                    return true;
                }

                if (state.Status == CheckoutStatus.Expired)
                {
                    payment.Status = BookingPaymentStatuses.Expired;
                }
            }

            await context.SaveChangesAsync(cancellationToken);
            return false;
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

            // Whoever paid is someone the photographer now deals with. The booking is already saved; this never undoes it.
            // A test booking is the owner trying things out: it makes nobody a client.
            if (!booking.IsTest)
            {
                await context.TrySeeContactAsync(new Studio.SeenContact(booking.ClientName, booking.ClientEmail, booking.ClientPhone,
                    StudioContactSources.Booking, IsClient: true, now), logger, cancellationToken);
            }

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
        /// Makes the calendar event match where the booking stands: confirmed with the deposit in it (paid),
        /// still tentative and saying the client has the link (approved), or removed (let go, declined or cancelled).
        /// False when the calendar couldn't be changed; the booking is left marked as needing it, and the
        /// sweep tries again.
        /// </summary>
        public async Task<bool> SyncCalendarAsync(SessionBooking booking, CancellationToken cancellationToken)
        {
            try
            {
                var zone = availabilityService.Rules.TimeZone;
                var now = timeProvider.GetUtcNow();
                string status;
                var confirmed = false;

                switch (booking.Status)
                {
                    case SessionBookingStatuses.Confirmed:
                        var payment = await context.BookingPayments.AsNoTracking()
                            .Where(p => p.SessionBookingId == booking.SessionBookingId && p.Status == BookingPaymentStatuses.Paid)
                            .OrderByDescending(p => p.PaidAt)
                            .FirstOrDefaultAsync(cancellationToken);
                        status = payment == null && booking.PaidOutsideAt is DateTimeOffset marked
                            ? BookingEvents.PaidOutsideStatus(marked, zone)
                            : BookingEvents.PaidStatus(payment?.AmountCents ?? booking.DepositCents ?? 0, payment?.PaidAt ?? now, zone);
                        confirmed = true;
                        break;

                    case SessionBookingStatuses.AwaitingDeposit:
                        status = BookingEvents.ApprovedStatus(booking.DepositCents ?? 0, booking.ApprovedAt ?? now, zone);
                        break;

                    case SessionBookingStatuses.Expired:
                    case SessionBookingStatuses.Declined:
                    case SessionBookingStatuses.Cancelled:
                        await calendarService.DeleteEventAsync(booking.CalendarEventId, cancellationToken);
                        booking.CalendarSyncedAt = now;
                        await context.SaveChangesAsync(cancellationToken);
                        return true;

                    default:
                        return true;
                }

                var found = await calendarService.UpdateEventAsync(booking.CalendarEventId, new CalendarEventChange(
                    confirmed
                        ? BookingEvents.ConfirmedTitle(booking.SessionName, booking.ClientName, booking.IsTest)
                        : BookingEvents.PendingTitle(booking.SessionName, booking.ClientName, booking.IsTest),
                    BookingEvents.Description(booking.SessionName, booking.DurationMinutes, Dollars(booking.PriceCents), booking.IsPriceFrom,
                        status, booking.ClientName, booking.ClientEmail, booking.ClientPhone, booking.ReferralSource, booking.Message,
                        BookingEvents.ClientLocalTime(booking.Start, ClientZone(booking), zone), booking.SocialHandle, booking.IsTest),
                    Tentative: !confirmed), cancellationToken);
                if (!found)
                {
                    logger.LogWarning("The calendar event of a booking ({Slug} at {Start:O}, {Status}) is no longer there", booking.SessionSlug, booking.Start, booking.Status);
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

        /// <summary>
        /// The deposit a client paid online for a booking; null when none was. Only a payment whose door is
        /// still there: one made with the other kind of key isn't this deployment's to touch.
        /// </summary>
        public async Task<BookingPayment?> PaidOnlineAsync(SessionBooking booking, CancellationToken cancellationToken) =>
            (await context.BookingPayments
                .Where(p => p.SessionBookingId == booking.SessionBookingId && p.Status == BookingPaymentStatuses.Paid)
                .OrderByDescending(p => p.PaidAt)
                .ToListAsync(cancellationToken))
            .FirstOrDefault(p => Door(p) != null);

        /// <summary>
        /// Gives back what is left of a deposit, to the card it was paid with, and notes it on the payment. The
        /// note isn't saved here: it goes in with whatever the caller changes about the booking. Stripe's own
        /// event brings the same amount, so nothing is lost if that save fails.
        /// </summary>
        /// <exception cref="PaymentGatewayException">Stripe couldn't do it, or the site's account is gone; nothing was given back</exception>
        public async Task RefundAsync(BookingPayment payment, CancellationToken cancellationToken)
        {
            var account = await connections.AccountAsync(payment.IsTest, cancellationToken);
            if (account is not { DisconnectedAt: null } || payment.PaymentId == null || Door(payment) is not { } door)
            {
                throw new PaymentGatewayException("The account a deposit was paid into isn't connected any more.");
            }

            await door.RefundAsync(payment.StripeAccountId ?? account.StripeAccountId, payment.PaymentId, cancellationToken);
            payment.RefundedCents = payment.AmountCents;
            payment.RefundedAt ??= timeProvider.GetUtcNow();
        }

        /// <summary>
        /// When a booking's session is now: the photographer may have moved its event since it was booked. As
        /// booked when the calendar can't be read, or the event isn't there.
        /// </summary>
        public async Task<DateTimeOffset> StartNowAsync(SessionBooking booking, CancellationToken cancellationToken)
        {
            try
            {
                var now = timeProvider.GetUtcNow();
                var events = await calendarService.GetTaggedEventsAsync(now, now.AddDays(Booking.Queries.GetBookingsQueryHandler.UpcomingDays),
                    Booking.Commands.CreateBookingCommandHandler.SourceProperty, "true", cancellationToken);
                return events.FirstOrDefault(e => e.Id == booking.CalendarEventId)?.Start ?? booking.Start;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The calendar couldn't be read for when {Slug} is now", booking.SessionSlug);
                return booking.Start;
            }
        }

        /// <summary>
        /// A booking as its emails describe it, from its record
        /// </summary>
        public async Task<BookingEmails.Details> DetailsAsync(SessionBooking booking, CancellationToken cancellationToken)
        {
            // The session as it is now, for where it takes place. It may have been renamed or removed since.
            string? location = null;
            try
            {
                location = (await context.FindSessionAsync(booking.SessionSlug, cancellationToken))?.Session.Location;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "The session of a booking couldn't be read for its emails");
            }

            return new BookingEmails.Details(booking.SessionName, booking.DurationMinutes, Dollars(booking.PriceCents), booking.IsPriceFrom,
                location, booking.Start, booking.ClientName, booking.ClientEmail, booking.ClientPhone, booking.Message, booking.ReferralSource,
                BookingReferences.For(booking.SessionBookingId), booking.SocialHandle);
        }

        /// <summary>The client's own time zone when it is known, else the photographer's</summary>
        public TimeZoneInfo EmailZone(SessionBooking booking) => ClientZone(booking) ?? availabilityService.Rules.TimeZone;

        private async Task SendPaidEmailsAsync(SessionBooking booking, BookingPayment payment, bool onCalendar, CancellationToken cancellationToken)
        {
            var details = await DetailsAsync(booking, cancellationToken);
            var ownerZone = availabilityService.Rules.TimeZone;

            await mailer.SendAsync(booking.SessionSlug, booking.Start,
                () => BookingEmails.ToClientPaid(details, payment.AmountCents, ClientZone(booking) ?? ownerZone, mailer.Settings),
                owner => BookingEmails.ToOwnerPaid(details, payment.AmountCents, ownerZone, booking.ClientTimeZone, owner, mailer.Settings, onCalendar),
                cancellationToken, TestLine(booking));
        }

        /// <summary>What every email about a test booking says first; null for a real one</summary>
        public static string? TestLine(SessionBooking booking) => booking.IsTest ? TestMarks.BookingLine : null;

        public static BookingStatusModel Model(SessionBooking booking, CheckoutState? state)
        {
            var publicState = booking.Status switch
            {
                SessionBookingStatuses.Confirmed => PublicBookingStates.Confirmed,
                SessionBookingStatuses.PendingPayment => PublicBookingStates.AwaitingPayment,
                SessionBookingStatuses.Expired => PublicBookingStates.Released,
                SessionBookingStatuses.AwaitingDeposit => PublicBookingStates.AwaitingDeposit,
                // Cancelled only in the moment it happens: its link is forgotten with it, and the client is emailed
                SessionBookingStatuses.Declined or SessionBookingStatuses.Cancelled => PublicBookingStates.Declined,
                _ => PublicBookingStates.Requested,
            };
            var held = publicState == PublicBookingStates.AwaitingPayment;
            var payable = held || publicState == PublicBookingStates.AwaitingDeposit;

            return new BookingStatusModel(publicState, booking.SessionSlug, booking.SessionName, booking.Start, booking.End, booking.DurationMinutes,
                booking.ClientName, booking.ClientEmail, booking.DepositCents,
                payable && state?.Status == CheckoutStatus.Open ? state.Url : null,
                held ? booking.HoldEndsAt : null,
                booking.PriceCents, booking.IsPriceFrom, BookingReferences.For(booking.SessionBookingId),
                booking.Status == SessionBookingStatuses.Confirmed && booking.DepositCents != null && booking.PaidOutsideAt == null,
                booking.IsTest);
        }

        public static decimal? Dollars(int? cents) => cents is int value ? value / 100m : null;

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
    /// The client of an approved booking chose to pay: makes Stripe's page for the deposit, or returns the one
    /// already open. Public: the token is the key. The page is made when it is asked for, never ahead of time,
    /// because Stripe keeps one for a day at the most and the email may be read later than that.
    ///
    /// What comes back has <see cref="BookingStatusModel.PaymentUrl"/> set when there is somewhere to pay. If
    /// the booking is no longer waiting for a deposit (paid, declined) it says so instead, and if the deposit
    /// can't be taken online right now the address is simply missing: the client is told to get in touch.
    /// </summary>
    public record StartBookingPaymentCommand(string? Token) : IRequest<BookingStatusModel>
    {
        /// <summary>
        /// The site's own host, as the visitor reached it: where they are sent back to after paying. Set by
        /// the host from what the edge reports, never read from the request body.
        /// </summary>
        [System.Text.Json.Serialization.JsonIgnore]
        public string? SiteHost { get; init; }

        public override string ToString() => nameof(StartBookingPaymentCommand);
    }

    public class StartBookingPaymentCommandHandler(ElysianContext context, BookingPayments payments, PaymentConnections connections,
        IPaymentGateway gateway, BookingMailer mailer, TimeProvider timeProvider, ILogger<StartBookingPaymentCommandHandler> logger)
        : IRequestHandler<StartBookingPaymentCommand, BookingStatusModel>
    {
        public async Task<BookingStatusModel> Handle(StartBookingPaymentCommand request, CancellationToken cancellationToken)
        {
            var booking = await payments.FindByTokenAsync(request.Token, cancellationToken) ?? throw new NotFoundException();

            CheckoutState? state;
            try
            {
                // It may have been paid already, on a page opened earlier
                state = await payments.SettleAsync(booking, release: false, cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogWarning(ex, "Stripe couldn't be asked about a deposit before taking it");
                return BookingPayments.Model(booking, null);
            }

            if (booking.Status != SessionBookingStatuses.AwaitingDeposit || state is { Status: CheckoutStatus.Open, Url: not null })
            {
                return BookingPayments.Model(booking, state);
            }

            var returnTo = BookingLinks.BookingPage(request.SiteHost, mailer.Settings, booking.SessionSlug);
            // A test booking pays in the sandbox, on the practice account. Any other pays into the site's
            // own account, and only while its visitors are asked for payments at all: a site put back in
            // sandbox takes no new payment from anybody.
            var test = booking.IsTest;
            var door = test ? connections.Gateway(true) : gateway;
            var account = test ? connections.PracticeAccount() : connections.Live ? await connections.FindAccountAsync(cancellationToken) : null;
            if (returnTo == null || booking.DepositCents is not int amount || account is not { DisconnectedAt: null, CanTakePayments: true })
            {
                logger.LogError("The deposit for an approved booking ({Slug} at {Start:O}) can't be taken online right now", booking.SessionSlug, booking.Start);
                return BookingPayments.Model(booking, null);
            }

            var now = timeProvider.GetUtcNow();
            var expires = now.AddMinutes(BookingPayments.PayMinutes);
            var attempt = await context.BookingPayments.CountAsync(p => p.SessionBookingId == booking.SessionBookingId, cancellationToken);

            CheckoutPage checkout;
            try
            {
                checkout = await door.CreateCheckoutAsync(new NewCheckout(account.StripeAccountId, booking.SessionBookingId,
                    connections.Tenant.Identifier!, amount, $"Deposit: {booking.SessionName}",
                    $"{BookingEmails.FormatWhen(booking.Start, payments.EmailZone(booking))}. Paying this deposit confirms your session.",
                    booking.ClientEmail, $"{returnTo}?{BookingLinks.PaidParameter}={request.Token}", $"{returnTo}?{BookingLinks.PayParameter}={request.Token}",
                    expires, attempt, Test: test), cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogError(ex, "Stripe wouldn't start the deposit for an approved booking ({Slug} at {Start:O})", booking.SessionSlug, booking.Start);
                return BookingPayments.Model(booking, null);
            }

            var payment = new BookingPayment
            {
                BookingPaymentId = Guid.NewGuid(),
                SessionBookingId = booking.SessionBookingId,
                AmountCents = amount,
                Currency = Infrastructure.Services.StripePaymentGateway.Currency,
                IsLive = door.IsLive,
                IsTest = test,
                StripeAccountId = account.StripeAccountId,
                CheckoutSessionId = checkout.Id,
                Status = BookingPaymentStatuses.Pending,
                ExpiresAt = expires,
            };
            context.BookingPayments.Add(payment);
            // So the sweep asks Stripe about it if neither the client's page nor Stripe's event does. The
            // booking's status is checked on this save: if the photographer declined it or marked it paid in
            // this very moment, nothing is saved and the page is closed again.
            booking.HoldEndsAt = expires;
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                context.Entry(payment).State = EntityState.Detached;
                await context.Entry(booking).ReloadAsync(cancellationToken);

                // The button pressed twice at once: both asked Stripe for the same page, and the other one's record is the record
                if (booking.Status == SessionBookingStatuses.AwaitingDeposit
                    && await context.BookingPayments.AnyAsync(p => p.CheckoutSessionId == checkout.Id, cancellationToken))
                {
                    return BookingPayments.Model(booking, new CheckoutState(CheckoutStatus.Open, Url: checkout.Url));
                }

                logger.LogError(ex, "A deposit's record couldn't be saved for an approved booking ({Slug} at {Start:O})", booking.SessionSlug, booking.Start);
                try
                {
                    // Nothing here would know of a payment made on that page, so it must not be payable
                    await door.ExpireCheckoutAsync(account.StripeAccountId, checkout.Id, cancellationToken);
                }
                catch (Exception closing) when (closing is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    logger.LogCritical(closing, "A checkout with no record here couldn't be closed and can still be paid until it expires");
                }
                return BookingPayments.Model(booking, null);
            }

            return BookingPayments.Model(booking, new CheckoutState(CheckoutStatus.Open, Url: checkout.Url));
        }
    }

    /// <summary>
    /// Runs when Stripe says a payment on the site's account was refunded. A refund can be made by the
    /// photographer in their own Stripe dashboard; this only keeps what the Bookings page shows in step. It
    /// asks Stripe about each recent paid deposit, so it doesn't matter which refund the event was about.
    /// Nothing is cancelled: what a refund means for the session is the photographer's to decide.
    /// </summary>
    public record CheckBookingRefundsCommand : IRequest<string>;

    public class CheckBookingRefundsCommandHandler(ElysianContext context, IPaymentGateway gateway, PaymentConnections connections,
        TimeProvider timeProvider, ILogger<CheckBookingRefundsCommandHandler> logger) : IRequestHandler<CheckBookingRefundsCommand, string>
    {
        /// <summary>Deposits for sessions that took place longer ago than this are no longer looked at</summary>
        public const int WindowDays = 120;
        public const int MaxPayments = 100;

        public async Task<string> Handle(CheckBookingRefundsCommand request, CancellationToken cancellationToken)
        {
            var account = await connections.FindAccountAsync(cancellationToken);
            if (account == null)
            {
                return "No payment account";
            }

            var now = timeProvider.GetUtcNow();
            var since = now.AddDays(-WindowDays);
            var live = gateway.IsLive;
            var paid = await (from payment in context.BookingPayments
                              join booking in context.SessionBookings on payment.SessionBookingId equals booking.SessionBookingId
                              // A test deposit is on the practice account, never the site's own: nothing to ask this account about
                              where payment.Status == BookingPaymentStatuses.Paid && payment.PaymentId != null && payment.IsLive == live && !payment.IsTest
                                  && booking.Start >= since
                              orderby payment.PaidAt descending
                              select payment).Take(MaxPayments).ToListAsync(cancellationToken);

            var changed = 0;
            var failed = 0;
            foreach (var payment in paid)
            {
                try
                {
                    var refunded = await gateway.GetRefundedCentsAsync(payment.StripeAccountId ?? account.StripeAccountId, payment.PaymentId!, cancellationToken);
                    if (refunded != (payment.RefundedCents ?? 0))
                    {
                        payment.RefundedCents = refunded > 0 ? refunded : null;
                        payment.RefundedAt = refunded > 0 ? payment.RefundedAt ?? now : null;
                        changed++;
                    }
                }
                catch (PaymentGatewayException ex)
                {
                    failed++;
                    logger.LogWarning(ex, "Stripe couldn't be asked whether a deposit was refunded");
                }
            }

            await context.SaveChangesAsync(cancellationToken);

            if (failed > 0)
            {
                // Thrown so the queue runs it again; what was learned is already saved
                throw new PaymentGatewayException($"{failed} of {paid.Count} deposit(s) couldn't be checked for refunds.");
            }

            return $"{paid.Count} deposit(s) checked, {changed} changed";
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

        /// <summary>
        /// The statuses whose calendar event is changed from here. A request's never is, so it never counts
        /// as behind.
        /// </summary>
        public static readonly string[] CalendarFollows =
        [
            SessionBookingStatuses.Confirmed, SessionBookingStatuses.Expired, SessionBookingStatuses.Declined, SessionBookingStatuses.AwaitingDeposit,
            SessionBookingStatuses.Cancelled,
        ];

        public async Task<string> Handle(SettleBookingPaymentsCommand request, CancellationToken cancellationToken)
        {
            // A time held to book, and an approved booking with a page open to pay on
            var holds = await context.SessionBookings
                .Where(b => b.Status == SessionBookingStatuses.PendingPayment
                    || (b.Status == SessionBookingStatuses.AwaitingDeposit && b.HoldEndsAt != null))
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
                .Where(b => CalendarFollows.Contains(b.Status) && b.CalendarSyncedAt == null && b.ModifiedAt >= since)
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

            var account = await connections.FindOwnAccountAsync(cancellationToken);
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
                var takesDeposits = BookingDepositModes.Normalize(mailer.Settings.DepositMode) != BookingDepositModes.Off;
                var told = takesDeposits && await mailer.TellOwnerAsync(to => BookingEmails.PaymentsNeedAttention(to, mailer.Settings), cancellationToken);
                return told ? "Paused by Stripe; the owner was told" : "Paused by Stripe";
            }

            return account.CanTakePayments ? "Ready" : "Not ready";
        }
    }
}
