using Elysian.Application.Exceptions;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Shop
{
    /// <summary>The first card payment gave back its part of a refund and the next wouldn't: some of the money went, and the record says how much</summary>
    public sealed class ShopPartRefundException(string message, long given) : ConflictException(message)
    {
        public long GivenCents { get; } = given;
    }

    /// <summary>
    /// The money of a change to an order that exists. A change that costs more is made only once the difference has
    /// been paid on Stripe's own page: until then the order stays exactly as it was and what is being added is held.
    /// One that costs less is made once Stripe has said the difference went back. Every step can be taken again from
    /// where it stopped, by the sweep or by whoever looks at the order next.
    /// </summary>
    public partial class ShopPayments
    {
        public const string NoAnswer = "Stripe didn't answer, so we don't know yet whether the money went back. We'll ask again in a few minutes, and the order stays as it was until then.";

        /// <summary>A step that was cut short is picked up again after this long</summary>
        public const int CutShortMinutes = 5;

        private enum Given
        {
            Yes,
            No,
            Unknown,
        }

        public Task<ShopOrderChange?> WaitingChangeAsync(Guid orderId, CancellationToken cancellationToken) =>
            context.ShopOrderChanges.FirstOrDefaultAsync(c => c.ShopOrderId == orderId && c.Status == ShopOrderChangeStatuses.Waiting, cancellationToken);

        /// <summary>Whether the customer is asked to pay for it. A few cents can't be charged to a card, so they are let go.</summary>
        public static bool Asks(ShopOrderChange change) => change.DifferenceCents >= MinCents;

        /// <summary>Makes the page the difference is paid on. False when Stripe wouldn't: the caller lets the change go.</summary>
        public async Task<bool> StartChangeAsync(ShopOrder order, ShopOrderChange change, PaymentAccount account, string site, CancellationToken cancellationToken)
        {
            var attempt = (await context.ShopPayments.Where(p => p.ShopOrderId == order.ShopOrderId).MaxAsync(p => (int?)p.Attempt, cancellationToken) ?? -1) + 1;
            var expires = change.HoldEndsAt ?? timeProvider.GetUtcNow().AddMinutes(ShopOrderChange.HoldMinutes);
            CheckoutPage page;
            try
            {
                // Back without paying, the order's own page says it is still as it was: nothing there may take this for an order never paid for
                page = await Door(order).CreateCheckoutAsync(new NewCheckout(account.StripeAccountId, order.ShopOrderId, connections.Tenant.Identifier!, (int)change.DifferenceCents,
                    $"Order {order.Number} from {SiteName}: the difference", "For the change to your order. It is made once this is paid.", order.CustomerEmail,
                    $"{site}{ShopLinks.OrderPath}?{ShopLinks.PaidParameter}=1", $"{site}{ShopLinks.OrderPath}", expires, attempt, NewCheckout.OrderPurpose, order.IsTest,
                    change.PlatformFeeCents), cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogError(ex, "Stripe wouldn't start a payment for a change to order {Number}", order.Number);
                return false;
            }

            context.ShopPayments.Add(new ShopPayment
            {
                ShopPaymentId = Guid.NewGuid(), ShopOrderId = order.ShopOrderId, ShopOrderChangeId = change.ShopOrderChangeId, AmountCents = change.DifferenceCents,
                ApplicationFeeCents = change.PlatformFeeCents, IsLive = Door(order).IsLive, IsTest = order.IsTest, StripeAccountId = account.StripeAccountId,
                CheckoutSessionId = page.Id, Status = ShopPaymentStatuses.Open, Attempt = attempt, ExpiresAt = expires,
            });
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                holds.Forget();
                logger.LogError(ex, "A page to pay for a change to order {Number} on couldn't be recorded", order.Number);
                try
                {
                    // Nothing here would know of a payment made on that page, so it must not be payable
                    await Door(order).ExpireCheckoutAsync(account.StripeAccountId, page.Id, cancellationToken);
                }
                catch (Exception closing) when (closing is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    logger.LogCritical(closing, "A checkout with no record here couldn't be closed and can still be paid until it expires");
                }
                return false;
            }
        }

        /// <summary>
        /// Brings a waiting change level with Stripe: paid, it is made; its page closed without being paid, or its time
        /// up, it is let go. Returns where the customer pays while it still waits. Throws
        /// <see cref="PaymentGatewayException"/> when Stripe can't be asked, and nothing is changed then.
        /// </summary>
        public async Task<string?> SettleChangeAsync(ShopOrder order, ShopOrderChange change, CancellationToken cancellationToken)
        {
            if (change.Status != ShopOrderChangeStatuses.Waiting)
            {
                return null;
            }
            if (!Asks(change))
            {
                // Costs the same or less, and was cut short before it was made
                if (change.RequestedAt.AddMinutes(CutShortMinutes) <= timeProvider.GetUtcNow())
                {
                    await FinishChangeAsync(order, change, change.By, cancellationToken);
                }
                return null;
            }

            var pages = await ChangePagesAsync(order, change, cancellationToken);
            foreach (var payment in pages)
            {
                var state = await Door(order).GetCheckoutAsync(payment.StripeAccountId, payment.CheckoutSessionId, cancellationToken);
                if (state.Status == CheckoutStatus.Paid)
                {
                    await PaidChangeAsync(order, change, payment, state, cancellationToken);
                    return null;
                }
                if (state.Status == CheckoutStatus.Open && change.HoldEndsAt > timeProvider.GetUtcNow())
                {
                    return state.Url;
                }
            }
            if (change.HoldEndsAt <= timeProvider.GetUtcNow() || pages.Count > 0)
            {
                await CallOffChangeAsync(order, change, null, null, cancellationToken);
            }
            return null;
        }

        /// <summary>
        /// Lets a waiting change go: its page is closed first, then what it held goes back. False when it turned out to
        /// have been paid in that moment, and was made. Throws <see cref="ConflictException"/> when Stripe can't be asked.
        /// </summary>
        /// <param name="by">Who called it off; null when its time ran out</param>
        public async Task<bool> CallOffChangeAsync(ShopOrder order, ShopOrderChange change, string? by, string? byName, CancellationToken cancellationToken)
        {
            foreach (var payment in await ChangePagesAsync(order, change, cancellationToken))
            {
                CheckoutState state;
                try
                {
                    state = await Door(order).ExpireCheckoutAsync(payment.StripeAccountId, payment.CheckoutSessionId, cancellationToken);
                }
                catch (PaymentGatewayException ex)
                {
                    logger.LogWarning(ex, "The page to pay for a change to an order on couldn't be closed");
                    throw new ConflictException(Busy);
                }
                if (state.Status == CheckoutStatus.Paid)
                {
                    await PaidChangeAsync(order, change, payment, state, cancellationToken);
                    return false;
                }
                payment.Status = ShopPaymentStatuses.Expired;
            }

            var held = change.Ins().Where(i => i.Held).Select(i => new ShopReturn(i.VariantId, i.Quantity)).ToList();
            (change.Status, change.EndedAt) = (ShopOrderChangeStatuses.Dropped, timeProvider.GetUtcNow());
            Note(order, ShopOrderEventKinds.Change, by == null ? "The difference wasn't paid in time, so the change wasn't made. What it held went back on sale."
                : "The change was called off. What it held went back on sale.", by ?? ShopActors.System, byName);
            if (!await holds.SaveGivingBackAsync(order, held, ShopStockReasons.Released, null, null, byName, cancellationToken))
            {
                // Made or let go in the same moment by something else
                return change.Status != ShopOrderChangeStatuses.Done;
            }
            if (by == null)
            {
                await TellAsync(order, null, (o, to) => ShopEmails.OwnerChangeNotPaid(o, order.ShopOrderId, change, to, mailer.Settings), cancellationToken);
            }
            return true;
        }

        /// <summary>
        /// Makes a change that asks the customer for nothing: gives the difference back first, when there is one. When
        /// Stripe won't, the change is let go and the order is as it was.
        /// </summary>
        public async Task FinishChangeAsync(ShopOrder order, ShopOrderChange change, string? byName, CancellationToken cancellationToken)
        {
            var owed = Math.Min(Math.Max(0, -change.DifferenceCents), Math.Max(0, order.PaidCents - order.RefundedCents));
            string? part = null;
            if (owed > 0)
            {
                var (given, cents, said) = await GiveOnceAsync(order, owed, $"{ChangePrefix}{change.ShopOrderChangeId:N}", "The order was changed", byName, cancellationToken);
                if (given == Given.Unknown)
                {
                    throw new ConflictException(NoAnswer);
                }
                if (given == Given.No)
                {
                    await CallOffChangeAsync(order, change, ShopActors.System, byName, cancellationToken);
                    throw new ConflictException(RefundFailed);
                }
                (owed, part) = (cents, said);
            }

            if (await MakeAsync(order, change, null, null, owed, byName, cancellationToken))
            {
                await TellAsync(order, (o, link) => ShopEmails.CustomerChanged(o, order.ShopOrderId, change, owed, link, mailer.Settings), null, cancellationToken);
            }
            if (part != null)
            {
                throw new ConflictException(part);
            }
        }

        private async Task PaidChangeAsync(ShopOrder order, ShopOrderChange change, ShopPayment payment, CheckoutState state, CancellationToken cancellationToken)
        {
            if (await MakeAsync(order, change, payment, state, 0, null, cancellationToken))
            {
                await TellAsync(order, (o, link) => ShopEmails.CustomerChanged(o, order.ShopOrderId, change, 0, link, mailer.Settings),
                    (o, to) => ShopEmails.OwnerChangePaid(o, order.ShopOrderId, change, to, mailer.Settings), cancellationToken);
            }
        }

        /// <summary>
        /// The change itself, saved with its payment and what goes back on the shelf, or not at all. False when it was
        /// dealt with by something else, or can't be made any more: a payment for it goes back by itself then.
        /// </summary>
        private async Task<bool> MakeAsync(ShopOrder order, ShopOrderChange change, ShopPayment? payment, CheckoutState? state, long refunded, string? byName, CancellationToken cancellationToken)
        {
            for (var attempt = 0; attempt < 5; attempt++)
            {
                await LinesAsync(order, cancellationToken);
                if (payment != null && payment.Status != ShopPaymentStatuses.Open)
                {
                    return false;
                }
                if (payment != null)
                {
                    (payment.Status, payment.PaidAt, payment.StripePaymentId) = (ShopPaymentStatuses.Paid, timeProvider.GetUtcNow(), state!.PaymentId);
                    order.PaidCents += payment.AmountCents;
                }

                if (change.Status != ShopOrderChangeStatuses.Waiting || !ShopOrderStatuses.Paid.Contains(order.Status) || !Fits(order, change))
                {
                    if (payment == null)
                    {
                        return false;
                    }
                    var held = new List<ShopReturn>();
                    if (change.Status == ShopOrderChangeStatuses.Waiting)
                    {
                        (change.Status, change.EndedAt) = (ShopOrderChangeStatuses.Dropped, timeProvider.GetUtcNow());
                        held = [.. change.Ins().Where(i => i.Held).Select(i => new ShopReturn(i.VariantId, i.Quantity))];
                    }
                    Note(order, ShopOrderEventKinds.Paid, $"{ShopEmails.Money(payment.AmountCents)} was paid for a change that could no longer be made. It is being sent back.", ShopActors.Customer);
                    if (!await holds.SaveGivingBackAsync(order, held, ShopStockReasons.Released, null, null, null, cancellationToken))
                    {
                        continue;
                    }
                    await GiveLateBackAsync(order, payment, cancellationToken);
                    return false;
                }

                var back = Alter(order, change);
                // What went back for the change isn't a refund of the order as it now is: it was never part of it
                order.PaidCents -= refunded;
                order.RefundedCents -= refunded;
                order.PlatformFeeCents += payment == null ? 0 : change.PlatformFeeCents;
                (change.Status, change.EndedAt, change.HoldEndsAt) = (ShopOrderChangeStatuses.Done, timeProvider.GetUtcNow(), null);
                if (change.ShopReturnCaseId is { } returnId
                    && await context.ShopReturnCases.Include(r => r.Lines).FirstOrDefaultAsync(r => r.ShopReturnCaseId == returnId, cancellationToken) is { } returned)
                {
                    ShopReturns.Settle(returned, timeProvider.GetUtcNow());
                }
                Note(order, ShopOrderEventKinds.Change, Words(change, payment, refunded), payment == null ? ShopActors.Shop : ShopActors.Customer, byName ?? change.By);
                if (await holds.SaveGivingBackAsync(order, back, ShopStockReasons.Returned, null, null, byName ?? change.By, cancellationToken))
                {
                    return true;
                }
            }
            throw new ConflictException(ShopOrders.ChangedMeanwhile);
        }

        /// <summary>Everything the change takes out is still there to be taken out</summary>
        private static bool Fits(ShopOrder order, ShopOrderChange change) => change.Outs().All(o => order.Lines.FirstOrDefault(l => l.ShopOrderLineId == o.LineId) is { } line
            && o.Quantity <= (o.Sent ? line.SentQuantity : line.ToSend()));

        /// <summary>Changes the order's lines and what it comes to. Returns what goes back on the shelf.</summary>
        private List<ShopReturn> Alter(ShopOrder order, ShopOrderChange change)
        {
            var lines = order.Lines.OrderBy(l => l.SortOrder).ToList();
            var (outs, ins) = (change.Outs(), change.Ins());
            var after = ShopChangeSums.After(ShopChangeSums.Pieces(order), outs, ins);
            var totals = ShopChangeSums.Sum(order, after);
            var back = new List<ShopReturn>();
            foreach (var line in lines)
            {
                line.DiscountCents = after.FirstOrDefault(p => p.LineId == line.ShopOrderLineId)?.DiscountCents ?? 0;
                foreach (var gone in outs.Where(o => o.LineId == line.ShopOrderLineId))
                {
                    line.Quantity -= gone.Quantity;
                    line.TotalCents = line.UnitCents * line.Quantity;
                    if (gone.Sent)
                    {
                        // Where it goes is decided when it is back and has been looked at
                        line.SentQuantity -= gone.Quantity;
                    }
                    else if (line.StockHeld)
                    {
                        back.Add(new ShopReturn(line.ShopVariantId, gone.Quantity));
                    }
                }
                if (line.Quantity == 0)
                {
                    context.ShopOrderLines.Remove(line);
                }
            }

            var place = lines.Count == 0 ? 0 : lines.Max(l => l.SortOrder) + 1;
            foreach (var thing in ins)
            {
                context.ShopOrderLines.Add(new ShopOrderLine
                {
                    ShopOrderLineId = Guid.NewGuid(), ShopOrderId = order.ShopOrderId, Order = order, ShopItemId = thing.ItemId, ShopVariantId = thing.VariantId, Name = thing.Name,
                    Options = thing.Options, AddOnsJson = thing.AddOns is { Count: > 0 } extras ? ShopEmails.AddOnsJson(extras) : null, UnitCents = thing.UnitCents,
                    Quantity = thing.Quantity, Note = thing.Note, NoteLabel = thing.Note == null ? null : thing.NoteLabel, TotalCents = thing.UnitCents * thing.Quantity,
                    DiscountCents = 0, UnitCostCents = thing.CostCents, Taxable = thing.Taxable, StockHeld = thing.Held, ReadyFrom = thing.ReadyFrom, Preorder = thing.Preorder,
                    SortOrder = place++,
                });
                if (thing.ReadyFrom is { } day && order.ReadyAt == null && (order.ReadyFrom == null || day > order.ReadyFrom))
                {
                    order.ReadyFrom = day;
                }
            }
            (order.SubtotalCents, order.DiscountCents, order.TaxCents, order.TotalCents) = (totals.SubtotalCents, totals.DiscountCents, totals.TaxCents, totals.TotalCents);

            if (ins.Count > 0 && order.Status is ShopOrderStatuses.Completed || (ins.Count > 0 && order.Status == ShopOrderStatuses.Ready && order.Method == ShopMethods.Shipping))
            {
                // An exchange: there is something to make up and send again
                (order.Status, order.CompletedAt, order.ReadyAt) = (ShopOrderStatuses.Preparing, null, null);
            }
            else if (order.Method == ShopMethods.Shipping && order.Status is ShopOrderStatuses.New or ShopOrderStatuses.Preparing && ins.Count == 0
                && order.Lines.Any(l => l.Quantity > 0 && l.SentQuantity > 0) && order.Lines.All(l => l.Quantity == 0 || l.ToSend() == 0))
            {
                // What was taken out was all that was left to send
                (order.Status, order.ReadyAt) = (ShopOrderStatuses.Ready, order.ReadyAt ?? timeProvider.GetUtcNow());
            }
            return back;
        }

        private static string Words(ShopOrderChange change, ShopPayment? payment, long refunded)
        {
            var added = string.Join(", ", change.Ins().Select(i => $"{i.Quantity} x {i.Name}{(i.Options == null ? "" : $" ({i.Options})")}"));
            var gone = change.Outs().Sum(o => o.Quantity);
            var what = (gone, added.Length) switch
            {
                ( > 0, > 0) => $"{gone} taken out, and added: {added}.",
                ( > 0, _) => $"{gone} taken out.",
                _ => $"Added: {added}.",
            };
            return $"The order was changed. {what}" + (payment != null ? $" The difference of {ShopEmails.Money(payment.AmountCents)} was paid by card."
                : refunded > 0 ? $" {ShopEmails.Money(refunded)} went back." : "");
        }

        private async Task<List<ShopPayment>> ChangePagesAsync(ShopOrder order, ShopOrderChange change, CancellationToken cancellationToken)
        {
            var door = Door(order);
            var (id, live, reachable) = (change.ShopOrderChangeId, door.IsLive, door.IsConfigured);
            return await context.ShopPayments.Where(p => reachable && p.ShopOrderChangeId == id && p.Status == ShopPaymentStatuses.Open && p.IsLive == live)
                .OrderBy(p => p.Attempt).ToListAsync(cancellationToken);
        }

        /// <summary>
        /// Gives an amount back once, however often this is asked under the same key, and finds out what really happened
        /// when Stripe's answer was lost: a refund that may have been made is never made again under another name.
        /// </summary>
        private async Task<(Given Given, long Cents, string? Part)> GiveOnceAsync(ShopOrder order, long cents, string key, string? reason, string? byName, CancellationToken cancellationToken)
        {
            try
            {
                await RefundAsync(order, cents, null, restock: false, reason, key, byName, tell: false, cancellationToken);
            }
            catch (ShopPartRefundException ex)
            {
                return (Given.Yes, ex.GivenCents, ex.Message);
            }
            catch (ConflictException ex)
            {
                logger.LogWarning(ex, "A refund for order {Number} wasn't made at the first asking", order.Number);
            }

            var row = await context.ShopRefunds.FirstOrDefaultAsync(r => r.ClientRequestId == key, cancellationToken);
            if (row == null)
            {
                return (Given.No, 0, null);
            }
            if (row.Status != ShopRefundStatuses.Done)
            {
                var payment = await context.ShopPayments.FirstAsync(p => p.ShopPaymentId == row.ShopPaymentId, cancellationToken);
                if (!await LevelWithStripeAsync(order, payment, cancellationToken))
                {
                    return (Given.Unknown, 0, null);
                }
            }
            if (row.Status == ShopRefundStatuses.Done)
            {
                return (Given.Yes, row.AmountCents, null);
            }
            // Stripe says it was never made, so the same thing can be asked for again. Left here, a later refund of
            // the same amount could be taken for this one.
            context.ShopRefunds.Remove(row);
            await holds.SaveAsync(cancellationToken);
            return (Given.No, 0, null);
        }

        /// <summary>What the names of the refunds made here begin with</summary>
        private const string ChangePrefix = "change-", ReturnPrefix = "return-", LatePrefix = "late-";

        private static string ReturnKey(ShopReturnCase returned) => $"{ReturnPrefix}{returned.ShopReturnCaseId:N}";

        /// <summary>Before a return is exchanged: its money didn't go back at an earlier try whose answer was lost</summary>
        public async Task NoMoneyForAsync(ShopOrder order, ShopReturnCase returned, CancellationToken cancellationToken)
        {
            var key = ReturnKey(returned);
            if (await context.ShopRefunds.FirstOrDefaultAsync(r => r.ClientRequestId == key, cancellationToken) is not { } row)
            {
                return;
            }
            if (row.Status != ShopRefundStatuses.Done)
            {
                var payment = await context.ShopPayments.FirstAsync(p => p.ShopPaymentId == row.ShopPaymentId, cancellationToken);
                if (!await LevelWithStripeAsync(order, payment, cancellationToken))
                {
                    throw new ConflictException(NoAnswer);
                }
            }
            if (row.Status == ShopRefundStatuses.Done)
            {
                throw new ConflictException(ShopReturns.MoneyWent);
            }
        }

        /// <summary>
        /// Gives the money for a return back, less what the shop keeps, and marks its things as returned. However often it
        /// is asked, and wherever it was cut short, the money goes back once.
        /// </summary>
        public async Task RefundReturnAsync(ShopOrder order, ShopReturnCase returned, long keep, string? why, string? byName, CancellationToken cancellationToken)
        {
            await LinesAsync(order, cancellationToken);
            var key = ReturnKey(returned);
            var again = await context.ShopRefunds.AsNoTracking().FirstOrDefaultAsync(r => r.ClientRequestId == key, cancellationToken);
            var worth = ShopReturns.Worth(order, returned);
            var amount = again?.AmountCents ?? worth - keep;
            if (keep > 0 && amount <= 0)
            {
                throw ShopStockBook.Refused(ShopReturns.KeepsAll, "KeepCents");
            }
            string? part = null;
            if (amount > 0)
            {
                var (given, cents, said) = await GiveOnceAsync(order, amount, key, returned.Reason, byName, cancellationToken);
                if (given != Given.Yes)
                {
                    throw new ConflictException(given == Given.Unknown ? NoAnswer : RefundFailed);
                }
                (amount, part) = (cents, said);
            }

            for (var attempt = 0; ; attempt++)
            {
                if (returned.IsSettled || returned.Status != ShopReturnStatuses.Waiting)
                {
                    return;
                }
                foreach (var thing in returned.Lines)
                {
                    if (order.Lines.FirstOrDefault(l => l.ShopOrderLineId == thing.ShopOrderLineId) is { } line)
                    {
                        line.SentQuantity = Math.Max(0, line.SentQuantity - thing.Quantity);
                        line.RefundedQuantity = Math.Min(line.Quantity, line.RefundedQuantity + thing.Quantity);
                        line.RefundedCents += line.UnitCents * thing.Quantity;
                    }
                }
                if (await context.ShopRefunds.FirstOrDefaultAsync(r => r.ClientRequestId == key, cancellationToken) is { } row)
                {
                    // Said on the refund too, so what it was for is with it
                    row.LinesJson = System.Text.Json.JsonSerializer.Serialize(returned.Lines.Select(l => new ShopRefundLine(l.ShopOrderLineId, l.Quantity)), Json);
                }
                (returned.Wants, returned.RefundedCents, returned.KeptCents, returned.KeptWhy) = (ShopReturnWants.Money, amount, keep, keep > 0 ? why : null);
                ShopReturns.Settle(returned, timeProvider.GetUtcNow());
                if (keep > 0)
                {
                    Note(order, ShopOrderEventKinds.Return, $"{ShopEmails.Money(keep)} was kept back: {why}", ShopActors.Shop, byName);
                }
                if (await holds.SaveAsync(cancellationToken))
                {
                    break;
                }
                if (attempt == 4)
                {
                    throw new ConflictException(ShopOrders.ChangedMeanwhile);
                }
            }
            await TellAsync(order, (o, link) => ShopEmails.CustomerReturnRefunded(o, order.ShopOrderId, returned, link, mailer.Settings), null, cancellationToken);
            if (part != null)
            {
                throw new ConflictException(part);
            }
        }

        /// <summary>Money that came in for a change that couldn't be made goes back by itself, and both are told</summary>
        private async Task GiveLateBackAsync(ShopOrder order, ShopPayment payment, CancellationToken cancellationToken)
        {
            var (given, cents, _) = await GiveOnceAsync(order, payment.AmountCents, $"{LatePrefix}{payment.ShopPaymentId:N}", "Paid for a change that wasn't made", null, cancellationToken);
            if (given == Given.Yes)
            {
                order.PaidCents -= cents;
                order.RefundedCents -= cents;
                await holds.SaveAsync(cancellationToken);
            }
            else
            {
                logger.LogCritical("A payment for a change to order {Number} that wasn't made couldn't be sent back", order.Number);
            }
            var sent = given == Given.Yes;
            await TellAsync(order, !sent ? null : (o, link) => ShopEmails.CustomerLateChange(o, order.ShopOrderId, payment.ShopPaymentId, payment.AmountCents, link, mailer.Settings),
                (o, to) => ShopEmails.OwnerLateChange(o, order.ShopOrderId, payment.ShopPaymentId, payment.AmountCents, sent, to, mailer.Settings), cancellationToken);
        }

        /// <summary>The site's part of the sweep: every waiting change is brought level with Stripe, and let go when its time is up</summary>
        /// <returns>How many were looked at, and how many are to be asked about again</returns>
        public async Task<(int Settled, int Failed)> SettleChangesAsync(CancellationToken cancellationToken)
        {
            var waiting = await context.ShopOrderChanges.Where(c => c.Status == ShopOrderChangeStatuses.Waiting).OrderBy(c => c.HoldEndsAt).Take(200).ToListAsync(cancellationToken);
            var (settled, failed) = (0, 0);
            foreach (var change in waiting)
            {
                try
                {
                    if (await context.ShopOrders.Include(o => o.Lines).FirstOrDefaultAsync(o => o.ShopOrderId == change.ShopOrderId, cancellationToken) is { } order)
                    {
                        await SettleChangeAsync(order, change, cancellationToken);
                        settled++;
                    }
                }
                catch (Exception ex) when (ex is PaymentGatewayException or ConflictException or DbUpdateException)
                {
                    failed++;
                    logger.LogWarning(ex, "A change to an order couldn't be settled this time");
                }
            }
            return (settled, failed);
        }
    }
}
