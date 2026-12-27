using System.Reflection;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Payments;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.Payments
{
    public class PaymentConnectionTests : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 11, 28, 12, 0, 0, TimeSpan.Zero);

        private readonly TestHost host = new();
        private readonly FakePaymentGateway gateway = new();
        private readonly StripeSettings settings = new()
        {
            SecretKey = "sk_test_placeholder",
            AdminAppUrl = "https://manage.example.com/",
            Tenants = "test",
        };

        public void Dispose() => host.Dispose();

        // ---- Who is offered payments

        [Fact]
        public async Task A_site_not_on_the_list_is_offered_nothing_and_cannot_connect()
        {
            settings.Tenants = "someone-else";

            Assert.Equal(PaymentConnectionModel.Unavailable, await Get());
            Assert.Equal(PaymentConnectionModel.Unavailable, await Check());
            await Assert.ThrowsAsync<CustomValidationException>(Start);
            await Assert.ThrowsAsync<CustomValidationException>(Disconnect);
            Assert.Empty(gateway.Created);
        }

        [Fact]
        public async Task With_no_key_on_the_platform_nobody_is_offered_payments()
        {
            gateway.IsConfigured = false;
            settings.Tenants = StripeSettings.EveryTenant;

            Assert.False((await Get()).Available);
            await Assert.ThrowsAsync<CustomValidationException>(Start);
        }

        [Theory]
        [InlineData("", "test", false)]
        [InlineData("   ", "test", false)]
        [InlineData("test", "test", true)]
        [InlineData("aspensmitha, Test ,other", "test", true)]
        [InlineData("testing", "test", false)]
        [InlineData("*", "anyone", true)]
        [InlineData("*", "", false)]
        [InlineData("*", null, false)]
        public void The_rollout_list_names_sites_exactly(string list, string? tenant, bool allowed) =>
            Assert.Equal(allowed, new StripeSettings { Tenants = list }.Allows(tenant));

        [Theory]
        [InlineData("live", true)]
        [InlineData("LIVE", true)]
        [InlineData(" live ", true)]
        // A new site has no mode, and anything that isn't plainly "live" is sandbox: a typo never switches payments on
        [InlineData(null, false)]
        [InlineData("", false)]
        [InlineData("sandbox", false)]
        [InlineData("lives", false)]
        [InlineData("on", false)]
        public void A_sites_payments_are_live_only_when_its_mode_plainly_says_so(string? mode, bool live)
        {
            Assert.Equal(live, PaymentsModes.IsLive(mode));
            Assert.Equal(live ? PaymentsModes.Live : PaymentsModes.Sandbox, PaymentsModes.Normalize(mode));
        }

        [Theory]
        [InlineData("sk_test_abc", true)]
        [InlineData("rk_test_abc", true)]
        [InlineData("sk_live_abc", false)]
        [InlineData("rk_live_abc", false)]
        public void A_sandbox_key_is_known_by_its_name(string key, bool testMode) =>
            Assert.Equal(testMode, new StripeSettings { SecretKey = key }.IsTestMode);

        [Theory]
        [InlineData("sk_test_abc", "https://manage.example.com", true)]
        [InlineData("sk_test_abc", "http://localhost:5173", true)]
        [InlineData("sk_test_abc", "http://manage.example.com", false)]
        [InlineData("sk_test_abc", "", false)]
        [InlineData("sk_test_abc", "manage.example.com", false)]
        [InlineData("", "https://manage.example.com", false)]
        public void Payments_are_set_up_only_with_a_key_and_a_secure_address_to_come_back_to(string key, string adminApp, bool configured) =>
            Assert.Equal(configured, new StripeSettings { SecretKey = key, AdminAppUrl = adminApp }.IsConfigured);

        // ---- Connecting

        [Fact]
        public async Task A_site_with_no_account_is_not_connected()
        {
            var model = await Get();

            Assert.True(model.Available);
            Assert.Equal(PaymentConnectionStates.NotConnected, model.State);
            Assert.True(model.TestMode);
            Assert.False(model.CanTakePayments);
        }

        [Fact]
        public async Task Connecting_makes_the_account_keeps_it_and_sends_the_owner_to_Stripe()
        {
            host.Context.TenantContactEmails.Add(new TenantContactEmail { Email = "owner@example.com", VerifiedAt = Now });
            await host.Context.SaveChangesAsync();

            var onboarding = await Start();

            var made = Assert.Single(gateway.Created);
            Assert.Equal(new NewPaymentAccount("test", "Test App", "owner@example.com"), made);
            Assert.Equal("https://stripe.example/onboard/acct_1", onboarding.Url);
            Assert.Equal(("acct_1", "https://manage.example.com/s/test/integrations?open=payments&stripe=return",
                "https://manage.example.com/s/test/integrations?open=payments&stripe=refresh"), Assert.Single(gateway.Links));

            var saved = await host.OtherContext().PaymentAccounts.SingleAsync();
            Assert.Equal("acct_1", saved.StripeAccountId);
            Assert.Equal(TestHost.Tenant.Id, saved.TenantId);
            Assert.False(saved.IsLive);
            Assert.False(saved.CanTakePayments);
            Assert.Equal(PaymentConnectionStates.SetupIncomplete, (await Get()).State);
        }

        [Fact]
        public async Task An_unconfirmed_contact_address_is_not_handed_to_Stripe()
        {
            host.Context.TenantContactEmails.Add(new TenantContactEmail { PendingEmail = "typo@example.com" });
            await host.Context.SaveChangesAsync();

            await Start();

            Assert.Null(Assert.Single(gateway.Created).ContactEmail);
        }

        [Fact]
        public async Task Going_back_to_finish_uses_the_same_account_and_a_new_address()
        {
            await Start();
            await Start();

            Assert.Single(gateway.Created);
            Assert.Equal(2, gateway.Links.Count);
            Assert.Single(await host.OtherContext().PaymentAccounts.ToListAsync());
        }

        [Fact]
        public async Task An_account_is_kept_even_when_its_onboarding_address_cannot_be_made()
        {
            gateway.FailLinks = true;

            var failure = await Assert.ThrowsAsync<CustomValidationException>(Start);
            gateway.FailLinks = false;
            await Start();

            Assert.Single(gateway.Created);
            Assert.DoesNotContain("acct_", string.Join(' ', failure.Errors.SelectMany(e => e.Value)));
        }

        [Fact]
        public async Task What_Stripe_says_when_it_fails_is_never_shown()
        {
            gateway.FailCreate = true;

            var failure = await Assert.ThrowsAsync<CustomValidationException>(Start);

            var shown = string.Join(' ', failure.Errors.SelectMany(e => e.Value));
            Assert.Contains("try again", shown);
            Assert.DoesNotContain("secret detail", shown);
            Assert.Empty(await host.OtherContext().PaymentAccounts.ToListAsync());
        }

        // ---- Where the account stands

        [Fact]
        public async Task Coming_back_from_Stripe_finished_makes_the_site_ready()
        {
            await Start();
            gateway.Status = new PaymentAccountStatus(true, false);

            var model = await Check();

            Assert.Equal(PaymentConnectionStates.Ready, model.State);
            Assert.True(model.CanTakePayments);
            Assert.False(model.NeedsInformation);
            Assert.Equal(Now, model.LastCheckedAt);
            Assert.Equal(Now, (await host.OtherContext().PaymentAccounts.SingleAsync()).ReadyAt);
            Assert.Equal(PaymentConnectionStates.Ready, (await Get()).State);
        }

        [Fact]
        public async Task Coming_back_without_finishing_leaves_setup_incomplete()
        {
            await Start();
            gateway.Status = new PaymentAccountStatus(false, true);

            var model = await Check();

            Assert.Equal(PaymentConnectionStates.SetupIncomplete, model.State);
            Assert.True(model.NeedsInformation);
            Assert.False(model.CanTakePayments);
        }

        [Fact]
        public async Task Coming_back_while_Stripe_is_still_checking_asks_nothing_more_of_the_owner()
        {
            await Start();
            gateway.Status = new PaymentAccountStatus(false, false);

            var model = await Check();

            Assert.Equal(PaymentConnectionStates.SetupIncomplete, model.State);
            Assert.False(model.NeedsInformation);
            Assert.False(model.CanTakePayments);
        }

        [Fact]
        public async Task An_account_Stripe_stops_after_it_worked_is_restricted_not_unfinished()
        {
            await Start();
            gateway.Status = new PaymentAccountStatus(true, false);
            await Check();
            gateway.Status = new PaymentAccountStatus(false, true);

            var model = await Check();

            Assert.Equal(PaymentConnectionStates.Restricted, model.State);
            Assert.False(model.CanTakePayments);
        }

        [Fact]
        public async Task A_working_account_Stripe_wants_something_from_still_takes_payments()
        {
            await Start();
            gateway.Status = new PaymentAccountStatus(true, true);

            var model = await Check();

            Assert.Equal(PaymentConnectionStates.Ready, model.State);
            Assert.True(model.NeedsInformation);
            Assert.True(model.CanTakePayments);
        }

        [Fact]
        public async Task When_Stripe_cannot_be_asked_what_was_last_known_stands()
        {
            await Start();
            gateway.Status = new PaymentAccountStatus(true, false);
            await Check();
            gateway.FailReads = true;

            var model = await Check();

            Assert.Equal(PaymentConnectionStates.Ready, model.State);
        }

        [Fact]
        public async Task An_account_Stripe_no_longer_has_is_disconnected()
        {
            await Start();
            gateway.Status = null;

            var model = await Check();

            Assert.Equal(PaymentConnectionStates.NotConnected, model.State);
            Assert.NotNull((await host.OtherContext().PaymentAccounts.SingleAsync()).DisconnectedAt);
        }

        // ---- Disconnecting

        [Fact]
        public async Task Disconnecting_stops_the_site_using_the_account_and_connecting_again_picks_it_back_up()
        {
            await Start();
            gateway.Status = new PaymentAccountStatus(true, false);
            await Check();

            var disconnected = await Disconnect();
            Assert.Equal(PaymentConnectionStates.NotConnected, disconnected.State);
            Assert.False(disconnected.CanTakePayments);
            Assert.Equal(PaymentConnectionStates.NotConnected, (await Check()).State);

            await Start();

            Assert.Single(gateway.Created);
            Assert.Equal(PaymentConnectionStates.Ready, (await Get()).State);
        }

        [Fact]
        public async Task An_account_closed_while_disconnected_cannot_be_picked_back_up()
        {
            await Start();
            await Disconnect();
            gateway.Status = null;

            await Assert.ThrowsAsync<CustomValidationException>(Start);

            Assert.Single(gateway.Created);
            Assert.Equal(PaymentConnectionStates.NotConnected, (await Get()).State);
        }

        // ---- Sandbox and live

        [Fact]
        public async Task An_account_made_with_a_sandbox_key_is_not_used_with_a_live_one()
        {
            await Start();
            gateway.Status = new PaymentAccountStatus(true, false);
            await Check();

            gateway.IsLive = true;
            Assert.Equal(PaymentConnectionStates.NotConnected, (await Get()).State);
            Assert.False((await Get()).TestMode);

            await Start();

            Assert.Equal(2, gateway.Created.Count);
            var accounts = await host.OtherContext().PaymentAccounts.OrderBy(a => a.PaymentAccountId).ToListAsync();
            Assert.Equal([false, true], accounts.Select(a => a.IsLive));
            Assert.Equal(PaymentConnectionStates.SetupIncomplete, (await Get()).State);
        }

        // ---- Who may do what

        [Theory]
        [InlineData(typeof(StartPaymentConnectionCommand), PolicyNames.MemberWrite)]
        [InlineData(typeof(CheckPaymentConnectionCommand), PolicyNames.MemberWrite)]
        [InlineData(typeof(DisconnectPaymentsCommand), PolicyNames.MemberWrite)]
        [InlineData(typeof(GetPaymentConnectionQuery), PolicyNames.PhotoRead)]
        public void Only_an_owner_can_change_where_a_sites_money_goes(Type request, string policy) =>
            Assert.Equal(policy, request.GetCustomAttribute<AuthorizeAttribute>()!.Policy);

        [Fact]
        public void An_onboarding_address_is_never_printed() =>
            Assert.DoesNotContain("stripe.example", new PaymentOnboardingModel("https://stripe.example/onboard/acct_1").ToString());

        // ---- What an account is made with

        [Fact]
        public void An_account_is_the_sites_own_with_Stripe_carrying_fees_and_losses()
        {
            var options = StripePaymentGateway.AccountOptions(new NewPaymentAccount("aspen", "Aspen Photo", "owner@example.com"));

            Assert.Equal("full", options.Dashboard);
            Assert.Equal("stripe", options.Defaults.Responsibilities.FeesCollector);
            Assert.Equal("stripe", options.Defaults.Responsibilities.LossesCollector);
            Assert.Equal("usd", options.Defaults.Currency);
            Assert.Equal("us", options.Identity.Country);
            Assert.True(options.Configuration.Merchant.Capabilities.CardPayments.Requested);
            Assert.Null(options.Configuration.Customer);
            Assert.Null(options.Configuration.Recipient);
            Assert.Equal("Aspen Photo", options.DisplayName);
            Assert.Equal("owner@example.com", options.ContactEmail);
            Assert.Equal("aspen", options.Metadata["tenant"]);
        }

        [Fact]
        public void An_account_with_no_known_address_is_made_without_one() =>
            Assert.Null(StripePaymentGateway.AccountOptions(new NewPaymentAccount("aspen", "Aspen Photo", " ")).ContactEmail);

        [Theory]
        [InlineData("active", null, null, true, false)]
        [InlineData("active", "user", "eventually_due", true, false)]
        [InlineData("active", "user", "currently_due", true, true)]
        [InlineData("active", "stripe", "currently_due", true, false)]
        [InlineData("pending", "user", "currently_due", false, true)]
        [InlineData("restricted", "user", "past_due", false, true)]
        // Stripe is checking what it was given
        [InlineData("pending", null, null, false, false)]
        [InlineData("pending", "stripe", "currently_due", false, false)]
        [InlineData("restricted", "stripe", "past_due", false, false)]
        // Not a review, though nothing is listed: the owner has to look at Stripe
        [InlineData("restricted", null, null, false, true)]
        [InlineData("rejected", null, null, false, true)]
        [InlineData("unsupported", null, null, false, true)]
        [InlineData(null, null, null, false, true)]
        public void What_Stripe_reports_becomes_what_the_site_can_do(string? cardPayments, string? from, string? deadline, bool canTake, bool needs) =>
            Assert.Equal(new PaymentAccountStatus(canTake, needs), StripePaymentGateway.Status(cardPayments,
                from == null ? [] : [new StripePaymentGateway.AccountRequirement(from, deadline)]));

        [Fact]
        public void One_thing_still_wanted_from_the_owner_is_not_hidden_by_another_being_checked() =>
            Assert.Equal(new PaymentAccountStatus(false, true), StripePaymentGateway.Status("pending",
                [new("stripe", "currently_due"), new("user", "past_due")]));

        [Fact]
        public async Task A_gateway_with_no_key_is_not_configured_and_calls_nothing()
        {
            var unconfigured = new StripePaymentGateway(Options.Create(new StripeSettings()));

            Assert.False(unconfigured.IsConfigured);
            await Assert.ThrowsAsync<PaymentGatewayException>(() => unconfigured.GetAccountAsync("acct_1"));
        }

        // ---- Helpers

        private PaymentConnections Connections(Elysian.Infrastructure.Context.ElysianContext context) =>
            new(context, gateway, Options.Create(settings), host.TenantAccessor, new FixedClock());

        private Task<PaymentConnectionModel> Get()
        {
            var context = host.OtherContext();
            return new GetPaymentConnectionQueryHandler(Connections(context)).Handle(new GetPaymentConnectionQuery(), default);
        }

        private Task<PaymentConnectionModel> Check() =>
            new CheckPaymentConnectionCommandHandler(Connections(host.Context), NullLogger<CheckPaymentConnectionCommandHandler>.Instance)
                .Handle(new CheckPaymentConnectionCommand(), default);

        private Task<PaymentOnboardingModel> Start() =>
            new StartPaymentConnectionCommandHandler(host.Context, Connections(host.Context), gateway, Options.Create(settings),
                NullLogger<StartPaymentConnectionCommandHandler>.Instance).Handle(new StartPaymentConnectionCommand(), default);

        private Task<PaymentConnectionModel> Disconnect() =>
            new DisconnectPaymentsCommandHandler(host.Context, Connections(host.Context), new FixedClock(),
                new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()), host.TenantAccessor,
                NullLogger<DisconnectPaymentsCommandHandler>.Instance).Handle(new DisconnectPaymentsCommand(), default);

        private sealed class FixedClock : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => Now;
        }
    }
}
