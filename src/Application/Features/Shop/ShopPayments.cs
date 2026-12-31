using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Studio;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Shop
{
    /// <summary>Which lines of an order a refund is for, and how many of each</summary>
    public sealed record ShopRefundLine(Guid LineId, int Quantity);

    /// <summary>
    /// Paying for an order by card on the site, and giving money back. The money goes straight into the
    /// shop's own Stripe account; the platform never holds it. Card details are typed on Stripe's own page
    /// and never reach this code.
    ///
    /// Stripe is the only word on whether money was taken. Nothing here believes a return address or an
    /// event: each asks Stripe where the page stands, so being told twice, late or never changes nothing.
    /// And what an unpaid order holds is never let go while its page could still be paid: the page is closed
    /// at Stripe first, and a page that turns out to have been paid in that moment makes the order real.
    /// </summary>
    public partial class ShopPayments(ElysianContext context, IPaymentGateway gateway, PaymentConnections connections, BookingMailer mailer, ShopHolds holds,
        TimeProvider timeProvider, ILogger<ShopPayments> logger, ShopCalendarSync? calendar = null)
    {
        /// <summary>Brings the business's calendar level with its appointments, when it follows one. Never throws.</summary>
        public Task LevelCalendarAsync(CancellationToken cancellationToken) => calendar?.LevelAsync(cancellationToken) ?? Task.CompletedTask;

        /// <summary>
        /// How long an order's stock and time are held while its customer pays. Stripe won't make a checkout
        /// that lasts less than half an hour; the extra minute is for the two clocks not agreeing.
        /// </summary>
        public const int HoldMinutes = 31;

        /// <summary>The least Stripe takes by card, in cents</summary>
        public const long MinCents = 50;

        /// <summary>The most one card payment can be, in cents: Stripe's own limit for US dollars</summary>
        public const long MaxCents = 99_999_999;

        /// <summary>Payments made longer ago than this are no longer asked about when Stripe says something was refunded or disputed</summary>
        public const int LookBackDays = 180;

        public const string Busy = "The page this customer may be paying on couldn't be closed just now. Try again in a moment.";
        public const string RefundFailed = "The refund couldn't be made just now, so nothing was changed. Try again in a moment.";
        public const string PaidJustNow = "This customer paid a moment ago. Look at the order again.";
        public const string NothingToRefund = "There is nothing left of this order to refund.";
        public const string TooMuch = "That is more than is left of what this customer paid.";

        public static bool Payable(long cents) => cents is >= MinCents and <= MaxCents;

        /// <summary>
        /// Whether a visitor holding this key is the owner trying payments out: the site's payments are in
        /// sandbox, the platform's sandbox is set up, and the key is the site's own test key. Asked when a
        /// cart is priced and ordered; after that the order's own mark says what it is, never the key.
        /// </summary>
        public bool Tests(string? testKey) => connections.CanTest && Deposits.KeyOpens(mailer.Settings.PaymentsPreviewKeyHash, testKey);

        /// <summary>The door an order's payments go through: the sandbox for a test order, the platform's own key for every other</summary>
        private IPaymentGateway Door(ShopOrder order) => order.IsTest ? connections.Gateway(true) : gateway;

        public string SiteName => connections.Tenant.Name ?? connections.Tenant.Identifier ?? string.Empty;

        public BookingSettings MailSettings => mailer.Settings;

        /// <summary>The account an order is paid into, when one can be paid for online right now; null when it can't</summary>
        public async Task<PaymentAccount?> AccountAsync(bool test, CancellationToken cancellationToken)
        {
            if (test)
            {
                return connections.PracticeAccount();
            }
            if (!connections.Live)
            {
                return null;
            }

            var account = await connections.FindAccountAsync(cancellationToken);
            return account is { DisconnectedAt: null, CanTakePayments: true } ? account : null;
        }

        /// <summary>Whether a customer can order and pay on the site right now. Anything that goes wrong finding out is "no", never an error.</summary>
        public async Task<bool> CanOrderAsync(bool test, CancellationToken cancellationToken)
        {
            try
            {
                return await AccountAsync(test, cancellationToken) != null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Whether orders can be paid for online couldn't be read");
                return false;
            }
        }

        /// <summary>A line for an order's history. Added, not saved.</summary>
        public void Note(ShopOrder order, string kind, string? detail, string by = ShopActors.System, string? byName = null) =>
            context.ShopOrderEvents.Add(new ShopOrderEvent
            {
                ShopOrderEventId = Guid.NewGuid(), ShopOrderId = order.ShopOrderId, At = timeProvider.GetUtcNow(), Kind = kind,
                Detail = detail is { Length: > 600 } ? detail[..600] : detail, By = by, ByName = byName,
            });

        /// <summary>
        /// Makes the page an order is paid on, and records it. The page lasts as long as the order's hold.
        /// Null when Stripe wouldn't make the page or it couldn't be recorded: the caller lets the order go.
        /// </summary>
        public async Task<string?> StartAsync(ShopOrder order, PaymentAccount account, string site, CancellationToken cancellationToken)
        {
            if (order.Status != ShopOrderStatuses.Pending || !Payable(order.DueNowCents))
            {
                return null;
            }

            var now = timeProvider.GetUtcNow();
            var expires = order.HoldEndsAt ?? now.AddMinutes(HoldMinutes);
            var attempt = await context.ShopPayments.CountAsync(p => p.ShopOrderId == order.ShopOrderId, cancellationToken);
            var count = order.Lines.Sum(l => l.Quantity);
            var how = order.Method switch
            {
                ShopMethods.Pickup => $"for pickup at {order.LocationName}",
                ShopMethods.Delivery => "for delivery",
                _ => "to be shipped",
            };
            var when = ShopEmails.When(order) is { } time ? $", {time}" : "";
            // A booking is named for the service; what is still to pay in person is said where the customer pays the deposit
            var service = order.Method == ShopMethods.Service;
            var title = service ? $"Booking {order.Number} with {SiteName}" : $"Order {order.Number} from {SiteName}";
            var what = !service ? $"{(count == 1 ? "1 item" : $"{count} items")} {how}{when}."
                : $"{order.Lines.OrderBy(l => l.SortOrder).Select(l => l.Name).FirstOrDefault()}{when}."
                    + (order.DepositCents is { } deposit ? $" A deposit: {ShopEmails.Money(order.TotalCents - deposit)} more is paid at your appointment." : "");

            CheckoutPage page;
            try
            {
                // The customer's key is in neither address: their browser keeps it for the tab while they are away
                page = await Door(order).CreateCheckoutAsync(new NewCheckout(account.StripeAccountId, order.ShopOrderId, connections.Tenant.Identifier!,
                    (int)order.DueNowCents, title, what,
                    order.CustomerEmail, $"{site}{ShopLinks.OrderPath}?{ShopLinks.PaidParameter}=1", $"{site}{ShopLinks.OrderPath}?{ShopLinks.CancelledParameter}=1",
                    expires, attempt, NewCheckout.OrderPurpose, order.IsTest, order.PlatformFeeCents), cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogError(ex, "Stripe wouldn't start a payment for order {Number}", order.Number);
                return null;
            }

            var payment = new ShopPayment
            {
                ShopPaymentId = Guid.NewGuid(),
                ShopOrderId = order.ShopOrderId,
                AmountCents = order.DueNowCents,
                ApplicationFeeCents = order.PlatformFeeCents,
                IsLive = Door(order).IsLive,
                IsTest = order.IsTest,
                StripeAccountId = account.StripeAccountId,
                CheckoutSessionId = page.Id,
                Status = ShopPaymentStatuses.Open,
                Attempt = attempt,
                ExpiresAt = expires,
            };
            context.ShopPayments.Add(payment);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                context.Entry(payment).State = EntityState.Detached;

                // The same request twice at once: both asked Stripe for the same page, and the other one's record is the record
                if (await context.ShopPayments.AnyAsync(p => p.CheckoutSessionId == page.Id, cancellationToken))
                {
                    return page.Url;
                }

                logger.LogError(ex, "A page to pay for order {Number} on couldn't be recorded", order.Number);
                try
                {
                    // Nothing here would know of a payment made on that page, so it must not be payable
                    await Door(order).ExpireCheckoutAsync(account.StripeAccountId, page.Id, cancellationToken);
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
        /// Asks Stripe about each of an order's open pages and writes down what it says: a paid one makes the
        /// order real, a closed one is closed, and an unpaid order whose every page is closed gives back what
        /// it held. Returns where the customer pays, while the order is still waiting and its page still open.
        /// Throws <see cref="PaymentGatewayException"/> when Stripe can't be asked; nothing is changed then.
        /// </summary>
        public async Task<string?> SettleAsync(ShopOrder order, CancellationToken cancellationToken)
        {
            var open = await OpenAsync(order, cancellationToken);
            if (open.Count == 0)
            {
                // Nothing to ask about. An unpaid order with no page yet is one being made this moment: left
                // alone until its hold runs out, when the sweep lets it go.
                return null;
            }

            var byHand = (await context.ShopSettingAsync(cancellationToken)).AcceptByHand;
            string? url = null;
            var stillOpen = false;
            var paid = new List<ShopPayment>();
            foreach (var payment in open)
            {
                var state = await Door(order).GetCheckoutAsync(payment.StripeAccountId, payment.CheckoutSessionId, cancellationToken);
                if (state.Status == CheckoutStatus.Paid)
                {
                    Confirm(order, payment, state, byHand);
                    paid.Add(payment);
                }
                else if (state.Status == CheckoutStatus.Expired)
                {
                    payment.Status = ShopPaymentStatuses.Expired;
                }
                else
                {
                    stillOpen = true;
                    url = state.Url ?? url;
                }
            }

            // Every page is closed and none was paid: nothing can be paid any more, so what it held is free
            if (order.Status == ShopOrderStatuses.Pending && paid.Count == 0 && !stillOpen)
            {
                await LetGoAsync(order, ShopOrderStatuses.Expired, "It was never paid for, so what it held went back on sale.", cancellationToken);
                return null;
            }

            if (!await holds.SaveAsync(cancellationToken))
            {
                // Something else settled it in the same moment, and told everyone who needed telling
                return null;
            }

            foreach (var payment in paid)
            {
                await AfterPaidAsync(order, payment, byHand, cancellationToken);
            }
            return paid.Count == 0 && stillOpen && order.Status == ShopOrderStatuses.Pending ? url : null;
        }

        /// <summary>
        /// Closes an order's open pages so none can be paid any more. One that was paid in the meantime is
        /// written down as paid, the order becomes real, and true is returned.
        /// Throws <see cref="ConflictException"/> when Stripe can't be asked: a page that may still be
        /// payable must not be left behind what is about to be done.
        /// </summary>
        public async Task<bool> ClosePendingAsync(ShopOrder order, CancellationToken cancellationToken)
        {
            var was = order.Status;
            var open = await OpenAsync(order, cancellationToken);
            if (open.Count == 0)
            {
                return false;
            }

            var byHand = (await context.ShopSettingAsync(cancellationToken)).AcceptByHand;
            var paid = new List<ShopPayment>();
            try
            {
                foreach (var payment in open)
                {
                    var state = await Door(order).ExpireCheckoutAsync(payment.StripeAccountId, payment.CheckoutSessionId, cancellationToken);
                    if (state.Status == CheckoutStatus.Paid)
                    {
                        Confirm(order, payment, state, byHand);
                        paid.Add(payment);
                    }
                    else
                    {
                        payment.Status = ShopPaymentStatuses.Expired;
                    }
                }
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogWarning(ex, "An order's page to pay on couldn't be closed");
                // What was learned before Stripe stopped answering is kept
                await holds.SaveAsync(cancellationToken);
                throw new ConflictException(Busy);
            }

            if (!await holds.SaveAsync(cancellationToken))
            {
                // Something else settled it in the same moment: if that made it real, it was paid
                return was == ShopOrderStatuses.Pending && ShopOrderStatuses.Paid.Contains(order.Status);
            }

            foreach (var payment in paid)
            {
                await AfterPaidAsync(order, payment, byHand, cancellationToken);
            }
            return paid.Count > 0;
        }

        /// <summary>
        /// Lets an unpaid order go: its stock, its time and its use of a discount code are given back. Only
        /// ever called once its pages are closed (<see cref="ClosePendingAsync"/>), or when it never had one.
        /// </summary>
        /// <param name="cancelled">The customer or the shop called it off, rather than its time running out</param>
        public async Task<bool> ReleaseAsync(ShopOrder order, bool cancelled, string? by, CancellationToken cancellationToken)
        {
            if (order.Status != ShopOrderStatuses.Pending)
            {
                return false;
            }

            if (cancelled)
            {
                (order.CancelledAt, order.CancelledBy) = (timeProvider.GetUtcNow(), by);
            }
            return await LetGoAsync(order, cancelled ? ShopOrderStatuses.Cancelled : ShopOrderStatuses.Expired,
                cancelled ? "It was called off before it was paid for." : "It was never paid for, so what it held went back on sale.", cancellationToken, by ?? ShopActors.System);
        }

        private async Task<bool> LetGoAsync(ShopOrder order, string status, string detail, CancellationToken cancellationToken, string by = ShopActors.System)
        {
            order.Status = status;
            order.HoldEndsAt = null;
            Note(order, ShopOrderEventKinds.Released, detail, by);
            return await GiveBackAsync(order, ShopStockReasons.Released, restock: true, discount: true, null, cancellationToken);
        }

        /// <summary>
        /// Saves the order as it now stands and, in the same breath, gives back what it held: its place in a
        /// time always, and what its lines took from the shelf when asked. False when something else changed
        /// the order first.
        /// </summary>
        /// <param name="discount">Give back its use of a discount code too: for an order that never happened</param>
        public async Task<bool> GiveBackAsync(ShopOrder order, string reason, bool restock, bool discount, string? by, CancellationToken cancellationToken)
        {
            var lines = await LinesAsync(order, cancellationToken);
            var returns = new List<ShopReturn>();
            foreach (var line in lines.Where(l => l.StockHeld))
            {
                // What has been sent is with the customer: calling the order off doesn't bring it back
                var left = line.ToSend();
                if (restock && left > 0)
                {
                    returns.Add(new ShopReturn(line.ShopVariantId, left));
                }
                // Whatever happens to it, this order no longer has a claim on the shelf
                line.StockHeld = false;
            }

            var (slot, offers) = (order.ShopSlotId, discount ? order.LetGo() : null);
            order.ShopSlotId = null;
            return await holds.SaveGivingBackAsync(order, returns, reason, slot, offers, by, cancellationToken, appointment: order.Method == ShopMethods.Service);
        }

        public async Task<List<ShopOrderLine>> LinesAsync(ShopOrder order, CancellationToken cancellationToken)
        {
            await context.Entry(order).Collection(o => o.Lines).LoadAsync(cancellationToken);
            return [.. order.Lines.OrderBy(l => l.SortOrder)];
        }

        /// <summary>
        /// Gives money back to the card an order was paid with, and tells the customer.
        /// <list type="bullet">
        /// <item>The refund is written down before Stripe is asked, and Stripe is asked under that row's own
        /// name: a press repeated, or a request that arrives twice, gives the money back once.</item>
        /// <item>The platform's share of the order goes back in the same proportion.</item>
        /// <item>If an earlier refund of this order was left unsettled (Stripe never answered), Stripe is asked
        /// first what really went back, so the same money is never sent twice under a new name.</item>
        /// </list>
        /// Throws <see cref="ConflictException"/> when Stripe wouldn't, and nothing is changed then.
        /// </summary>
        /// <param name="cents">How much; left out with no lines, everything that is left</param>
        /// <param name="lines">Which lines and how many of each, when the refund is for particular things</param>
        /// <param name="restock">Whether the things refunded go back on the shelf</param>
        /// <param name="requestId">Made up by the admin app for one press of the button</param>
        /// <param name="tell">Whether the customer is emailed; a cancelled order's own email says it instead</param>
        /// <returns>The cents that went back; for a request that was made before, what went back then</returns>
        public async Task<long> RefundAsync(ShopOrder order, long? cents, IReadOnlyList<ShopRefundLine>? lines, bool restock, string? reason, string? requestId,
            string? byName, bool tell, CancellationToken cancellationToken)
        {
            if (requestId != null && await context.ShopRefunds.FirstOrDefaultAsync(r => r.ClientRequestId == requestId, cancellationToken) is { } before)
            {
                return before.AmountCents;
            }

            var door = Door(order);
            var live = door.IsLive;
            // An order that was changed to cost more was paid for twice. Money goes back to the newest payment first.
            var payments = await context.ShopPayments
                .Where(p => p.ShopOrderId == order.ShopOrderId && p.Status == ShopPaymentStatuses.Paid && p.StripePaymentId != null && p.IsLive == live)
                .OrderByDescending(p => p.Attempt).ToListAsync(cancellationToken);
            if (payments.Count == 0)
            {
                throw new ConflictException(NothingToRefund);
            }

            var unsettled = await context.ShopRefunds.Where(r => r.ShopOrderId == order.ShopOrderId && r.Status != ShopRefundStatuses.Done)
                .Select(r => r.ShopPaymentId).Distinct().ToListAsync(cancellationToken);
            foreach (var payment in payments.Where(p => unsettled.Contains(p.ShopPaymentId)))
            {
                await LevelWithStripeAsync(order, payment, cancellationToken);
            }

            var orderLines = await LinesAsync(order, cancellationToken);
            var left = payments.Sum(LeftOf);
            var picked = new List<(ShopOrderLine Line, int Quantity)>();
            foreach (var asked in lines ?? [])
            {
                var line = orderLines.FirstOrDefault(l => l.ShopOrderLineId == asked.LineId);
                if (line == null || asked.Quantity < 1 || asked.Quantity > line.Quantity - line.RefundedQuantity)
                {
                    throw new CustomValidationException([new FluentValidation.Results.ValidationFailure("Lines", "That is more of something than is left to refund. Reload the order and try again.")]);
                }
                picked.Add((line, asked.Quantity));
            }

            var amount = cents ?? (picked.Count == 0 ? left : ShopQuoteCalculator.RefundFor(order, orderLines, picked, left));
            if (left <= 0 || amount <= 0)
            {
                throw new ConflictException(NothingToRefund);
            }
            if (amount > left)
            {
                throw new CustomValidationException([new FluentValidation.Results.ValidationFailure("AmountCents", TooMuch)]);
            }

            long given = 0;
            Guid? first = null;
            // Whether it is for things of the order, which come off what was sold, and not an amount given for its own sake
            var ofThings = picked.Count > 0 || (requestId != null && new[] { ChangePrefix, ReturnPrefix, LatePrefix }.Any(p => requestId.StartsWith(p, StringComparison.Ordinal)));
            foreach (var payment in payments.Where(p => LeftOf(p) > 0))
            {
                var part = Math.Min(amount - given, LeftOf(payment));
                if (part <= 0)
                {
                    break;
                }
                var refund = new ShopRefund
                {
                    ShopRefundId = Guid.NewGuid(), ShopOrderId = order.ShopOrderId, ShopPaymentId = payment.ShopPaymentId, AmountCents = part,
                    PlatformFeeCents = ShopQuoteCalculator.Share(payment.ApplicationFeeCents, part, payment.AmountCents),
                    // The first of them carries what it was for and the press's own name; a second payment's is the rest of the same refund
                    LinesJson = first == null && picked.Count > 0 ? JsonSerializer.Serialize(picked.Select(p => new ShopRefundLine(p.Line.ShopOrderLineId, p.Quantity)), Json) : ofThings ? "[]" : null,
                    Restocked = restock, Reason = reason, Status = ShopRefundStatuses.Pending, ClientRequestId = first == null ? requestId : null, ByName = byName,
                    RequestedAt = timeProvider.GetUtcNow(),
                };
                context.ShopRefunds.Add(refund);
                try
                {
                    // Written down before Stripe is asked
                    await context.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException) when (first == null && requestId != null)
                {
                    context.Entry(refund).State = EntityState.Detached;
                    // The same press, arriving twice at once: the other one's refund is the refund
                    return (await context.ShopRefunds.AsNoTracking().FirstOrDefaultAsync(r => r.ClientRequestId == requestId, cancellationToken)
                        ?? throw new ConflictException(RefundFailed)).AmountCents;
                }

                try
                {
                    await door.RefundOrderAsync(payment.StripeAccountId, payment.StripePaymentId!, part, $"shop-refund-{refund.ShopRefundId:N}",
                        payment.ApplicationFeeCents > 0, cancellationToken);
                }
                catch (PaymentGatewayException ex)
                {
                    logger.LogError(ex, "Stripe wouldn't refund order {Number}", order.Number);
                    refund.Status = ShopRefundStatuses.Failed;
                    await holds.SaveAsync(cancellationToken);
                    if (first == null)
                    {
                        throw new ConflictException(RefundFailed);
                    }
                    break;
                }

                first ??= refund.ShopRefundId;
                given += part;
                var now = timeProvider.GetUtcNow();
                (refund.Status, refund.CompletedAt) = (ShopRefundStatuses.Done, now);
                payment.RefundedCents += part;
                payment.RefundedAt ??= now;
                order.RefundedCents += part;
            }

            var all = given == amount;
            // Money has gone back, whatever happens to this save: one that loses to another change is made again on what was really saved
            for (var attempt = 0; attempt < 5; attempt++)
            {
                var returns = new List<ShopReturn>();
                foreach (var (line, asked) in picked)
                {
                    var quantity = Math.Min(asked, line.Quantity - line.RefundedQuantity);
                    if (quantity <= 0)
                    {
                        continue;
                    }
                    // What hasn't left yet is what is given up first: the rest was with the customer, and isn't any more
                    line.SentQuantity -= Math.Clamp(quantity - line.ToSend(), 0, line.SentQuantity);
                    line.RefundedQuantity += quantity;
                    line.RefundedCents += line.UnitCents * quantity;
                    if (restock && line.StockHeld)
                    {
                        returns.Add(new ShopReturn(line.ShopVariantId, quantity));
                    }
                }
                Note(order, ShopOrderEventKinds.Refund, $"{ShopEmails.Money(given)} refunded{(string.IsNullOrWhiteSpace(reason) ? "" : $": {reason}")}"
                    + (all ? "" : $". {ShopEmails.Money(amount - given)} more couldn't be sent just then, and is still to refund."), ShopActors.Shop, byName);
                if (await holds.SaveGivingBackAsync(order, returns, ShopStockReasons.Returned, null, null, byName, cancellationToken))
                {
                    break;
                }
                foreach (var payment in payments)
                {
                    await LevelWithStripeAsync(order, payment, cancellationToken);
                }
            }

            if (tell || !all)
            {
                await TellAsync(order, (o, link) => ShopEmails.CustomerRefunded(o, order.ShopOrderId, first!.Value, given, link, mailer.Settings), null, cancellationToken);
            }
            return all ? given : throw new ShopPartRefundException(
                $"{ShopEmails.Money(given)} was refunded. The other {ShopEmails.Money(amount - given)} couldn't be sent just now: refund that amount in a moment.", given);
        }

        private static long LeftOf(ShopPayment payment) => Math.Max(0, payment.AmountCents - payment.RefundedCents);

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        /// <summary>
        /// Asks Stripe how much of a payment has gone back and writes it down when it is more than is known
        /// here: a refund Stripe made without answering, or one the owner made in their dashboard. A refund
        /// of this order left unsettled that the difference covers is marked as made. Never throws for
        /// Stripe; false when it couldn't be asked.
        /// </summary>
        private async Task<bool> LevelWithStripeAsync(ShopOrder order, ShopPayment payment, CancellationToken cancellationToken)
        {
            long atStripe;
            try
            {
                atStripe = await Door(order).GetRefundedCentsAsync(payment.StripeAccountId, payment.StripePaymentId!, cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogWarning(ex, "Stripe couldn't be asked how much of order {Number} was refunded", order.Number);
                return false;
            }

            var now = timeProvider.GetUtcNow();
            var unseen = atStripe - payment.RefundedCents;
            var unsettled = await context.ShopRefunds.Where(r => r.ShopPaymentId == payment.ShopPaymentId && r.Status != ShopRefundStatuses.Done)
                .OrderBy(r => r.RequestedAt).ToListAsync(cancellationToken);
            foreach (var row in unsettled)
            {
                if (row.AmountCents <= unseen)
                {
                    // It went through after all
                    (row.Status, row.CompletedAt) = (ShopRefundStatuses.Done, now);
                    unseen -= row.AmountCents;
                }
                else if (row.Status == ShopRefundStatuses.Pending && row.RequestedAt < now.AddMinutes(-5))
                {
                    row.Status = ShopRefundStatuses.Failed;
                }
            }

            if (atStripe != payment.RefundedCents)
            {
                var change = atStripe - payment.RefundedCents;
                payment.RefundedCents = atStripe;
                payment.RefundedAt = atStripe > 0 ? payment.RefundedAt ?? now : null;
                order.RefundedCents = Math.Max(0, order.RefundedCents + change);
                if (unseen > 0)
                {
                    Note(order, ShopOrderEventKinds.Refund, $"{ShopEmails.Money(unseen)} was refunded in Stripe.");
                }
            }
            await holds.SaveAsync(cancellationToken);
            return true;
        }

        /// <summary>
        /// Asks Stripe how much of each recent card payment was given back and writes it down: an owner can
        /// refund in their Stripe dashboard, and nothing here is told. Never throws for Stripe.
        /// </summary>
        public async Task<(int Checked, int Changed, int Failed)> CheckRefundsAsync(CancellationToken cancellationToken)
        {
            if (!gateway.IsConfigured)
            {
                return (0, 0, 0);
            }

            var since = timeProvider.GetUtcNow().AddDays(-LookBackDays);
            var live = gateway.IsLive;
            // A test payment is in the sandbox, where nobody refunds anything behind the site's back: only real ones are asked about
            var paid = await context.ShopPayments
                .Where(p => p.Status == ShopPaymentStatuses.Paid && p.StripePaymentId != null && p.IsLive == live && !p.IsTest && p.PaidAt >= since)
                .OrderByDescending(p => p.PaidAt).Take(100).ToListAsync(cancellationToken);

            var (changed, failed) = (0, 0);
            foreach (var payment in paid)
            {
                var order = await context.ShopOrders.FirstOrDefaultAsync(o => o.ShopOrderId == payment.ShopOrderId, cancellationToken);
                if (order == null)
                {
                    continue;
                }
                var before = payment.RefundedCents;
                if (!await LevelWithStripeAsync(order, payment, cancellationToken))
                {
                    failed++;
                }
                else if (payment.RefundedCents != before)
                {
                    changed++;
                }
            }
            return (paid.Count, changed, failed);
        }

        /// <summary>
        /// Reads the disputes on the site's account and writes down the ones about its orders: a new one goes
        /// in the order's history and the shop is emailed, once. A dispute is answered in Stripe, not here.
        /// </summary>
        public async Task<(int Seen, int New)> CheckDisputesAsync(CancellationToken cancellationToken)
        {
            if (!gateway.IsConfigured || !connections.Live || await connections.FindAccountAsync(cancellationToken) is not { DisconnectedAt: null } account)
            {
                return (0, 0);
            }

            var now = timeProvider.GetUtcNow();
            IReadOnlyList<PaymentDispute> disputes;
            try
            {
                disputes = await gateway.ListDisputesAsync(account.StripeAccountId, now.AddDays(-LookBackDays), cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogWarning(ex, "Stripe couldn't be asked about the site's disputes");
                return (0, 0);
            }

            var ids = disputes.Where(d => d.PaymentId != null).Select(d => d.PaymentId!).Distinct().ToList();
            var payments = await context.ShopPayments.Where(p => p.StripePaymentId != null && ids.Contains(p.StripePaymentId)).ToListAsync(cancellationToken);
            var known = await context.ShopDisputes.ToDictionaryAsync(d => d.StripeDisputeId, cancellationToken);
            var (seen, fresh) = (0, 0);
            foreach (var dispute in disputes)
            {
                if (payments.FirstOrDefault(p => p.StripePaymentId == dispute.PaymentId) is not { } payment)
                {
                    // About a deposit, an invoice or a stay: not an order's
                    continue;
                }
                seen++;
                if (known.TryGetValue(dispute.Id, out var row))
                {
                    (row.Status, row.RespondBy) = (dispute.Status, dispute.RespondBy);
                    continue;
                }

                var order = await context.ShopOrders.FirstOrDefaultAsync(o => o.ShopOrderId == payment.ShopOrderId, cancellationToken);
                if (order == null)
                {
                    continue;
                }
                row = new ShopDispute
                {
                    ShopDisputeId = Guid.NewGuid(), ShopOrderId = order.ShopOrderId, ShopPaymentId = payment.ShopPaymentId, StripeDisputeId = dispute.Id,
                    AmountCents = dispute.AmountCents, Reason = dispute.Reason, Status = dispute.Status, RespondBy = dispute.RespondBy, OpenedAt = dispute.OpenedAt,
                };
                context.ShopDisputes.Add(row);
                Note(order, ShopOrderEventKinds.Dispute, $"The customer's bank is questioning this payment ({ShopEmails.Money(dispute.AmountCents)}). Answer it in your Stripe dashboard.");
                try
                {
                    await context.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException)
                {
                    // Another run wrote it down in the same moment, and tells the shop
                    holds.Forget();
                    continue;
                }

                fresh++;
                if (await TellAsync(order, null, (o, to) => ShopEmails.OwnerDispute(o, order.ShopOrderId, dispute.Id, dispute.AmountCents, dispute.Reason, dispute.RespondBy, to, mailer.Settings),
                        cancellationToken))
                {
                    row.ToldAt = timeProvider.GetUtcNow();
                }
            }
            await context.SaveChangesAsync(cancellationToken);
            return (seen, fresh);
        }

        private Task<List<ShopPayment>> OpenAsync(ShopOrder order, CancellationToken cancellationToken)
        {
            // Only pages made through the door that is there now: one made with the other kind of key is never asked about
            var door = Door(order);
            var (orderId, live, reachable) = (order.ShopOrderId, door.IsLive, door.IsConfigured);
            return context.ShopPayments
                .Where(p => reachable && p.ShopOrderId == orderId && p.Status == ShopPaymentStatuses.Open && p.IsLive == live
                    // A change's difference is paid on a page of its own, and says nothing about the order
                    && p.ShopOrderChangeId == null)
                .OrderBy(p => p.Attempt)
                .ToListAsync(cancellationToken);
        }

        private void Confirm(ShopOrder order, ShopPayment payment, CheckoutState state, bool byHand)
        {
            var now = timeProvider.GetUtcNow();
            payment.Status = ShopPaymentStatuses.Paid;
            payment.PaidAt = now;
            payment.StripePaymentId = state.PaymentId;

            order.PaidCents += payment.AmountCents;
            order.PaidAt ??= now;
            if (order.Status == ShopOrderStatuses.Pending)
            {
                order.Status = ShopOrderStatuses.New;
                order.HoldEndsAt = null;
                // An appointment is the customer's from the moment it is paid for: its time was taken for them, and there is nothing to accept
                order.AcceptedAt = byHand && order.Method != ShopMethods.Service ? null : now;
                Note(order, ShopOrderEventKinds.Paid, order.DepositCents != null ? $"Deposit paid by card: {ShopEmails.Money(payment.AmountCents)}."
                    : $"Paid by card: {ShopEmails.Money(payment.AmountCents)}.", ShopActors.Customer);
            }
            else
            {
                Note(order, ShopOrderEventKinds.Paid, $"Paid by card ({ShopEmails.Money(payment.AmountCents)}) after what it held had gone back on sale.", ShopActors.Customer);
            }
        }

        /// <summary>Tells the customer and the shop. The record is already saved, so nothing here can undo it or throws.</summary>
        private async Task AfterPaidAsync(ShopOrder order, ShopPayment payment, bool byHand, CancellationToken cancellationToken)
        {
            if (!ShopOrderStatuses.Paid.Contains(order.Status))
            {
                logger.LogCritical("Order {Number} was paid ({Cents} cents) after what it held had been let go", order.Number, payment.AmountCents);
                await TellAsync(order, null, (o, to) => ShopEmails.OwnerPaidAfterRelease(o, order.ShopOrderId, payment.AmountCents, to, mailer.Settings), cancellationToken);
                return;
            }

            await context.TrySeeCustomerAsync(order, timeProvider.GetUtcNow(), logger, cancellationToken);
            var waits = byHand && order.Method != ShopMethods.Service;
            await TellAsync(order, (o, link) => ShopEmails.CustomerReceived(o, order.ShopOrderId, link, waits, mailer.Settings),
                (o, to) => ShopEmails.OwnerNew(o, order.ShopOrderId, to, waits, mailer.Settings), cancellationToken);
            if (order.Method == ShopMethods.Service)
            {
                await LevelCalendarAsync(cancellationToken);
            }
        }

        /// <summary>
        /// Emails the customer, the shop, or both about an order as it now stands, and writes in its history
        /// that it did (or couldn't). The customer's email is given a link to their order with a key of its
        /// own, which is saved before anything is sent. Whatever goes wrong is logged and never thrown: by
        /// now the order itself is saved, and an email can be sent again.
        /// </summary>
        /// <returns>True when everyone who was to be told was</returns>
        public async Task<bool> TellAsync(ShopOrder order, Func<ShopEmails.Details, string?, OutgoingEmail>? toCustomer,
            Func<ShopEmails.Details, string, OutgoingEmail>? toShop, CancellationToken cancellationToken)
        {
            try
            {
                await LinesAsync(order, cancellationToken);
                var details = ShopEmails.Details.From(order, SiteName);
                if (toCustomer != null)
                {
                    details = details with
                    {
                        Notes = await context.ForPlaceAsync(order.BusinessLocationId, logger, cancellationToken),
                        Returns = order.Method == ShopMethods.Service ? null : (await context.ShopSettingAsync(cancellationToken)).ReturnsText,
                    };
                }
                var testLine = order.IsTest ? TestMarks.OrderLine : null;
                var start = order.WindowStart ?? order.CreatedAt;
                var slug = $"order-{order.Number}";
                var ok = true;
                if (toCustomer != null)
                {
                    var link = await LinkAsync(order, cancellationToken);
                    var sent = await mailer.TellClientAsync(slug, start, () => toCustomer(details, link), cancellationToken, testLine);
                    if (!sent)
                    {
                        Note(order, ShopOrderEventKinds.EmailFailed, "An email to the customer couldn't be sent.");
                    }
                    ok &= sent;
                }
                if (toShop != null)
                {
                    ok &= await mailer.TellOwnerAsync(to => toShop(details, to), cancellationToken, testLine);
                }
                if (context.ChangeTracker.HasChanges())
                {
                    await context.SaveChangesAsync(cancellationToken);
                }
                return ok;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "An email about order {Number} couldn't be sent", order.Number);
                return false;
            }
        }

        /// <summary>
        /// Tells the customer a parcel is on its way. An order that goes whole says what it always said, and says
        /// it once; one that goes in parts has an email a parcel.
        /// </summary>
        public Task<bool> TellSentAsync(ShopOrder order, ShopParcel parcel, bool first, CancellationToken cancellationToken)
        {
            var toCome = ShopParcels.ToCome(order);
            return TellAsync(order, (o, link) => first && toCome.Count == 0
                ? ShopEmails.CustomerReady(o, order.ShopOrderId, link, mailer.Settings) with { IdempotencyKey = $"shop-{order.ShopOrderId:N}-ready-{parcel.ShopParcelId:N}" }
                : ShopEmails.CustomerParcel(o, order.ShopOrderId, parcel, toCome, link, mailer.Settings), null, cancellationToken);
        }

        /// <summary>A link to the customer's order with a new key of its own, saved. Null when the site has no address to lead to.</summary>
        public async Task<string?> LinkAsync(ShopOrder order, CancellationToken cancellationToken)
        {
            var site = await context.PrimaryUrlAsync(cancellationToken);
            if (site == null)
            {
                return null;
            }

            var token = context.NewShopLink(order, timeProvider);
            await context.SaveChangesAsync(cancellationToken);
            return ShopLinks.Order(site, token);
        }
    }
}
