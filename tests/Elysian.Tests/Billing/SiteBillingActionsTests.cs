using Elysian.Application.Exceptions;
using Elysian.Application.Features.Billing;
using Elysian.Application.Features.Platform;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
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
    public sealed class SiteBillingActionsTests : IDisposable
    {
        private const string Seller = "smithadigital";
        private const string Site = "harbor-pine";
        private static readonly DateTimeOffset Now = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

        private readonly PlatformContext platform = new(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        private readonly Gateway gateway = new() { IsLive = true };
        private readonly Queue queue = new();
        private readonly Mailer mailer = new();
        private readonly HostMap hostMap = new();
        private readonly BillingSettings settings = new() { Signup = BillingSettings.Open, SignupTenant = Seller, SiteUrl = "https://smithadigital.example" };
        private readonly StripeSettings stripe = new() { AdminAppUrl = "https://manage.example.com" };

        public SiteBillingActionsTests()
        {
            platform.Tenants.Add(new ElysianTenantInfo { Id = "t-1", Identifier = Site, Name = "Harbor & Pine", Platform = PlatformNames.Photography, Status = TenantStatusNames.Active });
            platform.TenantModules.Add(PlatformContext.Stamp(new TenantModule { TenantId = "t-1", ModuleKey = ModuleNames.Photos, Status = TenantModuleStatus.Active }, "seed", Now));
            foreach (var plan in SitePlanCatalog.All)
            {
                foreach (var (kind, cents) in new[] { (BillingPriceKinds.Setup, plan.SetupCents), (BillingPriceKinds.Monthly, plan.MonthlyCents), (BillingPriceKinds.Yearly, plan.YearlyCents) })
                {
                    platform.BillingPrices.Add(PlatformContext.Stamp(new BillingPrice
                    {
                        PlanKey = plan.Key, Kind = kind, AmountCents = cents, IsLive = true, ProviderPriceId = $"price_{plan.Key}_{kind}",
                    }, "seed", Now));
                }
            }
            platform.SaveChanges();
        }

        public void Dispose() => platform.Dispose();

        private SiteBillingActions Actions()
        {
            var user = new Mock<IClaimsPrincipalAccessor>();
            user.SetupGet(u => u.UserId).Returns("oid-admin");
            user.SetupGet(u => u.UserName).Returns("Rob");
            return new SiteBillingActions(platform, Options.Create(settings), new Clock(), user.Object, queue, NullLogger<SiteBillingActions>.Instance, gateway, hostMap);
        }

        /// <summary>The site, paying for a plan</summary>
        private async Task<SiteSubscription> SubscribedAsync(string plan = "basic", string interval = "monthly", int cents = 20_00)
        {
            var row = PlatformContext.Stamp(new SiteSubscription
            {
                TenantIdentifier = Site, Kind = SiteBillingKinds.Subscription, PlanKey = plan, Interval = interval, AmountCents = cents,
                ProviderCustomerId = "cus_1", ProviderSubscriptionId = "sub_1", Status = SubscriptionStatuses.Active, IsLive = true,
                CurrentPeriodEnd = Now.AddDays(20), StartedAt = Now.AddDays(-10),
            }, "seed", Now);
            platform.SiteSubscriptions.Add(row);
            await platform.SaveChangesAsync();
            return row;
        }

        private async Task<SitePayment> PaidAsync(int cents = 420_00, int refunded = 0, string status = "paid")
        {
            var payment = PlatformContext.Stamp(new SitePayment
            {
                TenantIdentifier = Site, ProviderSubscriptionId = "sub_1", ProviderInvoiceId = $"in_{Guid.NewGuid():N}", Number = "HP-0001", Status = status,
                AmountDueCents = cents, AmountPaidCents = status == "paid" ? cents : 0, RefundedCents = refunded, InvoicedAt = Now, PaidAt = Now, IsLive = true,
            }, "seed", Now);
            platform.SitePayments.Add(payment);
            await platform.SaveChangesAsync();
            return payment;
        }

        private async Task<List<BillingActionModel>> HistoryAsync() =>
            await new GetBillingActionsQueryHandler(platform).Handle(new GetBillingActionsQuery(Site), default);

        private static string Said(CustomValidationException ex) => string.Join(" ", ex.Errors.Values.SelectMany(v => v));

        // ---- Refunds

        [Fact]
        public async Task Part_of_a_payment_can_be_given_back_and_is_written_down_with_who_and_why()
        {
            var row = await SubscribedAsync();
            var payment = await PaidAsync();

            await new RefundSitePaymentCommandHandler(Actions(), platform).Handle(new RefundSitePaymentCommand(" Harbor-Pine ", payment.SitePaymentId, 100_00, "Agreed on the phone"), default);

            Assert.Equal((payment.ProviderInvoiceId, (int?)100_00), Assert.Single(gateway.Refunds));
            Assert.Equal(100_00, payment.RefundedCents);
            var action = Assert.Single(await HistoryAsync());
            Assert.Equal((BillingActionKinds.Refund, "Refunded $100 of invoice HP-0001", "Agreed on the phone", (int?)100_00, "Rob"), (action.Action, action.Detail, action.Reason, action.AmountCents, action.Actor));
            Assert.Equal("oid-admin", (await platform.BillingActions.SingleAsync()).CreatedByUserId);

            // The record is brought level with what Stripe now says
            Assert.NotNull(row.SyncRequestedAt);
            Assert.Equal(new TenantJobMessage(Seller, TenantJobCatalog.SiteBillingSync), Assert.Single(queue.Sent));
            Assert.Empty(gateway.Cancelled);
        }

        [Fact]
        public async Task With_no_amount_all_that_is_left_is_given_back_and_the_subscription_can_be_ended_with_it()
        {
            await SubscribedAsync();
            var payment = await PaidAsync(420_00, refunded: 20_00);

            await new RefundSitePaymentCommandHandler(Actions(), platform).Handle(new RefundSitePaymentCommand(Site, payment.SitePaymentId, null, "Changed their mind", EndSubscription: true), default);

            Assert.Equal((payment.ProviderInvoiceId, (int?)400_00), Assert.Single(gateway.Refunds));
            Assert.Equal(420_00, payment.RefundedCents);
            Assert.Equal(("sub_1", false), Assert.Single(gateway.Cancelled));
            Assert.Equal([BillingActionKinds.Cancel, BillingActionKinds.Refund], (await HistoryAsync()).Select(a => a.Action));
        }

        [Fact]
        public async Task More_than_is_left_or_a_payment_that_was_never_made_cannot_be_given_back()
        {
            await SubscribedAsync();
            var handler = new RefundSitePaymentCommandHandler(Actions(), platform);
            var partly = await PaidAsync(420_00, refunded: 400_00);
            var open = await PaidAsync(20_00, status: "open");

            Assert.Contains("Only $20", Said(await Assert.ThrowsAsync<CustomValidationException>(() => handler.Handle(new RefundSitePaymentCommand(Site, partly.SitePaymentId, 50_00, "x"), default))));
            Assert.Contains("nothing left", Said(await Assert.ThrowsAsync<CustomValidationException>(() => handler.Handle(new RefundSitePaymentCommand(Site, open.SitePaymentId, null, "x"), default))));
            await Assert.ThrowsAsync<NotFoundException>(() => handler.Handle(new RefundSitePaymentCommand("another-site", partly.SitePaymentId, null, "x"), default));

            Assert.Empty(gateway.Refunds);
            Assert.Empty(await HistoryAsync());
        }

        [Fact]
        public async Task When_Stripe_refuses_nothing_is_changed_or_written_down_and_its_own_words_are_not_shown()
        {
            await SubscribedAsync();
            var payment = await PaidAsync();
            gateway.Fail = true;

            var ex = await Assert.ThrowsAsync<CustomValidationException>(() =>
                new RefundSitePaymentCommandHandler(Actions(), platform).Handle(new RefundSitePaymentCommand(Site, payment.SitePaymentId, null, "x"), default));

            Assert.Equal(SiteBillingActions.StripeFailed, Said(ex));
            platform.ChangeTracker.Clear();
            Assert.Equal(0, (await platform.SitePayments.SingleAsync()).RefundedCents);
            Assert.Empty(platform.BillingActions);
            Assert.Empty(queue.Sent);
        }

        // ---- Cancelling

        [Fact]
        public async Task A_subscription_can_be_stopped_from_renewing_ended_at_once_or_set_going_again()
        {
            var row = await SubscribedAsync();
            var actions = Actions();

            await new CancelSiteSubscriptionCommandHandler(actions).Handle(new CancelSiteSubscriptionCommand(Site, AtPeriodEnd: true, "Asked by email"), default);
            Assert.Equal(("sub_1", true), Assert.Single(gateway.Cancelled));

            // Nothing to take back until Stripe has said it is cancelling
            await Assert.ThrowsAsync<CustomValidationException>(() => new ResumeSiteSubscriptionCommandHandler(actions).Handle(new ResumeSiteSubscriptionCommand(Site, "x"), default));
            row.CancelAtPeriodEnd = true;
            await platform.SaveChangesAsync();
            await new ResumeSiteSubscriptionCommandHandler(actions).Handle(new ResumeSiteSubscriptionCommand(Site, "They are staying"), default);
            Assert.Equal(["sub_1"], gateway.Resumed);

            await new CancelSiteSubscriptionCommandHandler(actions).Handle(new CancelSiteSubscriptionCommand(Site, AtPeriodEnd: false, "Closing down"), default);
            Assert.Equal(("sub_1", false), gateway.Cancelled.Last());

            Assert.Equal(
                ["Ended the subscription at once", "Took back the cancellation: the subscription renews again", "Stopped the subscription renewing: it runs to the end of what was paid for"],
                (await HistoryAsync()).Select(a => a.Detail));
            Assert.Equal(3, queue.Sent.Count);
        }

        [Fact]
        public async Task A_site_with_no_subscription_has_nothing_to_change()
        {
            var ex = await Assert.ThrowsAsync<CustomValidationException>(() =>
                new CancelSiteSubscriptionCommandHandler(Actions()).Handle(new CancelSiteSubscriptionCommand(Site, true, "x"), default));
            Assert.Contains("no subscription", Said(ex));

            // One that has ended, or was made in the sandbox, is not one to change either
            var ended = await SubscribedAsync();
            ended.Status = SubscriptionStatuses.Canceled;
            await platform.SaveChangesAsync();
            await Assert.ThrowsAsync<CustomValidationException>(() => Actions().CurrentAsync(Site, default));
        }

        // ---- Plans

        [Fact]
        public async Task Moving_up_a_plan_changes_the_price_charges_the_setup_difference_when_asked_and_switches_on_what_the_plan_adds()
        {
            var row = await SubscribedAsync("basic");
            platform.BillingPlans.Add(PlatformContext.Stamp(new BillingPlan { PlanKey = "pro", SetupCents = 400_00, MonthlyCents = 20_00, YearlyCents = 200_00, StorageQuotaGb = 50 }, "seed", Now));
            await platform.SaveChangesAsync();

            await new ChangeSitePlanCommandHandler(Actions()).Handle(new ChangeSitePlanCommand(Site, "pro", "yearly", ChargeSetupDifference: true, "Wants booking"), default);

            var change = Assert.Single(gateway.Changes);
            Assert.Equal(new SubscriptionChange("sub_1", "price_pro_yearly", 200_00, "Pro setup", "pro"), change);
            Assert.Equal(("pro", "yearly", 200_00), (row.PlanKey, row.Interval, row.AmountCents));

            var modules = await platform.TenantModules.Where(m => m.Status == TenantModuleStatus.Active).Select(m => m.ModuleKey).ToListAsync();
            Assert.Equal([ModuleNames.Booking, ModuleNames.Delivery, ModuleNames.Instagram, ModuleNames.Photos, ModuleNames.Studio], modules.Order());
            Assert.All(await platform.TenantModules.Where(m => m.ModuleKey != ModuleNames.Photos).ToListAsync(), m => Assert.Equal("sub_1", m.BillingReference));
            Assert.Equal(50, (await platform.Tenants.SingleAsync()).StorageQuotaGb);
            Assert.Equal([Site], hostMap.Synced);

            var action = Assert.Single(await HistoryAsync());
            Assert.Equal(("Moved from Basic, monthly to Pro, yearly, charging $200 once", (int?)200_00), (action.Detail, action.AmountCents));
        }

        [Fact]
        public async Task A_module_no_plan_sells_is_left_as_it_was_when_the_plan_changes()
        {
            // A shop given invoices by hand: no shop plan sells Studio, though a photographer's does
            (await platform.Tenants.SingleAsync()).Platform = PlatformNames.Shop;
            await SubscribedAsync("ordering");
            platform.TenantModules.Add(
                PlatformContext.Stamp(new TenantModule { TenantId = "t-1", ModuleKey = ModuleNames.Studio, Status = TenantModuleStatus.Active }, "seed", Now));
            await platform.SaveChangesAsync();

            await new ChangeSitePlanCommandHandler(Actions()).Handle(new ChangeSitePlanCommand(Site, "website", "monthly", ChargeSetupDifference: true, "Smaller"), default);

            Assert.Equal(TenantModuleStatus.Active, (await platform.TenantModules.SingleAsync(m => m.ModuleKey == ModuleNames.Studio)).Status);
            Assert.DoesNotContain(SitePlanCatalog.For(PlatformNames.Shop), plan => plan.Modules.Contains(ModuleNames.Studio));
        }

        [Fact]
        public async Task Paying_by_the_year_instead_takes_nothing_away_that_the_site_was_given_by_hand()
        {
            await SubscribedAsync("basic");
            platform.TenantModules.Add(
                PlatformContext.Stamp(new TenantModule { TenantId = "t-1", ModuleKey = ModuleNames.Delivery, Status = TenantModuleStatus.Active }, "seed", Now));
            await platform.SaveChangesAsync();

            await new ChangeSitePlanCommandHandler(Actions()).Handle(new ChangeSitePlanCommand(Site, "basic", "yearly", ChargeSetupDifference: true, "Prefers a year"), default);

            Assert.Equal(TenantModuleStatus.Active, (await platform.TenantModules.SingleAsync(m => m.ModuleKey == ModuleNames.Delivery)).Status);
            // Nor does it switch on anything Basic doesn't have
            Assert.Equal(2, await platform.TenantModules.CountAsync());
        }

        [Fact]
        public async Task A_site_already_on_Pro_gets_what_was_added_to_the_plan_when_the_plan_is_next_applied()
        {
            await SubscribedAsync("pro");
            platform.TenantModules.Add(
                PlatformContext.Stamp(new TenantModule { TenantId = "t-1", ModuleKey = ModuleNames.Booking, Status = TenantModuleStatus.Active }, "seed", Now));
            await platform.SaveChangesAsync();

            await new ChangeSitePlanCommandHandler(Actions()).Handle(new ChangeSitePlanCommand(Site, "pro", "yearly", ChargeSetupDifference: true, "Prefers a year"), default);

            var modules = await platform.TenantModules.Where(m => m.Status == TenantModuleStatus.Active).Select(m => m.ModuleKey).ToListAsync();
            Assert.Equal(SitePlanCatalog.Pro.Modules.Order(), modules.Order());
        }

        [Fact]
        public async Task Moving_down_switches_off_what_the_plan_does_not_include_and_charges_nothing_once()
        {
            await SubscribedAsync("pro");
            platform.TenantModules.AddRange(
                PlatformContext.Stamp(new TenantModule { TenantId = "t-1", ModuleKey = ModuleNames.Booking, Status = TenantModuleStatus.Active }, "seed", Now),
                PlatformContext.Stamp(new TenantModule { TenantId = "t-1", ModuleKey = ModuleNames.Instagram, Status = TenantModuleStatus.Active }, "seed", Now));
            await platform.SaveChangesAsync();

            await new ChangeSitePlanCommandHandler(Actions()).Handle(new ChangeSitePlanCommand(Site, "basic", "monthly", ChargeSetupDifference: true, "Not using booking"), default);

            Assert.Equal(0, Assert.Single(gateway.Changes).OnceCents);
            Assert.Equal(TenantModuleStatus.Active, (await platform.TenantModules.SingleAsync(m => m.ModuleKey == ModuleNames.Photos)).Status);
            Assert.All(await platform.TenantModules.Where(m => m.ModuleKey != ModuleNames.Photos).ToListAsync(), m => Assert.Equal(TenantModuleStatus.Suspended, m.Status));
        }

        [Fact]
        public async Task A_plan_change_needs_a_plan_Stripe_can_sell_and_a_different_one()
        {
            await SubscribedAsync("basic");
            var handler = new ChangeSitePlanCommandHandler(Actions());

            Assert.Contains("already on that plan", Said(await Assert.ThrowsAsync<CustomValidationException>(() => handler.Handle(new ChangeSitePlanCommand(Site, "basic", "monthly", false, "x"), default))));
            await Assert.ThrowsAsync<CustomValidationException>(() => handler.Handle(new ChangeSitePlanCommand(Site, "enterprise", "monthly", false, "x"), default));
            await Assert.ThrowsAsync<CustomValidationException>(() => handler.Handle(new ChangeSitePlanCommand(Site, "pro", "weekly", false, "x"), default));

            platform.BillingPrices.Remove(await platform.BillingPrices.SingleAsync(p => p.ProviderPriceId == "price_pro_monthly"));
            await platform.SaveChangesAsync();
            Assert.Contains("no price for that plan", Said(await Assert.ThrowsAsync<CustomValidationException>(() => handler.Handle(new ChangeSitePlanCommand(Site, "pro", "monthly", false, "x"), default))));

            Assert.Empty(gateway.Changes);
            Assert.Empty(await HistoryAsync());
        }

        // ---- Two kinds of site: a plan never crosses from one to the other

        private async Task<SiteSubscription> AStaysSiteAsync()
        {
            (await platform.Tenants.SingleAsync()).Platform = PlatformNames.Stays;
            platform.TenantModules.Add(PlatformContext.Stamp(new TenantModule { TenantId = "t-1", ModuleKey = ModuleNames.Stays, Status = TenantModuleStatus.Active }, "seed", Now));
            await platform.SaveChangesAsync();
            return await SubscribedAsync("stays");
        }

        [Fact]
        public async Task A_photographers_site_is_never_moved_to_the_stays_plan_nor_offered_it_however_it_is_asked()
        {
            await SubscribedAsync("pro");

            var refused = await Assert.ThrowsAsync<CustomValidationException>(() =>
                new ChangeSitePlanCommandHandler(Actions()).Handle(new ChangeSitePlanCommand(Site, "stays", "monthly", false, "x"), default));
            Assert.Equal(SiteBillingActions.OtherKind, Said(refused));
            Assert.Empty(gateway.Changes);
            Assert.Empty(await HistoryAsync());

            // At the top of its own plans there is nothing above, though Stripe could sell the stays plan
            Assert.Contains(await platform.BillingPrices.ToListAsync(), p => p.PlanKey == "stays");
            Assert.Null((await Reader().ReadAsync(default)).Model.Upgrade);

            // Nor is it billed for one
            platform.TenantMemberships.Add(PlatformContext.Stamp(new TenantMembership { TenantId = "t-1", Subject = "oid-1", Email = "owner@example.com", Role = RoleNames.Owner }, "seed", Now));
            (await platform.SiteSubscriptions.SingleAsync()).Status = SubscriptionStatuses.Canceled;
            await platform.SaveChangesAsync();
            var bills = new SendSiteBillCommandHandler(Actions(), platform, Options.Create(settings), new Clock(), NullLogger<SendSiteBillCommandHandler>.Instance, mailer);
            Assert.Equal(SiteBillingActions.OtherKind, Said(await Assert.ThrowsAsync<CustomValidationException>(() =>
                bills.Handle(new SendSiteBillCommand(Site, "stays", "yearly", 200_00, 400_00, Reason: "x"), default))));
            Assert.Empty(platform.SiteOrders);
            Assert.Empty(mailer.Sent);
        }

        [Fact]
        public async Task A_stays_site_moves_between_its_own_plans_prices_keeps_what_it_was_given_by_hand_and_is_never_put_on_a_photographers_plan()
        {
            var row = await AStaysSiteAsync();
            // Instagram was switched on for it by hand. Pro sells Instagram to photographers, which says nothing here.
            platform.TenantModules.Add(PlatformContext.Stamp(new TenantModule { TenantId = "t-1", ModuleKey = ModuleNames.Instagram, Status = TenantModuleStatus.Active }, "seed", Now));
            await platform.SaveChangesAsync();
            var handler = new ChangeSitePlanCommandHandler(Actions());

            foreach (var plan in new[] { "basic", "pro" })
            {
                Assert.Equal(SiteBillingActions.OtherKind, Said(await Assert.ThrowsAsync<CustomValidationException>(() =>
                    handler.Handle(new ChangeSitePlanCommand(Site, plan, "monthly", true, "x"), default))));
            }
            Assert.Empty(gateway.Changes);

            await handler.Handle(new ChangeSitePlanCommand(Site, "stays", "yearly", ChargeSetupDifference: false, "Paying by the year"), default);

            Assert.Equal(new SubscriptionChange("sub_1", "price_stays_yearly", 0, null, "stays"), Assert.Single(gateway.Changes));
            Assert.Equal(("stays", "yearly", 200_00), (row.PlanKey, row.Interval, row.AmountCents));
            var active = await platform.TenantModules.Where(m => m.Status == TenantModuleStatus.Active).Select(m => m.ModuleKey).ToListAsync();
            Assert.Equal(new[] { ModuleNames.Instagram, ModuleNames.Photos, ModuleNames.Stays }.Order(), active.Order());

            // Its own page shows its plan and nothing to move up to
            var model = (await Reader().ReadAsync(default)).Model;
            Assert.Equal(("stays", "Stays", (SitePlanUpgrade?)null), (model.PlanKey, model.PlanName, model.Upgrade));
        }

        // ---- Free time

        [Fact]
        public async Task The_next_charge_can_be_pushed_back_to_a_date_after_what_is_already_paid()
        {
            await SubscribedAsync();
            var handler = new GiveFreeTimeCommandHandler(Actions(), new Clock());

            foreach (var bad in new[] { Now, Now.AddHours(20), Now.AddDays(15), Now.AddYears(3) })
            {
                await Assert.ThrowsAsync<CustomValidationException>(() => handler.Handle(new GiveFreeTimeCommand(Site, bad, "x"), default));
            }
            Assert.Empty(gateway.Extended);

            var until = new DateTimeOffset(2027, 3, 1, 12, 0, 0, TimeSpan.Zero);
            await handler.Handle(new GiveFreeTimeCommand(Site, until, "Their site was down for a week"), default);

            Assert.Equal(("sub_1", until), Assert.Single(gateway.Extended));
            Assert.Equal("Nothing is charged until 1 March 2027", Assert.Single(await HistoryAsync()).Detail);
        }

        // ---- Sending a bill

        [Fact]
        public async Task A_site_that_exists_can_be_sent_a_bill_for_any_amount_and_nothing_changes_until_it_is_paid()
        {
            platform.TenantMemberships.Add(PlatformContext.Stamp(new TenantMembership { TenantId = "t-1", Subject = "oid-1", Email = "owner@example.com", Role = RoleNames.Owner }, "seed", Now));
            await platform.SaveChangesAsync();
            var handler = new SendSiteBillCommandHandler(Actions(), platform, Options.Create(settings), new Clock(), NullLogger<SendSiteBillCommandHandler>.Instance, mailer);

            var sent = await handler.Handle(new SendSiteBillCommand(Site, "custom", "yearly", 600_00, 150_00, Reason: "Custom build, agreed in March"), default);

            Assert.StartsWith("https://smithadigital.example/start/pay/?bill=", sent.Url);
            var order = await platform.SiteOrders.SingleAsync();
            Assert.Equal((SiteOrderKinds.Bill, SiteOrderStatuses.Offered, "custom", "yearly", 600_00, 150_00, Site, "owner@example.com"),
                (order.Kind, order.Status, order.PlanKey, order.Interval, order.RecurringCents, order.SetupCents, order.Identifier, order.OwnerEmail));
            Assert.Equal(Now.AddDays(30), order.OfferEndsAt);
            Assert.Equal(SiteOrderTokens.Hash(sent.Url.Split("bill=")[1]), order.TokenHash);
            // Its owner is there already: no way in is sent, and nothing to remind of
            Assert.NotNull(order.InviteEmailedAt);
            Assert.NotNull(order.InviteRemindedAt);

            var email = Assert.Single(mailer.Sent);
            Assert.Equal(("owner@example.com", "Paying for your site Harbor & Pine"), (email.To, email.Subject));
            Assert.Contains("$600 a year, plus $150 once", email.TextBody);
            Assert.Contains(sent.Url, email.TextBody);

            Assert.Equal("Sent owner@example.com a bill: $600 a year plus $150 once, custom", Assert.Single(await HistoryAsync()).Detail);
            Assert.Empty(platform.SiteSubscriptions);
            Assert.DoesNotContain("bill=", sent.ToString());
        }

        [Fact]
        public async Task A_bill_needs_someone_to_send_it_to_and_a_site_that_is_not_already_paying()
        {
            var handler = new SendSiteBillCommandHandler(Actions(), platform, Options.Create(settings), new Clock(), NullLogger<SendSiteBillCommandHandler>.Instance, mailer);

            Assert.Contains("no owner with an email", Said(await Assert.ThrowsAsync<CustomValidationException>(() => handler.Handle(new SendSiteBillCommand(Site, "pro", "monthly", 20_00, 0), default))));
            await Assert.ThrowsAsync<NotFoundException>(() => handler.Handle(new SendSiteBillCommand("no-such-site", "pro", "monthly", 20_00, 0, "a@example.com"), default));

            await handler.Handle(new SendSiteBillCommand(Site, "pro", "monthly", 20_00, 0, " payer@example.com ", "Sam"), default);
            Assert.Equal(("payer@example.com", "Sam", "pro"), ((await platform.SiteOrders.SingleAsync()).OwnerEmail, (await platform.SiteOrders.SingleAsync()).OwnerName, (await platform.SiteOrders.SingleAsync()).PlanKey));

            await SubscribedAsync();
            Assert.Contains("already has a subscription", Said(await Assert.ThrowsAsync<CustomValidationException>(() => handler.Handle(new SendSiteBillCommand(Site, "pro", "monthly", 20_00, 0, "a@example.com"), default))));
        }

        [Fact]
        public void Only_a_sensible_bill_is_accepted()
        {
            var validator = new SendSiteBillCommandValidator();
            Assert.True(validator.Validate(new SendSiteBillCommand(Site, "Custom", "yearly", 600_00, 0)).IsValid);
            foreach (var bad in new[]
            {
                new SendSiteBillCommand(Site, "enterprise", "monthly", 20_00, 0),
                new SendSiteBillCommand(Site, "pro", "weekly", 20_00, 0),
                new SendSiteBillCommand(Site, "pro", "monthly", 50, 0),
                new SendSiteBillCommand(Site, "pro", "monthly", 20_00, 50),
                new SendSiteBillCommand(Site, "pro", "monthly", 20_00, 0, "not-an-email"),
            })
            {
                Assert.False(validator.Validate(bad).IsValid);
            }
        }

        // ---- A site's own owner

        private SitePlanReader Reader()
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(new MultiTenantContext<ElysianTenantInfo>(new ElysianTenantInfo { Id = "t-1", Identifier = Site }));
            return new SitePlanReader(platform, Actions(), accessor.Object, gateway);
        }

        [Fact]
        public async Task An_owner_sees_what_the_site_is_on_and_what_moving_up_would_cost()
        {
            Assert.Equal(SiteBillingStates.None, (await new GetSitePlanQueryHandler(Reader()).Handle(new GetSitePlanQuery(), default)).State);

            await SubscribedAsync("basic", "yearly", 200_00);
            var model = await new GetSitePlanQueryHandler(Reader()).Handle(new GetSitePlanQuery(), default);

            Assert.Equal((SiteBillingStates.Ok, "basic", "Basic", "yearly", 200_00, Now.AddDays(20), true, false),
                (model.State, model.PlanKey, model.PlanName, model.Interval, model.AmountCents, model.PaidThrough, model.CanManage, model.TestMode));
            // The difference in setup fee, once, and then the plan's price for the same period
            Assert.Equal(new SitePlanUpgrade("pro", "Pro", 200_00, 200_00), model.Upgrade);
        }

        [Fact]
        public async Task There_is_nothing_above_the_top_plan_and_nothing_to_move_to_while_a_payment_is_owed()
        {
            var row = await SubscribedAsync("pro");
            Assert.Null((await Reader().ReadAsync(default)).Model.Upgrade);

            row.PlanKey = "basic";
            row.Status = SubscriptionStatuses.PastDue;
            await platform.SaveChangesAsync();
            var late = (await Reader().ReadAsync(default)).Model;
            Assert.Equal((SiteBillingStates.PastDue, (SitePlanUpgrade?)null, true), (late.State, late.Upgrade, late.CanManage));

            row.PlanKey = "custom";
            row.Status = SubscriptionStatuses.Active;
            await platform.SaveChangesAsync();
            var custom = (await Reader().ReadAsync(default)).Model;
            Assert.Equal(("Custom", (SitePlanUpgrade?)null), (custom.PlanName, custom.Upgrade));
        }

        [Fact]
        public async Task A_free_site_has_nothing_to_manage()
        {
            platform.SiteSubscriptions.Add(PlatformContext.Stamp(new SiteSubscription { TenantIdentifier = Site, Kind = SiteBillingKinds.Complimentary, Status = SiteBillingKinds.Complimentary, IsLive = true }, "seed", Now));
            await platform.SaveChangesAsync();

            var model = (await Reader().ReadAsync(default)).Model;
            Assert.Equal((SiteBillingStates.Free, false, (SitePlanUpgrade?)null), (model.State, model.CanManage, model.Upgrade));
            await Assert.ThrowsAsync<CustomValidationException>(() =>
                new OpenBillingPortalCommandHandler(Reader(), Actions(), Options.Create(stripe)).Handle(new OpenBillingPortalCommand(), default));
        }

        [Fact]
        public async Task An_owner_is_sent_to_Stripes_own_page_and_comes_back_to_the_sites_plan_page()
        {
            var row = await SubscribedAsync();

            var link = await new OpenBillingPortalCommandHandler(Reader(), Actions(), Options.Create(stripe)).Handle(new OpenBillingPortalCommand(), default);

            Assert.Equal("https://billing.stripe.example/session", link.Url);
            Assert.Equal(("cus_1", "https://manage.example.com/s/harbor-pine/plan"), Assert.Single(gateway.Portals));
            // Whatever is done there, the record is brought level afterwards
            Assert.NotNull(row.SyncRequestedAt);
            Assert.Single(queue.Sent);
            Assert.DoesNotContain("stripe.example", link.ToString());
        }

        private Task<BillingPortalLink> OpenPortalAsync() =>
            new OpenBillingPortalCommandHandler(Reader(), Actions(), Options.Create(stripe)).Handle(new OpenBillingPortalCommand(), default);

        [Theory]
        [InlineData("basic", "monthly", 20_00)]
        [InlineData("basic", "yearly", 200_00)]
        public async Task Stripes_page_switches_between_the_sites_own_plans_two_prices_and_offers_no_other_plan(string plan, string interval, int cents)
        {
            await SubscribedAsync(plan, interval, cents);

            await OpenPortalAsync();

            Assert.Equal(new PortalSwitching("basic", "Basic", "price_basic_monthly", "price_basic_yearly"), Assert.Single(gateway.Switching));
        }

        [Fact]
        public async Task Someone_still_paying_an_older_price_may_switch_to_the_plans_prices_as_they_are_now()
        {
            platform.BillingPrices.Add(PlatformContext.Stamp(new BillingPrice
            {
                PlanKey = "basic", Kind = BillingPriceKinds.Monthly, AmountCents = 15_00, IsLive = true, ProviderPriceId = "price_old", RetiredAt = Now.AddDays(-5),
            }, "seed", Now));
            await SubscribedAsync(cents: 15_00);

            await OpenPortalAsync();

            Assert.Equal(new PortalSwitching("basic", "Basic", "price_basic_monthly", "price_basic_yearly"), Assert.Single(gateway.Switching));
        }

        [Theory]
        [InlineData("basic", 35_00)]
        [InlineData("custom", 20_00)]
        public async Task An_amount_agreed_by_hand_cannot_be_swapped_for_a_plans_price(string plan, int cents)
        {
            await SubscribedAsync(plan, cents: cents);

            await OpenPortalAsync();

            Assert.Null(Assert.Single(gateway.Switching));
        }

        [Fact]
        public async Task Nothing_is_offered_to_switch_to_while_a_payment_is_owed_the_site_is_ending_or_a_price_is_missing()
        {
            var row = await SubscribedAsync();
            row.Status = SubscriptionStatuses.PastDue;
            await platform.SaveChangesAsync();
            await OpenPortalAsync();

            row.Status = SubscriptionStatuses.Active;
            row.CancelAtPeriodEnd = true;
            await platform.SaveChangesAsync();
            await OpenPortalAsync();

            row.CancelAtPeriodEnd = false;
            (await platform.BillingPrices.SingleAsync(p => p.ProviderPriceId == "price_basic_yearly")).RetiredAt = Now;
            await platform.SaveChangesAsync();
            await OpenPortalAsync();

            Assert.Equal([null, null, null], gateway.Switching);
        }

        [Fact]
        public async Task Stripes_page_still_opens_when_switching_cannot_be_offered()
        {
            await SubscribedAsync();
            gateway.FailSwitching = true;

            Assert.Equal("https://billing.stripe.example/session", (await OpenPortalAsync()).Url);

            Assert.Null(Assert.Single(gateway.Switching));
        }

        [Fact]
        public async Task An_owner_can_move_their_own_site_up_and_only_to_the_plan_they_were_offered()
        {
            await SubscribedAsync("basic");
            var handler = new UpgradeSitePlanCommandHandler(Reader(), Actions());

            await Assert.ThrowsAsync<CustomValidationException>(() => handler.Handle(new UpgradeSitePlanCommand("basic"), default));
            await Assert.ThrowsAsync<CustomValidationException>(() => handler.Handle(new UpgradeSitePlanCommand(null), default));
            Assert.Empty(gateway.Changes);

            var model = await handler.Handle(new UpgradeSitePlanCommand(" PRO "), default);

            Assert.Equal(new SubscriptionChange("sub_1", "price_pro_monthly", 200_00, "Pro setup", "pro"), Assert.Single(gateway.Changes));
            Assert.Equal(("pro", "Pro", (SitePlanUpgrade?)null), (model.PlanKey, model.PlanName, model.Upgrade));
            Assert.Contains(await platform.TenantModules.ToListAsync(), m => m.ModuleKey == ModuleNames.Booking && m.Status == TenantModuleStatus.Active);
            Assert.Equal("Moved up by the site's owner", Assert.Single(await HistoryAsync()).Reason);
        }

        // ---- Who may do what, and what must be said

        [Fact]
        public void The_back_office_is_for_platform_admins_and_a_sites_plan_is_for_its_owner()
        {
            foreach (var admin in new[] { typeof(RefundSitePaymentCommand), typeof(CancelSiteSubscriptionCommand), typeof(ResumeSiteSubscriptionCommand), typeof(ChangeSitePlanCommand),
                typeof(GiveFreeTimeCommand), typeof(SendSiteBillCommand), typeof(GetBillingActionsQuery) })
            {
                Assert.NotEmpty(admin.GetCustomAttributes(typeof(RequiresPlatformAdminAttribute), false));
            }
            foreach (var owner in new[] { typeof(GetSitePlanQuery), typeof(OpenBillingPortalCommand), typeof(UpgradeSitePlanCommand) })
            {
                var authorize = Assert.Single(owner.GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>());
                Assert.Equal(PolicyNames.MemberWrite, authorize.Policy);
            }
        }

        [Fact]
        public void Every_back_office_action_needs_a_reason()
        {
            Assert.False(new RefundSitePaymentCommandValidator().Validate(new RefundSitePaymentCommand(Site, 1, null, " ")).IsValid);
            Assert.False(new RefundSitePaymentCommandValidator().Validate(new RefundSitePaymentCommand(Site, 1, 0, "why")).IsValid);
            Assert.True(new RefundSitePaymentCommandValidator().Validate(new RefundSitePaymentCommand(Site, 1, null, "why")).IsValid);
            Assert.False(new CancelSiteSubscriptionCommandValidator().Validate(new CancelSiteSubscriptionCommand(Site, true, null)).IsValid);
            Assert.False(new ResumeSiteSubscriptionCommandValidator().Validate(new ResumeSiteSubscriptionCommand(Site, "")).IsValid);
            Assert.False(new ChangeSitePlanCommandValidator().Validate(new ChangeSitePlanCommand(Site, "pro", "monthly", false, new string('x', 501))).IsValid);
            Assert.False(new GiveFreeTimeCommandValidator().Validate(new GiveFreeTimeCommand(Site, Now.AddDays(40), null)).IsValid);
        }

        [Fact]
        public void A_bills_payment_page_asks_for_its_own_amounts_and_never_Stripes_merchant_of_record()
        {
            var order = Guid.NewGuid();
            var options = StripeBillingGateway.BillOptions(new NewBillCheckout(order, 2, "custom", "Custom", Site, "yearly", 600_00, 150_00, "payer@example.com",
                "https://s/done", "https://s/pay", Now.AddHours(1)));

            Assert.Equal("subscription", options.Mode);
            Assert.Equal(2, options.LineItems.Count);
            Assert.Equal(("site-custom", 600_00L, "year"), (options.LineItems[0].PriceData.Product, options.LineItems[0].PriceData.UnitAmount!.Value, options.LineItems[0].PriceData.Recurring.Interval));
            Assert.Equal(("site-custom-setup", 150_00L), (options.LineItems[1].PriceData.Product, options.LineItems[1].PriceData.UnitAmount!.Value));
            Assert.Null(options.LineItems[1].PriceData.Recurring);
            Assert.False(options.ManagedPayments.Enabled);
            Assert.Equal((Site, order.ToString()), (options.SubscriptionData.Metadata["site"], options.Metadata["order"]));

            var monthly = StripeBillingGateway.BillOptions(new NewBillCheckout(order, 1, "pro", "Pro", Site, "monthly", 20_00, 0, "e", "s", "c", Now));
            Assert.Equal("month", Assert.Single(monthly.LineItems).PriceData.Recurring.Interval);
        }

        // ---- A bill paid once

        private static SendSiteBillCommand OnceBill(int cents = 50_00, string? description = "Domain setup", string plan = "custom", int recurring = 0) =>
            new(Site, plan, "once", recurring, cents, "payer@example.com", Description: description);

        [Fact]
        public async Task A_site_that_already_pays_can_be_sent_a_bill_paid_once()
        {
            await SubscribedAsync();

            await new SendSiteBillCommandHandler(Actions(), platform, Options.Create(settings), new Clock(), NullLogger<SendSiteBillCommandHandler>.Instance, mailer)
                .Handle(OnceBill(description: "  Domain setup "), default);

            var order = await platform.SiteOrders.SingleAsync();
            Assert.Equal((SiteOrderKinds.Bill, "custom", "once", 0, 50_00, "Domain setup"),
                (order.Kind, order.PlanKey, order.Interval, order.RecurringCents, order.SetupCents, order.Description));
            Assert.Equal("Sent payer@example.com a one-time bill: $50 for Domain setup", Assert.Single(await HistoryAsync()).Detail);
            var email = Assert.Single(mailer.Sent);
            Assert.Contains("$50 for Domain setup", email.TextBody);
            Assert.Contains("charged once and doesn't renew", email.TextBody);
        }

        [Fact]
        public void A_bill_paid_once_says_what_it_is_for_and_has_one_amount_and_no_plan()
        {
            var validator = new SendSiteBillCommandValidator();
            string[] Errors(SendSiteBillCommand command) => validator.Validate(command).Errors.Select(e => e.PropertyName).ToArray();

            Assert.Empty(Errors(OnceBill()));
            Assert.Equal(["Description"], Errors(OnceBill(description: " ")));
            Assert.Equal(["Description"], Errors(OnceBill(description: new string('x', 201))));
            Assert.Equal(["SetupCents"], Errors(OnceBill(cents: 0)));
            Assert.Equal(["RecurringCents"], Errors(OnceBill(recurring: 20_00)));
            Assert.Equal(["Plan"], Errors(OnceBill(plan: "pro")));

            // Only a bill can be paid once: nobody can buy a site that way
            Assert.Null(BillingIntervals.Find("once"));
        }

        [Fact]
        public async Task A_payment_made_once_can_be_given_back_and_leaves_the_subscription_alone()
        {
            await SubscribedAsync();
            var payment = PlatformContext.Stamp(new SitePayment
            {
                TenantIdentifier = Site, ProviderInvoiceId = "pi_1", Status = "paid", AmountDueCents = 50_00, AmountPaidCents = 50_00,
                Reason = SiteBilling.OnceReason, Description = "Domain setup", InvoicedAt = Now, PaidAt = Now, IsLive = true,
            }, "seed", Now);
            platform.SitePayments.Add(payment);
            await platform.SaveChangesAsync();

            await new RefundSitePaymentCommandHandler(Actions(), platform).Handle(new RefundSitePaymentCommand(Site, payment.SitePaymentId, null, "Not needed"), default);

            Assert.Equal(("pi_1", (int?)50_00), Assert.Single(gateway.Refunds));
            Assert.Equal(50_00, payment.RefundedCents);
            Assert.Equal("Refunded $50 of the payment for Domain setup", Assert.Single(await HistoryAsync()).Detail);
            Assert.Empty(gateway.Cancelled);
        }

        [Fact]
        public void A_bill_paid_once_asks_Stripe_for_one_payment_and_no_subscription()
        {
            var order = Guid.NewGuid();
            var options = StripeBillingGateway.BillOptions(new NewBillCheckout(order, 1, "custom", "Custom", Site, "once", 0, 50_00, "payer@example.com",
                "https://s/done", "https://s/pay", Now.AddHours(1), "Domain setup"));

            Assert.Equal("payment", options.Mode);
            Assert.Equal(["card"], options.AllowedPaymentMethodTypes);
            Assert.Null(options.SubscriptionData);
            var line = Assert.Single(options.LineItems);
            Assert.Equal((50_00L, "Domain setup"), (line.PriceData.UnitAmount!.Value, line.PriceData.ProductData.Name));
            Assert.Null(line.PriceData.Recurring);
            Assert.False(options.ManagedPayments.Enabled);
            Assert.Equal(("payer@example.com", order.ToString()), (options.PaymentIntentData.ReceiptEmail, options.PaymentIntentData.Metadata["order"]));
        }

        // ---- Stand-ins

        private sealed class Clock : TimeProvider
        {
            public override DateTimeOffset GetUtcNow() => Now;
        }

        private sealed class Gateway : StubBillingGateway
        {
            public bool Fail { get; set; }
            public List<(string Invoice, int? Cents)> Refunds { get; } = [];
            public List<(string Subscription, bool AtPeriodEnd)> Cancelled { get; } = [];
            public List<string> Resumed { get; } = [];
            public List<SubscriptionChange> Changes { get; } = [];
            public List<(string Subscription, DateTimeOffset Until)> Extended { get; } = [];
            public List<(string Customer, string ReturnUrl)> Portals { get; } = [];
            public List<PortalSwitching?> Switching { get; } = [];
            public bool FailSwitching { get; set; }

            private void Check()
            {
                if (Fail) throw new PaymentGatewayException("Stripe couldn't do it (a secret detail).");
            }

            public override Task<int> RefundInvoiceAsync(string invoiceId, int? amountCents, string reference, CancellationToken cancellationToken = default)
            {
                Check();
                Refunds.Add((invoiceId, amountCents));
                return Task.FromResult(amountCents ?? 0);
            }

            public override Task CancelSubscriptionAsync(string subscriptionId, bool atPeriodEnd, CancellationToken cancellationToken = default)
            {
                Check();
                Cancelled.Add((subscriptionId, atPeriodEnd));
                return Task.CompletedTask;
            }

            public override Task ResumeSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default)
            {
                Check();
                Resumed.Add(subscriptionId);
                return Task.CompletedTask;
            }

            public override Task ChangeSubscriptionAsync(SubscriptionChange change, CancellationToken cancellationToken = default)
            {
                Check();
                Changes.Add(change);
                return Task.CompletedTask;
            }

            public override Task ExtendSubscriptionAsync(string subscriptionId, DateTimeOffset until, CancellationToken cancellationToken = default)
            {
                Check();
                Extended.Add((subscriptionId, until));
                return Task.CompletedTask;
            }

            public override Task<string> CreatePortalLinkAsync(string customerId, string returnUrl, PortalSwitching? switching = null, CancellationToken cancellationToken = default)
            {
                Check();
                if (FailSwitching && switching != null) throw new PaymentGatewayException("Stripe couldn't do it (a secret detail).");
                Portals.Add((customerId, returnUrl));
                Switching.Add(switching);
                return Task.FromResult("https://billing.stripe.example/session");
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

        private sealed class Mailer : IEmailService
        {
            public List<OutgoingEmail> Sent { get; } = [];

            public Task<string?> SendAsync(OutgoingEmail email, CancellationToken cancellationToken = default)
            {
                Sent.Add(email);
                return Task.FromResult<string?>(null);
            }
        }

        private sealed class HostMap : IEdgeHostMap
        {
            public List<string> Synced { get; } = [];

            public Task SyncAsync(string tenantIdentifier, CancellationToken cancellationToken)
            {
                Synced.Add(tenantIdentifier);
                return Task.CompletedTask;
            }

            public Task RemoveAsync(string host, CancellationToken cancellationToken) => Task.CompletedTask;
        }
    }
}
