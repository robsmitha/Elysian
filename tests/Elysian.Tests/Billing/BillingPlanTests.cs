using Elysian.Application.Exceptions;
using Elysian.Application.Features.Billing;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json.Linq;

namespace Elysian.Tests.Billing
{
    public sealed class BillingPlanTests : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

        private readonly PlatformContext platform = new(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        private readonly Gateway gateway = new();
        private readonly Edge edge = new();

        public void Dispose() => platform.Dispose();

        private SaveBillingPlanCommandHandler Saver(IBillingGateway? billing, IEdgeConfigStore? store)
        {
            var user = new Mock<IClaimsPrincipalAccessor>();
            user.SetupGet(u => u.UserId).Returns("owner");
            return new SaveBillingPlanCommandHandler(platform, user.Object, new Clock(), NullLogger<SaveBillingPlanCommandHandler>.Instance, billing, store);
        }

        private Task<BillingPlansModel> SaveAsync(SaveBillingPlanCommand command) => Saver(gateway, edge).Handle(command, default);

        private Task<BillingPlansModel> ReadAsync() => new GetBillingPlansQueryHandler(platform, gateway).Handle(new GetBillingPlansQuery(), default);

        private static SaveBillingPlanCommand Pro(int setup = 400_00, int monthly = 20_00, int yearly = 200_00, int? storage = null, bool offered = true) =>
            new("pro", setup, monthly, yearly, storage, offered);

        // ---- Reading

        [Fact]
        public async Task Before_anything_is_saved_each_plan_costs_what_the_catalogue_says_and_cannot_be_bought_yet()
        {
            var model = await ReadAsync();

            Assert.True(model.ProviderAvailable);
            Assert.True(model.TestMode);
            Assert.Null(model.ShownOnSite);
            Assert.Equal(["basic", "pro", "stays", "website", "ordering"], model.Plans.Select(p => p.Key));
            // Each says what kind of site it is for, so a page can keep them apart
            Assert.Equal([PlatformNames.Photography, PlatformNames.Photography, PlatformNames.Stays, PlatformNames.Shop, PlatformNames.Shop], model.Plans.Select(p => p.Platform));
            // A local business's two plans: the website alone, and the website with ordering and bookings. Neither can be bought until it is saved.
            Assert.Equal([ModuleNames.Photos, ModuleNames.Business], model.Plans[3].Modules);
            Assert.Equal([ModuleNames.Photos, ModuleNames.Business, ModuleNames.Shop, ModuleNames.Services], model.Plans[4].Modules);
            Assert.All(model.Plans.Skip(3), plan => Assert.Equal((false, false), (plan.IsSaved, plan.AtProvider)));
            Assert.Equal((400_00, 20_00, 200_00, false, false), (model.Plans[2].SetupCents, model.Plans[2].MonthlyCents, model.Plans[2].YearlyCents, model.Plans[2].IsSaved, model.Plans[2].AtProvider));

            var basic = model.Plans[0];
            Assert.Equal((200_00, 20_00, 200_00), (basic.SetupCents, basic.MonthlyCents, basic.YearlyCents));
            Assert.Equal([ModuleNames.Photos], basic.Modules);
            Assert.False(basic.IsSaved);
            Assert.False(basic.AtProvider);
            Assert.True(basic.IsOffered);

            var pro = model.Plans[1];
            Assert.Equal((400_00, 20_00, 200_00), (pro.SetupCents, pro.MonthlyCents, pro.YearlyCents));
            Assert.Equal([ModuleNames.Photos, ModuleNames.Booking, ModuleNames.Instagram, ModuleNames.Delivery, ModuleNames.Studio], pro.Modules);
        }

        [Fact]
        public async Task With_no_key_the_amounts_are_saved_and_nothing_is_made_at_the_provider()
        {
            var model = await Saver(null, edge).Handle(Pro(setup: 450_00), default);

            Assert.False(model.ProviderAvailable);
            Assert.False(model.TestMode);
            var pro = model.Plans.Single(p => p.Key == "pro");
            Assert.Equal(450_00, pro.SetupCents);
            Assert.True(pro.IsSaved);
            Assert.False(pro.AtProvider);
            Assert.Empty(platform.BillingPrices);
        }

        // ---- Saving

        [Fact]
        public async Task The_first_save_makes_a_price_for_each_amount()
        {
            var model = await SaveAsync(Pro());

            var pro = model.Plans.Single(p => p.Key == "pro");
            Assert.True(pro.IsSaved);
            Assert.True(pro.AtProvider);
            Assert.False(model.Plans.Single(p => p.Key == "basic").AtProvider);

            Assert.Equal(
                [("pro", "setup", 400_00), ("pro", "monthly", 20_00), ("pro", "yearly", 200_00)],
                gateway.Made.Select(p => (p.PlanKey, p.Kind, p.AmountCents)));
            Assert.All(gateway.Made, p => Assert.Equal("Pro", p.PlanName));

            var prices = await platform.BillingPrices.ToListAsync();
            Assert.Equal(3, prices.Count);
            Assert.All(prices, p =>
            {
                Assert.False(p.IsLive);
                Assert.Null(p.RetiredAt);
                Assert.Equal("owner", p.CreatedByUserId);
            });
        }

        [Fact]
        public async Task Saving_the_same_amounts_again_makes_nothing_new()
        {
            await SaveAsync(Pro());
            gateway.Made.Clear();

            var model = await SaveAsync(Pro(storage: 50, offered: false));

            Assert.Empty(gateway.Made);
            Assert.Empty(gateway.Switched);
            var pro = model.Plans.Single(p => p.Key == "pro");
            Assert.Equal(50, pro.StorageQuotaGb);
            Assert.False(pro.IsOffered);
            Assert.True(pro.AtProvider);
            Assert.Equal(1, await platform.BillingPlans.CountAsync());
        }

        [Fact]
        public async Task A_changed_amount_gets_a_new_price_and_the_old_one_is_retired_only_after()
        {
            await SaveAsync(Pro());
            var old = (await platform.BillingPrices.SingleAsync(p => p.Kind == "monthly")).ProviderPriceId;
            gateway.Made.Clear();

            await SaveAsync(Pro(monthly: 25_00));

            var made = Assert.Single(gateway.Made);
            Assert.Equal(("monthly", 25_00), (made.Kind, made.AmountCents));
            Assert.Equal([(old, false)], gateway.Switched);
            // Made first, retired second
            Assert.True(gateway.Calls.IndexOf("make monthly 2500") < gateway.Calls.IndexOf($"switch {old} False"));

            var monthly = await platform.BillingPrices.Where(p => p.Kind == "monthly").OrderBy(p => p.AmountCents).ToListAsync();
            Assert.Equal(Now, monthly[0].RetiredAt);
            Assert.Null(monthly[1].RetiredAt);
            Assert.Equal(25_00, (await ReadAsync()).Plans.Single(p => p.Key == "pro").MonthlyCents);
        }

        [Fact]
        public async Task An_amount_the_plan_has_had_before_gets_its_old_price_back()
        {
            await SaveAsync(Pro());
            var first = (await platform.BillingPrices.SingleAsync(p => p.Kind == "yearly")).ProviderPriceId;
            await SaveAsync(Pro(yearly: 220_00));
            gateway.Made.Clear();
            gateway.Switched.Clear();

            await SaveAsync(Pro(yearly: 200_00));

            Assert.Empty(gateway.Made);
            Assert.Contains((first, true), gateway.Switched);
            Assert.Equal(2, await platform.BillingPrices.CountAsync(p => p.Kind == "yearly"));
            Assert.Equal(first, (await platform.BillingPrices.SingleAsync(p => p.Kind == "yearly" && p.RetiredAt == null)).ProviderPriceId);
        }

        [Fact]
        public async Task A_setup_fee_of_nothing_retires_its_price_and_the_plan_can_still_be_bought()
        {
            await SaveAsync(Pro());
            gateway.Made.Clear();

            var model = await SaveAsync(Pro(setup: 0));

            Assert.Empty(gateway.Made);
            Assert.NotNull((await platform.BillingPrices.SingleAsync(p => p.Kind == "setup")).RetiredAt);
            var pro = model.Plans.Single(p => p.Key == "pro");
            Assert.Equal(0, pro.SetupCents);
            Assert.True(pro.AtProvider);
        }

        [Fact]
        public async Task Sandbox_prices_are_not_used_once_the_key_is_live()
        {
            await SaveAsync(Pro());
            gateway.IsLive = true;

            var before = await ReadAsync();
            Assert.False(before.TestMode);
            Assert.False(before.Plans.Single(p => p.Key == "pro").AtProvider);

            gateway.Made.Clear();
            var after = await SaveAsync(Pro());

            Assert.Equal(3, gateway.Made.Count);
            Assert.Empty(gateway.Switched);
            Assert.True(after.Plans.Single(p => p.Key == "pro").AtProvider);
            Assert.Equal(3, await platform.BillingPrices.CountAsync(p => p.IsLive));
            Assert.Equal(3, await platform.BillingPrices.CountAsync(p => !p.IsLive && p.RetiredAt == null));
        }

        // ---- When the provider fails

        [Fact]
        public async Task When_the_provider_refuses_an_amount_that_one_stays_as_it_was_and_the_ones_before_it_are_saved()
        {
            await SaveAsync(Pro());
            gateway.FailOn = "monthly";

            var ex = await Assert.ThrowsAsync<CustomValidationException>(() => SaveAsync(Pro(setup: 450_00, monthly: 25_00, yearly: 250_00)));
            Assert.Contains("monthly price", ex.Errors.Values.SelectMany(v => v).Single());
            // Stripe's own words are never shown
            Assert.DoesNotContain("secret", ex.Errors.Values.SelectMany(v => v).Single());

            gateway.FailOn = null;
            var pro = (await ReadAsync()).Plans.Single(p => p.Key == "pro");
            Assert.Equal((450_00, 20_00, 200_00), (pro.SetupCents, pro.MonthlyCents, pro.YearlyCents));
            Assert.True(pro.AtProvider);
            Assert.Null((await platform.BillingPrices.SingleAsync(p => p.Kind == "monthly")).RetiredAt);
        }

        [Fact]
        public async Task When_the_old_price_cannot_be_retired_the_old_price_stays_in_use()
        {
            await SaveAsync(Pro());
            gateway.FailSwitch = true;

            await Assert.ThrowsAsync<CustomValidationException>(() => SaveAsync(Pro(yearly: 250_00)));

            gateway.FailSwitch = false;
            platform.ChangeTracker.Clear();
            var yearly = await platform.BillingPrices.SingleAsync(p => p.Kind == "yearly");
            Assert.Equal(200_00, yearly.AmountCents);
            Assert.Null(yearly.RetiredAt);
            Assert.Equal(200_00, (await ReadAsync()).Plans.Single(p => p.Key == "pro").YearlyCents);
        }

        // ---- The public page

        [Fact]
        public async Task A_save_gives_the_public_page_every_plans_amounts()
        {
            var model = await SaveAsync(Pro(yearly: 220_00, offered: false));

            Assert.True(model.ShownOnSite);
            var written = JObject.Parse(edge.Written[BillingPlanEdge.Key]);
            Assert.Equal(Now.ToUnixTimeSeconds(), (long)written["version"]!);
            // Nothing says anyone may buy, so the page's buttons stay on the contact form
            Assert.False((bool)written["signup"]!);
            Assert.Equal(400_00, (int)written["plans"]!["pro"]!["setup"]!);
            Assert.Equal(20_00, (int)written["plans"]!["pro"]!["monthly"]!);
            Assert.Equal(220_00, (int)written["plans"]!["pro"]!["yearly"]!);
            Assert.False((bool)written["plans"]!["pro"]!["offered"]!);
            // A plan nobody has saved is there too, at what the catalogue says
            Assert.Equal(200_00, (int)written["plans"]!["basic"]!["setup"]!);
            Assert.True((bool)written["plans"]!["basic"]!["offered"]!);
        }

        [Theory]
        [InlineData("open", true, true)]
        [InlineData("open", false, false)]
        [InlineData("preview", true, false)]
        [InlineData("closed", true, false)]
        public async Task The_page_is_told_its_buttons_may_lead_to_sign_up_only_when_anyone_may_buy(string setting, bool live, bool expected)
        {
            gateway.IsLive = live;
            var settings = Microsoft.Extensions.Options.Options.Create(new Elysian.Infrastructure.Settings.BillingSettings
            {
                Signup = setting, SignupTenant = "smithadigital", SiteUrl = "https://smithadigital.example",
            });
            var user = new Mock<IClaimsPrincipalAccessor>();
            var handler = new SaveBillingPlanCommandHandler(platform, user.Object, new Clock(), NullLogger<SaveBillingPlanCommandHandler>.Instance, gateway, edge, settings);

            await handler.Handle(Pro(), default);

            Assert.Equal(expected, (bool)JObject.Parse(edge.Written[BillingPlanEdge.Key])["signup"]!);
        }

        [Fact]
        public async Task The_amounts_are_saved_even_when_the_public_page_cannot_be_told()
        {
            edge.Fail = true;

            var model = await SaveAsync(Pro(setup: 450_00));

            Assert.False(model.ShownOnSite);
            Assert.Equal(450_00, model.Plans.Single(p => p.Key == "pro").SetupCents);
        }

        [Fact]
        public async Task A_host_with_no_edge_store_saves_and_says_the_page_was_not_told()
        {
            Assert.False((await Saver(gateway, null).Handle(Pro(), default)).ShownOnSite);

            edge.IsConfigured = false;
            Assert.False((await SaveAsync(Pro())).ShownOnSite);
            Assert.Empty(edge.Written);
        }

        // ---- What may be sent

        [Theory]
        [InlineData("pro", 400_00, 20_00, 200_00, null, true)]
        [InlineData("BASIC", 0, 1_00, 10_000_00, 2000, true)]
        [InlineData("enterprise", 400_00, 20_00, 200_00, null, false)]
        [InlineData(null, 400_00, 20_00, 200_00, null, false)]
        [InlineData("pro", 50, 20_00, 200_00, null, false)]
        [InlineData("pro", -1, 20_00, 200_00, null, false)]
        [InlineData("pro", 400_00, 0, 200_00, null, false)]
        [InlineData("pro", 400_00, 20_00, 0, null, false)]
        [InlineData("pro", 400_00, 20_00, 10_000_01, null, false)]
        [InlineData("pro", 400_00, 20_00, 200_00, 0, false)]
        [InlineData("pro", 400_00, 20_00, 200_00, 2001, false)]
        public void Only_a_known_plan_with_sensible_amounts_is_accepted(string? key, int setup, int monthly, int yearly, int? storage, bool valid) =>
            Assert.Equal(valid, new SaveBillingPlanCommandValidator().Validate(new SaveBillingPlanCommand(key, setup, monthly, yearly, storage)).IsValid);

        [Fact]
        public void Only_a_platform_admin_may_read_or_set_what_a_plan_costs()
        {
            Assert.NotEmpty(typeof(GetBillingPlansQuery).GetCustomAttributes(typeof(RequiresPlatformAdminAttribute), false));
            Assert.NotEmpty(typeof(SaveBillingPlanCommand).GetCustomAttributes(typeof(RequiresPlatformAdminAttribute), false));
        }

        // ---- What Stripe is sent

        [Fact]
        public void A_plans_recurring_prices_share_one_product_and_its_setup_has_its_own()
        {
            var monthly = StripeBillingGateway.PriceOptions(new NewBillingPrice("pro", "Pro", BillingPriceKinds.Monthly, 20_00));
            Assert.Equal("site-pro", monthly.Product);
            Assert.Equal("usd", monthly.Currency);
            Assert.Equal(20_00, monthly.UnitAmount);
            Assert.Equal("month", monthly.Recurring.Interval);

            var yearly = StripeBillingGateway.PriceOptions(new NewBillingPrice("pro", "Pro", BillingPriceKinds.Yearly, 200_00));
            Assert.Equal("site-pro", yearly.Product);
            Assert.Equal("year", yearly.Recurring.Interval);

            var setup = StripeBillingGateway.PriceOptions(new NewBillingPrice("pro", "Pro", BillingPriceKinds.Setup, 400_00));
            Assert.Equal("site-pro-setup", setup.Product);
            Assert.Null(setup.Recurring);
            Assert.Equal("pro", setup.Metadata["plan"]);
            Assert.Equal("setup", setup.Metadata["kind"]);

            var product = StripeBillingGateway.ProductOptions(new NewBillingPrice("pro", "Pro", BillingPriceKinds.Setup, 400_00));
            Assert.Equal("site-pro-setup", product.Id);
            Assert.Equal("Pro site setup", product.Name);
            Assert.Equal("Pro site", StripeBillingGateway.ProductOptions(new NewBillingPrice("pro", "Pro", BillingPriceKinds.Yearly, 1)).Name);
        }

        [Fact]
        public void The_billing_page_keeps_the_dashboards_settings_and_switches_one_plans_two_prices_only()
        {
            var dashboard = new Stripe.BillingPortal.ConfigurationFeatures
            {
                CustomerUpdate = new() { Enabled = true, AllowedUpdates = ["email", "address"] },
                InvoiceHistory = new() { Enabled = true },
                PaymentMethodUpdate = new() { Enabled = true },
                SubscriptionCancel = new()
                {
                    Enabled = true, Mode = "at_period_end", ProrationBehavior = "none",
                    CancellationReason = new() { Enabled = true, Options = ["too_expensive", "other"] },
                },
                SubscriptionUpdate = new() { Enabled = false },
            };

            var features = StripeBillingGateway.PortalFeatures(dashboard, new PortalSwitching("basic", "Basic", "price_m", "price_y"));

            Assert.Equal((true, true, true), (features.CustomerUpdate.Enabled, features.InvoiceHistory.Enabled, features.PaymentMethodUpdate.Enabled));
            Assert.Equal((true, "at_period_end", "none"), (features.SubscriptionCancel.Enabled, features.SubscriptionCancel.Mode, features.SubscriptionCancel.ProrationBehavior));
            Assert.Equal(true, features.SubscriptionCancel.CancellationReason.Enabled);

            var update = features.SubscriptionUpdate;
            Assert.Equal((true, "always_invoice", "continue_trial"), (update.Enabled, update.ProrationBehavior, update.TrialUpdateBehavior));
            // On a schedule, a subscription couldn't be cancelled or changed from the back office
            Assert.Null(update.ScheduleAtPeriodEnd);
            var product = Assert.Single(update.Products);
            Assert.Equal("site-basic", product.Product);
            Assert.Equal(2, product.Prices.Count);

            var profile = StripeBillingGateway.PortalProfile(new() { Headline = "", PrivacyPolicyUrl = "", TermsOfServiceUrl = "https://example.com/terms/" });
            Assert.Equal((null, null, "https://example.com/terms/"), (profile.Headline, profile.PrivacyPolicyUrl, profile.TermsOfServiceUrl));

            // What is switched off in the dashboard stays off
            var off = StripeBillingGateway.PortalFeatures(new(), new PortalSwitching("basic", "Basic", "price_m", "price_y"));
            Assert.Equal((false, false, false), (off.InvoiceHistory.Enabled, off.PaymentMethodUpdate.Enabled, off.SubscriptionCancel.Enabled));
        }

        private sealed class Clock : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => Now;
        }

