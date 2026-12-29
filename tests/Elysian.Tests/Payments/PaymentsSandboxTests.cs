using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Platform.Commands;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Payments
{
    /// <summary>
    /// A site's payments are in sandbox or live. The platform's people switch it; the owner can only ask.
    /// And what Stripe's sandbox says reaches the right site, by what this platform itself wrote on the
    /// checkout, and nothing else.
    /// </summary>
    public sealed class PaymentsSandboxTests : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 27, 15, 0, 0, TimeSpan.Zero);

        private readonly PlatformContext platform = new(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        private readonly TestHost host = new();
        private readonly FakePaymentGateway gateway = new();
        private readonly FakePaymentGateway sandbox = FakePaymentGateway.Sandbox();
        private readonly RecordingQueue queue = new();
        private readonly List<OutgoingEmail> sent = [];
        private readonly Mock<IEmailService> email = new();
        private readonly Mock<TimeProvider> clock = new();
        private readonly StripeSettings stripe = new()
        {
            SecretKey = "sk_test_placeholder", AdminAppUrl = "https://manage.example.com", Tenants = "*", SandboxAccountId = FakePaymentGateway.PracticeAccount,
        };

        public PaymentsSandboxTests()
        {
            clock.Setup(c => c.GetUtcNow()).Returns(Now);
            email.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Callback<OutgoingEmail, CancellationToken>((message, _) => sent.Add(message)).ReturnsAsync("id");

            // The site, as a new one starts: no mode at all
            platform.Tenants.Add(new ElysianTenantInfo { Id = TestHost.Tenant.Id, Identifier = TestHost.Tenant.Identifier, Name = "Test App", Status = TenantStatusNames.Active });
            platform.SaveChanges();
        }

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        // ---- The switch

        [Fact]
        public async Task A_site_is_not_switched_to_live_until_its_own_stripe_account_can_take_a_payment()
        {
            var none = await Assert.ThrowsAsync<ConflictException>(() => SetMode(PaymentsModes.Live));
            Assert.Equal(SetTenantPaymentsModeCommandHandler.NotReady, none.Message);

            // Connected, and Stripe hasn't cleared it; then one that was disconnected; then one of the wrong kind for the platform's key
            var account = AddAccount(canTakePayments: false);
            await Assert.ThrowsAsync<ConflictException>(() => SetMode(PaymentsModes.Live));
            (account.CanTakePayments, account.DisconnectedAt) = (true, Now);
            await platform.SaveChangesAsync();
            await Assert.ThrowsAsync<ConflictException>(() => SetMode(PaymentsModes.Live));
            (account.DisconnectedAt, account.IsLive) = (null, true);
            await platform.SaveChangesAsync();
            await Assert.ThrowsAsync<ConflictException>(() => SetMode(PaymentsModes.Live));

            var tenant = await platform.Tenants.AsNoTracking().SingleAsync();
            Assert.Null(tenant.PaymentsMode);
            Assert.Empty(queue.Messages);
        }

        [Fact]
        public async Task Going_live_is_recorded_with_who_and_when_and_queues_the_clean_up_for_that_site()
        {
            AddAccount();
            var tenant = await platform.Tenants.SingleAsync();
            tenant.PaymentsLiveRequestedAt = Now.AddDays(-1);
            await platform.SaveChangesAsync();

            await SetMode(" LIVE ");

            tenant = await platform.Tenants.AsNoTracking().SingleAsync();
            Assert.Equal((PaymentsModes.Live, (DateTimeOffset?)Now, "actor-swa-id", (DateTimeOffset?)null),
                (tenant.PaymentsMode, tenant.PaymentsModeChangedAt, tenant.PaymentsModeChangedBy, tenant.PaymentsLiveRequestedAt));
            Assert.Equal(new TenantJobMessage("test", TenantJobCatalog.PaymentsWentLive), Assert.Single(queue.Messages));

            // Saying it again changes nothing and queues nothing
            await SetMode(PaymentsModes.Live);
            Assert.Single(queue.Messages);

            var listed = Assert.Single(await Tenants());
            Assert.Equal((PaymentsModes.Live, true, true, (DateTimeOffset?)null), (listed.PaymentsMode, listed.PaymentsOffered, listed.PaymentsReady, listed.PaymentsLiveRequestedAt));
        }

        [Fact]
        public async Task Back_to_sandbox_needs_nothing_removes_nothing_and_queues_nothing()
        {
            AddAccount();
            await SetMode(PaymentsModes.Live);
            queue.Messages.Clear();

            await SetMode(PaymentsModes.Sandbox);

            Assert.Equal(PaymentsModes.Sandbox, (await platform.Tenants.AsNoTracking().SingleAsync()).PaymentsMode);
            Assert.Empty(queue.Messages);
            Assert.Equal(PaymentsModes.Sandbox, Assert.Single(await Tenants()).PaymentsMode);
        }

        [Fact]
        public async Task The_switch_stands_when_the_clean_up_cant_be_queued()
        {
            AddAccount();
            queue.Fail = true;

            await SetMode(PaymentsModes.Live);

            Assert.Equal(PaymentsModes.Live, (await platform.Tenants.AsNoTracking().SingleAsync()).PaymentsMode);
        }

        [Fact]
        public async Task Only_sandbox_and_live_are_modes_and_only_a_site_that_exists_and_is_staying_can_be_switched()
        {
            var validator = new SetTenantPaymentsModeCommandValidator();
            Assert.True(validator.Validate(new SetTenantPaymentsModeCommand("test", "Sandbox")).IsValid);
            Assert.False(validator.Validate(new SetTenantPaymentsModeCommand("test", "on")).IsValid);
            Assert.False(validator.Validate(new SetTenantPaymentsModeCommand("test", null)).IsValid);
            Assert.False(validator.Validate(new SetTenantPaymentsModeCommand(" ", "live")).IsValid);

            await Assert.ThrowsAsync<NotFoundException>(() => SetMode(PaymentsModes.Live, "nobody"));

            var tenant = await platform.Tenants.SingleAsync();
            tenant.Status = TenantStatusNames.Deleting;
            await platform.SaveChangesAsync();
            await Assert.ThrowsAsync<ConflictException>(() => SetMode(PaymentsModes.Sandbox));
        }

        [Fact]
        public void Switching_a_sites_payments_is_for_the_platforms_people_only()
        {
            Assert.NotEmpty(typeof(SetTenantPaymentsModeCommand).GetCustomAttributes(typeof(Elysian.Domain.Security.RequiresPlatformAdminAttribute), false));
        }

        [Fact]
        public async Task The_list_of_sites_says_which_are_in_sandbox_which_are_ready_and_who_has_asked()
        {
            platform.Tenants.Add(new ElysianTenantInfo { Id = "t-2", Identifier = "waiting", PaymentsLiveRequestedAt = Now.AddHours(-2) });
            platform.PaymentAccounts.Add(PlatformContext.Stamp(new PaymentAccount { TenantId = "t-2", StripeAccountId = "acct_2", CanTakePayments = true }, "test", Now));
            await platform.SaveChangesAsync();

            var sites = (await Tenants()).ToDictionary(t => t.Identifier);

            Assert.Equal((PaymentsModes.Sandbox, true, false, (DateTimeOffset?)null),
                (sites["test"].PaymentsMode, sites["test"].PaymentsOffered, sites["test"].PaymentsReady, sites["test"].PaymentsLiveRequestedAt));
            Assert.Equal((PaymentsModes.Sandbox, true, true, (DateTimeOffset?)Now.AddHours(-2)),
                (sites["waiting"].PaymentsMode, sites["waiting"].PaymentsOffered, sites["waiting"].PaymentsReady, sites["waiting"].PaymentsLiveRequestedAt));

            // A site that isn't offered payments has nothing to switch
            stripe.Tenants = "waiting";
            Assert.False((await Tenants()).Single(t => t.Identifier == "test").PaymentsOffered);
        }

        // ---- The owner asks

        [Fact]
        public async Task An_owner_can_ask_for_live_payments_once_their_account_is_ready_and_the_platform_is_told_once()
        {
            var billing = new BillingSettings { SignupTenant = "home" };

            var early = await Assert.ThrowsAsync<ConflictException>(() => Ask(billing));
            Assert.Equal(RequestLivePaymentsCommandHandler.NotReady, early.Message);
            Assert.Null((await platform.Tenants.AsNoTracking().SingleAsync()).PaymentsLiveRequestedAt);

            host.Context.PaymentAccounts.Add(new PaymentAccount { StripeAccountId = "acct_1", CanTakePayments = true, ReadyAt = Now });
            await host.Context.SaveChangesAsync();

            var asked = await Ask(billing);

            Assert.Equal((PaymentsModes.Sandbox, (DateTimeOffset?)Now), (asked.Mode, asked.LiveRequestedAt));
            Assert.Equal(Now, (await platform.Tenants.AsNoTracking().SingleAsync()).PaymentsLiveRequestedAt);
            // Told through the platform's own site, where its people's email goes
            Assert.Equal(new TenantJobMessage("home", TenantJobCatalog.PaymentsLiveAsked), Assert.Single(queue.Messages));

            // Asking again is asking once, and keeps when they first asked
            clock.Setup(c => c.GetUtcNow()).Returns(Now.AddHours(3));
            Assert.Equal(Now, (await Ask(billing)).LiveRequestedAt);
            Assert.Single(queue.Messages);
        }

        [Fact]
        public async Task The_platforms_people_are_emailed_every_site_that_is_waiting_and_nothing_when_none_is()
        {
            var resend = new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "platform@example.com" });
            Task<string> Tell() => new TellPlatformLiveAskedCommandHandler(platform, Options.Create(stripe), email.Object, resend).Handle(new TellPlatformLiveAskedCommand(), default);

            await Tell();
            Assert.Empty(sent);

            platform.Tenants.AddRange(
                new ElysianTenantInfo { Id = "t-2", Identifier = "waiting", Name = "Waiting <Studio>", PaymentsLiveRequestedAt = Now },
                // Already live: an old request means nothing
                new ElysianTenantInfo { Id = "t-3", Identifier = "done", PaymentsMode = PaymentsModes.Live, PaymentsLiveRequestedAt = Now });
            await platform.SaveChangesAsync();

            await Tell();

            var message = Assert.Single(sent);
            Assert.Equal("platform@example.com", message.To);
            Assert.Contains("waiting", message.TextBody);
            Assert.DoesNotContain("done", message.TextBody);
            Assert.Contains("https://manage.example.com/platform/sites", message.TextBody);
            // A site's name is something its owner typed
            Assert.Contains("Waiting &lt;Studio&gt;", message.HtmlBody);
        }

        // ---- What Stripe's sandbox says

        [Fact]
        public async Task A_sandbox_checkout_event_about_the_practice_account_reaches_the_site_this_platform_wrote_on_it()
        {
            sandbox.Event = new PaymentEvent("evt_1", "checkout.session.completed", FakePaymentGateway.PracticeAccount, false, "test");

            var result = await Receive(sandboxAddress: true);

            Assert.Equal(WebhookResult.Accepted, result);
            Assert.Equal([TenantJobCatalog.PaymentSettle, TenantJobCatalog.InvoicePaymentSettle, TenantJobCatalog.StayPaymentSettle, TenantJobCatalog.ShopOrderSettle], queue.Messages.Select(m => m.Job));
            Assert.All(queue.Messages, m => Assert.Equal("test", m.Tenant));
        }

        [Theory]
        // A live event can never be about a test
        [InlineData("checkout.session.completed", true, "test")]
        // Nothing but a checkout is ever followed on the shared account: it is nobody's own to check or refund
        [InlineData("charge.refunded", false, "test")]
        [InlineData("account.updated", false, "test")]
        // A site nobody has, a name that isn't one, and no name at all
        [InlineData("checkout.session.completed", false, "nobody")]
        [InlineData("checkout.session.completed", false, "'; DROP TABLE TenantInfo;--")]
        [InlineData("checkout.session.completed", false, null)]
        public async Task Anything_else_about_the_practice_account_is_received_and_left(string type, bool live, string? named)
        {
            sandbox.Event = new PaymentEvent("evt_1", type, FakePaymentGateway.PracticeAccount, live, named);

            Assert.Equal(WebhookResult.Accepted, await Receive(sandboxAddress: true));
            Assert.Empty(queue.Messages);
        }

        [Fact]
        public async Task A_site_named_on_a_checkout_is_believed_only_for_the_practice_account()
        {
            // A site's own account: the account says whose it is, whatever the checkout names
            platform.Tenants.Add(new ElysianTenantInfo { Id = "t-2", Identifier = "other" });
            AddAccount();
            await platform.SaveChangesAsync();
            gateway.Event = new PaymentEvent("evt_1", "checkout.session.completed", "acct_1", false, "other");

            await Receive(sandboxAddress: false);

            Assert.NotEmpty(queue.Messages);
            Assert.All(queue.Messages, m => Assert.Equal("test", m.Tenant));
        }

        [Fact]
        public async Task Each_address_believes_only_its_own_signing_secret()
        {
            // Signed for the platform's own address, and posted to the sandbox's
            gateway.Event = new PaymentEvent("evt_1", "checkout.session.completed", FakePaymentGateway.PracticeAccount, false, "test");
            Assert.Equal(WebhookResult.Rejected, await Receive(sandboxAddress: true));

            // A host with no sandbox believes nothing at that address
            sandbox.Event = gateway.Event;
            Assert.Equal(WebhookResult.Rejected, await Receive(sandboxAddress: true, withSandbox: false));
            Assert.Equal(WebhookResult.Rejected, await Receive(sandboxAddress: true, signature: "bad"));
            Assert.Empty(queue.Messages);

            // On a developer's machine the Stripe CLI forwards everything to the one address: the platform's
            // own key is a sandbox key there, and a test checkout still finds its site
            Assert.Equal(WebhookResult.Accepted, await Receive(sandboxAddress: false));
            Assert.Equal(4, queue.Messages.Count);
        }

        [Theory]
        [InlineData("checkout.session.completed", """{"data":{"object":{"metadata":{"tenant":"friend"}}}}""", "friend")]
        [InlineData("checkout.session.expired", """{"data":{"object":{"metadata":{"tenant":"friend","booking":"x"}}}}""", "friend")]
        // Only a checkout carries what this platform wrote
        [InlineData("charge.refunded", """{"data":{"object":{"metadata":{"tenant":"friend"}}}}""", null)]
        [InlineData("checkout.session.completed", """{"data":{"object":{"metadata":{}}}}""", null)]
        [InlineData("checkout.session.completed", """{"data":{"object":{"metadata":{"tenant":7}}}}""", null)]
        [InlineData("checkout.session.completed", """{"data":{"object":{}}}""", null)]
        [InlineData("checkout.session.completed", "not json", null)]
        [InlineData(null, """{"data":{"object":{"metadata":{"tenant":"friend"}}}}""", null)]
        public void The_site_is_read_from_a_checkouts_own_metadata_and_nowhere_else(string? type, string payload, string? expected)
        {
            Assert.Equal(expected, StripePaymentGateway.CheckoutTenant(type, payload));
        }

        // ---- Marks

        [Fact]
        public void A_test_mark_goes_first_in_an_email_and_its_words_are_encoded()
        {
            var marked = TestMarks.Mark(new OutgoingEmail("a@example.com", "Your booking", "<p>Hello</p>", "Hello"), "A <test> & nothing more");

            Assert.Equal("[Test] Your booking", marked.Subject);
            Assert.StartsWith("A <test> & nothing more", marked.TextBody);
            Assert.Contains("A &lt;test&gt; &amp; nothing more", marked.HtmlBody);
            Assert.DoesNotContain("<test>", marked.HtmlBody);
            Assert.EndsWith("<p>Hello</p>", marked.HtmlBody);
        }

        [Fact]
        public void A_test_payment_says_so_on_stripes_own_page()
        {
            var checkout = new NewCheckout("acct_practice", Guid.NewGuid(), "test", 5000, "Deposit for Family Session", "Saturday at 10", "c@example.com",
                "https://a.example.com/ok", "https://a.example.com/back", Now.AddMinutes(30), Test: true);

            Assert.Equal("TEST: Deposit for Family Session", checkout.ShownTitle);
            Assert.StartsWith(NewCheckout.TestNote, checkout.ShownDescription);
            Assert.Equal("Deposit for Family Session", (checkout with { Test = false }).ShownTitle);
        }

        [Fact]
        public void The_new_jobs_are_only_ever_queued_for_one_site_on_request()
        {
            foreach (var key in new[] { TenantJobCatalog.PaymentsWentLive, TenantJobCatalog.PaymentsLiveAsked })
            {
                var job = TenantJobCatalog.Find(key)!;
                Assert.True(job.OnRequest);
                Assert.Null(job.Module);
            }
            Assert.IsType<FinishGoingLiveCommand>(TenantJobCatalog.Find(TenantJobCatalog.PaymentsWentLive)!.CreateRequest());
            Assert.IsType<TellPlatformLiveAskedCommand>(TenantJobCatalog.Find(TenantJobCatalog.PaymentsLiveAsked)!.CreateRequest());
        }

        // ---- Once live

        [Fact]
        public async Task Going_live_removes_everything_made_while_testing_tells_the_owner_and_leaves_what_is_real()
        {
            var day = Now.AddDays(10);
            SessionBooking Session(bool test) => new()
            {
                SessionBookingId = Guid.NewGuid(), ProductId = 1, SessionSlug = "s", SessionName = "S", DurationMinutes = 60, Start = day, End = day.AddHours(1),
                ClientName = "C", ClientEmail = "c@example.com", Status = SessionBookingStatuses.Confirmed,
                CalendarEventId = Guid.NewGuid().ToString("N"), IsTest = test,
            };
            Invoice Bill(bool test, int number) => new()
            {
                InvoiceId = Guid.NewGuid(), Number = number, IsTest = test, ContactId = test ? Guid.Empty : Guid.NewGuid(), Title = "T", LinesJson = "[]", Status = InvoiceStatuses.Sent,
            };
            var (testSession, realSession, testInvoice, realInvoice) = (Session(true), Session(false), Bill(true, 1), Bill(false, 1));
            host.Context.SessionBookings.AddRange(testSession, realSession);
            host.Context.Invoices.AddRange(testInvoice, realInvoice);
            host.Context.InvoicePayments.AddRange(
                new InvoicePayment { PaymentId = Guid.NewGuid(), InvoiceId = testInvoice.InvoiceId, Amount = 100, DueOn = new DateOnly(2027, 1, 1) },
                new InvoicePayment { PaymentId = Guid.NewGuid(), InvoiceId = realInvoice.InvoiceId, Amount = 100, DueOn = new DateOnly(2027, 1, 1) });
            host.Context.BookingPayments.Add(new BookingPayment
            {
                BookingPaymentId = Guid.NewGuid(), SessionBookingId = testSession.SessionBookingId, AmountCents = 100, Currency = "usd",
                CheckoutSessionId = "cs_sandbox_9", Status = BookingPaymentStatuses.Paid, IsTest = true,
            });
            await host.Context.SaveChangesAsync();

            // Still in sandbox when the job runs (switched back in the meantime): nothing is touched
            Assert.Equal("Not live", await Finish(TestHost.InSandbox()));
            Assert.Equal(2, await host.OtherContext().SessionBookings.CountAsync());
            Assert.Empty(sent);

            var said = await Finish(host.TenantAccessor);

            Assert.Equal("1 test bookings, 0 test stays, 1 test invoices and 0 test orders removed", said);
            Assert.Equal(realSession.SessionBookingId, (await host.OtherContext().SessionBookings.SingleAsync()).SessionBookingId);
            Assert.Equal(realInvoice.InvoiceId, (await host.OtherContext().Invoices.SingleAsync()).InvoiceId);
            Assert.Equal(realInvoice.InvoiceId, (await host.OtherContext().InvoicePayments.SingleAsync()).InvoiceId);
            Assert.Empty(await host.OtherContext().BookingPayments.ToListAsync());
            var message = Assert.Single(sent);
            Assert.Equal(("owner@example.com", "Payments are live on your site"), (message.To, message.Subject));
            Assert.Contains("has been removed", message.TextBody);

            // Run again (the queue delivers at least once): nothing more to remove, and it only says so again
            await Finish(host.TenantAccessor);
            Assert.Single(await host.OtherContext().SessionBookings.ToListAsync());
        }

        // ---- Helpers

        private PaymentAccount AddAccount(bool canTakePayments = true)
        {
            var account = PlatformContext.Stamp(new PaymentAccount { TenantId = TestHost.Tenant.Id!, StripeAccountId = "acct_1", CanTakePayments = canTakePayments }, "test", Now);
            platform.PaymentAccounts.Add(account);
            platform.SaveChanges();
            return account;
        }

        private Task SetMode(string mode, string site = "test") =>
            new SetTenantPaymentsModeCommandHandler(platform, gateway, host.ClaimsPrincipalAccessor, clock.Object, queue, NullLogger<SetTenantPaymentsModeCommandHandler>.Instance)
                .Handle(new SetTenantPaymentsModeCommand(site, mode), default);

        private Task<List<TenantSummary>> Tenants() =>
            new GetTenantsQueryHandler(platform, gateway, Options.Create(stripe)).Handle(new GetTenantsQuery(), default);

        private PaymentConnections Connections(Finbuckle.MultiTenant.Abstractions.IMultiTenantContextAccessor<ElysianTenantInfo> site) =>
            new(host.Context, gateway, Options.Create(stripe), site, clock.Object, new FakePaymentGateways(gateway, sandbox));

        private Task<PaymentConnectionModel> Ask(BillingSettings billing) =>
            new RequestLivePaymentsCommandHandler(Connections(TestHost.InSandbox()), platform, queue, Options.Create(billing), clock.Object,
                NullLogger<RequestLivePaymentsCommandHandler>.Instance).Handle(new RequestLivePaymentsCommand(), default);

        private Task<string> Finish(Finbuckle.MultiTenant.Abstractions.IMultiTenantContextAccessor<ElysianTenantInfo> site)
        {
            var connections = Connections(site);
            var settings = new FixedTenantSettings<BookingSettings>(new BookingSettings());
            var mailer = new BookingMailer(host.Context, email.Object, settings,
                new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@example.com" }), NullLogger<BookingMailer>.Instance);
            return new FinishGoingLiveCommandHandler(new TestCleanup(host.Context, connections, NullLogger<TestCleanup>.Instance), connections, mailer,
                NullLogger<FinishGoingLiveCommandHandler>.Instance).Handle(new FinishGoingLiveCommand(), default);
        }

        private Task<WebhookResult> Receive(bool sandboxAddress, bool withSandbox = true, string signature = "good") =>
            new HandlePaymentEventCommandHandler(gateway, platform, queue, NullLogger<HandlePaymentEventCommandHandler>.Instance,
                    withSandbox ? new FakePaymentGateways(gateway, sandbox) : null, Options.Create(stripe))
                .Handle(new HandlePaymentEventCommand("{}", signature, sandboxAddress), default);

        private sealed class RecordingQueue : ITenantJobQueue
        {
            public List<TenantJobMessage> Messages { get; } = [];
            public bool Fail { get; set; }

            public Task EnqueueAsync(TenantJobMessage message, CancellationToken cancellationToken = default)
            {
                if (Fail) throw new InvalidOperationException("The queue is unreachable");
                Messages.Add(message);
                return Task.CompletedTask;
            }
        }
    }
}
