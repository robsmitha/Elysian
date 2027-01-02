using Elysian.Application.Exceptions;
using Elysian.Application.Features.Billing;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Platform.Commands;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Billing
{
    public sealed class SiteOrderTests : IDisposable
    {
        private const string Seller = "smithadigital";
        private const string Inbox = "owner@smithadigital.example";

        private readonly string database = Guid.NewGuid().ToString();
        private readonly PlatformContext platform;
        private readonly Clock clock = new();
        private readonly Gateway gateway = new();
        private readonly Mailer mailer = new();
        private readonly Queue queue = new();
        private readonly Human human = new();
        private readonly BillingSettings billing = new() { Signup = BillingSettings.Open, SignupTenant = Seller, SiteUrl = "https://smithadigital.example" };
        private readonly StripeSettings stripe = new() { AdminAppUrl = "https://manage.example.com" };
        private readonly PlatformDomainSettings domains = new() { Domains = { ["photography"] = "framenice.example" } };
        private SiteTemplateCatalog templates = SiteTemplateCatalog.FromJson(TemplateJson("classic", 1));
        private string tenant = Seller;

        public SiteOrderTests()
        {
            platform = Context();
            platform.MerchantTypes.Add(PlatformContext.Stamp(new MerchantType { MerchantTypeId = 2, Name = "Store", Description = "Store" }, "seed", clock.Now));
            // Both plans have been saved, so Stripe has their prices
            foreach (var plan in SitePlanCatalog.All)
            {
                platform.BillingPrices.AddRange(
                    Price(plan.Key, BillingPriceKinds.Setup, plan.SetupCents),
                    Price(plan.Key, BillingPriceKinds.Monthly, plan.MonthlyCents),
                    Price(plan.Key, BillingPriceKinds.Yearly, plan.YearlyCents));
            }
            platform.SaveChanges();
            // The sandbox is not open to everyone, so most tests run as it will be when live
            gateway.IsLive = true;
            foreach (var price in platform.BillingPrices) price.IsLive = true;
            platform.SaveChanges();
        }

        public void Dispose() => platform.Dispose();

        private PlatformContext Context() => new(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(database).Options);

        private BillingPrice Price(string plan, string kind, int cents) => PlatformContext.Stamp(
            new BillingPrice { PlanKey = plan, Kind = kind, AmountCents = cents, ProviderPriceId = $"price_{plan}_{kind}" }, "seed", clock.Now);

        private static string TemplateJson(string key, int version) => $$"""
            {
              "key": "{{key}}", "version": {{version}}, "name": "{{key}}",
              "palettes": [ { "key": "paper", "name": "Paper", "background": "#ffffff", "surface": "#f3f5f7", "text": "#16181d", "muted": "#4a5160", "accent": "#1f5f4f", "onAccent": "#ffffff" } ],
              "fonts": [ { "key": "sans", "name": "Sans" } ],
              "fields": [],
              "links": [],
              "categories": [ { "slug": "weddings", "name": "Weddings" } ]
            }
            """;

        private SiteOrders Orders(PlatformContext? context = null, IEmailService? email = null)
        {
            context ??= platform;
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(new ElysianTenantInfo { Id = "t", Identifier = tenant }));
            var resend = new Mock<ITenantSettings<ResendSettings>>();
            resend.SetupGet(r => r.Value).Returns(new ResendSettings { ToEmailAddress = Inbox });
            var create = new CreateTenantCommandHandler(context, new ClaimsPrincipalAccessor(), clock, Options.Create(new AuthSettings()), templates,
                domains: Options.Create(domains));
            return new SiteOrders(context, Options.Create(billing), Options.Create(stripe), clock, NullLogger<SiteOrders>.Instance, accessor.Object,
                create, gateway, email ?? mailer, resend.Object, Options.Create(domains), templates: templates);
        }

        private static StartSiteOrderCommand Form(string plan = "pro", string interval = "monthly", string identifier = "harbor-pine", string? previewKey = null,
            string? website = null) =>
            new(plan, interval, "Harbor & Pine", identifier, "Sam Rivera", "sam@example.com", "I own harborpine.com", true, "turnstile-token", website, previewKey);

        private Task<StartedSiteOrder> StartAsync(StartSiteOrderCommand? form = null) =>
            new StartSiteOrderCommandHandler(Orders(), human, Options.Create(billing), NullLogger<StartSiteOrderCommandHandler>.Instance)
                .Handle((form ?? Form()) with { RemoteIp = "203.0.113.9" }, default);

        private Task<SiteOrderModel> CheckAsync(string token, SiteOrders? orders = null) =>
            new CheckSiteOrderCommandHandler(orders ?? Orders(), NullLogger<CheckSiteOrderCommandHandler>.Instance).Handle(new CheckSiteOrderCommand(token), default);

        private Task<SiteOrderModel> CancelAsync(string token) =>
            new CancelSiteOrderCommandHandler(Orders(), NullLogger<CancelSiteOrderCommandHandler>.Instance).Handle(new CancelSiteOrderCommand(token), default);

        private Task<SettledSiteOrders> RunJobAsync(IEmailService? email = null) =>
            new SettleSiteOrdersCommandHandler(Orders(email: email), platform, clock, NullLogger<SettleSiteOrdersCommandHandler>.Instance)
                .Handle(new SettleSiteOrdersCommand(), default);

        private Task<bool> SweepAsync() =>
            new EnqueueDueSiteOrdersCommandHandler(platform, queue, clock, Options.Create(billing), gateway).Handle(new EnqueueDueSiteOrdersCommand(), default);

        /// <summary>Starts an order and returns the token Stripe would bring the buyer back with</summary>
        private async Task<string> StartedAsync(StartSiteOrderCommand? form = null)
        {
            await StartAsync(form);
            return gateway.Checkouts.Last().SuccessUrl.Split("order=")[1];
        }

        private async Task<SiteOrder> OrderAsync()
        {
            platform.ChangeTracker.Clear();
            return await platform.SiteOrders.SingleAsync();
        }

        // ---- What the site starts with

        [Theory]
        [InlineData(true, "families", " Tampa ", "families", "Tampa")]
        [InlineData(true, null, null, "", null)]
        [InlineData(false, "families", "Tampa", null, null)]
        public async Task The_site_is_filled_with_the_samples_the_buyer_asked_for(bool samples, string? specialty, string? city, string? expected, string? expectedCity)
        {
            var token = await StartedAsync(Form() with { Samples = samples, Specialty = specialty, City = city });
            Assert.Equal((expected, expectedCity), ((await OrderAsync()).SampleSpecialty, (await OrderAsync()).City));

            gateway.Pay();
            await CheckAsync(token);

            var ask = Elysian.Application.Features.Samples.TenantSamples.Read((await platform.Tenants.SingleAsync(t => t.Identifier == "harbor-pine")).Samples).Ask;
            Assert.Equal(expected == null ? null : new Elysian.Application.Features.Samples.SampleAsk(expected, "Sam", expectedCity), ask);
        }

        // ---- The template it starts with

        private async Task<ElysianTenantInfo> SiteAsync()
        {
            platform.ChangeTracker.Clear();
            return await platform.Tenants.SingleAsync(t => t.Identifier == "harbor-pine");
        }

        [Fact]
        public async Task The_site_is_made_with_the_template_the_buyer_chose_at_its_newest_version()
        {
            templates = SiteTemplateCatalog.FromJson(TemplateJson("classic", 1), TemplateJson("journal", 1), TemplateJson("gallery", 1), TemplateJson("gallery", 2));
            var token = await StartedAsync(Form() with { Template = " Gallery " });
            Assert.Equal("gallery", (await OrderAsync()).TemplateKey);

            gateway.Pay();
            Assert.Equal(SiteOrderStates.Ready, (await CheckAsync(token)).State);

            var site = await SiteAsync();
            Assert.Equal(("gallery", 2), (site.TemplateKey, site.TemplateVersion));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        public async Task Without_a_template_the_site_gets_the_platforms_default_as_before(string? template)
        {
            templates = SiteTemplateCatalog.FromJson(TemplateJson("classic", 1), TemplateJson("journal", 1), TemplateJson("gallery", 1));
            var token = await StartedAsync(Form() with { Template = template });
            Assert.Null((await OrderAsync()).TemplateKey);

            gateway.Pay();
            await CheckAsync(token);

            Assert.Equal(PlatformCatalog.Find(PlatformNames.Photography)!.DefaultTemplate, (await SiteAsync()).TemplateKey);
        }

        [Fact]
        public async Task A_template_taken_away_after_the_order_still_leaves_the_buyer_a_site_on_the_default()
        {
            templates = SiteTemplateCatalog.FromJson(TemplateJson("classic", 1), TemplateJson("journal", 1), TemplateJson("gallery", 1));
            var token = await StartedAsync(Form() with { Template = "gallery" });

            // A release between the order and its payment no longer has it
            templates = SiteTemplateCatalog.FromJson(TemplateJson("classic", 1), TemplateJson("journal", 1));
            gateway.Pay();

            Assert.Equal(SiteOrderStates.Ready, (await CheckAsync(token)).State);
            var order = await OrderAsync();
            Assert.Equal((SiteOrderStatuses.Provisioned, null), (order.Status, order.Problem));
            // What they asked for is kept on the order, so the platform's owner can see it and offer the change
            Assert.Equal("gallery", order.TemplateKey);
            Assert.Equal("journal", (await SiteAsync()).TemplateKey);
            Assert.Single(mailer.Sent, m => m.To == "sam@example.com");
        }

        [Fact]
        public void Only_a_template_this_host_draws_sites_with_can_be_chosen()
        {
            var validator = new StartSiteOrderCommandValidator(SiteTemplateCatalog.FromJson(TemplateJson("classic", 1), TemplateJson("gallery", 1)));
            Assert.True(validator.Validate(Form() with { Template = "gallery" }).IsValid);
            Assert.True(validator.Validate(Form() with { Template = " Gallery " }).IsValid);
            Assert.True(validator.Validate(Form() with { Template = null }).IsValid);
            Assert.True(validator.Validate(Form() with { Template = "" }).IsValid);

            foreach (var unknown in new[] { "neon", "gallery-2", new string('x', 500) })
            {
                var error = Assert.Single(validator.Validate(Form() with { Template = unknown }).Errors);
                Assert.Equal((nameof(StartSiteOrderCommand.Template), "That template isn't available. Choose another."), (error.PropertyName, error.ErrorMessage));
            }

            // A host given no templates offers no choice of one
            Assert.False(new StartSiteOrderCommandValidator().Validate(Form() with { Template = "gallery" }).IsValid);
            Assert.True(new StartSiteOrderCommandValidator().Validate(Form()).IsValid);
        }

        // ---- Who may buy

        // ---- Another kind of site: short-term stays

        private static string StaysTemplateJson(string key = "haven") =>
            TemplateJson(key, 1).Replace($"\"key\": \"{key}\"", $"\"key\": \"{key}\", \"platform\": \"stays\"");

        [Fact]
        public async Task Each_kind_of_sites_form_lists_its_own_plans_and_its_own_address_and_never_the_others()
        {
            domains.Domains["stays"] = "staynice.example";

            // Asked as it always was, with no kind named: a photographer's, exactly as before
            var photography = await new GetSignupStateQueryHandler(Orders()).Handle(new GetSignupStateQuery(), default);
            Assert.Equal((".framenice.example", "basic,pro"), (photography.AddressSuffix, string.Join(",", photography.Plans.Select(p => p.Key))));
            Assert.Equal(photography, await new GetSignupStateQueryHandler(Orders()).Handle(new GetSignupStateQuery(null, "photography"), default) with { Plans = photography.Plans });

            var stays = await new GetSignupStateQueryHandler(Orders()).Handle(new GetSignupStateQuery(null, " Stays "), default);
            Assert.Equal((true, ".staynice.example", "stays"), (stays.Open, stays.AddressSuffix, string.Join(",", stays.Plans.Select(p => p.Key))));
            Assert.Equal((400_00, 20_00, 200_00), (stays.Plans[0].SetupCents, stays.Plans[0].MonthlyCents, stays.Plans[0].YearlyCents));

            // A kind nobody sells has nothing to buy and no address
            var boats = await new GetSignupStateQueryHandler(Orders()).Handle(new GetSignupStateQuery(null, "boats"), default);
            Assert.Equal((true, (string?)null), (boats.Open, boats.AddressSuffix));
            Assert.Empty(boats.Plans);

            // The name is one site's whatever its kind; the address shown is its own kind's
            var (free, name, address, _) = await new CheckSiteAddressQueryHandler(Orders()).Handle(new CheckSiteAddressQuery("Harbor-Pine", null, "stays"), default);
            Assert.Equal((true, "harbor-pine", "harbor-pine.staynice.example"), (free, name, address));
            var (_, _, asBefore, _) = await new CheckSiteAddressQueryHandler(Orders()).Handle(new CheckSiteAddressQuery("Harbor-Pine"), default);
            Assert.Equal("harbor-pine.framenice.example", asBefore);

            // Until the platform's owner has saved the stays plan, Stripe has no price for it and it isn't listed
            platform.BillingPrices.RemoveRange(await platform.BillingPrices.Where(p => p.PlanKey == "stays").ToListAsync());
            await platform.SaveChangesAsync();
            Assert.Empty((await Orders().StateAsync(null, default, "stays")).Plans);
            Assert.Equal(2, (await Orders().StateAsync(null, default)).Plans.Count);
            await Assert.ThrowsAsync<CustomValidationException>(() => StartAsync(Form(plan: "stays")));
            Assert.Empty(platform.SiteOrders);
        }

        [Fact]
        public async Task A_paid_order_for_the_stays_plan_makes_a_stays_site_on_a_stays_template_with_what_a_stays_site_includes()
        {
            domains.Domains["stays"] = "staynice.example";
            templates = SiteTemplateCatalog.FromJson(TemplateJson("classic", 1), TemplateJson("journal", 1), StaysTemplateJson());

            // Asked for, so noted on the order, without what a photographer photographs: a stays site has one
            // set of samples. This host was given none, so the site is made with none (CreateTenantCommand decides).
            var token = await StartedAsync(Form(plan: "stays") with { Samples = true, Specialty = "weddings", City = "Tampa" });
            var order = await OrderAsync();
            Assert.Equal(("stays", string.Empty, "Tampa", 400_00, 20_00), (order.PlanKey, order.SampleSpecialty, order.City, order.SetupCents, order.RecurringCents));

            gateway.Pay();
            var model = await CheckAsync(token);

            Assert.Equal((SiteOrderStates.Ready, "harbor-pine.staynice.example"), (model.State, model.Address));
            var site = await SiteAsync();
            Assert.Equal((PlatformNames.Stays, RuntimeNames.Cloud, "haven", (string?)null), (site.Platform, site.Runtime, site.TemplateKey, site.Samples));
            Assert.Equal(new[] { ModuleNames.Photos, ModuleNames.Stays }.Order(), (await platform.TenantModules.Select(m => m.ModuleKey).ToListAsync()).Order());
            Assert.Contains("https://harbor-pine.staynice.example", mailer.Sent.Single(m => m.To == "sam@example.com").TextBody);
        }

        [Fact]
        public void A_site_is_only_ever_started_on_a_template_of_its_own_kind()
        {
            var validator = new StartSiteOrderCommandValidator(SiteTemplateCatalog.FromJson(TemplateJson("classic", 1), StaysTemplateJson()));

            Assert.True(validator.Validate(Form(plan: "stays") with { Template = "haven" }).IsValid);
            Assert.True(validator.Validate(Form(plan: "stays") with { Template = null }).IsValid);
            Assert.True(validator.Validate(Form(plan: "pro") with { Template = "classic" }).IsValid);
            foreach (var crossed in new[] { Form(plan: "stays") with { Template = "classic" }, Form(plan: "pro") with { Template = "haven" }, Form(plan: "basic") with { Template = "haven" } })
            {
                var error = Assert.Single(validator.Validate(crossed).Errors);
                Assert.Equal((nameof(StartSiteOrderCommand.Template), StartSiteOrderCommandValidator.TemplateUnavailable), (error.PropertyName, error.ErrorMessage));
            }
        }

        [Fact]
        public void A_plan_suits_its_own_kind_of_site_and_a_site_built_by_hand_keeps_the_photography_plans_it_could_always_have()
        {
            Assert.Equal(["basic", "pro"], SitePlanCatalog.For(null).Select(p => p.Key));
            Assert.Equal(["basic", "pro"], SitePlanCatalog.For(" Photography ").Select(p => p.Key));
            Assert.Equal(["stays"], SitePlanCatalog.For(PlatformNames.Stays).Select(p => p.Key));
            Assert.Empty(SitePlanCatalog.For(PlatformNames.Personal));

            foreach (var plan in new[] { SitePlanCatalog.Basic, SitePlanCatalog.Pro })
            {
                Assert.True(SitePlanCatalog.Suits(plan, null));
                Assert.True(SitePlanCatalog.Suits(plan, PlatformNames.Photography));
                Assert.True(SitePlanCatalog.Suits(plan, PlatformNames.Personal));
                Assert.False(SitePlanCatalog.Suits(plan, PlatformNames.Stays));
                // Nor a shop, whether or not it has plans of its own yet
                Assert.False(SitePlanCatalog.Suits(plan, PlatformNames.Shop));
                Assert.False(SitePlanCatalog.Suits(plan, "a-kind-there-is-not-yet"));
            }
            Assert.False(SitePlanCatalog.Suits(SitePlanCatalog.Stays, PlatformNames.Shop));
            Assert.True(SitePlanCatalog.Suits(SitePlanCatalog.Stays, PlatformNames.Stays));
            Assert.False(SitePlanCatalog.Suits(SitePlanCatalog.Stays, null));
            Assert.False(SitePlanCatalog.Suits(SitePlanCatalog.Stays, PlatformNames.Photography));
            Assert.False(SitePlanCatalog.Suits(SitePlanCatalog.Stays, PlatformNames.Personal));

            // What the stays plan switches on is what a stays site includes, and nothing a photographer's plan sells
            Assert.Equal(PlatformCatalog.Find(PlatformNames.Stays)!.IncludedModules, SitePlanCatalog.Stays.Modules);
            Assert.Equal(PlatformNames.Stays, SitePlanCatalog.Stays.Platform);
        }

        [Fact]
        public async Task Sign_up_is_closed_until_it_is_opened_and_says_nothing_of_the_plans()
        {
            billing.Signup = "anything else";
            var state = await Orders().StateAsync(null, default);
            Assert.False(state.Open);
            Assert.Empty(state.Plans);
            Assert.Null(state.AddressSuffix);

            var ex = await Assert.ThrowsAsync<CustomValidationException>(() => StartAsync());
            Assert.Contains("isn't open yet", ex.Errors.Values.SelectMany(v => v).Single());
            Assert.Empty(platform.SiteOrders);
        }

        [Fact]
        public async Task Open_shows_the_plans_that_can_be_bought_and_what_follows_a_sites_name()
        {
            var state = await Orders().StateAsync(null, default);

            Assert.True(state.Open);
            Assert.False(state.TestMode);
            Assert.Equal(".framenice.example", state.AddressSuffix);
            Assert.Equal(["basic", "pro"], state.Plans.Select(p => p.Key));
            Assert.Equal((400_00, 20_00, 200_00), (state.Plans[1].SetupCents, state.Plans[1].MonthlyCents, state.Plans[1].YearlyCents));
        }

        [Fact]
        public async Task A_plan_that_is_not_offered_or_has_no_price_at_the_provider_cannot_be_bought()
        {
            platform.BillingPlans.Add(PlatformContext.Stamp(new BillingPlan { PlanKey = "basic", SetupCents = 200_00, MonthlyCents = 20_00, YearlyCents = 200_00, IsOffered = false }, "seed", clock.Now));
            platform.BillingPrices.Remove(await platform.BillingPrices.SingleAsync(p => p.PlanKey == "pro" && p.Kind == "yearly"));
            await platform.SaveChangesAsync();

            Assert.Empty((await Orders().StateAsync(null, default)).Plans);
            await Assert.ThrowsAsync<CustomValidationException>(() => StartAsync());
        }

        [Fact]
        public async Task With_a_sandbox_key_open_means_preview_and_only_the_owners_link_gets_in()
        {
            gateway.IsLive = false;
            foreach (var price in platform.BillingPrices) price.IsLive = false;
            await platform.SaveChangesAsync();

            Assert.Equal(BillingSettings.Preview, Orders().Mode);
            Assert.False((await Orders().StateAsync(null, default)).Open);

            var admin = new Mock<IClaimsPrincipalAccessor>();
            var link = await new CreateSignupPreviewLinkCommandHandler(platform, admin.Object, clock, Options.Create(billing)).Handle(new CreateSignupPreviewLinkCommand(), default);
            Assert.StartsWith("https://smithadigital.example/start/?signup=", link.Url);
            var key = link.Url.Split("signup=")[1];

            var state = await Orders().StateAsync(key, default);
            Assert.True(state.Open);
            Assert.True(state.TestMode);
            Assert.False((await Orders().StateAsync(key + "x", default)).Open);
            Assert.False((await Orders().StateAsync(new string('a', 43), default)).Open);

            await Assert.ThrowsAsync<CustomValidationException>(() => StartAsync());
            await StartAsync(Form(previewKey: key));
            Assert.False((await OrderAsync()).IsLive);

            // A new link ends the old one
            var second = await new CreateSignupPreviewLinkCommandHandler(platform, admin.Object, clock, Options.Create(billing)).Handle(new CreateSignupPreviewLinkCommand(), default);
            Assert.False((await Orders().StateAsync(key, default)).Open);
            Assert.True((await Orders().StateAsync(second.Url.Split("signup=")[1], default)).Open);

            var settings = await new GetSignupSettingsQueryHandler(Orders(), platform).Handle(new GetSignupSettingsQuery(), default);
            Assert.Equal(new SignupSettingsModel(BillingSettings.Preview, true), settings);
        }

        [Fact]
        public async Task Only_the_site_that_sells_sites_can_reach_any_of_it()
        {
            var token = await StartedAsync();
            tenant = "aspensmitha";

            await Assert.ThrowsAsync<NotFoundException>(() => StartAsync(Form(identifier: "other")));
            await Assert.ThrowsAsync<NotFoundException>(() => CheckAsync(token));
            await Assert.ThrowsAsync<NotFoundException>(() => CancelAsync(token));
            await Assert.ThrowsAsync<NotFoundException>(() => RunJobAsync());
            await Assert.ThrowsAsync<NotFoundException>(() => new GetSignupStateQueryHandler(Orders()).Handle(new GetSignupStateQuery(), default));
            await Assert.ThrowsAsync<NotFoundException>(() => new CheckSiteAddressQueryHandler(Orders()).Handle(new CheckSiteAddressQuery("free-name"), default));
        }

        // ---- The site's name

        [Fact]
        public async Task A_name_is_free_unless_it_is_malformed_reserved_taken_or_being_paid_for()
        {
            var orders = Orders();
            Assert.Equal(new SiteAddressModel(true, "harbor-pine", "harbor-pine.framenice.example", null), await orders.CheckAddressAsync(" Harbor-Pine ", default));
            Assert.False((await orders.CheckAddressAsync("ab", default)).Available);
            Assert.False((await orders.CheckAddressAsync("har bor", default)).Available);
            Assert.Contains("reserved", (await orders.CheckAddressAsync(TenantIdentifiers.Reserved.First(), default)).Problem);

            await StartAsync();
            var held = await orders.CheckAddressAsync("harbor-pine", default);
            Assert.False(held.Available);
            Assert.Contains("taken", held.Problem);
            var ex = await Assert.ThrowsAsync<CustomValidationException>(() => StartAsync());
            Assert.True(ex.Errors.ContainsKey(nameof(StartSiteOrderCommand.Identifier)));

            // The hold runs out with the payment page
            clock.Now = clock.Now.AddMinutes(61);
            Assert.True((await orders.CheckAddressAsync("harbor-pine", default)).Available);
        }

        // preview-journal.{platform domain} is the Journal template's preview
        [Theory]
        [InlineData("preview", false)]
        [InlineData("preview-x", false)]
        [InlineData(" Preview-Journal ", false)]
        [InlineData("previewer", true)]
        public async Task A_templates_preview_address_can_never_be_bought(string name, bool available)
        {
            var check = await Orders().CheckAddressAsync(name, default);
            Assert.Equal((available, available ? null : "That name is reserved. Please choose another."), (check.Available, check.Problem));

            var errors = new StartSiteOrderCommandValidator().Validate(Form() with { Identifier = name }).Errors;
            Assert.Equal(available ? [] : new[] { "That name is reserved. Please choose another." }, errors.Select(e => e.ErrorMessage));
        }

        // ---- Starting

        [Fact]
        public async Task The_form_holds_the_name_and_sends_the_buyer_to_a_page_for_the_plan_and_its_setup()
        {
            var started = await StartAsync();

            var checkout = Assert.Single(gateway.Checkouts);
            Assert.Equal(gateway.Url(checkout), started.CheckoutUrl);
            Assert.Equal(("pro", "harbor-pine", "price_pro_monthly", "price_pro_setup", "sam@example.com"),
                (checkout.PlanKey, checkout.Identifier, checkout.RecurringPriceId, checkout.SetupPriceId, checkout.Email));
            Assert.StartsWith("https://smithadigital.example/start/done/?order=", checkout.SuccessUrl);
            Assert.StartsWith("https://smithadigital.example/start/?cancelled=", checkout.CancelUrl);
            Assert.Equal(clock.Now.AddMinutes(60), checkout.ExpiresAt);
            Assert.Equal("203.0.113.9", human.LastIp);

            var order = await OrderAsync();
            Assert.Equal(checkout.OrderId, order.SiteOrderId);
            Assert.Equal((SiteOrderStatuses.Pending, "pro", "monthly", "Harbor & Pine", "harbor-pine"), (order.Status, order.PlanKey, order.Interval, order.SiteName, order.Identifier));
            Assert.Equal((400_00, 20_00, true), (order.SetupCents, order.RecurringCents, order.IsLive));
            Assert.Equal("I own harborpine.com", order.DomainNote);
            Assert.Equal(clock.Now, order.TermsAcceptedAt);
            Assert.NotNull(order.CheckoutId);
            // Of the buyer's link and the code it leads to, only hashes are kept
            var token = checkout.SuccessUrl.Split("order=")[1];
            Assert.Equal(SiteOrderTokens.Hash(token), order.TokenHash);
            Assert.Equal(InviteCodes.Hash(SiteOrderTokens.InviteCode(token)), order.InviteCodeHash);
            Assert.Empty(platform.Tenants);
            Assert.Empty(mailer.Sent);
        }

        [Fact]
        public async Task A_year_uses_the_yearly_price_and_a_plan_with_no_setup_fee_has_one_line()
        {
            platform.BillingPlans.Add(PlatformContext.Stamp(new BillingPlan { PlanKey = "basic", SetupCents = 0, MonthlyCents = 20_00, YearlyCents = 200_00 }, "seed", clock.Now));
            await platform.SaveChangesAsync();

            await StartAsync(Form(plan: "basic", interval: "YEARLY"));

            var checkout = Assert.Single(gateway.Checkouts);
            Assert.Equal(("price_basic_yearly", (string?)null), (checkout.RecurringPriceId, checkout.SetupPriceId));
            var order = await OrderAsync();
            Assert.Equal(("yearly", 0, 200_00), (order.Interval, order.SetupCents, order.RecurringCents));
        }

        [Fact]
        public async Task A_bot_gets_a_quiet_answer_and_someone_who_fails_the_check_is_told()
        {
            var quiet = await StartAsync(Form(website: "https://spam.example"));
            Assert.Equal("https://smithadigital.example/start/", quiet.CheckoutUrl);

            human.Passes = false;
            var ex = await Assert.ThrowsAsync<CustomValidationException>(() => StartAsync());
            Assert.True(ex.Errors.ContainsKey(nameof(StartSiteOrderCommand.TurnstileToken)));

            Assert.Empty(platform.SiteOrders);
            Assert.Empty(gateway.Checkouts);
        }

        [Fact]
        public async Task When_the_payment_page_cannot_be_made_the_name_is_free_again()
        {
            gateway.FailCreate = true;

            var ex = await Assert.ThrowsAsync<CustomValidationException>(() => StartAsync());
            Assert.Contains("couldn't be opened", ex.Errors.Values.SelectMany(v => v).Single());

            Assert.Equal(SiteOrderStatuses.Closed, (await OrderAsync()).Status);
            Assert.True((await Orders().CheckAddressAsync("harbor-pine", default)).Available);
        }

        // ---- Paid

        [Fact]
        public async Task A_paid_order_makes_the_site_with_its_plan_and_shows_and_emails_the_way_in()
        {
            var token = await StartedAsync();
            Assert.Equal(SiteOrderStates.Paying, (await CheckAsync(token)).State);

            gateway.Pay();
            var model = await CheckAsync(token);

            Assert.Equal(SiteOrderStates.Ready, model.State);
            Assert.Equal(("Harbor & Pine", "harbor-pine.framenice.example", "sam@example.com"), (model.SiteName, model.Address, model.Email));

            var site = await platform.Tenants.SingleAsync();
            Assert.Equal(("harbor-pine", "Harbor & Pine", PlatformNames.Photography, RuntimeNames.Cloud, TenantStatusNames.Active),
                (site.Identifier, site.Name, site.Platform, site.Runtime, site.Status));
            var modules = await platform.TenantModules.ToListAsync();
            Assert.Equal([ModuleNames.Booking, ModuleNames.Delivery, ModuleNames.Instagram, ModuleNames.Photos, ModuleNames.Studio], modules.Select(m => m.ModuleKey).Order());
            Assert.All(modules, m => Assert.Equal("sub_1", m.BillingReference));

            // The page's link leads to a code that really is one of the site's invites, for an owner, for 30 days
            Assert.StartsWith("https://manage.example.com/invite?code=", model.ClaimUrl);
            var pageCode = Uri.UnescapeDataString(model.ClaimUrl!.Split("code=")[1]);
            var invites = await platform.TenantInvites.ToListAsync();
            Assert.Equal(2, invites.Count);
            Assert.Contains(invites, i => i.CodeHash == InviteCodes.Hash(pageCode));
            Assert.All(invites, i =>
            {
                Assert.Equal(RoleNames.Owner, i.Role);
                Assert.Null(i.Email);
                Assert.Equal(clock.Now.AddDays(30), i.ExpiresAt);
            });

            // The email carries the site's other invite
            var welcome = mailer.Sent.Single(m => m.To == "sam@example.com");
            Assert.Equal("Your site Harbor & Pine is ready", welcome.Subject);
            Assert.Equal(Inbox, welcome.ReplyTo);
            var emailCode = Uri.UnescapeDataString(welcome.TextBody.Split("invite?code=")[1].Split('\n')[0].Trim());
            Assert.NotEqual(pageCode, emailCode);
            Assert.Contains(invites, i => i.CodeHash == InviteCodes.Hash(emailCode));
            Assert.Contains("Harbor &amp; Pine", welcome.HtmlBody);
            Assert.Contains("https://harbor-pine.framenice.example", welcome.TextBody);

            var told = mailer.Sent.Single(m => m.To == Inbox);
            Assert.Equal("New site: Harbor & Pine", told.Subject);
            Assert.Contains("I own harborpine.com", told.TextBody);
            Assert.Contains("$20 plus $400 setup", told.TextBody);

            var order = await OrderAsync();
            Assert.Equal((SiteOrderStatuses.Provisioned, "harbor-pine", "cus_1", "sub_1", 1), (order.Status, order.TenantIdentifier, order.ProviderCustomerId, order.ProviderSubscriptionId, order.Attempts));
            Assert.Equal((clock.Now, clock.Now, clock.Now), (order.PaidAt, order.ProvisionedAt, order.InviteEmailedAt));
        }

        [Fact]
        public async Task A_basic_site_gets_only_what_basic_includes_and_its_plans_storage()
        {
            platform.BillingPlans.Add(PlatformContext.Stamp(new BillingPlan { PlanKey = "basic", SetupCents = 200_00, MonthlyCents = 20_00, YearlyCents = 200_00, StorageQuotaGb = 25 }, "seed", clock.Now));
            await platform.SaveChangesAsync();
            var token = await StartedAsync(Form(plan: "basic"));
            gateway.Pay();

            await CheckAsync(token);

            Assert.Equal([ModuleNames.Photos], await platform.TenantModules.Select(m => m.ModuleKey).ToListAsync());
            Assert.Equal(25, (await platform.Tenants.SingleAsync()).StorageQuotaGb);
        }

        [Fact]
        public async Task However_often_it_is_asked_about_a_payment_makes_one_site_and_one_email()
        {
            var token = await StartedAsync();
            gateway.Pay();

            await CheckAsync(token);
            await CheckAsync(token);
            await RunJobAsync();
            Assert.Equal(SiteOrderStates.Ready, (await CheckAsync(token)).State);

            Assert.Equal(1, await platform.Tenants.CountAsync());
            Assert.Equal(2, await platform.TenantInvites.CountAsync());
            Assert.Single(mailer.Sent, m => m.To == "sam@example.com");
            Assert.Single(mailer.Sent, m => m.To == Inbox);
        }

        [Fact]
        public async Task Two_requests_that_find_it_paid_at_once_make_one_site()
        {
            var token = await StartedAsync();
            gateway.Pay();

            // Both read the order while it is still waiting to be paid
            await using var other = Context();
            var first = Orders();
            var second = Orders(other);
            var a = await first.FindAsync(token, default);
            var b = await second.FindAsync(token, default);

            await first.SettleAsync(a!, default);
            await second.SettleAsync(b!, default);

            Assert.Equal(SiteOrderStatuses.Provisioned, b!.Status);
            Assert.Equal(1, await platform.Tenants.CountAsync());
            Assert.Single(mailer.Sent, m => m.To == "sam@example.com");
        }

        // ---- Paid, and the site could not be made

        [Fact]
        public async Task A_paid_order_whose_site_cannot_be_made_is_kept_tried_again_and_the_owner_is_told_once()
        {
            var token = await StartedAsync();
            gateway.Pay();
            templates = new SiteTemplateCatalog();

            var model = await CheckAsync(token);

            // The buyer is told the payment is safe, not that anything failed
            Assert.Equal(SiteOrderStates.Making, model.State);
            Assert.Null(model.ClaimUrl);
            var order = await OrderAsync();
            Assert.Equal((SiteOrderStatuses.NeedsAttention, 1), (order.Status, order.Attempts));
            Assert.Contains("template", order.Problem);
            Assert.NotNull(order.PaidAt);
            Assert.Empty(platform.Tenants);
            var alert = Assert.Single(mailer.Sent);
            Assert.Equal((Inbox, "Needs attention: Harbor & Pine is paid and has no site"), (alert.To, alert.Subject));
            Assert.Contains("nobody is charged twice", alert.TextBody);

            // The name stays held, and the sweep sends the job after it
            Assert.False((await Orders().CheckAddressAsync("harbor-pine", default)).Available);
            Assert.True(await SweepAsync());
            await RunJobAsync();
            Assert.Equal(2, (await OrderAsync()).Attempts);
            Assert.Single(mailer.Sent);

            // Put right, the next try makes it
            templates = SiteTemplateCatalog.FromJson(TemplateJson("classic", 1));
            await RunJobAsync();
            Assert.Equal(SiteOrderStates.Ready, (await CheckAsync(token)).State);
            Assert.Equal(1, await platform.Tenants.CountAsync());
            Assert.Null((await OrderAsync()).Problem);
            Assert.False(await SweepAsync());
        }

        [Fact]
        public async Task It_is_tried_only_so_many_times_before_it_is_left_for_a_person()
        {
            billing.MaxAttempts = 2;
            var token = await StartedAsync();
            gateway.Pay();
            templates = new SiteTemplateCatalog();

            await CheckAsync(token);
            await RunJobAsync();
            await RunJobAsync();
            await CheckAsync(token);

            Assert.Equal((SiteOrderStatuses.NeedsAttention, 2), ((await OrderAsync()).Status, (await OrderAsync()).Attempts));
            Assert.False(await SweepAsync());
        }

        [Fact]
        public async Task A_site_made_by_a_try_that_was_cut_off_is_recognised_and_not_made_twice()
        {
            var token = await StartedAsync();
            gateway.Pay();
            await CheckAsync(token);

            // As if the process stopped after the site was saved and before the order could say so
            var order = await OrderAsync();
            order.Status = SiteOrderStatuses.Provisioning;
            order.TenantIdentifier = null;
            order.Address = null;
            order.ProvisionedAt = null;
            await platform.SaveChangesAsync();

            Assert.Equal(SiteOrderStates.Making, (await CheckAsync(token)).State);
            Assert.False(await SweepAsync());

            clock.Now = clock.Now.AddMinutes(11);
            Assert.True(await SweepAsync());
            await RunJobAsync();

            var model = await CheckAsync(token);
            Assert.Equal((SiteOrderStates.Ready, "harbor-pine.framenice.example"), (model.State, model.Address));
            Assert.Equal(1, await platform.Tenants.CountAsync());
        }

        [Fact]
        public async Task A_name_someone_else_took_in_the_meantime_leaves_the_order_for_a_person()
        {
            var token = await StartedAsync();
            platform.Tenants.Add(new ElysianTenantInfo { Id = "other", Identifier = "harbor-pine", Name = "Somebody else" });
            await platform.SaveChangesAsync();
            gateway.Pay();

            Assert.Equal(SiteOrderStates.Making, (await CheckAsync(token)).State);

            var order = await OrderAsync();
            Assert.Equal(SiteOrderStatuses.NeedsAttention, order.Status);
            Assert.Contains("already exists", order.Problem);
            Assert.Empty(platform.TenantInvites);
        }

        [Fact]
        public async Task The_site_is_ready_even_when_its_owner_cannot_be_emailed_and_the_email_is_tried_again()
        {
            var token = await StartedAsync();
            gateway.Pay();
            mailer.FailFor = "sam@example.com";

            var model = await CheckAsync(token);

            Assert.Equal(SiteOrderStates.Ready, model.State);
            Assert.NotNull(model.ClaimUrl);
            var order = await OrderAsync();
            Assert.Null(order.InviteEmailedAt);
            Assert.Contains("could not be emailed", order.Problem);

            Assert.True(await SweepAsync());
            mailer.FailFor = null;
            await RunJobAsync();

            Assert.NotNull((await OrderAsync()).InviteEmailedAt);
            var welcome = mailer.Sent.Single(m => m.To == "sam@example.com");
            // The first code went nowhere, so the second email carries a new one that works
            var code = Uri.UnescapeDataString(welcome.TextBody.Split("invite?code=")[1].Split('\n')[0].Trim());
            Assert.Contains(await platform.TenantInvites.ToListAsync(), i => i.CodeHash == InviteCodes.Hash(code));
            Assert.False(await SweepAsync());
        }

        [Fact]
        public async Task A_site_nobody_has_claimed_after_three_days_gets_one_reminder_with_a_new_way_in()
        {
            var token = await StartedAsync();
            gateway.Pay();
            await CheckAsync(token);
            mailer.Sent.Clear();

            clock.Now = clock.Now.AddDays(2);
            Assert.False(await SweepAsync());

            clock.Now = clock.Now.AddDays(1);
            Assert.True(await SweepAsync());
            await RunJobAsync();

            var reminder = Assert.Single(mailer.Sent);
            Assert.Equal(("sam@example.com", "Your site Harbor & Pine is waiting for you"), (reminder.To, reminder.Subject));
            var code = Uri.UnescapeDataString(reminder.TextBody.Split("invite?code=")[1].Split('\n')[0].Trim());
            Assert.Contains(await platform.TenantInvites.ToListAsync(), i => i.CodeHash == InviteCodes.Hash(code) && i.Role == RoleNames.Owner);

            // Once only
            clock.Now = clock.Now.AddDays(10);
            Assert.False(await SweepAsync());
            await RunJobAsync();
            Assert.Single(mailer.Sent);
        }

        [Fact]
        public async Task Someone_who_has_claimed_their_site_is_not_reminded()
        {
            var token = await StartedAsync();
            gateway.Pay();
            await CheckAsync(token);
            var site = await platform.Tenants.SingleAsync();
            platform.TenantMemberships.Add(PlatformContext.Stamp(new TenantMembership { TenantId = site.Id!, Subject = "oid-1", Role = RoleNames.Owner }, "seed", clock.Now));
            await platform.SaveChangesAsync();
            mailer.Sent.Clear();

            clock.Now = clock.Now.AddDays(4);
            Assert.True(await SweepAsync());
            await RunJobAsync();

            Assert.Empty(mailer.Sent);
            Assert.NotNull((await OrderAsync()).InviteRemindedAt);
            Assert.False(await SweepAsync());
        }

        // ---- A bill for a site that already exists

        /// <summary>A site that was there before billing, marked as free, and a bill sent for it</summary>
        private async Task<string> BilledAsync(string plan = "pro", int recurring = 20_00, int setup = 0, string interval = "monthly", string? description = null)
        {
            platform.Tenants.Add(new ElysianTenantInfo { Id = "t-old", Identifier = "old-site", Name = "Old Site", Platform = PlatformNames.Photography, Runtime = RuntimeNames.Cloud, Status = TenantStatusNames.Active });
            platform.TenantModules.Add(PlatformContext.Stamp(new TenantModule { TenantId = "t-old", ModuleKey = ModuleNames.Photos, Status = TenantModuleStatus.Active }, "seed", clock.Now));
            platform.SiteSubscriptions.Add(PlatformContext.Stamp(new SiteSubscription { TenantIdentifier = "old-site", Kind = SiteBillingKinds.Complimentary, Status = SiteBillingKinds.Complimentary, IsLive = true }, "seed", clock.Now));
            await platform.SaveChangesAsync();

            var admin = new Mock<IClaimsPrincipalAccessor>();
            var actions = new SiteBillingActions(platform, Options.Create(billing), clock, admin.Object, queue, NullLogger<SiteBillingActions>.Instance, gateway);
            var sent = await new SendSiteBillCommandHandler(actions, platform, Options.Create(billing), clock, NullLogger<SendSiteBillCommandHandler>.Instance, mailer)
                .Handle(new SendSiteBillCommand("old-site", plan, interval, recurring, setup, "payer@example.com", Description: description), default);
            mailer.Sent.Clear();
            queue.Sent.Clear();
            return sent.Url.Split("bill=")[1];
        }

        private Task<SiteBillModel> BillAsync(string token) => new GetSiteBillQueryHandler(Orders(), clock).Handle(new GetSiteBillQuery(token), default);

        private Task<StartedSiteOrder> PayBillAsync(string token) =>
            new StartSiteBillCommandHandler(Orders(), NullLogger<StartSiteBillCommandHandler>.Instance).Handle(new StartSiteBillCommand(token), default);

        [Fact]
        public async Task A_bills_link_shows_what_is_owed_and_makes_a_payment_page_each_time_it_is_used()
        {
            var token = await BilledAsync("custom", 600_00, 150_00);

            Assert.Equal(new SiteBillModel(SiteBillStates.Open, "Old Site", "monthly", 600_00, 150_00, false), await BillAsync(token));

            var first = await PayBillAsync(token);
            var bill = Assert.Single(gateway.Bills);
            Assert.Equal(("custom", "Custom", "old-site", "monthly", 600_00, 150_00, "payer@example.com", 1),
                (bill.Product, bill.ProductName, bill.Identifier, bill.Interval, bill.RecurringCents, bill.SetupCents, bill.Email, bill.Attempt));
            Assert.Equal($"https://smithadigital.example/start/done/?order={token}", bill.SuccessUrl);
            Assert.Equal($"https://smithadigital.example/start/pay/?bill={token}", bill.CancelUrl);
            Assert.Equal(clock.Now.AddMinutes(60), bill.ExpiresAt);
            Assert.Equal(SiteOrderStatuses.Pending, (await OrderAsync()).Status);

            // Used again while the first page is still open: that page is closed, so the bill can only be paid once
            var second = await PayBillAsync(token);
            Assert.NotEqual(first.CheckoutUrl, second.CheckoutUrl);
            Assert.Equal(2, gateway.Bills.Last().Attempt);
            Assert.Single(gateway.Expired);
            Assert.Equal(SiteBillStates.Open, (await BillAsync(token)).State);
        }

        [Fact]
        public async Task A_paid_bill_gives_the_site_its_plan_and_its_record_and_makes_no_new_site()
        {
            var token = await BilledAsync("pro");
            await PayBillAsync(token);
            gateway.PayBill();

            var model = await CheckAsync(token);

            Assert.Equal((SiteOrderStates.Ready, SiteOrderKinds.Bill, (string?)null), (model.State, model.Kind, model.ClaimUrl));
            Assert.Equal(1, await platform.Tenants.CountAsync());
            Assert.Empty(platform.TenantInvites);

            // The plan it was for, paid for by the new subscription, and no longer marked as free
            Assert.Equal([ModuleNames.Booking, ModuleNames.Delivery, ModuleNames.Instagram, ModuleNames.Photos, ModuleNames.Studio],
                (await platform.TenantModules.Where(m => m.Status == TenantModuleStatus.Active).Select(m => m.ModuleKey).ToListAsync()).Order());
            var row = await platform.SiteSubscriptions.SingleAsync();
            Assert.Equal((SiteBillingKinds.Subscription, "old-site", "pro", "monthly", 20_00, "sub_1"),
                (row.Kind, row.TenantIdentifier, row.PlanKey, row.Interval, row.AmountCents, row.ProviderSubscriptionId));
            Assert.NotNull(row.SyncRequestedAt);

            // Its owner is there already: only the platform's owner is written to
            var told = Assert.Single(mailer.Sent);
            Assert.Equal((Inbox, "Bill paid: Old Site"), (told.To, told.Subject));
            Assert.Equal(SiteBillStates.Paid, (await BillAsync(token)).State);
            Assert.Contains("already been paid", (await Assert.ThrowsAsync<CustomValidationException>(() => PayBillAsync(token))).Errors.Values.SelectMany(v => v).Single());
        }

        [Fact]
        public async Task A_custom_bill_leaves_the_site_as_it_is_and_a_site_billing_took_off_comes_back()
        {
            var token = await BilledAsync("custom", 600_00);
            var site = await platform.Tenants.SingleAsync();
            site.Status = TenantStatusNames.Suspended;
            platform.SiteSubscriptions.Add(PlatformContext.Stamp(new SiteSubscription
            {
                TenantIdentifier = "old-site", Kind = SiteBillingKinds.Subscription, Status = SubscriptionStatuses.Canceled, IsLive = true,
                ProviderSubscriptionId = "sub_ended", SuspendedAt = clock.Now, SuspendedByBilling = true,
            }, "seed", clock.Now));
            await platform.SaveChangesAsync();

            await PayBillAsync(token);
            gateway.PayBill();
            await CheckAsync(token);

            platform.ChangeTracker.Clear();
            Assert.Equal(TenantStatusNames.Active, (await platform.Tenants.SingleAsync()).Status);
            Assert.Equal([ModuleNames.Photos], await platform.TenantModules.Select(m => m.ModuleKey).ToListAsync());
            Assert.Equal("custom", (await platform.SiteSubscriptions.SingleAsync(s => s.ProviderSubscriptionId == "sub_1")).PlanKey);
        }

        [Fact]
        public async Task A_bill_left_unpaid_waits_for_its_link_to_be_used_again_until_the_links_own_life_runs_out()
        {
            var token = await BilledAsync();
            await PayBillAsync(token);

            // The payment page runs out: the bill is not over
            clock.Now = clock.Now.AddMinutes(61);
            Assert.True(await SweepAsync());
            await RunJobAsync();
            Assert.Equal(SiteOrderStatuses.Offered, (await OrderAsync()).Status);
            Assert.False(await SweepAsync());
            await PayBillAsync(token);
            await CancelAsync(token);
            Assert.Equal(SiteOrderStatuses.Offered, (await OrderAsync()).Status);

            // Thirty days on, it is
            clock.Now = clock.Now.AddDays(31);
            Assert.True(await SweepAsync());
            await RunJobAsync();
            Assert.Equal(SiteOrderStatuses.Closed, (await OrderAsync()).Status);
            Assert.Equal(SiteBillStates.Closed, (await BillAsync(token)).State);
            Assert.Contains("run out", (await Assert.ThrowsAsync<CustomValidationException>(() => PayBillAsync(token))).Errors.Values.SelectMany(v => v).Single());
            Assert.Empty(platform.SiteSubscriptions.Where(s => s.Kind == SiteBillingKinds.Subscription));
        }

        [Fact]
        public async Task A_sign_ups_link_is_not_a_bills_and_a_bill_is_only_reached_through_the_site_that_sells_sites()
        {
            var signup = await StartedAsync();
            await Assert.ThrowsAsync<NotFoundException>(() => BillAsync(signup));
            await Assert.ThrowsAsync<NotFoundException>(() => PayBillAsync(signup));
            await Assert.ThrowsAsync<NotFoundException>(() => BillAsync(SiteOrderTokens.New()));

            tenant = "aspensmitha";
            await Assert.ThrowsAsync<NotFoundException>(() => BillAsync(signup));
            await Assert.ThrowsAsync<NotFoundException>(() => PayBillAsync(signup));
        }

        // ---- A bill paid once

        private Task<string> OnceAsync() => BilledAsync("custom", 0, 50_00, "once", "Domain setup");

        private Task<SyncedSiteBilling> RunBillingJobAsync()
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(new ElysianTenantInfo { Id = "t", Identifier = tenant }));
            var sync = new SiteBilling(platform, clock, NullLogger<SiteBilling>.Instance, Options.Create(billing), accessor.Object, gateway);
            return new SyncSiteBillingCommandHandler(sync, platform, NullLogger<SyncSiteBillingCommandHandler>.Instance).Handle(new SyncSiteBillingCommand(), default);
        }

        [Fact]
        public async Task A_bill_paid_once_is_written_down_and_changes_nothing_about_the_site()
        {
            var token = await OnceAsync();
            Assert.Equal(new SiteBillModel(SiteBillStates.Open, "Old Site", "once", 0, 50_00, false, "Domain setup"), await BillAsync(token));

            await PayBillAsync(token);
            var page = Assert.Single(gateway.Bills);
            Assert.Equal(("once", 0, 50_00, "Domain setup"), (page.Interval, page.RecurringCents, page.SetupCents, page.Description));
            gateway.PayBill();

            var model = await CheckAsync(token);
            Assert.Equal((SiteOrderStates.Ready, SiteOrderKinds.Bill, true), (model.State, model.Kind, model.Once));

            var payment = await platform.SitePayments.SingleAsync();
            Assert.Equal(("old-site", (string?)null, "pi_1", "paid", 50_00, 50_00, SiteBilling.OnceReason, "Domain setup", true),
                (payment.TenantIdentifier, payment.ProviderSubscriptionId, payment.ProviderInvoiceId, payment.Status, payment.AmountDueCents, payment.AmountPaidCents, payment.Reason, payment.Description, payment.IsLive));

            // Still free, still with the modules it had, and no subscription
            Assert.Equal(SiteBillingKinds.Complimentary, (await platform.SiteSubscriptions.SingleAsync()).Kind);
            Assert.Equal([ModuleNames.Photos], await platform.TenantModules.Select(m => m.ModuleKey).ToListAsync());

            var told = Assert.Single(mailer.Sent);
            Assert.Equal((Inbox, "Bill paid: Old Site"), (told.To, told.Subject));
            Assert.Contains("$50 once, for Domain setup", told.TextBody);

            // Looked at again, it is not written down twice
            await CheckAsync(token);
            Assert.Equal(1, await platform.SitePayments.CountAsync());
            Assert.Equal(SiteBillStates.Paid, (await BillAsync(token)).State);
        }

        [Fact]
        public async Task A_bill_paid_once_does_not_bring_back_a_site_billing_took_off()
        {
            var token = await OnceAsync();
            (await platform.Tenants.SingleAsync()).Status = TenantStatusNames.Suspended;
            await platform.SaveChangesAsync();

            await PayBillAsync(token);
            gateway.PayBill();
            await CheckAsync(token);

            platform.ChangeTracker.Clear();
            Assert.Equal(TenantStatusNames.Suspended, (await platform.Tenants.SingleAsync()).Status);
        }

        [Fact]
        public async Task A_refund_made_in_Stripe_of_a_payment_made_once_is_heard_and_written_down()
        {
            var token = await OnceAsync();
            await PayBillAsync(token);
            gateway.PayBill();
            await CheckAsync(token);
            queue.Sent.Clear();

            gateway.Event = new BillingEvent("evt_1", "charge.refunded", true, true, PaymentId: "pi_1");
            await new HandleBillingEventCommandHandler(queue, Options.Create(billing), NullLogger<HandleBillingEventCommandHandler>.Instance, gateway, platform, clock)
                .Handle(new HandleBillingEventCommand("signed", "signature"), default);
            Assert.Equal(new TenantJobMessage(Seller, TenantJobCatalog.SiteBillingSync), Assert.Single(queue.Sent));

            // Stripe can't be reached: the payment stays marked, so it is asked about again
            gateway.FailRead = true;
            await Assert.ThrowsAnyAsync<Exception>(RunBillingJobAsync);
            Assert.NotNull((await platform.SitePayments.AsNoTracking().SingleAsync()).SyncRequestedAt);

            gateway.FailRead = false;
            gateway.Once = new OncePaymentState(50_00, 20_00, true);
            await RunBillingJobAsync();
            var payment = await platform.SitePayments.AsNoTracking().SingleAsync();
            Assert.Equal((50_00, 20_00, true, (DateTimeOffset?)null), (payment.AmountPaidCents, payment.RefundedCents, payment.IsDisputed, payment.SyncRequestedAt));
        }

        // ---- Not paid

        [Fact]
        public async Task Going_back_without_paying_closes_the_page_and_frees_the_name()
        {
            var token = await StartedAsync();

            var model = await CancelAsync(token);

            Assert.Equal(SiteOrderStates.Closed, model.State);
            Assert.Single(gateway.Expired);
            Assert.NotNull((await OrderAsync()).ClosedAt);
            Assert.True((await Orders().CheckAddressAsync("harbor-pine", default)).Available);
            Assert.Equal(SiteOrderStates.Closed, (await CheckAsync(token)).State);
            Assert.Empty(platform.Tenants);
        }

        [Fact]
        public async Task Someone_who_paid_and_then_pressed_back_still_gets_their_site()
        {
            var token = await StartedAsync();
            gateway.Pay();

            Assert.Equal(SiteOrderStates.Ready, (await CancelAsync(token)).State);
            Assert.Equal(1, await platform.Tenants.CountAsync());
        }

        [Fact]
        public async Task A_page_that_ran_out_is_closed_by_the_sweep_and_a_payment_that_landed_in_that_moment_wins()
        {
            await StartedAsync();
            Assert.False(await SweepAsync());

            clock.Now = clock.Now.AddMinutes(60);
            Assert.True(await SweepAsync());
            Assert.Equal(new TenantJobMessage(Seller, TenantJobCatalog.SiteOrderSettle), Assert.Single(queue.Sent));

            await RunJobAsync();
            Assert.Equal(SiteOrderStatuses.Closed, (await OrderAsync()).Status);
            Assert.Single(gateway.Expired);
            Assert.False(await SweepAsync());

            // The same moment, but the payment got there first: closing it answers "paid"
            var token = await StartedAsync(Form(identifier: "second-site"));
            clock.Now = clock.Now.AddMinutes(60);
            gateway.PayOnExpire = true;
            await RunJobAsync();
            Assert.Equal(SiteOrderStates.Ready, (await CheckAsync(token)).State);
        }

        [Fact]
        public async Task When_Stripe_cannot_be_asked_nothing_changes_the_page_carries_on_and_the_job_fails_so_it_runs_again()
        {
            var token = await StartedAsync();
            gateway.Pay();
            gateway.FailRead = true;

            Assert.Equal(SiteOrderStates.Paying, (await CheckAsync(token)).State);
            await Assert.ThrowsAsync<InvalidOperationException>(() => RunJobAsync());
            Assert.Equal(SiteOrderStatuses.Pending, (await OrderAsync()).Status);

            gateway.FailRead = false;
            Assert.Equal(new SettledSiteOrders(1, 0), await RunJobAsync());
            Assert.Equal(SiteOrderStatuses.Provisioned, (await OrderAsync()).Status);
        }

        [Fact]
        public async Task A_sandbox_order_never_makes_a_site_once_the_key_is_live()
        {
            var token = await StartedAsync();
            var order = await OrderAsync();
            order.IsLive = false;
            await platform.SaveChangesAsync();
            gateway.Pay();
            clock.Now = clock.Now.AddMinutes(61);

            Assert.Equal(SiteOrderStates.Paying, (await CheckAsync(token)).State);
            Assert.Equal(SiteOrderStates.Paying, (await CancelAsync(token)).State);
            Assert.False(await SweepAsync());
            await RunJobAsync();

            Assert.Empty(platform.Tenants);
            Assert.Equal(0, gateway.Reads);
        }

        [Fact]
        public async Task A_link_that_is_not_an_orders_is_not_found()
        {
            await StartedAsync();
            await Assert.ThrowsAsync<NotFoundException>(() => CheckAsync(SiteOrderTokens.New()));
            await Assert.ThrowsAsync<NotFoundException>(() => CheckAsync("not-a-token"));
            await Assert.ThrowsAsync<NotFoundException>(() => CancelAsync(""));
        }

        // ---- Stripe's own word

        [Fact]
        public async Task An_event_is_believed_only_when_signed_and_then_only_queues_the_job()
        {
            Task<WebhookResult> Handle(string payload) =>
                new HandleBillingEventCommandHandler(queue, Options.Create(billing), NullLogger<HandleBillingEventCommandHandler>.Instance, gateway)
                    .Handle(new HandleBillingEventCommand(payload, "signature"), default);

            Assert.Equal(WebhookResult.Rejected, await Handle("unsigned"));

            gateway.Event = new BillingEvent("evt_1", "checkout.session.completed", IsLive: true, OwnAccount: true);
            Assert.Equal(WebhookResult.Accepted, await Handle("signed"));
            Assert.Equal(new TenantJobMessage(Seller, TenantJobCatalog.SiteOrderSettle), Assert.Single(queue.Sent));

            // A sandbox event, one about a connected account, and one of a kind nothing follows: received, nothing done
            foreach (var ignored in new[]
            {
                gateway.Event with { IsLive = false },
                gateway.Event with { OwnAccount = false },
                gateway.Event with { Type = "invoice.paid" },
            })
            {
                gateway.Event = ignored;
                Assert.Equal(WebhookResult.Accepted, await Handle("signed"));
            }
            Assert.Single(queue.Sent);
        }

        [Fact]
        public void The_job_is_one_only_ever_queued_on_request_and_needs_no_module()
        {
            var job = TenantJobCatalog.Find(TenantJobCatalog.SiteOrderSettle)!;
            Assert.Null(job.Module);
            Assert.True(job.OnRequest);
            Assert.IsType<SettleSiteOrdersCommand>(job.CreateRequest());
        }

        // ---- What may be sent, and by whom

        [Fact]
        public void Only_a_complete_form_is_accepted()
        {
            var validator = new StartSiteOrderCommandValidator();
            Assert.True(validator.Validate(Form()).IsValid);
            // A bot is answered quietly by the handler, so nothing about its form is checked
            Assert.True(validator.Validate(new StartSiteOrderCommand(null, null, null, null, null, null, null, false, null, "spam")).IsValid);

            foreach (var bad in new[]
            {
                Form() with { Plan = "enterprise" },
                Form() with { Interval = "weekly" },
                Form() with { SiteName = " " },
                Form() with { SiteName = new string('x', 101) },
                Form() with { Identifier = "Har bor" },
                Form() with { Identifier = TenantIdentifiers.Reserved.First() },
                Form() with { Name = "" },
                Form() with { Email = "not-an-email" },
                Form() with { DomainNote = new string('x', 501) },
                Form() with { AcceptTerms = false },
                Form() with { TurnstileToken = "" },
            })
            {
                Assert.False(validator.Validate(bad).IsValid);
            }
        }

        [Fact]
        public void The_owners_settings_are_for_platform_admins_and_the_sign_up_is_for_anyone()
        {
            Assert.NotEmpty(typeof(GetSignupSettingsQuery).GetCustomAttributes(typeof(RequiresPlatformAdminAttribute), false));
            Assert.NotEmpty(typeof(CreateSignupPreviewLinkCommand).GetCustomAttributes(typeof(RequiresPlatformAdminAttribute), false));
            foreach (var open in new[] { typeof(GetSignupStateQuery), typeof(CheckSiteAddressQuery), typeof(StartSiteOrderCommand), typeof(CheckSiteOrderCommand), typeof(CancelSiteOrderCommand) })
            {
                Assert.Empty(open.GetCustomAttributes(typeof(RequiresPlatformAdminAttribute), false));
            }
        }

        [Fact]
        public void What_a_plan_adds_to_a_site_can_never_be_sent_in_a_request()
        {
            const string body = """{"identifier":"friend","name":"Friend","platform":"photography","runtime":"cloud","paid":{"inviteCodeHash":"AB","modules":["booking"],"billingReference":null,"storageQuotaGb":999,"inviteLifetimeDays":9999,"actor":"me"}}""";
            var options = new System.Text.Json.JsonSerializerOptions { PropertyNameCaseInsensitive = true };

            Assert.Null(System.Text.Json.JsonSerializer.Deserialize<CreateTenantCommand>(body, options)!.Paid);
            Assert.Null(Newtonsoft.Json.JsonConvert.DeserializeObject<CreateTenantCommand>(body)!.Paid);
        }

        [Fact]
        public void Nothing_private_is_written_to_the_log()
        {
            var form = Form(previewKey: "the-preview-key").ToString();
            Assert.DoesNotContain("sam@example.com", form);
            Assert.DoesNotContain("turnstile-token", form);
            Assert.DoesNotContain("the-preview-key", form);
            Assert.DoesNotContain("secret", new CheckSiteOrderCommand("secret-token").ToString());
            Assert.DoesNotContain("secret", new StartedSiteOrder("https://checkout.example/secret").ToString());
            Assert.DoesNotContain("code=", new SiteOrderModel(SiteOrderStates.Ready, "x", null, "https://m/invite?code=ABCD", "e").ToString());
        }

        // ---- Tokens and what Stripe is sent

        [Fact]
        public void An_orders_invite_code_is_the_usual_shape_and_always_the_same_for_its_token()
        {
            var token = SiteOrderTokens.New();
            var code = SiteOrderTokens.InviteCode(token);

            Assert.Matches("^[A-HJ-NP-Z2-9]{4}(-[A-HJ-NP-Z2-9]{4}){3}$", code);
            Assert.Equal(code, SiteOrderTokens.InviteCode(token));
            Assert.NotEqual(code, SiteOrderTokens.InviteCode(SiteOrderTokens.New()));
            Assert.True(SiteOrderTokens.IsWellFormed(token));
        }

        [Fact]
        public void The_payment_page_is_a_subscription_with_the_setup_fee_on_its_first_bill()
        {
            var order = Guid.NewGuid();
            var expires = new DateTimeOffset(2026, 11, 29, 13, 0, 0, TimeSpan.Zero);
            var options = StripeBillingGateway.CheckoutOptions(new NewSiteCheckout(order, "pro", "harbor-pine", "price_month", "price_setup",
                "sam@example.com", "https://s/done", "https://s/back", expires));

            Assert.Equal("subscription", options.Mode);
            Assert.Equal([("price_month", 1L), ("price_setup", 1L)], options.LineItems.Select(i => (i.Price, i.Quantity!.Value)));
            Assert.Equal(("sam@example.com", order.ToString(), "https://s/done", "https://s/back"), (options.CustomerEmail, options.ClientReferenceId, options.SuccessUrl, options.CancelUrl));
            Assert.Equal(expires.UtcDateTime, options.ExpiresAt);
            Assert.Equal("required", options.BillingAddressCollection);
            // Never Stripe's merchant-of-record option, whatever the account's own default is
            Assert.False(options.ManagedPayments.Enabled);
            Assert.Equal(("harbor-pine", "pro", order.ToString()), (options.SubscriptionData.Metadata["site"], options.SubscriptionData.Metadata["plan"], options.Metadata["order"]));

            var none = StripeBillingGateway.CheckoutOptions(new NewSiteCheckout(order, "basic", "x", "price_month", null, "e", "s", "c", expires));
            Assert.Single(none.LineItems);
        }

        [Theory]
        [InlineData("complete", "paid", SiteCheckoutStatus.Paid)]
        [InlineData("complete", "no_payment_required", SiteCheckoutStatus.Paid)]
        [InlineData("complete", "unpaid", SiteCheckoutStatus.Open)]
        [InlineData("open", "unpaid", SiteCheckoutStatus.Open)]
        [InlineData("expired", "unpaid", SiteCheckoutStatus.Closed)]
        [InlineData(null, null, SiteCheckoutStatus.Open)]
        public void A_checkout_is_paid_only_when_Stripe_says_it_is_complete_and_the_money_is_in(string? status, string? payment, SiteCheckoutStatus expected)
        {
            var state = StripeBillingGateway.State(status, payment, "cus_1", "sub_1");
            Assert.Equal(expected, state.Status);
            Assert.Equal(expected == SiteCheckoutStatus.Paid ? "sub_1" : null, state.SubscriptionId);
        }

        [Theory]
        [InlineData("open", true, "open")]
        [InlineData("OPEN", false, "preview")]
        [InlineData("preview", true, "preview")]
        [InlineData("closed", true, "closed")]
        [InlineData("", true, "closed")]
        public void Who_may_buy_follows_the_setting_and_a_sandbox_is_never_open_to_all(string setting, bool live, string expected)
        {
            var settings = new BillingSettings { Signup = setting, SignupTenant = Seller, SiteUrl = "https://s.example" };
            Assert.Equal(expected, settings.Mode(live));
            Assert.Equal(BillingSettings.Closed, new BillingSettings { Signup = "open", SiteUrl = "https://s.example" }.Mode(true));
            Assert.Equal(BillingSettings.Closed, new BillingSettings { Signup = "open", SignupTenant = Seller, SiteUrl = "http://not-secure.example" }.Mode(true));
        }

        // ---- Stand-ins

        private sealed class Clock : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
            public override DateTimeOffset GetUtcNow() => Now;
        }

        private sealed class Gateway : IBillingGateway
        {
            public bool IsConfigured => true;
            public bool IsLive { get; set; }
            public bool FailCreate { get; set; }
            public bool FailRead { get; set; }
            public bool PayOnExpire { get; set; }
            public int Reads { get; private set; }
            public BillingEvent? Event { get; set; }
            public List<NewSiteCheckout> Checkouts { get; } = [];
            public List<string> Expired { get; } = [];
            private readonly Dictionary<string, SiteCheckoutStatus> states = [];

            public string Url(NewSiteCheckout checkout) => $"https://checkout.stripe.example/{checkout.OrderId:N}";

            /// <summary>The buyer pays on the newest page</summary>
            public void Pay() => states[$"cs_{Checkouts.Last().OrderId:N}"] = SiteCheckoutStatus.Paid;

            public Task<CheckoutPage> CreateSiteCheckoutAsync(NewSiteCheckout checkout, CancellationToken cancellationToken = default)
            {
                if (FailCreate) throw new PaymentGatewayException("Stripe couldn't start a checkout.");
                Checkouts.Add(checkout);
                var id = $"cs_{checkout.OrderId:N}";
                states[id] = SiteCheckoutStatus.Open;
                return Task.FromResult(new CheckoutPage(id, Url(checkout)));
            }

            private SiteCheckoutState State(string id) => states[id] == SiteCheckoutStatus.Paid
                // One paid once starts no subscription, and Stripe makes no customer for it
                ? Bills.Any(b => b.Interval == BillingIntervals.Once && id.Contains($"{b.OrderId:N}"))
                    ? new SiteCheckoutState(SiteCheckoutStatus.Paid, PaymentId: "pi_1")
                    : new SiteCheckoutState(SiteCheckoutStatus.Paid, "cus_1", "sub_1")
                : new SiteCheckoutState(states[id]);

            public Task<SiteCheckoutState> GetSiteCheckoutAsync(string checkoutId, CancellationToken cancellationToken = default)
            {
                if (FailRead) throw new PaymentGatewayException("Stripe couldn't read a checkout.");
                Reads++;
                return Task.FromResult(State(checkoutId));
            }

            public Task<SiteCheckoutState> ExpireSiteCheckoutAsync(string checkoutId, CancellationToken cancellationToken = default)
            {
                if (FailRead) throw new PaymentGatewayException("Stripe couldn't close a checkout.");
                Reads++;
                if (PayOnExpire) states[checkoutId] = SiteCheckoutStatus.Paid;
                if (states[checkoutId] == SiteCheckoutStatus.Open)
                {
                    states[checkoutId] = SiteCheckoutStatus.Closed;
                    Expired.Add(checkoutId);
                }
                return Task.FromResult(State(checkoutId));
            }

            public BillingEvent? ReadEvent(string payload, string? signature) => payload == "signed" ? Event : null;

            public List<NewBillCheckout> Bills { get; } = [];

            public Task<CheckoutPage> CreateBillCheckoutAsync(NewBillCheckout checkout, CancellationToken cancellationToken = default)
            {
                if (FailCreate) throw new PaymentGatewayException("Stripe couldn't start a checkout.");
                Bills.Add(checkout);
                var id = $"cs_bill_{checkout.OrderId:N}_{checkout.Attempt}";
                states[id] = SiteCheckoutStatus.Open;
                return Task.FromResult(new CheckoutPage(id, $"https://checkout.stripe.example/{id}"));
            }

            /// <summary>The payer pays on the newest page made for a bill</summary>
            public void PayBill() => states[$"cs_bill_{Bills.Last().OrderId:N}_{Bills.Last().Attempt}"] = SiteCheckoutStatus.Paid;

            public OncePaymentState? Once { get; set; }

            public Task<OncePaymentState?> GetOncePaymentAsync(string paymentId, CancellationToken cancellationToken = default) =>
                FailRead ? throw new PaymentGatewayException("Stripe couldn't read a payment.") : Task.FromResult(Once);
            public Task<int> RefundInvoiceAsync(string invoiceId, int? amountCents, string reference, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task CancelSubscriptionAsync(string subscriptionId, bool atPeriodEnd, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task ResumeSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task ChangeSubscriptionAsync(SubscriptionChange change, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task ExtendSubscriptionAsync(string subscriptionId, DateTimeOffset until, CancellationToken cancellationToken = default) => throw new NotSupportedException();
            public Task<string> CreatePortalLinkAsync(string customerId, string returnUrl, PortalSwitching? switching = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

            public Task<SubscriptionState?> GetSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default) => Task.FromResult<SubscriptionState?>(null);
            public Task<IReadOnlyList<InvoiceState>> ListInvoicesAsync(string subscriptionId, DateTimeOffset chargesSince, CancellationToken cancellationToken = default) =>
                Task.FromResult<IReadOnlyList<InvoiceState>>([]);

            public Task<string> CreatePriceAsync(NewBillingPrice price, CancellationToken cancellationToken = default) => throw new NotSupportedException();

            public Task SetPriceActiveAsync(string priceId, bool active, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        }

        private sealed class Mailer : IEmailService
        {
            public string? FailFor { get; set; }
            public List<OutgoingEmail> Sent { get; } = [];

            public Task<string?> SendAsync(OutgoingEmail email, CancellationToken cancellationToken = default)
            {
                if (email.To == FailFor) throw new InvalidOperationException("The email provider is down.");
                Sent.Add(email);
                return Task.FromResult<string?>(null);
            }
        }

        private sealed class Queue : ITenantJobQueue
        {
            public List<TenantJobMessage> Sent { get; } = [];

            public Task EnqueueAsync(TenantJobMessage message, CancellationToken cancellationToken = default)
            {
                Sent.Add(message);
                return Task.CompletedTask;
            }
        }

        private sealed class Human : IHumanVerificationService
        {
            public bool Passes { get; set; } = true;
            public string? LastIp { get; private set; }

            public Task<bool> VerifyAsync(string token, string? remoteIp, CancellationToken cancellationToken = default)
            {
                LastIp = remoteIp;
                return Task.FromResult(Passes);
            }
        }
    }
}
