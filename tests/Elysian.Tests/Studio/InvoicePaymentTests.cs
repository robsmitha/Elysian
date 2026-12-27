using Elysian.Application.Exceptions;
using Elysian.Application.Features.Contracts;
using Elysian.Application.Features.Invoices;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Studio.Commands;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Studio
{
    /// <summary>Paying an invoice by card on the site: who is offered it, that it is never paid twice, and what is written down</summary>
    public class InvoicePaymentTests : IDisposable
    {
        private const string Site = "https://friend.example.com";

        private readonly TestHost host = new();
        private readonly FakePaymentGateway gateway = new();
        private readonly StripeSettings stripe = new() { SecretKey = "sk_test_placeholder", AdminAppUrl = "https://manage.example.com", Tenants = "test", SandboxAccountId = FakePaymentGateway.PracticeAccount };
        private readonly FakePaymentGateway sandbox = FakePaymentGateway.Sandbox();

        /// <summary>The site as the request sees it: live for payments unless a test puts it in sandbox</summary>
        private Finbuckle.MultiTenant.Abstractions.IMultiTenantContextAccessor<ElysianTenantInfo>? asSite;
        private Finbuckle.MultiTenant.Abstractions.IMultiTenantContextAccessor<ElysianTenantInfo> SiteNow => asSite ?? host.TenantAccessor;

        /// <summary>Puts the site's payments in sandbox, as a new site's are</summary>
        private void InSandbox() => asSite = TestHost.InSandbox();
        private readonly List<OutgoingEmail> sent = [];
        private readonly Mock<IEmailService> email = new();
        private readonly Mock<ITenantSettings<ResendSettings>> resend = new();
        private DateTimeOffset now = new(2026, 12, 14, 15, 0, 0, TimeSpan.Zero);

        public InvoicePaymentTests()
        {
            email.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Callback<OutgoingEmail, CancellationToken>((message, _) => sent.Add(message)).ReturnsAsync("id");
            resend.Setup(r => r.Value).Returns(new ResendSettings { ToEmailAddress = "owner@example.com" });
            host.Context.TenantDomains.Add(new TenantDomain { Host = "friend.example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
            host.Context.PaymentAccounts.Add(new PaymentAccount { StripeAccountId = "acct_1", CanTakePayments = true, ReadyAt = now });
            host.Context.SaveChanges();
        }

        public void Dispose() => host.Dispose();

        private TimeProvider Clock()
        {
            var clock = new Mock<TimeProvider>();
            clock.Setup(c => c.GetUtcNow()).Returns(() => now);
            return clock.Object;
        }

        private PaymentConnections Connections() => new(host.Context, gateway, Options.Create(stripe), SiteNow, Clock(), new FakePaymentGateways(gateway, sandbox));

        private InvoicePayments Online() => new(host.Context, gateway, Connections(), email.Object, resend.Object, host.TenantAccessor, Clock(), NullLogger<InvoicePayments>.Instance);

        private Task<ClientInvoicePayModel> Pay(string token) =>
            new StartClientInvoicePaymentCommandHandler(host.Context, Online(), Connections(), gateway, host.TenantAccessor, Clock(),
                NullLogger<StartClientInvoicePaymentCommandHandler>.Instance).Handle(new StartClientInvoicePaymentCommand(token), CancellationToken.None);

        private Task<ClientInvoiceModel> Open(string token) =>
            new OpenClientInvoiceCommandHandler(host.Context, host.TenantAccessor, Clock(), Online()).Handle(new OpenClientInvoiceCommand(token), CancellationToken.None);

        /// <summary>An invoice that is out, in two payments of $100 and $350, and the token of its link</summary>
        private async Task<(Invoice Invoice, string Token)> SentInvoice(params long[] amounts)
        {
            amounts = amounts.Length == 0 ? [10_000, 35_000] : amounts;
            var contact = new StudioContact { ContactId = Guid.NewGuid(), Name = "Ana Lima", Email = "ana@example.com", Status = "client", Source = "manual" };
            var invoice = new Invoice
            {
                InvoiceId = Guid.NewGuid(), Number = host.Context.Invoices.Count() + 1, ContactId = contact.ContactId, Title = "Family portraits",
                LinesJson = """[{"description":"Session","quantity":1,"unitAmount":45000}]""", Total = amounts.Sum(), Status = InvoiceStatuses.Sent,
                ClientName = "Ana Lima", ClientEmail = "ana@example.com", SentAt = now,
            };
            host.Context.StudioContacts.Add(contact);
            host.Context.Invoices.Add(invoice);
            for (var i = 0; i < amounts.Length; i++)
            {
                host.Context.InvoicePayments.Add(new InvoicePayment
                {
                    PaymentId = Guid.NewGuid(), InvoiceId = invoice.InvoiceId, Position = i, DueOn = new DateOnly(2026, 12, 20).AddDays(30 * i), Amount = amounts[i],
                });
            }
            var token = host.Context.NewLink(ClientLinkKinds.Invoice, invoice.InvoiceId, now.AddDays(30));
            await host.Context.SaveChangesAsync();
            return (invoice, token);
        }

        [Fact]
        public async Task A_test_invoice_is_numbered_apart_goes_only_to_the_owner_and_is_paid_in_the_sandbox()
        {
            // Real invoices are there already: number 1 and 2
            var (real, _) = await SentInvoice();
            await SentInvoice();

            // A live site makes none
            var live = await Assert.ThrowsAsync<ConflictException>(() => CreateTest());
            Assert.Equal(InvoicePayments.NotInSandbox, live.Message);

            InSandbox();
            var draft = await CreateTest();
            Assert.Equal((1, true, InvoicePayments.TestClientName, Guid.Empty), (draft.Number, draft.IsTest, draft.ClientName, draft.ContactId));
            Assert.Equal(2, (await CreateTest()).Number);
            // And a real one made now takes the next real number
            Assert.Equal(3, (await new CreateInvoiceCommandHandler(host.Context, null, Online())
                .Handle(new CreateInvoiceCommand(real.ContactId, null, "Portraits"), CancellationToken.None)).Number);

            await new UpdateInvoiceCommandHandler(host.Context).Handle(new UpdateInvoiceCommand(draft.InvoiceId, "A practice run", null,
                [new("Session", 1, 20_000)], [new("2027-01-09", 20_000)]), CancellationToken.None);
            sent.Clear();
            var out_ = await new SendInvoiceCommandHandler(host.Context, email.Object, resend.Object, host.TenantAccessor, Clock(), null, Online())
                .Handle(new SendInvoiceCommand(draft.InvoiceId), CancellationToken.None);

            // To the owner, and marked
            Assert.Equal((InvoiceStatuses.Sent, "owner@example.com", true), (out_.Status, out_.ClientEmail, out_.IsTest));
            var mail = Assert.Single(sent);
            Assert.Equal("owner@example.com", mail.To);
            Assert.StartsWith(TestMarks.SubjectPrefix, mail.Subject);
            Assert.StartsWith(TestMarks.InvoiceLine, mail.TextBody);
            var token = mail.TextBody![(mail.TextBody.IndexOf("/client/invoice#", StringComparison.Ordinal) + 16)..][..43];

            // Opened and paid: in the sandbox, into the practice account
            var opened = await Open(token);
            Assert.Equal((true, true, true), (opened.IsTest, opened.PayOnline, opened.PayTest));
            Assert.Equal($"https://checkout.stripe.com/c/pay/{FakePaymentGateway.SandboxPrefix}1", (await Pay(token)).Url);
            Assert.Empty(gateway.Checkouts);
            var page = Assert.Single(sandbox.Checkouts);
            Assert.Equal((FakePaymentGateway.PracticeAccount, true, "test"), (page.AccountId, page.Test, page.TenantIdentifier));
            var row = await host.Context.InvoiceCheckouts.SingleAsync();
            Assert.Equal((true, false, FakePaymentGateway.PracticeAccount), (row.IsTest, row.IsLive, row.StripeAccountId));

            sent.Clear();
            sandbox.CheckoutStates[$"{FakePaymentGateway.SandboxPrefix}1"] = CheckoutStatus.Paid;
            Assert.Equal(InvoiceStatuses.Paid, (await Open(token)).Status);
            Assert.Equal(2, sent.Count);
            Assert.All(sent, m =>
            {
                Assert.Equal("owner@example.com", m.To);
                Assert.StartsWith(TestMarks.SubjectPrefix, m.Subject);
            });

            // The list: test invoices are marked, and never counted as money owed or taken
            var list = await new GetInvoicesQueryHandler(host.Context, Online()).Handle(new GetInvoicesQuery(), CancellationToken.None);
            Assert.True(list.CanTest);
            Assert.Equal(2, list.Items.Count(i => i.IsTest));
            Assert.Equal(90_000, list.Outstanding);

            // Removed: every test invoice and what hangs off it, and no real one
            var removed = await new RemoveTestInvoicesCommandHandler(new TestCleanup(host.Context, Connections(), NullLogger<TestCleanup>.Instance))
                .Handle(new RemoveTestInvoicesCommand(), CancellationToken.None);
            Assert.Equal(2, removed.Invoices);
            Assert.Equal(3, await host.Context.Invoices.CountAsync());
            Assert.DoesNotContain(await host.Context.Invoices.ToListAsync(), i => i.IsTest);
            Assert.Empty(await host.Context.InvoiceCheckouts.ToListAsync());
            Assert.DoesNotContain(await host.Context.ClientLinks.ToListAsync(), l => l.RefId == draft.InvoiceId);
        }

        [Fact]
        public async Task A_test_invoice_is_not_sent_when_there_is_no_owner_to_send_it_to_and_a_real_one_is_never_paid_in_the_sandbox()
        {
            InSandbox();
            var draft = await CreateTest();
            await new UpdateInvoiceCommandHandler(host.Context).Handle(new UpdateInvoiceCommand(draft.InvoiceId, "A practice run", null,
                [new("Session", 1, 20_000)], [new("2027-01-09", 20_000)]), CancellationToken.None);
            resend.Setup(r => r.Value).Returns(new ResendSettings());

            var none = await Assert.ThrowsAsync<ConflictException>(() =>
                new SendInvoiceCommandHandler(host.Context, email.Object, resend.Object, host.TenantAccessor, Clock(), null, Online())
                    .Handle(new SendInvoiceCommand(draft.InvoiceId), CancellationToken.None));
            Assert.Equal(InvoicePayments.NoOwnerAddress, none.Message);
            Assert.Empty(sent);

            // A real invoice on a site in sandbox: its client sees it and is offered no card payment at all
            var (_, token) = await SentInvoice();
            Assert.False((await Open(token)).PayOnline);
            Assert.Null((await Pay(token)).Url);
            Assert.Empty(sandbox.Checkouts);
            Assert.Empty(gateway.Checkouts);
        }

        private Task<InvoiceModel> CreateTest() =>
            new CreateInvoiceCommandHandler(host.Context, null, Online()).Handle(new CreateInvoiceCommand(Guid.Empty, null, "A practice run", Test: true), CancellationToken.None);

        [Fact]
        public async Task A_client_is_offered_paying_only_where_the_site_s_public_is_asked_for_payments()
        {
            var (_, token) = await SentInvoice();

            var offered = await Open(token);
            Assert.True(offered.PayOnline);
            Assert.Equal(10_000, offered.PayAmount);
            // A sandbox key: the page says so, and no money moves
            Assert.True(offered.PayTest);
            Assert.Equal(InvoiceOnlineModes.Test, await Online().ModeAsync(test: false, CancellationToken.None));
            gateway.IsLive = true;
            host.Context.PaymentAccounts.Add(new PaymentAccount { StripeAccountId = "acct_live", IsLive = true, CanTakePayments = true, ReadyAt = now });
            await host.Context.SaveChangesAsync();
            Assert.False((await Open(token)).PayTest);
            Assert.Equal(InvoiceOnlineModes.Live, await Online().ModeAsync(test: false, CancellationToken.None));
            gateway.IsLive = false;

            // Offered payments, but not yet switched on for the public: its clients see an invoice and no button
            InSandbox();
            Assert.False((await Open(token)).PayOnline);
            Assert.Null((await Pay(token)).Url);
            Assert.Empty(gateway.Checkouts);
            Assert.Empty(sandbox.Checkouts);
            asSite = null;

            // An account that can't take a payment right now, and no key at all
            var account = await host.Context.PaymentAccounts.FirstAsync(a => !a.IsLive);
            account.CanTakePayments = false;
            await host.Context.SaveChangesAsync();
            Assert.False((await Open(token)).PayOnline);
            Assert.Null((await Pay(token)).Url);
            account.CanTakePayments = true;
            await host.Context.SaveChangesAsync();
            gateway.IsConfigured = false;
            Assert.False((await Open(token)).PayOnline);
            Assert.Empty(gateway.Checkouts);

            // A handler with no payments wired in is the invoice as it always was
            var plain = await new OpenClientInvoiceCommandHandler(host.Context, host.TenantAccessor, Clock()).Handle(new OpenClientInvoiceCommand(token), CancellationToken.None);
            Assert.False(plain.PayOnline);
        }

        [Fact]
        public async Task Pressing_pay_makes_one_page_for_the_next_payment_and_pressing_again_returns_it()
        {
            var (invoice, token) = await SentInvoice();

            var first = await Pay(token);
            Assert.Equal("https://checkout.stripe.com/c/pay/cs_test_1", first.Url);
            var asked = Assert.Single(gateway.Checkouts);
            Assert.Equal(("acct_1", 10_000, "test", "ana@example.com"), (asked.AccountId, asked.AmountCents, asked.TenantIdentifier, asked.CustomerEmail));
            Assert.Equal($"Invoice {invoice.Number}: Family portraits", asked.Title);
            Assert.Equal("Payment 1 of 2, to Test App", asked.Description);
            // The link's token is in neither address, and nothing of a client's is in what is logged
            Assert.Equal(($"{Site}/client/invoice?paid=1", $"{Site}/client/invoice"), (asked.SuccessUrl, asked.CancelUrl));
            Assert.DoesNotContain(token, asked.SuccessUrl + asked.CancelUrl);
            Assert.DoesNotContain(token, new StartClientInvoicePaymentCommand(token).ToString());
            Assert.Equal(now.AddMinutes(InvoicePayments.PayMinutes), asked.ExpiresAt);
            // Named apart from a booking's deposit at Stripe
            Assert.StartsWith("invoice-", StripePaymentGateway.IdempotencyKey(asked));
            var options = StripePaymentGateway.CheckoutOptions(asked);
            Assert.Equal(asked.BookingId.ToString(), options.Metadata["invoicePayment"]);
            Assert.False(options.Metadata.ContainsKey("booking"));

            var row = await host.Context.InvoiceCheckouts.SingleAsync();
            Assert.Equal((InvoiceCheckoutStatuses.Open, 0, 10_000L, false, "acct_1"), (row.Status, row.Attempt, row.AmountCents, row.IsLive, row.StripeAccountId));

            // Again, and from the invoice opened again: the same page, and no second one
            Assert.Equal(first.Url, (await Pay(token)).Url);
            Assert.True((await Open(token)).PayOnline);
            Assert.Single(gateway.Checkouts);
            Assert.Equal(1, await host.Context.InvoiceCheckouts.CountAsync());

            // It ran out unpaid: the next press makes a new page, which Stripe sees as a new one
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Expired;
            Assert.Equal("https://checkout.stripe.com/c/pay/cs_test_2", (await Pay(token)).Url);
            Assert.Equal([InvoiceCheckoutStatuses.Expired, InvoiceCheckoutStatuses.Open], await host.Context.InvoiceCheckouts.OrderBy(c => c.Attempt).Select(c => c.Status).ToListAsync());
            Assert.Equal(1, gateway.Checkouts[1].Attempt);
        }

        [Fact]
        public async Task A_paid_page_pays_its_payment_once_and_tells_both_sides()
        {
            var (invoice, token) = await SentInvoice();
            await Pay(token);
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Paid;
            now = now.AddMinutes(5);

            // Coming back from Stripe is opening the invoice again
            var back = await Open(token);
            Assert.Equal((10_000L, InvoiceStatuses.Sent), (back.Paid, back.Status));
            Assert.Equal([true, false], back.Payments.Select(p => p.Paid));
            // The second payment is now the one offered
            Assert.Equal((true, 35_000L), (back.PayOnline, back.PayAmount));

            var payments = await host.Context.InvoicePayments.OrderBy(p => p.Position).ToListAsync();
            Assert.Equal((InvoicePaymentMethods.Online, now), (payments[0].Method, payments[0].PaidAt));
            Assert.Null(payments[1].PaidAt);
            var row = await host.Context.InvoiceCheckouts.SingleAsync();
            Assert.Equal((InvoiceCheckoutStatuses.Paid, "pi_cs_test_1"), (row.Status, row.StripePaymentId));

            Assert.Equal(2, sent.Count);
            Assert.Equal(("ana@example.com", $"Receipt for invoice {invoice.Number} from Test App"), (sent[0].To, sent[0].Subject));
            Assert.Contains("Your payment of $100.00 for Family portraits has been received.", sent[0].TextBody);
            Assert.Contains("$350.00 is still to pay.", sent[0].TextBody);
            Assert.Contains("This was a test payment: no money moved.", sent[0].TextBody);
            Assert.Contains($"{Site}/client/invoice#", sent[0].TextBody);
            Assert.Equal(("owner@example.com", $"Ana Lima paid $100.00 on invoice {invoice.Number}"), (sent[1].To, sent[1].Subject));

            // Told again, by Stripe's event and by the sweep: nothing changes and nobody is written to twice
            var settle = new SettleInvoicePaymentsCommandHandler(host.Context, Online(), gateway, NullLogger<SettleInvoicePaymentsCommandHandler>.Instance);
            Assert.Equal("Asked about 0 invoices, 0 failed", await settle.Handle(new SettleInvoicePaymentsCommand(), CancellationToken.None));
            await Open(token);
            Assert.Equal(2, sent.Count);

            // The photographer can't take back what a card paid
            var record = new RecordInvoicePaymentCommandHandler(host.Context, Clock(), null, Online());
            var refused = await Assert.ThrowsAsync<ConflictException>(() => record.Handle(
                new RecordInvoicePaymentCommand(invoice.InvoiceId, payments[0].PaymentId, false, null, null), CancellationToken.None));
            Assert.Equal(RecordInvoicePaymentCommandHandler.PaidOnline, refused.Message);
            Assert.DoesNotContain(InvoicePaymentMethods.Online, InvoicePaymentMethods.All);

            // The last payment, paid online, pays the invoice
            await Pay(token);
            gateway.CheckoutStates["cs_test_2"] = CheckoutStatus.Paid;
            Assert.Equal("Asked about 1 invoices, 0 failed", await settle.Handle(new SettleInvoicePaymentsCommand(), CancellationToken.None));
            var paid = await Open(token);
            Assert.Equal((InvoiceStatuses.Paid, 45_000L, false), (paid.Status, paid.Paid, paid.PayOnline));
            Assert.Contains("The invoice is now paid in full.", sent[2].TextBody);
            Assert.Null((await Pay(token)).Url);
        }

        [Fact]
        public async Task The_sweep_asks_about_open_pages_and_an_owner_looking_does_too()
        {
            var (invoice, token) = await SentInvoice();
            await Pay(token);
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Paid;

            var seen = await new GetInvoiceQueryHandler(host.Context, null, Online()).Handle(new GetInvoiceQuery(invoice.InvoiceId), CancellationToken.None);
            Assert.Equal((10_000L, InvoiceOnlineModes.Test), (seen.Paid, seen.OnlinePayments));
            Assert.Equal(InvoicePaymentMethods.Online, seen.Payments[0].Method);

            // Stripe not answering leaves the invoice readable, as it was last known
            await Pay(token);
            gateway.FailCheckoutReads = true;
            Assert.Equal(10_000L, (await Open(token)).Paid);
            Assert.Equal(10_000L, (await new GetInvoiceQueryHandler(host.Context, null, Online()).Handle(new GetInvoiceQuery(invoice.InvoiceId), CancellationToken.None)).Paid);
            Assert.Null((await Pay(token)).Url);
            gateway.FailCheckoutReads = false;

            // Without payments wired in, the photographer's view says they are off
            Assert.Equal(InvoiceOnlineModes.Off, (await new GetInvoiceQueryHandler(host.Context).Handle(new GetInvoiceQuery(invoice.InvoiceId), CancellationToken.None)).OnlinePayments);

            // Stripe's event for a checkout queues both jobs, and the catalogue has the second for sites with the Clients add-on
            var job = TenantJobCatalog.All.Single(j => j.Key == TenantJobCatalog.InvoicePaymentSettle);
            Assert.Equal(ModuleNames.Studio, job.Module);
            Assert.IsType<SettleInvoicePaymentsCommand>(job.CreateRequest());
        }

        [Fact]
        public async Task Recording_by_hand_or_withdrawing_first_closes_the_page_a_client_may_be_paying_on()
        {
            var (invoice, token) = await SentInvoice();
            var payments = await host.Context.InvoicePayments.OrderBy(p => p.Position).ToListAsync();
            var record = new RecordInvoicePaymentCommandHandler(host.Context, Clock(), null, Online());
            await Pay(token);

            // Recorded as cash: the page is closed, so the card can't pay it as well
            var byHand = await record.Handle(new RecordInvoicePaymentCommand(invoice.InvoiceId, payments[0].PaymentId, true, InvoicePaymentMethods.Cash, null), CancellationToken.None);
            Assert.Equal(InvoicePaymentMethods.Cash, byHand.Payments[0].Method);
            Assert.Equal(["cs_test_1"], gateway.Expired);
            Assert.Equal(InvoiceCheckoutStatuses.Expired, (await host.Context.InvoiceCheckouts.SingleAsync()).Status);

            // The client paid in the moment before it was closed: the card payment is what is recorded
            await Pay(token);
            gateway.PayOnExpire = true;
            var raced = await record.Handle(new RecordInvoicePaymentCommand(invoice.InvoiceId, payments[1].PaymentId, true, InvoicePaymentMethods.Check, "No. 12"), CancellationToken.None);
            Assert.Equal((InvoicePaymentMethods.Online, InvoiceStatuses.Paid), (raced.Payments[1].Method, raced.Status));
            Assert.Null(raced.Payments[1].Note);
            gateway.PayOnExpire = false;

            // Withdrawing closes every page; Stripe not answering stops it, since a page could still be paid
            var (other, otherToken) = await SentInvoice(5_000);
            await Pay(otherToken);
            var withdraw = new VoidInvoiceCommandHandler(host.Context, Clock(), null, Online());
            gateway.FailCheckoutReads = true;
            var busy = await Assert.ThrowsAsync<ConflictException>(() => withdraw.Handle(new VoidInvoiceCommand(other.InvoiceId), CancellationToken.None));
            Assert.Equal(InvoicePayments.Busy, busy.Message);
            Assert.Equal(InvoiceStatuses.Sent, (await host.Context.Invoices.SingleAsync(i => i.InvoiceId == other.InvoiceId)).Status);
            gateway.FailCheckoutReads = false;
            Assert.Equal(InvoiceStatuses.Void, (await withdraw.Handle(new VoidInvoiceCommand(other.InvoiceId), CancellationToken.None)).Status);
            Assert.Equal(InvoiceCheckoutStatuses.Expired, (await host.Context.InvoiceCheckouts.SingleAsync(c => c.InvoiceId == other.InvoiceId)).Status);
            await Assert.ThrowsAsync<NotFoundException>(() => Pay(otherToken));

            // Paid in the moment it was being withdrawn, and that was all of it: there is nothing left to withdraw
            var (last, lastToken) = await SentInvoice(5_000);
            await Pay(lastToken);
            gateway.PayOnExpire = true;
            await Assert.ThrowsAsync<ConflictException>(() => withdraw.Handle(new VoidInvoiceCommand(last.InvoiceId), CancellationToken.None));
            Assert.Equal(InvoiceStatuses.Paid, (await host.Context.Invoices.SingleAsync(i => i.InvoiceId == last.InvoiceId)).Status);
        }

        [Fact]
        public async Task An_amount_a_card_cannot_pay_a_link_that_is_no_good_and_another_site_s_invoice_are_all_refused()
        {
            // Under Stripe's least, and over its most
            var (_, small) = await SentInvoice(49);
            Assert.False((await Open(small)).PayOnline);
            Assert.Null((await Pay(small)).Url);
            Assert.False(InvoicePayments.Payable(InvoicePayments.MaxCents + 1));
            Assert.True(InvoicePayments.Payable(InvoicePayments.MinCents));
            Assert.Empty(gateway.Checkouts);

            await Assert.ThrowsAsync<NotFoundException>(() => Pay("not-a-token"));
            await Assert.ThrowsAsync<NotFoundException>(() => Pay(Elysian.Application.Features.Payments.BookingLinkTokens.New()));

            // A draft has no page to pay on, even with a link
            var (draft, draftToken) = await SentInvoice(5_000);
            draft.Status = InvoiceStatuses.Draft;
            await host.Context.SaveChangesAsync();
            await Assert.ThrowsAsync<NotFoundException>(() => Pay(draftToken));

            // Another site can't pay, or see, this site's invoice with its link
            var (mine, token) = await SentInvoice(5_000);
            var (other, accessor) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Another Site" });
            var theirs = new PaymentConnections(other, gateway, Options.Create(stripe), accessor, Clock());
            var online = new InvoicePayments(other, gateway, theirs, email.Object, resend.Object, accessor, Clock(), NullLogger<InvoicePayments>.Instance);
            await Assert.ThrowsAsync<NotFoundException>(() => new StartClientInvoicePaymentCommandHandler(other, online, theirs, gateway, accessor, Clock(),
                NullLogger<StartClientInvoicePaymentCommandHandler>.Instance).Handle(new StartClientInvoicePaymentCommand(token), CancellationToken.None));
            await Pay(token);
            Assert.Empty(await other.InvoiceCheckouts.ToListAsync());
            Assert.Equal(mine.InvoiceId, (await host.Context.InvoiceCheckouts.SingleAsync()).InvoiceId);
        }

        [Fact]
        public async Task The_quarter_hourly_sweep_settles_pages_stripe_never_spoke_of()
        {
            var (_, token) = await SentInvoice();
            await Pay(token);
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Paid;

            var sender = new Mock<MediatR.ISender>();
            sender.Setup(s => s.Send(It.IsAny<SettleInvoicePaymentsCommand>(), It.IsAny<CancellationToken>()))
                .Returns(() => new SettleInvoicePaymentsCommandHandler(host.Context, Online(), gateway, NullLogger<SettleInvoicePaymentsCommandHandler>.Instance)
                    .Handle(new SettleInvoicePaymentsCommand(), CancellationToken.None));
            var sweep = new Elysian.Application.Features.Studio.StudioEmailSweep(host.Context, email.Object, resend.Object, host.TenantAccessor, Clock(),
                NullLogger<Elysian.Application.Features.Studio.StudioEmailSweep>.Instance);
            var said = await new RunStudioSweepCommandHandler(sweep, host.Context, Clock(), sender.Object).Handle(new RunStudioSweepCommand(), CancellationToken.None);

            Assert.EndsWith("; Asked about 1 invoices, 0 failed", said);
            Assert.Equal(10_000L, (await Open(token)).Paid);
        }

        [Fact]
        public async Task A_refund_made_in_Stripe_shows_beside_the_payment_and_un_pays_nothing()
        {
            var (invoice, token) = await SentInvoice();
            await Pay(token);
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Paid;
            await Open(token);
            var refunds = new CheckInvoiceRefundsCommandHandler(Online());

            // Nothing given back yet
            Assert.Equal("1 invoice payment(s) checked, 0 changed", await refunds.Handle(new CheckInvoiceRefundsCommand(), CancellationToken.None));

            gateway.Refunds["pi_cs_test_1"] = 4_000;
            Assert.Equal("1 invoice payment(s) checked, 1 changed", await refunds.Handle(new CheckInvoiceRefundsCommand(), CancellationToken.None));
            var checkout = await host.Context.InvoiceCheckouts.SingleAsync();
            Assert.Equal((4_000L, now), (checkout.RefundedCents, checkout.RefundedAt));

            var seen = await new GetInvoiceQueryHandler(host.Context, null, Online()).Handle(new GetInvoiceQuery(invoice.InvoiceId), CancellationToken.None);
            Assert.Equal((4_000L, 10_000L, InvoiceStatuses.Sent), (seen.Refunded, seen.Paid, seen.Status));
            Assert.Equal([4_000L, 0L], seen.Payments.Select(p => p.Refunded));
            // The client sees it too, and the payment still reads as paid
            var theirs = (await Open(token)).Payments[0];
            Assert.Equal((true, 4_000L), (theirs.Paid, theirs.Refunded));

            // The photographer opening the invoice is a reason to ask, in case Stripe never said
            gateway.Refunds["pi_cs_test_1"] = 10_000;
            seen = await new GetInvoiceQueryHandler(host.Context, null, Online()).Handle(new GetInvoiceQuery(invoice.InvoiceId), CancellationToken.None);
            Assert.Equal(10_000L, seen.Refunded);

            // Stripe not answering fails the job, so it is run again, and never the page
            gateway.FailRefundReads = true;
            await Assert.ThrowsAsync<PaymentGatewayException>(() => refunds.Handle(new CheckInvoiceRefundsCommand(), CancellationToken.None));
            seen = await new GetInvoiceQueryHandler(host.Context, null, Online()).Handle(new GetInvoiceQuery(invoice.InvoiceId), CancellationToken.None);
            Assert.Equal(10_000L, seen.Refunded);
            gateway.FailRefundReads = false;

            // Taken back at Stripe (a refund that failed): it is no longer shown
            gateway.Refunds.Clear();
            await refunds.Handle(new CheckInvoiceRefundsCommand(), CancellationToken.None);
            Assert.Null((await host.Context.InvoiceCheckouts.SingleAsync()).RefundedCents);

            var job = TenantJobCatalog.Find(TenantJobCatalog.InvoiceRefundCheck)!;
            Assert.Equal((ModuleNames.Studio, true), (job.Module, job.OnRequest));
            Assert.IsType<CheckInvoiceRefundsCommand>(job.CreateRequest());
        }
    }
}
