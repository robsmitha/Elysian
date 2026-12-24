using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Sites;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Stays
{
    /// <summary>The pages of a stays site a guest's booking sends them to</summary>
    public static class StayLinks
    {
        /// <summary>Where a guest sees their booking, comes back to after paying, and is led by the link in their email</summary>
        public const string BookingPath = "/booking";

        public const string PaidParameter = "paid";
        public const string CancelledParameter = "cancelled";

        /// <summary>The token goes after the #, which a browser sends to no server: it is in no log</summary>
        public static string Booking(string site, string token) => $"{site}{BookingPath}#s={token}";
    }

    /// <summary>
    /// Paying for a stay by card on the site. The money goes straight into the owner's own Stripe account;
    /// the platform never holds it and takes no cut.
    ///
    /// Stripe is the only word on whether money was taken. Nothing here believes a return address or an
    /// event: each asks Stripe where the page stands, so being told twice, late or never changes nothing.
    /// And a held stay's dates are never let go while its page could still be paid: the page is closed at
    /// Stripe first, and a page that turns out to have been paid in that moment confirms the stay instead.
    /// </summary>
    public class StayPayments(ElysianContext context, IPaymentGateway gateway, PaymentConnections connections, BookingMailer mailer,
        TimeProvider timeProvider, ILogger<StayPayments> logger)
    {
        /// <summary>
        /// How long a guest's dates are held while they pay. Stripe won't make a checkout that lasts less than
        /// half an hour; the extra minute is for the two clocks not agreeing.
        /// </summary>
        public const int HoldMinutes = 31;

        /// <summary>The least Stripe takes by card, in cents</summary>
        public const long MinCents = 50;

        /// <summary>The most one card payment can be, in cents: Stripe's own limit for US dollars</summary>
        public const long MaxCents = 99_999_999;

        /// <summary>Payments made longer ago than this are no longer asked about when Stripe says something was refunded</summary>
        public const int RefundWindowDays = 180;

        public const string Busy = "The page this guest may be paying on couldn't be closed just now. Try again in a moment.";
        public const string RefundFailed = "The refund couldn't be made just now, so nothing was changed. Try again in a moment, or refund it in your Stripe dashboard and cancel here without a refund.";
        public const string PaidJustNow = "This guest paid a moment ago, so the stay is confirmed. Look at it again before you cancel it.";

        /// <summary>Whether an amount is one a card payment can be made for</summary>
        public static bool Payable(long cents) => cents is >= MinCents and <= MaxCents;

        /// <summary>The site's account, when its guests can pay online right now; null when they can't</summary>
        public async Task<PaymentAccount?> AccountAsync(CancellationToken cancellationToken)
        {
            if (!connections.Live)
            {
                return null;
            }

            var account = await connections.FindAccountAsync(cancellationToken);
            return account is { DisconnectedAt: null, CanTakePayments: true } ? account : null;
        }

        /// <summary>Whether a guest can book and pay on the site right now. Anything that goes wrong finding out is "no", never an error.</summary>
        public async Task<bool> CanBookAsync(CancellationToken cancellationToken)
        {
            try
            {
                return await AccountAsync(cancellationToken) != null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Whether stays can be paid for online couldn't be read");
                return false;
            }
        }

        /// <summary>
        /// Makes the page a held stay is paid on, good until the hold ends, and records it. Null when Stripe
        /// wouldn't make one or it couldn't be recorded: the caller lets the dates go.
        /// </summary>
        public async Task<string?> StartAsync(StayBooking booking, PaymentAccount account, string site, CancellationToken cancellationToken)
        {
            var expires = booking.HoldEndsAt ?? timeProvider.GetUtcNow().AddMinutes(HoldMinutes);
            var attempt = await context.StayPayments.CountAsync(p => p.StayBookingId == booking.StayBookingId, cancellationToken);
            var nights = booking.CheckOut.DayNumber - booking.CheckIn.DayNumber;

            CheckoutPage page;
            try
            {
                // The guest's token is in neither address: their browser keeps it for the tab while they are away
                page = await gateway.CreateCheckoutAsync(new NewCheckout(account.StripeAccountId, booking.StayBookingId, connections.Tenant.Identifier!,
                    (int)booking.TotalCents, $"{booking.PropertyName}: {StayEmails.Range(booking.CheckIn, booking.CheckOut)}",
                    $"{StayEmails.Count(nights, "night", "nights")}, {StayEmails.Count(booking.Guests, "guest", "guests")}. Booking {booking.Reference} with {connections.Tenant.Name}.",
                    booking.GuestEmail, $"{site}{StayLinks.BookingPath}?{StayLinks.PaidParameter}=1", $"{site}{StayLinks.BookingPath}?{StayLinks.CancelledParameter}=1",
                    expires, attempt, NewCheckout.StayPurpose), cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogError(ex, "Stripe wouldn't start a payment for stay {Reference}", booking.Reference);
                return null;
            }

            var payment = new StayPayment
            {
                StayPaymentId = Guid.NewGuid(),
                StayBookingId = booking.StayBookingId,
                Kind = StayPaymentKinds.Full,
                AmountCents = booking.TotalCents,
                IsLive = gateway.IsLive,
                StripeAccountId = account.StripeAccountId,
                CheckoutSessionId = page.Id,
                Status = StayPaymentStatuses.Open,
                Attempt = attempt,
                ExpiresAt = expires,
            };
            context.StayPayments.Add(payment);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                context.Entry(payment).State = EntityState.Detached;

                // The same request twice at once: both asked Stripe for the same page, and the other one's record is the record
                if (await context.StayPayments.AnyAsync(p => p.CheckoutSessionId == page.Id, cancellationToken))
                {
                    return page.Url;
                }

                logger.LogError(ex, "A page to pay for stay {Reference} on couldn't be recorded", booking.Reference);
                try
                {
                    // Nothing here would know of a payment made on that page, so it must not be payable
                    await gateway.ExpireCheckoutAsync(account.StripeAccountId, page.Id, cancellationToken);
                }
                catch (Exception closing) when (closing is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    logger.LogCritical(closing, "A checkout with no record here couldn't be closed and can still be paid until it expires");
                }
                return null;
            }

            return page.Url;
        }

        /// <summary>
        /// Asks Stripe about each of a stay's open pages and writes down what it says: a paid one confirms the
        /// stay, a closed one is closed, and a held stay whose every page is closed gives its dates back.
        /// Returns where the guest pays, while the stay is still held and its page still open.
        /// Throws <see cref="PaymentGatewayException"/> when Stripe can't be asked; nothing is changed then.
        /// </summary>
        public async Task<string?> SettleAsync(StayBooking booking, CancellationToken cancellationToken)
        {
            var open = await OpenAsync(booking.StayBookingId, cancellationToken);
            if (open.Count == 0)
            {
                // Nothing to ask about. A held stay with no page yet is one being made this moment: left alone
                // until its hold runs out, when the sweep lets it go.
                return null;
            }

            string? url = null;
            var stillOpen = false;
            var paid = new List<StayPayment>();
            foreach (var payment in open)
            {
                var state = await gateway.GetCheckoutAsync(payment.StripeAccountId, payment.CheckoutSessionId, cancellationToken);
                if (state.Status == CheckoutStatus.Paid)
                {
                    Confirm(booking, payment, state);
                    paid.Add(payment);
                }
                else if (state.Status == CheckoutStatus.Expired)
                {
                    payment.Status = StayPaymentStatuses.Expired;
                }
                else
                {
                    stillOpen = true;
                    url = state.Url ?? url;
                }
            }

            // Every page is closed and none was paid: nothing can be paid any more, so the dates are free
            if (booking.Status == StayBookingStatuses.Held && paid.Count == 0 && !stillOpen)
            {
                await LetGoAsync(booking, cancellationToken);
            }

            if (!await SaveAsync(cancellationToken))
            {
                // Something else settled it in the same moment, and told everyone who needed telling
                return null;
            }

            foreach (var payment in paid)
            {
                await AfterPaidAsync(booking, payment, cancellationToken);
            }
            return booking.Status == StayBookingStatuses.Held ? url : null;
        }

        /// <summary>
        /// Closes a stay's open pages so none can be paid any more. One that was paid in the meantime is
        /// written down as paid, the stay is confirmed, and true is returned.
        /// Throws <see cref="ConflictException"/> when Stripe can't be asked: a page that may still be
        /// payable must not be left behind what is about to be done.
        /// </summary>
        public async Task<bool> ClosePendingAsync(StayBooking booking, CancellationToken cancellationToken)
        {
            var open = await OpenAsync(booking.StayBookingId, cancellationToken);
            if (open.Count == 0)
            {
                return false;
            }

            var paid = new List<StayPayment>();
            try
            {
                foreach (var payment in open)
                {
                    var state = await gateway.ExpireCheckoutAsync(payment.StripeAccountId, payment.CheckoutSessionId, cancellationToken);
                    if (state.Status == CheckoutStatus.Paid)
                    {
                        Confirm(booking, payment, state);
                        paid.Add(payment);
                    }
                    else
                    {
                        payment.Status = StayPaymentStatuses.Expired;
                    }
                }
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogWarning(ex, "A stay's page to pay on couldn't be closed");
                // What was learned before Stripe stopped answering is kept
                await SaveAsync(cancellationToken);
                throw new ConflictException(Busy);
            }

            if (!await SaveAsync(cancellationToken))
            {
                return booking.Status == StayBookingStatuses.Confirmed;
            }

            foreach (var payment in paid)
            {
                await AfterPaidAsync(booking, payment, cancellationToken);
            }
            return paid.Count > 0;
        }

        /// <summary>
        /// Gives a held stay's dates back: it was never paid for. Only ever called once its pages are closed
        /// (<see cref="ClosePendingAsync"/>), or when it never had one.
        /// </summary>
        public async Task ReleaseAsync(StayBooking booking, CancellationToken cancellationToken)
        {
            if (booking.Status != StayBookingStatuses.Held)
            {
                return;
            }

            await LetGoAsync(booking, cancellationToken);
            await SaveAsync(cancellationToken);
        }

        /// <summary>
        /// Gives back everything that is left of what a stay was paid by card, and marks it on the stay and
        /// its payments. Nothing is saved: the caller saves it with whatever the refund was for. Returns the
        /// cents given back. Throws <see cref="ConflictException"/> when Stripe wouldn't.
        /// </summary>
        public async Task<long> RefundAsync(StayBooking booking, CancellationToken cancellationToken)
        {
            var live = gateway.IsLive;
            var payments = await context.StayPayments
                .Where(p => p.StayBookingId == booking.StayBookingId && p.Status == StayPaymentStatuses.Paid && p.StripePaymentId != null && p.IsLive == live)
                .ToListAsync(cancellationToken);

            var now = timeProvider.GetUtcNow();
            long refunded = 0;
            foreach (var payment in payments)
            {
                var left = payment.AmountCents - (payment.RefundedCents ?? 0);
                if (left <= 0)
                {
                    continue;
                }

                try
                {
                    // Safe to ask twice: a payment with nothing left to give back is left as it is
                    await gateway.RefundAsync(payment.StripeAccountId, payment.StripePaymentId!, cancellationToken);
                }
                catch (PaymentGatewayException ex)
                {
                    logger.LogError(ex, "Stripe wouldn't refund the payment for stay {Reference}", booking.Reference);
                    throw new ConflictException(RefundFailed);
                }

                payment.RefundedCents = payment.AmountCents;
                payment.RefundedAt ??= now;
                refunded += left;
            }

            if (refunded > 0)
            {
                booking.RefundedCents = (booking.RefundedCents ?? 0) + refunded;
                booking.RefundedAt ??= now;
            }
            return refunded;
        }

        /// <summary>
        /// Asks Stripe how much of each recent card payment was given back and writes it down: an owner can
        /// refund in their Stripe dashboard, and nothing here is told. Never throws for Stripe: what couldn't
        /// be asked is counted and asked again next time.
        /// </summary>
        public async Task<(int Checked, int Changed, int Failed)> CheckRefundsAsync(CancellationToken cancellationToken)
        {
            if (!gateway.IsConfigured)
            {
                return (0, 0, 0);
            }

            var now = timeProvider.GetUtcNow();
            var since = now.AddDays(-RefundWindowDays);
            var live = gateway.IsLive;
            var paid = await context.StayPayments
                .Where(p => p.Status == StayPaymentStatuses.Paid && p.StripePaymentId != null && p.IsLive == live && p.PaidAt >= since)
                .OrderByDescending(p => p.PaidAt).Take(100).ToListAsync(cancellationToken);

            var (failed, changed) = (0, new HashSet<Guid>());
            foreach (var payment in paid)
            {
                try
                {
                    var refunded = await gateway.GetRefundedCentsAsync(payment.StripeAccountId, payment.StripePaymentId!, cancellationToken);
                    if (refunded != (payment.RefundedCents ?? 0))
                    {
                        payment.RefundedCents = refunded > 0 ? refunded : null;
                        payment.RefundedAt = refunded > 0 ? payment.RefundedAt ?? now : null;
                        changed.Add(payment.StayBookingId);
                    }
                }
                catch (PaymentGatewayException ex)
                {
                    failed++;
                    logger.LogWarning(ex, "Stripe couldn't be asked whether a stay's payment was refunded");
                }
            }

            foreach (var bookingId in changed)
            {
                var booking = await context.StayBookings.FirstOrDefaultAsync(b => b.StayBookingId == bookingId, cancellationToken);
                if (booking == null)
                {
                    continue;
                }
                var total = paid.Where(p => p.StayBookingId == bookingId).Sum(p => p.RefundedCents ?? 0)
                    + await context.StayPayments.Where(p => p.StayBookingId == bookingId && p.Status == StayPaymentStatuses.Paid && (p.PaidAt < since || p.IsLive != live))
                        .SumAsync(p => p.RefundedCents ?? 0, cancellationToken);
                booking.RefundedCents = total > 0 ? total : null;
                booking.RefundedAt = total > 0 ? booking.RefundedAt ?? now : null;
            }
            if (changed.Count > 0)
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            return (paid.Count, changed.Count, failed);
        }

        private Task<List<StayPayment>> OpenAsync(Guid bookingId, CancellationToken cancellationToken)
        {
            var live = gateway.IsLive;
            return context.StayPayments
                .Where(p => p.StayBookingId == bookingId && p.Status == StayPaymentStatuses.Open && p.IsLive == live)
                .OrderBy(p => p.Attempt)
                .ToListAsync(cancellationToken);
        }

        private void Confirm(StayBooking booking, StayPayment payment, CheckoutState state)
        {
            var now = timeProvider.GetUtcNow();
            payment.Status = StayPaymentStatuses.Paid;
            payment.PaidAt = now;
            payment.StripePaymentId = state.PaymentId;

            booking.PaidCents += payment.AmountCents;
            booking.PaidAt ??= now;
            booking.PaidMethod = StayPaidMethods.Card;
            if (booking.Status == StayBookingStatuses.Held)
            {
                booking.Status = StayBookingStatuses.Confirmed;
                booking.ConfirmedAt = now;
                booking.HoldEndsAt = null;
            }
        }

        private async Task LetGoAsync(StayBooking booking, CancellationToken cancellationToken)
        {
            booking.Status = StayBookingStatuses.Expired;
            booking.HoldEndsAt = null;
            await context.FreeBookingNightsAsync(booking.StayBookingId, cancellationToken);
        }

        /// <summary>
        /// Saves, and says whether this request's changes were the ones kept. A stay's status is checked as it
        /// is saved, so when two things settle it at once only one of them makes the change and sends the
        /// emails; the other is brought level with what was saved and does nothing more.
        /// </summary>
        private async Task<bool> SaveAsync(CancellationToken cancellationToken)
        {
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                foreach (var entry in context.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).ToList())
                {
                    if (entry.State == EntityState.Added)
                    {
                        entry.State = EntityState.Detached;
                    }
                    else
                    {
                        await entry.ReloadAsync(cancellationToken);
                    }
                }
                return false;
            }
        }

        /// <summary>Tells the guest and the owner. The record is already saved, so nothing here can undo it or throws.</summary>
        private async Task AfterPaidAsync(StayBooking booking, StayPayment payment, CancellationToken cancellationToken)
        {
            try
            {
                var property = await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == booking.StayPropertyId, cancellationToken);
                var start = new DateTimeOffset(booking.CheckIn.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
                var siteName = connections.Tenant.Name ?? connections.Tenant.Identifier ?? string.Empty;

                if (booking.Status != StayBookingStatuses.Confirmed)
                {
                    logger.LogCritical("Stay {Reference} was paid ({Cents} cents) after its dates had been let go", booking.Reference, payment.AmountCents);
                    var gone = StayEmails.Details.From(booking, property, siteName);
                    await mailer.TellOwnerAsync(to => StayEmails.OwnerPaidWithoutDates(gone, payment.AmountCents, to, mailer.Settings), cancellationToken);
                    return;
                }

                // The link in the email has a token of its own: the one the guest's browser holds is theirs for that tab
                string? link = null;
                var site = booking.GuestEmail == null ? null : await context.PrimaryUrlAsync(cancellationToken);
                if (site != null)
                {
                    var token = BookingLinkTokens.New();
                    booking.MailTokenHash = BookingLinkTokens.Hash(token);
                    await context.SaveChangesAsync(cancellationToken);
                    link = StayLinks.Booking(site, token);
                }

                var stay = StayEmails.Details.From(booking, property, siteName);
                if (booking.GuestEmail == null)
                {
                    await mailer.TellOwnerAsync(to => StayEmails.OwnerBooked(stay, to, mailer.Settings), cancellationToken);
                }
                else
                {
                    await mailer.SendAsync(booking.PropertySlug, start, () => StayEmails.GuestConfirmed(stay, link, mailer.Settings),
                        to => StayEmails.OwnerBooked(stay, to, mailer.Settings), cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "The emails for stay {Reference} couldn't be sent", booking.Reference);
            }
        }

        /// <summary>Tells the guest their stay was cancelled. False when there was nobody to tell or it couldn't be sent.</summary>
        public async Task<bool> TellCancelledAsync(StayBooking booking, long refundedCents, CancellationToken cancellationToken)
        {
            if (booking.GuestEmail == null)
            {
                return false;
            }

            try
            {
                var property = await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == booking.StayPropertyId, cancellationToken);
                var stay = StayEmails.Details.From(booking, property, connections.Tenant.Name ?? connections.Tenant.Identifier ?? string.Empty);
                return await mailer.TellClientAsync(booking.PropertySlug, new DateTimeOffset(booking.CheckIn.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero),
                    () => StayEmails.GuestCancelled(stay, refundedCents, booking.CancelReason, mailer.Settings), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "The cancellation email for stay {Reference} couldn't be sent", booking.Reference);
                return false;
            }
        }
    }

    /// <summary>
    /// The site's part of the sweep, and what runs when Stripe says something happened on the site's account:
    /// every held stay is brought level with Stripe, and one whose hold has run out has its page closed and,
    /// unless it was paid in that moment, its dates given back. Safe to run at any time, any number of times.
    /// </summary>
    public record SettleStayPaymentsCommand : IRequest<string>;

    public class SettleStayPaymentsCommandHandler(ElysianContext context, StayPayments payments, TimeProvider timeProvider,
        ILogger<SettleStayPaymentsCommandHandler> logger) : IRequestHandler<SettleStayPaymentsCommand, string>
    {
        public async Task<string> Handle(SettleStayPaymentsCommand request, CancellationToken cancellationToken)
        {
            var held = await context.StayBookings.Where(b => b.Status == StayBookingStatuses.Held)
                .OrderBy(b => b.HoldEndsAt).Take(200).ToListAsync(cancellationToken);

            var (settled, failed) = (0, 0);
            foreach (var booking in held)
            {
                try
                {
                    if (booking.HoldEndsAt == null || booking.HoldEndsAt <= timeProvider.GetUtcNow())
                    {
                        if (!await payments.ClosePendingAsync(booking, cancellationToken))
                        {
                            await payments.ReleaseAsync(booking, cancellationToken);
                        }
                    }
                    else
                    {
                        await payments.SettleAsync(booking, cancellationToken);
                    }
                    settled++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // Left held: the next run asks again, and the dates stay the guest's until Stripe answers
                    failed++;
                    logger.LogWarning(ex, "A stay's payment couldn't be settled with Stripe");
                }
            }
            return $"Asked about {settled} held stays, {failed} failed";
        }
    }

    /// <summary>Runs when Stripe says a payment on the site's account was refunded: asks about each recent card payment for a stay</summary>
    public record CheckStayRefundsCommand : IRequest<string>;

    public class CheckStayRefundsCommandHandler(StayPayments payments) : IRequestHandler<CheckStayRefundsCommand, string>
    {
        public async Task<string> Handle(CheckStayRefundsCommand request, CancellationToken cancellationToken)
        {
            var (asked, changed, failed) = await payments.CheckRefundsAsync(cancellationToken);
            if (failed > 0)
            {
                // Thrown so the queue runs it again; what was learned is already saved
                throw new PaymentGatewayException($"{failed} of {asked} stay payment(s) couldn't be checked for refunds.");
            }
            return $"{asked} stay payment(s) checked, {changed} changed";
        }
    }
}