        private sealed partial class Gateway : IBillingGateway
        {
            public bool IsConfigured => true;
            public bool IsLive { get; set; }
            public string? FailOn { get; set; }
            public bool FailSwitch { get; set; }
            public List<NewBillingPrice> Made { get; } = [];
            public List<(string Id, bool Active)> Switched { get; } = [];
            public List<string> Calls { get; } = [];
            private int next;

            public Task<string> CreatePriceAsync(NewBillingPrice price, CancellationToken cancellationToken = default)
            {
                if (price.Kind == FailOn)
                {
                    throw new PaymentGatewayException("Stripe couldn't make a price (secret detail).");
                }

                Made.Add(price);
                Calls.Add($"make {price.Kind} {price.AmountCents}");
                return Task.FromResult($"price_{(IsLive ? "live" : "test")}_{++next}");
            }

            public Task SetPriceActiveAsync(string priceId, bool active, CancellationToken cancellationToken = default)
            {
                if (FailSwitch)
                {
                    throw new PaymentGatewayException("Stripe couldn't retire a price.");
                }

                Switched.Add((priceId, active));
                Calls.Add($"switch {priceId} {active}");
                return Task.CompletedTask;
            }
        }

        private sealed partial class Gateway
        {
            public Task<CheckoutPage> CreateSiteCheckoutAsync(NewSiteCheckout checkout, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<SiteCheckoutState> GetSiteCheckoutAsync(string checkoutId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<SiteCheckoutState> ExpireSiteCheckoutAsync(string checkoutId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public BillingEvent? ReadEvent(string payload, string? signature) => null;
            public Task<CheckoutPage> CreateBillCheckoutAsync(NewBillCheckout checkout, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<OncePaymentState?> GetOncePaymentAsync(string paymentId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<int> RefundInvoiceAsync(string invoiceId, int? amountCents, string reference, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task CancelSubscriptionAsync(string subscriptionId, bool atPeriodEnd, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task ResumeSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task ChangeSubscriptionAsync(SubscriptionChange change, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task ExtendSubscriptionAsync(string subscriptionId, DateTimeOffset until, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<string> CreatePortalLinkAsync(string customerId, string returnUrl, PortalSwitching? switching = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<SubscriptionState?> GetSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default) => Task.FromResult<SubscriptionState?>(null);
            public Task<IReadOnlyList<InvoiceState>> ListInvoicesAsync(string subscriptionId, DateTimeOffset chargesSince, CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<InvoiceState>>([]);
        }

        private sealed class Edge : IEdgeConfigStore
        {
            public bool IsConfigured { get; set; } = true;
            public bool Fail { get; set; }
            public Dictionary<string, string> Written { get; } = [];

            public Task PutAsync(string key, string json, CancellationToken cancellationToken)
            {
                if (Fail)
                {
                    throw new InvalidOperationException("The edge store refused the write.");
                }

                Written[key] = json;
                return Task.CompletedTask;
            }

            public Task DeleteAsync(string key, CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }
}
