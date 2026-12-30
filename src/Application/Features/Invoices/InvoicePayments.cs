using Elysian.Application.Exceptions;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Studio;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Invoices
{
    /// <summary>How a site's clients can pay an invoice online right now</summary>
    public static class InvoiceOnlineModes
    {
        /// <summary>They can't: the photographer records each payment by hand</summary>
        public const string Off = "off";

        /// <summary>By card, in a sandbox: Stripe's test cards only, and no money moves. What a test invoice is always paid with.</summary>
        public const string Test = "test";

        /// <summary>By card, for real</summary>
        public const string Live = "live";
    }

    /// <param name="Url">Where the client pays, at Stripe. Null when the payment can't be taken online right now.</param>
    /// <param name="Invoice">The invoice as it stands, which may have been paid in the meantime</param>
    public sealed record ClientInvoicePayModel(string? Url, ClientInvoiceModel Invoice);

    /// <summary>
    /// Paying an invoice by card on the site. The money goes straight into the photographer's own Stripe
    /// account; the platform never holds it.
    ///
    /// A site's clients are offered it only when the site's public is asked for payments at all (the same
    /// list that decides deposits) and its account can take one. Everything else about an invoice works as
    /// it does without: the photographer can still record a payment by hand.
    ///
    /// Stripe is the only word on whether money was taken. Nothing here believes a return address or an
    /// event: each asks Stripe where the page stands, so being told twice, late or never changes nothing.
    /// </summary>
    public class InvoicePayments(ElysianContext context, IPaymentGateway gateway, PaymentConnections connections, IEmailService emailService,
        ITenantSettings<ResendSettings> resendSettings, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        TimeProvider timeProvider, ILogger<InvoicePayments> logger, InvoiceOrders? orders = null)
    {
        /// <summary>How long a page to pay on takes payment. Stripe allows 30 minutes to 24 hours.</summary>
        public const int PayMinutes = 60;

        /// <summary>The least Stripe takes by card, in cents</summary>
        public const long MinCents = 50;

        /// <summary>The most one card payment can be, in cents: Stripe's own limit for US dollars</summary>
        public const long MaxCents = 99_999_999;

        public const string Busy = "The page your client may be paying on couldn't be closed just now. Try again in a moment.";

        public const string NotInSandbox = "Test invoices can be made while your site's payments are in sandbox, and the sandbox is set up.";
        public const string NoOwnerAddress = "A test invoice is emailed to you, and this site has no email address for you yet. Add one under Settings first.";

        /// <summary>What a test invoice is made out to: it is only ever sent to the site's own owner</summary>
        public const string TestClientName = "Test client";

        /// <summary>New test invoices can be made on this site right now: its payments are in sandbox, the sandbox is set up, and it can take a card at all</summary>
        public async Task<bool> CanTestAsync(CancellationToken cancellationToken) => connections.CanTest && await TakesCardsAsync(cancellationToken);

        /// <summary>A shop takes cards with Ordering. One that is only a website sends invoices and records what is paid by hand.</summary>
        private async Task<bool> TakesCardsAsync(CancellationToken cancellationToken) =>
            context.PlatformKey() != PlatformNames.Shop || await ShopInvoices.HasOrderingAsync(context, cancellationToken);

        /// <summary>The door an invoice's payments go through: the sandbox for a test invoice, the platform's own key for every other</summary>
        private IPaymentGateway Door(bool test) => test ? connections.Gateway(true) : gateway;

        /// <summary>
        /// The account an invoice is paid into, when it can be paid online right now; null when it can't.
        /// A test invoice pays into the platform's practice account, in the sandbox. Any other pays into the
        /// site's own, and only while its clients are asked for payments at all.
        /// </summary>
        public async Task<PaymentAccount?> AccountAsync(bool test, CancellationToken cancellationToken)
        {
            if (!await TakesCardsAsync(cancellationToken))
            {
                return null;
            }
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

        /// <summary>One of <see cref="InvoiceOnlineModes"/>. Anything that goes wrong reading it is "off", never an error.</summary>
        /// <param name="test">Asked for a test invoice</param>
        public async Task<string> ModeAsync(bool test, CancellationToken cancellationToken)
        {
            try
            {
                return await AccountAsync(test, cancellationToken) == null ? InvoiceOnlineModes.Off
                    : Door(test).IsLive ? InvoiceOnlineModes.Live : InvoiceOnlineModes.Test;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Whether invoices can be paid online couldn't be read");
                return InvoiceOnlineModes.Off;
            }
        }

        /// <summary>Whether an amount is one a card payment can be made for</summary>
        public static bool Payable(long cents) => cents is >= MinCents and <= MaxCents;

        /// <summary>The payment a client pays next: the earliest that isn't paid</summary>
        public static InvoicePayment? Next(IEnumerable<InvoicePayment> payments) =>
            payments.Where(p => p.PaidAt == null).OrderBy(p => p.DueOn).ThenBy(p => p.Position).FirstOrDefault();

        /// <summary>
        /// Asks Stripe about each of an invoice's open pages and writes down what it says: a paid one pays
        /// its payment, a closed one is closed. Returns the pages still open, by payment, with where each is.
        /// </summary>
        public async Task<Dictionary<Guid, string>> SettleAsync(Invoice invoice, List<InvoicePayment> payments, CancellationToken cancellationToken)
        {
            var stillOpen = new Dictionary<Guid, string>();
            var open = await OpenAsync(invoice, null, cancellationToken);
            if (open.Count == 0)
            {
                return stillOpen;
            }

            var paid = new List<InvoiceCheckout>();
            foreach (var checkout in open)
            {
                var state = await Door(invoice.IsTest).GetCheckoutAsync(checkout.StripeAccountId, checkout.CheckoutSessionId, cancellationToken);
                if (state.Status == CheckoutStatus.Paid)
                {
                    Confirm(invoice, payments, checkout, state);
                    paid.Add(checkout);
                }
                else if (state.Status == CheckoutStatus.Expired)
                {
                    checkout.Status = InvoiceCheckoutStatuses.Expired;
                }
                else if (state.Url != null)
                {
                    stillOpen[checkout.PaymentId] = state.Url;
                }
            }

            if (!await SaveOnceAsync(cancellationToken))
            {
                return stillOpen;
            }
            if (paid.Count > 0)
            {
                await PutOnDeskAsync(invoice, cancellationToken);
            }
            foreach (var checkout in paid)
            {
                await SendPaidEmailsAsync(invoice, payments, checkout, cancellationToken);
            }
            return stillOpen;
        }

        /// <summary>
        /// Closes the open pages of an invoice (or of one of its payments) so none can be paid any more.
        /// One that was paid in the meantime is written down as paid, and true is returned.
        /// Throws <see cref="ConflictException"/> when Stripe can't be asked: a page that may still be
        /// payable must not be left behind what is about to be done.
        /// </summary>
        public async Task<bool> ClosePendingAsync(Invoice invoice, List<InvoicePayment> payments, Guid? paymentId, CancellationToken cancellationToken)
        {
            var open = await OpenAsync(invoice, paymentId, cancellationToken);
            if (open.Count == 0)
            {
                return false;
            }

            var paid = new List<InvoiceCheckout>();
            try
            {
                foreach (var checkout in open)
                {
                    var state = await Door(invoice.IsTest).ExpireCheckoutAsync(checkout.StripeAccountId, checkout.CheckoutSessionId, cancellationToken);
                    if (state.Status == CheckoutStatus.Paid)
                    {
                        Confirm(invoice, payments, checkout, state);
                        paid.Add(checkout);
                    }
                    else
                    {
                        checkout.Status = InvoiceCheckoutStatuses.Expired;
                    }
                }
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogWarning(ex, "An invoice's page to pay on couldn't be closed");
                // What was learned before Stripe stopped answering is kept
                await SaveOnceAsync(cancellationToken);
                throw new ConflictException(context.InvoiceWords(Busy));
            }

            if (!await SaveOnceAsync(cancellationToken))
            {
                // Something else settled it in the same moment: whether it was paid is what that wrote down
                return open.Any(c => c.Status == InvoiceCheckoutStatuses.Paid);
            }
            if (paid.Count > 0)
            {
                await PutOnDeskAsync(invoice, cancellationToken);
            }
            foreach (var checkout in paid)
            {
                await SendPaidEmailsAsync(invoice, payments, checkout, cancellationToken);
            }
            return paid.Count > 0;
        }

        /// <summary>Once a payment is recorded: a shop's invoice for a day goes on its order desk, if it isn't there</summary>
        internal Task PutOnDeskAsync(Invoice invoice, CancellationToken cancellationToken) => orders?.AfterPaymentAsync(invoice, cancellationToken) ?? Task.CompletedTask;

        /// <summary>Puts on the desk any that a failure kept off it</summary>
        internal Task CatchUpDeskAsync(CancellationToken cancellationToken) => orders?.CatchUpAsync(cancellationToken) ?? Task.CompletedTask;

        /// <summary>
        /// Saves what Stripe said. The client coming back, Stripe's event and the sweep can all ask in the same
        /// moment: the first to save records the payment and sends its receipt, and the others are given what it
        /// wrote. False for those.
        /// </summary>
        private async Task<bool> SaveOnceAsync(CancellationToken cancellationToken)
        {
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                foreach (var entry in context.ChangeTracker.Entries().Where(e => e.State is not (EntityState.Unchanged or EntityState.Detached)).ToList())
                {
                    await entry.ReloadAsync(cancellationToken);
                }
                return false;
            }
        }

        /// <summary>Payments made by card longer ago than this are no longer asked about when Stripe says something was refunded</summary>
        public const int RefundWindowDays = 180;

        /// <summary>
        /// Asks Stripe how much of each card payment was given back and writes it down. A refund is made by
        /// the photographer in their Stripe dashboard; nothing here un-pays the invoice, which stays as it
        /// was with the refund shown beside the payment. For one invoice, or for every recent payment of the
        /// site. Never throws for Stripe: what couldn't be asked is counted and asked again next time.
        /// </summary>
        public async Task<(int Checked, int Changed, int Failed)> CheckRefundsAsync(Guid? invoiceId, CancellationToken cancellationToken)
        {
            if (!gateway.IsConfigured)
            {
                return (0, 0, 0);
            }
            var now = timeProvider.GetUtcNow();
            var since = now.AddDays(-RefundWindowDays);
            var live = gateway.IsLive;
            var paid = await context.InvoiceCheckouts
                // A test payment is in the sandbox, where nobody refunds anything behind the site's back: only real ones are asked about
                .Where(c => c.Status == InvoiceCheckoutStatuses.Paid && c.StripePaymentId != null && c.IsLive == live && !c.IsTest
                    && (invoiceId == null ? c.PaidAt >= since : c.InvoiceId == invoiceId))
                .OrderByDescending(c => c.PaidAt).Take(100).ToListAsync(cancellationToken);

            var (changed, failed) = (0, 0);
            foreach (var checkout in paid)
            {
                try
                {
                    var refunded = await gateway.GetRefundedCentsAsync(checkout.StripeAccountId, checkout.StripePaymentId!, cancellationToken);
                    if (refunded != (checkout.RefundedCents ?? 0))
                    {
                        if (refunded > 0 && checkout.ApplicationFeeCents > 0)
                        {
                            // Refunded in the shop's own dashboard, which leaves the platform's share where it was.
                            // Before it is written down, so one that fails is tried again.
                            await gateway.ReturnFeeAsync(checkout.StripeAccountId, checkout.StripePaymentId!,
                                Shop.ShopQuoteCalculator.Share(checkout.ApplicationFeeCents, refunded, checkout.AmountCents), cancellationToken);
                        }
                        checkout.RefundedCents = refunded > 0 ? refunded : null;
                        checkout.RefundedAt = refunded > 0 ? checkout.RefundedAt ?? now : null;
                        changed++;
                    }
                }
                catch (PaymentGatewayException ex)
                {
                    failed++;
                    logger.LogWarning(ex, "Stripe couldn't be asked whether an invoice's payment was refunded");
                }
            }
            if (changed > 0)
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            return (paid.Count, changed, failed);
        }

        /// <summary>
        /// Reads the disputes on the site's account and writes down the ones about its invoices: a payer's bank
        /// questioning a card payment. The owner is told of each once; it is answered in Stripe, not here.
        /// </summary>
        public async Task<(int Seen, int New)> CheckDisputesAsync(CancellationToken cancellationToken)
        {
            var since = timeProvider.GetUtcNow().AddDays(-RefundWindowDays);
            if (!gateway.IsConfigured || !connections.Live || await connections.FindAccountAsync(cancellationToken) is not { DisconnectedAt: null } account
                || !await context.InvoiceCheckouts.AnyAsync(c => c.StripePaymentId != null && !c.IsTest, cancellationToken))
            {
                return (0, 0);
            }

            IReadOnlyList<PaymentDispute> disputes;
            try
            {
                disputes = await gateway.ListDisputesAsync(account.StripeAccountId, since, cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogWarning(ex, "Stripe couldn't be asked about disputes of the site's invoices");
                return (0, 0);
            }

            var ids = disputes.Where(d => d.PaymentId != null).Select(d => d.PaymentId!).Distinct().ToList();
            var checkouts = await context.InvoiceCheckouts.Where(c => c.StripePaymentId != null && ids.Contains(c.StripePaymentId)).ToListAsync(cancellationToken);
            var (seen, told) = (0, new List<(InvoiceCheckout Checkout, PaymentDispute Dispute)>());
            foreach (var dispute in disputes)
            {
                if (checkouts.FirstOrDefault(c => c.StripePaymentId == dispute.PaymentId) is not { } checkout)
                {
                    // About an order, which looks after its own
                    continue;
                }
                seen++;
                if (checkout.StripeDisputeId != dispute.Id)
                {
                    told.Add((checkout, dispute));
                }
                (checkout.StripeDisputeId, checkout.DisputeStatus) = (dispute.Id, dispute.Status);
            }
            await context.SaveChangesAsync(cancellationToken);

            foreach (var (checkout, dispute) in told)
            {
                try
                {
                    var invoice = await context.Invoices.AsNoTracking().FirstOrDefaultAsync(i => i.InvoiceId == checkout.InvoiceId, cancellationToken);
                    var owner = await context.OwnerAddressAsync(resendSettings.Value, cancellationToken);
                    if (invoice == null || string.IsNullOrWhiteSpace(owner))
                    {
                        continue;
                    }
                    var by = dispute.RespondBy is { } due ? $" Stripe needs your answer by {StudioEmails.Day(DateOnly.FromDateTime(due.UtcDateTime))}." : string.Empty;
                    var why = string.IsNullOrWhiteSpace(dispute.Reason) ? string.Empty : $" The reason given is \"{dispute.Reason.Replace('_', ' ')}\".";
                    await emailService.SendAsync(StudioEmails.Build(owner, $"A payment is being disputed: invoice {invoice.Number}",
                        context.InvoiceWords("The client's bank is questioning ") + $"a payment of {StudioEmails.Money(dispute.AmountCents)} on invoice {invoice.Number}.{why}\n\n"
                        + $"Stripe has taken the amount out of your balance while it is looked at. You answer a dispute in your Stripe dashboard, not here.{by}", null, null)
                        // Two runs at once send the same email, and it leaves once
                        with { IdempotencyKey = $"invoice-dispute-{dispute.Id}" }, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "An owner couldn't be told that a payment of an invoice is disputed");
                }
            }
            return (seen, told.Count);
        }

        /// <summary>The pages made through the door that is there now. A sandbox page is never asked about with a live key.</summary>
        private Task<List<InvoiceCheckout>> OpenAsync(Invoice invoice, Guid? paymentId, CancellationToken cancellationToken)
        {
            var door = Door(invoice.IsTest);
            var (invoiceId, live, reachable) = (invoice.InvoiceId, door.IsLive, door.IsConfigured);
            return context.InvoiceCheckouts
                .Where(c => reachable && c.InvoiceId == invoiceId && c.Status == InvoiceCheckoutStatuses.Open && c.IsLive == live
                    && (paymentId == null || c.PaymentId == paymentId))
                .OrderBy(c => c.Attempt)
                .ToListAsync(cancellationToken);
        }

        /// <summary>Writes down that a page was paid. Nothing is saved here.</summary>
        private void Confirm(Invoice invoice, List<InvoicePayment> payments, InvoiceCheckout checkout, CheckoutState state)
        {
            var now = timeProvider.GetUtcNow();
            checkout.Status = InvoiceCheckoutStatuses.Paid;
            checkout.PaidAt = now;
            checkout.StripePaymentId = state.PaymentId;

            var payment = payments.FirstOrDefault(p => p.PaymentId == checkout.PaymentId);
            if (payment == null)
            {
                logger.LogCritical("Invoice {Number} was paid online ({Amount} cents) for a payment that is no longer part of it", invoice.Number, checkout.AmountCents);
                return;
            }

            if (payment.PaidAt != null && payment.Method != InvoicePaymentMethods.Online)
            {
                // Recorded by hand and then paid by card as well: the photographer has to see it to give one back
                logger.LogWarning("Invoice {Number}: a payment recorded by hand was also paid online", invoice.Number);
                payment.Note = $"Also recorded as paid by {payment.Method}. Check whether it was paid twice.";
            }
            else
            {
                payment.Note = null;
            }
            payment.PaidAt ??= now;
            payment.Method = InvoicePaymentMethods.Online;

            if (invoice.Status is InvoiceStatuses.Sent or InvoiceStatuses.Paid)
            {
                var allPaid = payments.All(p => p.PaidAt != null);
                invoice.Status = allPaid ? InvoiceStatuses.Paid : InvoiceStatuses.Sent;
                invoice.PaidAt = allPaid ? invoice.PaidAt ?? now : null;
            }
        }

        /// <summary>
        /// Tells the client their payment arrived and the photographer that it was made. The record is
        /// already saved: an email that can't be sent undoes nothing, and is only logged.
        /// </summary>
        private async Task SendPaidEmailsAsync(Invoice invoice, List<InvoicePayment> payments, InvoiceCheckout checkout, CancellationToken cancellationToken)
        {
            var siteName = multiTenantContextAccessor.SiteName();
            var amount = StudioEmails.Money(checkout.AmountCents);
            var owed = invoice.Total - Invoices.PaidOf(payments);
            var next = Next(payments);
            var remaining = next == null ? "The invoice is now paid in full."
                : $"{StudioEmails.Money(owed)} is still to pay. The next payment, {StudioEmails.Money(next.Amount)}, is due on {StudioEmails.Day(next.DueOn)}.";
            // A test invoice says so at the top of both emails; a real one paid with a sandbox key (a developer's machine) says it underneath
            var test = checkout.IsLive || invoice.IsTest ? string.Empty : "\n\nThis was a test payment: no money moved.";
            OutgoingEmail Marked(OutgoingEmail email) => invoice.IsTest ? TestMarks.Mark(email, TestMarks.InvoiceLine) : email;

            try
            {
                var owner = await context.OwnerAddressAsync(resendSettings.Value, cancellationToken);
                var site = await context.PrimaryUrlAsync(cancellationToken);
                if (!string.IsNullOrWhiteSpace(invoice.ClientEmail))
                {
                    EmailButton? button = null;
                    if (site != null && invoice.Status != InvoiceStatuses.Void)
                    {
                        var token = context.NewLink(ClientLinkKinds.Invoice, invoice.InvoiceId, timeProvider.GetUtcNow().AddDays(Invoice.DaysLinkWorks));
                        await context.SaveChangesAsync(cancellationToken);
                        button = new EmailButton("See the invoice", $"{site}{context.PagePath(StudioPartNames.Invoices)}#{token}");
                    }
                    await emailService.SendAsync(Marked(StudioEmails.Build(invoice.ClientEmail, $"Receipt for invoice {invoice.Number} from {siteName}",
                        $"Hi {StudioEmails.FirstName(invoice.ClientName ?? string.Empty)},\n\nThank you. Your payment of {amount} for {invoice.Title} has been received.\n\n{remaining}{test}",
                        button, owner, button == null ? null : "The link is only for you. Please don't forward it.")), cancellationToken);
                }

                if (!string.IsNullOrWhiteSpace(owner))
                {
                    var where = invoice.IsTest ? context.InvoiceWords("This is how you are told when a client pays; the invoice already shows it as paid.")
                        : "The money is in your Stripe account, and the invoice already shows it as paid.";
                    await emailService.SendAsync(Marked(StudioEmails.Build(owner, $"{invoice.ClientName} paid {amount} on invoice {invoice.Number}",
                        $"{invoice.ClientName} paid {amount} by card for invoice {invoice.Number}: {invoice.Title}.\n\n{remaining}\n\n{where}{test}",
                        null, invoice.ClientEmail)), cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                logger.LogError(ex, "Invoice {Number} was paid online and its emails couldn't be sent", invoice.Number);
            }
        }

        /// <summary>What the client's page needs to offer paying, added to the invoice as they see it</summary>
        public async Task<ClientInvoiceModel> OfferAsync(ClientInvoiceModel model, Invoice invoice, List<InvoicePayment> payments, CancellationToken cancellationToken)
        {
            var next = Next(payments);
            if (invoice.Status != InvoiceStatuses.Sent || next == null || !Payable(next.Amount))
            {
                return model;
            }

            var mode = await ModeAsync(invoice.IsTest, cancellationToken);
            return mode == InvoiceOnlineModes.Off ? model : model with { PayOnline = true, PayAmount = next.Amount, PayTest = mode == InvoiceOnlineModes.Test };
        }
    }

    internal static class InvoiceOnline
    {
        /// <summary>The invoice as the photographer sees it, with whether their clients can pay it online</summary>
        public static async Task<InvoiceModel> WithOnlineAsync(this Task<InvoiceModel> model, InvoicePayments? online, CancellationToken cancellationToken) =>
            online == null ? await model : await WithOnlineAsync(await model, online, cancellationToken);

        private static async Task<InvoiceModel> WithOnlineAsync(InvoiceModel model, InvoicePayments online, CancellationToken cancellationToken) =>
            model with { OnlinePayments = await online.ModeAsync(model.IsTest, cancellationToken) };
    }

    // ---- The client's side. No sign-in: the link's token is the key, and it pays one invoice.

    /// <summary>
    /// The client pressed Pay. Answers with where to pay the next payment that is due: the page already open
    /// for it, or a new one. Pressing twice never makes two pages that can both be paid.
    /// </summary>
    public record StartClientInvoicePaymentCommand(string? Token) : IRequest<ClientInvoicePayModel>
    {
        public override string ToString() => nameof(StartClientInvoicePaymentCommand);
    }

    public class StartClientInvoicePaymentCommandHandler(ElysianContext context, InvoicePayments online, PaymentConnections connections, IPaymentGateway gateway,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider, ILogger<StartClientInvoicePaymentCommandHandler> logger)
        : IRequestHandler<StartClientInvoicePaymentCommand, ClientInvoicePayModel>
    {
        /// <summary>Added to the address the client comes back to, so the page can say thank you. It proves nothing.</summary>
        public const string PaidParameter = "paid";

        public async Task<ClientInvoicePayModel> Handle(StartClientInvoicePaymentCommand request, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var id = await context.LinkedAsync(ClientLinkKinds.Invoice, request.Token, now, cancellationToken) ?? throw new NotFoundException(OpenClientInvoiceCommandHandler.Gone);
            var invoice = await context.Invoices.FirstOrDefaultAsync(i => i.InvoiceId == id, cancellationToken);
            if (invoice == null || invoice.Status is InvoiceStatuses.Draft or InvoiceStatuses.Void)
            {
                throw new NotFoundException(OpenClientInvoiceCommandHandler.Gone);
            }
            var payments = await context.PaymentsAsync(invoice.InvoiceId, cancellationToken);
            var siteName = multiTenantContextAccessor.SiteName();

            async Task<ClientInvoicePayModel> Answer(string? url) => new(url,
                await online.OfferAsync(await context.ToClientInvoiceAsync(invoice, siteName, cancellationToken), invoice, payments, cancellationToken));

            Dictionary<Guid, string> open;
            try
            {
                // It may have been paid already, on a page opened earlier
                open = await online.SettleAsync(invoice, payments, cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogWarning(ex, "Stripe couldn't be asked about an invoice before taking a payment for it");
                return await Answer(null);
            }

            var next = InvoicePayments.Next(payments);
            if (invoice.Status != InvoiceStatuses.Sent || next == null || !InvoicePayments.Payable(next.Amount))
            {
                return await Answer(null);
            }
            if (open.TryGetValue(next.PaymentId, out var already))
            {
                return await Answer(already);
            }

            var account = await online.AccountAsync(invoice.IsTest, cancellationToken);
            var door = invoice.IsTest ? connections.Gateway(true) : gateway;
            var site = await context.PrimaryUrlAsync(cancellationToken);
            if (account == null || site == null)
            {
                return await Answer(null);
            }

            var expires = now.AddMinutes(InvoicePayments.PayMinutes);
            var attempt = await context.InvoiceCheckouts.CountAsync(c => c.PaymentId == next.PaymentId, cancellationToken);
            var which = payments.Count == 1 ? "Payment in full" : $"Payment {payments.OrderBy(p => p.Position).ToList().IndexOf(next) + 1} of {payments.Count}";

            // Named by the business alone on a shop's: its title may repeat what a customer wrote
            var title = invoice.IsShops() ? $"Invoice {invoice.Number} from {siteName}" : $"Invoice {invoice.Number}: {invoice.Title}";
            var fee = invoice.FeeFor(payments, next);

            CheckoutPage page;
            try
            {
                // The link's token is in neither address: the page keeps it for the tab while the client is away
                page = await door.CreateCheckoutAsync(new NewCheckout(account.StripeAccountId, next.PaymentId, connections.Tenant.Identifier!,
                    (int)next.Amount, title, $"{which}, to {siteName}", invoice.ClientEmail,
                    $"{site}{context.PagePath(StudioPartNames.Invoices)}?{PaidParameter}=1", $"{site}{context.PagePath(StudioPartNames.Invoices)}", expires, attempt, NewCheckout.InvoicePurpose, invoice.IsTest, fee), cancellationToken);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogError(ex, "Stripe wouldn't start a payment for invoice {Number}", invoice.Number);
                return await Answer(null);
            }

            var checkout = new InvoiceCheckout
            {
                InvoiceCheckoutId = Guid.NewGuid(),
                InvoiceId = invoice.InvoiceId,
                PaymentId = next.PaymentId,
                AmountCents = next.Amount,
                ApplicationFeeCents = fee,
                IsLive = door.IsLive,
                IsTest = invoice.IsTest,
                StripeAccountId = account.StripeAccountId,
                CheckoutSessionId = page.Id,
                Status = InvoiceCheckoutStatuses.Open,
                Attempt = attempt,
                ExpiresAt = expires,
            };
            context.InvoiceCheckouts.Add(checkout);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                context.Entry(checkout).State = EntityState.Detached;

                // The button pressed twice at once: both asked Stripe for the same page, and the other one's record is the record
                if (await context.InvoiceCheckouts.AnyAsync(c => c.CheckoutSessionId == page.Id, cancellationToken))
                {
                    return await Answer(page.Url);
                }

                logger.LogError(ex, "A page to pay invoice {Number} on couldn't be recorded", invoice.Number);
                try
                {
                    // Nothing here would know of a payment made on that page, so it must not be payable
                    await door.ExpireCheckoutAsync(account.StripeAccountId, page.Id, cancellationToken);
                }
                catch (Exception closing) when (closing is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    logger.LogCritical(closing, "A checkout with no record here couldn't be closed and can still be paid until it expires");
                }
                return await Answer(null);
            }

            return await Answer(page.Url);
        }
    }

    /// <summary>
    /// Runs when Stripe says a payment on the site's account was refunded: asks about each recent card
    /// payment of an invoice, so it doesn't matter which refund the event was about.
    /// </summary>
    public record CheckInvoiceRefundsCommand : IRequest<string>;

    public class CheckInvoiceRefundsCommandHandler(InvoicePayments online) : IRequestHandler<CheckInvoiceRefundsCommand, string>
    {
        public async Task<string> Handle(CheckInvoiceRefundsCommand request, CancellationToken cancellationToken)
        {
            var (asked, changed, failed) = await online.CheckRefundsAsync(null, cancellationToken);
            if (failed > 0)
            {
                // Thrown so the queue runs it again; what was learned is already saved
                throw new PaymentGatewayException($"{failed} of {asked} invoice payment(s) couldn't be checked for refunds.");
            }
            return $"{asked} invoice payment(s) checked, {changed} changed";
        }
    }

    /// <summary>
    /// Asks Stripe about every page a site's clients have open to pay an invoice on. Run when Stripe says
    /// something happened on the site's account, and by the quarter-hourly sweep in case it never said.
    /// </summary>
    public record SettleInvoicePaymentsCommand : IRequest<string>;

    public class SettleInvoicePaymentsCommandHandler(ElysianContext context, InvoicePayments online, IPaymentGateway gateway,
        ILogger<SettleInvoicePaymentsCommandHandler> logger) : IRequestHandler<SettleInvoicePaymentsCommand, string>
    {
        public async Task<string> Handle(SettleInvoicePaymentsCommand request, CancellationToken cancellationToken)
        {
            // A test page is always a sandbox one, whatever key the platform itself runs on; settling asks through its own door
            var invoiceIds = await context.InvoiceCheckouts
                .Where(c => c.Status == InvoiceCheckoutStatuses.Open && (c.IsTest || c.IsLive == gateway.IsLive))
                .Select(c => c.InvoiceId).Distinct().Take(200).ToListAsync(cancellationToken);

            var (settled, failed) = (0, 0);
            foreach (var invoiceId in invoiceIds)
            {
                try
                {
                    var invoice = await context.Invoices.FirstOrDefaultAsync(i => i.InvoiceId == invoiceId, cancellationToken);
                    if (invoice == null)
                    {
                        continue;
                    }
                    await online.SettleAsync(invoice, await context.PaymentsAsync(invoiceId, cancellationToken), cancellationToken);
                    settled++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    failed++;
                    logger.LogWarning(ex, "An invoice's payments couldn't be settled with Stripe");
                }
            }
            await online.CatchUpDeskAsync(cancellationToken);
            return $"Asked about {settled} invoices, {failed} failed";
        }
    }
}
