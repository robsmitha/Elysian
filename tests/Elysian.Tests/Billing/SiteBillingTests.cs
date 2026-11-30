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
    public sealed class SiteBillingTests : IDisposable
    {
        private const string Seller = "smithadigital";
        private const string Inbox = "owner@smithadigital.example";
        private static readonly DateTimeOffset Start = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);

        private readonly PlatformContext platform = new(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        private readonly Clock clock = new();
        private readonly Gateway gateway = new() { IsLive = true };
        private readonly Mailer mailer = new();
        private readonly Queue queue = new();
        private readonly BillingSettings settings = new() { Signup = BillingSettings.Open, SignupTenant = Seller, SiteUrl = "https://smithadigital.example" };
        private string tenant = Seller;

        public void Dispose() => platform.Dispose();

        private SiteBilling Billing()
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo> { TenantInfo = new ElysianTenantInfo { Id = "t", Identifier = tenant } });
            var resend = new Mock<ITenantSettings<ResendSettings>>();
            resend.SetupGet(r => r.Value).Returns(new ResendSettings { ToEmailAddress = Inbox });
            return new SiteBilling(platform, clock, NullLogger<SiteBilling>.Instance, Options.Create(settings), accessor.Object, gateway, mailer, resend.Object);
        }

        private Task<SyncedSiteBilling> RunJobAsync() =>
            new SyncSiteBillingCommandHandler(Billing(), platform, NullLogger<SyncSiteBillingCommandHandler>.Instance).Handle(new SyncSiteBillingCommand(), default);

        private Task<BillingOverviewModel> OverviewAsync() =>
            new GetBillingOverviewQueryHandler(Billing(), platform, clock).Handle(new GetBillingOverviewQuery(), default);

        private Task<WebhookResult> EventAsync(BillingEvent billingEvent)
        {
            gateway.Event = billingEvent;
            return new HandleBillingEventCommandHandler(queue, Options.Create(settings), NullLogger<HandleBillingEventCommandHandler>.Instance, gateway, platform, clock)
                .Handle(new HandleBillingEventCommand("signed", "signature"), default);
        }

        /// <summary>A site with a subscription record, as an order leaves it: not yet asked about</summary>
        private async Task<SiteSubscription> SiteAsync(string identifier = "harbor-pine", string interval = "monthly", int cents = 20_00, bool live = true, string? status = null)
        {
            platform.Tenants.Add(new ElysianTenantInfo { Id = $"t-{identifier}", Identifier = identifier, Name = identifier, Status = TenantStatusNames.Active });
            var row = SiteBilling.From(new SiteOrder
            {
                SiteOrderId = Guid.NewGuid(), Identifier = identifier, TenantIdentifier = identifier, PlanKey = "pro", Interval = interval,
                RecurringCents = cents, ProviderCustomerId = $"cus_{identifier}", ProviderSubscriptionId = $"sub_{identifier}", IsLive = live, PaidAt = clock.Now,
            }, clock.Now);
            if (status != null)
            {
                row.Status = status;
                row.SyncRequestedAt = null;
            }
            platform.SiteSubscriptions.Add(row);
            await platform.SaveChangesAsync();
            gateway.Subscriptions[row.ProviderSubscriptionId!] = new SubscriptionState(row.ProviderSubscriptionId!, row.ProviderCustomerId, "active",
                clock.Now.AddMonths(1), false, null, clock.Now, cents, interval);
            return row;
        }

        private async Task<SiteSubscription> RowAsync(string identifier = "harbor-pine")
        {
            platform.ChangeTracker.Clear();
            return await platform.SiteSubscriptions.SingleAsync(s => s.TenantIdentifier == identifier && s.Kind == SiteBillingKinds.Subscription);
        }

        private static InvoiceState Invoice(string id, int paid = 420_00, string status = "paid", DateTimeOffset? at = null, int? refunded = 0, bool? disputed = false) =>
            new(id, $"INV-{id}", status, paid, status == "paid" ? paid : 0, at ?? Start, status == "paid" ? at ?? Start : null, "subscription_create",
                $"https://invoice.stripe.example/{id}", refunded, disputed);

        // ---- Bringing a record level with Stripe

        [Fact]
        public async Task A_new_record_is_marked_and_the_job_writes_down_what_Stripe_says()
        {
            var made = await SiteAsync();
            Assert.Equal((SubscriptionStatuses.Unknown, Start), (made.Status, made.SyncRequestedAt));
            gateway.Invoices["sub_harbor-pine"] = [Invoice("in_1")];

            Assert.Equal(new SyncedSiteBilling(1, 0), await RunJobAsync());

            var row = await RowAsync();
            Assert.Equal((SubscriptionStatuses.Active, 20_00, "monthly", Start.AddMonths(1), false), (row.Status, row.AmountCents, row.Interval, row.CurrentPeriodEnd, row.CancelAtPeriodEnd));
            Assert.Equal((null, Start), (row.SyncRequestedAt, row.LastSyncedAt));

            var payment = await platform.SitePayments.SingleAsync();
            Assert.Equal(("harbor-pine", "sub_harbor-pine", "in_1", "INV-in_1", "paid", 420_00, 420_00, 0, false),
                (payment.TenantIdentifier, payment.ProviderSubscriptionId, payment.ProviderInvoiceId, payment.Number, payment.Status,
                    payment.AmountDueCents, payment.AmountPaidCents, payment.RefundedCents, payment.IsDisputed));
            Assert.Equal((Start, Start, "https://invoice.stripe.example/in_1", true), (payment.InvoicedAt, payment.PaidAt, payment.InvoiceUrl, payment.IsLive));
            // The first look at a subscription is not news
            Assert.Empty(mailer.Sent);
            // Refunds and disputes are looked for on bills from the last 120 days
            Assert.Equal(Start.AddDays(-120), gateway.ChargesSince);

            // Nothing is marked, so nothing is asked
            gateway.Reads = 0;
            Assert.Equal(new SyncedSiteBilling(0, 0), await RunJobAsync());
            Assert.Equal(0, gateway.Reads);
        }

        [Fact]
        public async Task A_later_look_updates_the_same_bills_and_keeps_what_an_old_bill_was_known_to_be()
        {
            await SiteAsync();
            gateway.Invoices["sub_harbor-pine"] = [Invoice("in_1", refunded: 100_00)];
            await RunJobAsync();

            // A renewal, and the first bill now too old to have its charge looked at again
            (await RowAsync()).SyncRequestedAt = clock.Now;
            await platform.SaveChangesAsync();
            gateway.Invoices["sub_harbor-pine"] = [Invoice("in_2", 20_00, at: Start.AddMonths(1)), Invoice("in_1", refunded: null, disputed: null)];
            await RunJobAsync();

            var payments = await platform.SitePayments.OrderBy(p => p.ProviderInvoiceId).ToListAsync();
            Assert.Equal(["in_1", "in_2"], payments.Select(p => p.ProviderInvoiceId));
            Assert.Equal(100_00, payments[0].RefundedCents);
            Assert.Equal(20_00, payments[1].AmountPaidCents);
        }

        [Fact]
        public async Task The_owner_is_told_when_Stripe_gives_up_when_a_site_is_cancelled_or_ends_and_when_a_payment_is_disputed()
        {
            await SiteAsync();
            gateway.Invoices["sub_harbor-pine"] = [Invoice("in_1")];
            await RunJobAsync();

            async Task<OutgoingEmail> ChangeAsync(Func<SubscriptionState, SubscriptionState> change, List<InvoiceState>? invoices = null)
            {
                mailer.Sent.Clear();
                gateway.Subscriptions["sub_harbor-pine"] = change(gateway.Subscriptions["sub_harbor-pine"]!);
                if (invoices != null) gateway.Invoices["sub_harbor-pine"] = invoices;
                (await RowAsync()).SyncRequestedAt = clock.Now;
                await platform.SaveChangesAsync();
                await RunJobAsync();
                return Assert.Single(mailer.Sent);
            }

            // A failed payment that Stripe is still retrying is on the page, not in the inbox
            mailer.Sent.Clear();
            gateway.Subscriptions["sub_harbor-pine"] = gateway.Subscriptions["sub_harbor-pine"]! with { Status = "past_due" };
            (await RowAsync()).SyncRequestedAt = clock.Now;
            await platform.SaveChangesAsync();
            await RunJobAsync();
            Assert.Empty(mailer.Sent);

            var unpaid = await ChangeAsync(s => s with { Status = "unpaid" });
            Assert.Equal((Inbox, "Billing: harbor-pine"), (unpaid.To, unpaid.Subject));
            Assert.Contains("given up collecting", unpaid.TextBody);

            var cancelling = await ChangeAsync(s => s with { Status = "active", CancelAtPeriodEnd = true });
            Assert.Contains("Its owner has cancelled", cancelling.TextBody);
            Assert.Contains("29 December 2026", cancelling.TextBody);

            var ended = await ChangeAsync(s => s with { Status = "canceled", CanceledAt = clock.Now });
            Assert.Contains("has ended", ended.TextBody);
            Assert.DoesNotContain("Its owner has cancelled", ended.TextBody);

            var disputed = await ChangeAsync(s => s, [Invoice("in_1", disputed: true)]);
            Assert.Contains("$420 was disputed", disputed.TextBody);

            // Told once: the same dispute seen again is not news
            mailer.Sent.Clear();
            (await RowAsync()).SyncRequestedAt = clock.Now;
            await platform.SaveChangesAsync();
            await RunJobAsync();
            Assert.Empty(mailer.Sent);
        }

        [Fact]
        public async Task When_Stripe_cannot_be_asked_the_record_stays_marked_the_others_are_still_done_and_the_job_fails_so_it_runs_again()
        {
            await SiteAsync("harbor-pine");
            await SiteAsync("second-site");
            gateway.FailFor = "sub_harbor-pine";

            await Assert.ThrowsAsync<InvalidOperationException>(() => RunJobAsync());

            Assert.NotNull((await RowAsync("harbor-pine")).SyncRequestedAt);
            Assert.Equal(SubscriptionStatuses.Unknown, (await RowAsync("harbor-pine")).Status);
            Assert.Equal((SubscriptionStatuses.Active, (DateTimeOffset?)null), ((await RowAsync("second-site")).Status, (await RowAsync("second-site")).SyncRequestedAt));

            gateway.FailFor = null;
            Assert.Equal(new SyncedSiteBilling(1, 0), await RunJobAsync());
        }

        [Fact]
        public async Task A_subscription_Stripe_no_longer_has_is_recorded_as_ended()
        {
            await SiteAsync();
            gateway.Subscriptions["sub_harbor-pine"] = null;

            await RunJobAsync();

            var row = await RowAsync();
            Assert.Equal((SubscriptionStatuses.Canceled, Start), (row.Status, row.CanceledAt));
        }

        [Fact]
        public async Task A_sandbox_record_is_never_asked_about_or_counted_once_the_key_is_live()
        {
            await SiteAsync(live: false);

            Assert.Equal(new SyncedSiteBilling(0, 0), await RunJobAsync());
            Assert.Equal(0, gateway.Reads);
            var overview = await OverviewAsync();
            Assert.Empty(overview.Subscriptions);
            Assert.Equal(0, overview.PayingSites);
            Assert.False(overview.TestMode);
        }

        [Fact]
        public async Task A_site_an_order_made_before_there_were_records_is_given_one()
        {
            platform.SiteOrders.Add(new SiteOrder
            {
                SiteOrderId = Guid.NewGuid(), PlanKey = "basic", Interval = "yearly", SiteName = "Old", Identifier = "old-site", TenantIdentifier = "old-site",
                OwnerName = "Sam", OwnerEmail = "sam@example.com", Status = SiteOrderStatuses.Provisioned, TokenHash = "A", InviteCodeHash = "B", IsLive = true,
                RecurringCents = 200_00, ProviderCustomerId = "cus_old", ProviderSubscriptionId = "sub_old", PaidAt = Start.AddDays(-3),
                CreatedByUserId = "seed", ModifiedByUserId = "seed",
            });
            await platform.SaveChangesAsync();
            gateway.Subscriptions["sub_old"] = new SubscriptionState("sub_old", "cus_old", "active", Start.AddYears(1), false, null, Start.AddDays(-3), 200_00, "yearly");

            Assert.Equal(new SyncedSiteBilling(1, 1), await RunJobAsync());

            var row = await RowAsync("old-site");
            Assert.Equal(("basic", "yearly", 200_00, SubscriptionStatuses.Active, "cus_old"), (row.PlanKey, row.Interval, row.AmountCents, row.Status, row.ProviderCustomerId));
            Assert.Equal(new SyncedSiteBilling(0, 0), await RunJobAsync());
        }

        [Fact]
        public async Task Only_the_site_that_sells_sites_runs_the_jobs()
        {
            tenant = "aspensmitha";
            await Assert.ThrowsAsync<NotFoundException>(() => RunJobAsync());
            await Assert.ThrowsAsync<NotFoundException>(() => new SendBillingSummaryCommandHandler(Billing(), platform, clock, mailer).Handle(new SendBillingSummaryCommand(), default));
        }

        // ---- Word from Stripe, and the daily look

        [Fact]
        public async Task An_event_marks_the_subscription_it_is_about_and_queues_the_job()
        {
            await SiteAsync(status: SubscriptionStatuses.Active);
            await SiteAsync("second-site", status: SubscriptionStatuses.Active);
            clock.Now = Start.AddHours(2);

            await EventAsync(new BillingEvent("evt_1", "invoice.payment_failed", true, true, "cus_harbor-pine", "sub_harbor-pine"));

            Assert.Equal(new TenantJobMessage(Seller, TenantJobCatalog.SiteBillingSync), Assert.Single(queue.Sent));
            var marked = await RowAsync();
            Assert.Equal((clock.Now, clock.Now), (marked.SyncRequestedAt, marked.LastEventAt));
            Assert.Null((await RowAsync("second-site")).SyncRequestedAt);

            // A refund names the customer and no subscription
            await EventAsync(new BillingEvent("evt_2", "charge.refunded", true, true, "cus_second-site"));
            Assert.NotNull((await RowAsync("second-site")).SyncRequestedAt);
            Assert.Equal(2, queue.Sent.Count);
        }

        [Fact]
        public async Task An_event_about_nobodys_subscription_here_queues_nothing()
        {
            await SiteAsync(status: SubscriptionStatuses.Active);

            foreach (var ignored in new[]
            {
                new BillingEvent("evt_1", "invoice.paid", true, true, "cus_someone_else", "sub_someone_else"),
                new BillingEvent("evt_2", "invoice.paid", true, true),
                new BillingEvent("evt_3", "invoice.paid", false, true, "cus_harbor-pine", "sub_harbor-pine"),
                new BillingEvent("evt_4", "invoice.paid", true, false, "cus_harbor-pine", "sub_harbor-pine"),
                new BillingEvent("evt_5", "invoice.created", true, true, "cus_harbor-pine", "sub_harbor-pine"),
            })
            {
                Assert.Equal(WebhookResult.Accepted, await EventAsync(ignored));
            }

            Assert.Empty(queue.Sent);
            Assert.Null((await RowAsync()).SyncRequestedAt);
        }

        [Fact]
        public async Task Once_a_day_every_subscription_that_could_still_change_is_marked()
        {
            Task<bool> ReconcileAsync() =>
                new EnqueueBillingReconcileCommandHandler(platform, queue, clock, Options.Create(settings), gateway).Handle(new EnqueueBillingReconcileCommand(), default);

            Assert.False(await ReconcileAsync());

            await SiteAsync("paying", status: SubscriptionStatuses.Active);
            var recent = await SiteAsync("ended-lately", status: SubscriptionStatuses.Canceled);
            recent.CanceledAt = Start.AddDays(-30);
            var old = await SiteAsync("ended-long-ago", status: SubscriptionStatuses.Canceled);
            old.CanceledAt = Start.AddDays(-200);
            await SiteAsync("sandbox", live: false, status: SubscriptionStatuses.Active);
            await platform.SaveChangesAsync();

            Assert.True(await ReconcileAsync());

            Assert.Equal(new TenantJobMessage(Seller, TenantJobCatalog.SiteBillingSync), Assert.Single(queue.Sent));
            Assert.NotNull((await RowAsync("paying")).SyncRequestedAt);
            // Its last payment can still be refunded or disputed
            Assert.NotNull((await RowAsync("ended-lately")).SyncRequestedAt);
            Assert.Null((await RowAsync("ended-long-ago")).SyncRequestedAt);
            Assert.Null((await RowAsync("sandbox")).SyncRequestedAt);
        }

        // ---- The back office

        [Fact]
        public async Task The_overview_counts_money_coming_in_and_money_paid()
        {
            await SiteAsync("monthly-site", "monthly", 20_00, status: SubscriptionStatuses.Active);
            await SiteAsync("yearly-site", "yearly", 240_00, status: SubscriptionStatuses.PastDue);
            var ended = await SiteAsync("ended-site", status: SubscriptionStatuses.Canceled);
            ended.CanceledAt = Start.AddDays(-2);
            ended.StartedAt = Start.AddDays(-90);
            (await platform.SiteSubscriptions.SingleAsync(s => s.TenantIdentifier == "monthly-site")).LastEventAt = Start.AddHours(-1);

            platform.SitePayments.AddRange(
                Payment("monthly-site", "in_1", 420_00, Start.AddDays(-1)),
                Payment("yearly-site", "in_2", 640_00, Start.AddDays(-10), refunded: 40_00),
                Payment("ended-site", "in_3", 420_00, Start.AddDays(-90)),
                Payment("yearly-site", "in_4", 240_00, null, status: "open"));
            await platform.SaveChangesAsync();

            var overview = await OverviewAsync();

            Assert.True(overview.ProviderAvailable);
            Assert.Equal(2, overview.PayingSites);
            // A year's price is spread over twelve months
            Assert.Equal(20_00 + 20_00, overview.MonthlyCents);
            // The last 30 days, less what was given back; an open bill is not money in
            Assert.Equal((420_00 + 600_00, 2), (overview.PaidCents, overview.Payments));
            Assert.Equal((2, 1), (overview.NewSites, overview.EndedSites));
            Assert.Equal(Start.AddHours(-1), overview.LastHeardAt);

            var yearly = overview.Subscriptions.Single(s => s.Site == "yearly-site");
            Assert.Equal(("yearly-site", TenantStatusNames.Active, "pro", "yearly", 240_00, SubscriptionStatuses.PastDue, 640_00),
                (yearly.SiteName, yearly.SiteStatus, yearly.PlanKey, yearly.Interval, yearly.AmountCents, yearly.Status, yearly.LastPaidCents));
            Assert.Equal(Start.AddDays(-10), yearly.LastPaidAt);
        }

        [Fact]
        public async Task What_needs_a_person_is_listed_with_why()
        {
            await SiteAsync("past-due", status: SubscriptionStatuses.PastDue);
            await SiteAsync("unpaid", status: SubscriptionStatuses.Unpaid);
            await SiteAsync("fine", status: SubscriptionStatuses.Active);
            await SiteAsync("left", status: SubscriptionStatuses.Canceled);
            platform.Tenants.Add(new ElysianTenantInfo { Id = "t-own", Identifier = "robsmitha", Name = "Rob", Status = TenantStatusNames.Active });
            platform.Tenants.Add(new ElysianTenantInfo { Id = "t-gone", Identifier = "going", Name = "Going", Status = TenantStatusNames.Deleting });
            platform.SitePayments.Add(Payment("fine", "in_1", 420_00, Start.AddDays(-1), disputed: true));
            var orderId = Guid.NewGuid();
            platform.SiteOrders.Add(new SiteOrder
            {
                SiteOrderId = orderId, PlanKey = "pro", Interval = "monthly", SiteName = "Stuck", Identifier = "stuck", OwnerName = "Sam Rivera",
                OwnerEmail = "sam@example.com", Status = SiteOrderStatuses.NeedsAttention, Problem = "This host has no template.", TokenHash = "A",
                InviteCodeHash = "B", IsLive = true, PaidAt = Start, CreatedByUserId = "seed", ModifiedByUserId = "seed",
            });
            await platform.SaveChangesAsync();

            var attention = (await OverviewAsync()).Attention;

            Assert.Equal(
                [("order", "stuck"), ("unpaid", "unpaid"), ("past_due", "past-due"), ("dispute", "fine"), ("unbilled", "left"), ("unbilled", "robsmitha")],
                attention.Select(a => (a.Kind, a.Site)));
            Assert.Equal(orderId, attention[0].OrderId);
            Assert.Contains("Sam Rivera", attention[0].Text);
            Assert.Contains("no template", attention[0].Text);
            Assert.Contains("$420", attention[3].Text);

            // Marked as free, a site is no longer unbilled
            var admin = new Mock<IClaimsPrincipalAccessor>();
            Task MarkAsync(string site, bool free) =>
                new SetSiteComplimentaryCommandHandler(platform, admin.Object, clock).Handle(new SetSiteComplimentaryCommand(site, free), default);
            await MarkAsync(" RobSmitha ", true);
            await MarkAsync("robsmitha", true);

            var after = await OverviewAsync();
            Assert.DoesNotContain(after.Attention, a => a.Site == "robsmitha");
            var free = after.Subscriptions.Single(s => s.Site == "robsmitha");
            Assert.Equal((SiteBillingKinds.Complimentary, SiteBillingKinds.Complimentary, 0), (free.Kind, free.Status, free.AmountCents));
            Assert.Equal(1, await platform.SiteSubscriptions.CountAsync(s => s.TenantIdentifier == "robsmitha"));

            await MarkAsync("robsmitha", false);
            Assert.Contains((await OverviewAsync()).Attention, a => a.Site == "robsmitha");
            await Assert.ThrowsAsync<NotFoundException>(() => MarkAsync("no-such-site", true));
        }

        [Fact]
        public async Task Sign_ups_show_how_far_each_new_site_has_got()
        {
            platform.Tenants.Add(new ElysianTenantInfo { Id = "t-claimed", Identifier = "claimed", Name = "Claimed", Status = TenantStatusNames.Active, ContentVersion = 3 });
            platform.Tenants.Add(new ElysianTenantInfo { Id = "t-waiting", Identifier = "waiting", Name = "Waiting", Status = TenantStatusNames.Active });
            platform.TenantMemberships.Add(PlatformContext.Stamp(new TenantMembership { TenantId = "t-claimed", Subject = "oid-1", Role = RoleNames.Owner }, "seed", Start));
            platform.TenantMemberships.Add(PlatformContext.Stamp(new TenantMembership { TenantId = "t-waiting", Email = "x@example.com", Role = RoleNames.Owner }, "seed", Start));
            SiteOrder Order(string identifier, string status, DateTimeOffset created, bool live = true) => new()
            {
                SiteOrderId = Guid.NewGuid(), PlanKey = "pro", Interval = "monthly", SiteName = identifier, Identifier = identifier,
                TenantIdentifier = status == SiteOrderStatuses.Provisioned ? identifier : null, OwnerName = "Sam", OwnerEmail = "sam@example.com", Status = status,
                TokenHash = identifier, InviteCodeHash = "B", IsLive = live, SetupCents = 400_00, RecurringCents = 20_00, DomainNote = "I own it.com",
                CreatedAt = created, CreatedByUserId = "seed", ModifiedByUserId = "seed",
            };
            platform.SiteOrders.AddRange(
                Order("claimed", SiteOrderStatuses.Provisioned, Start.AddDays(-3)),
                Order("waiting", SiteOrderStatuses.Provisioned, Start.AddDays(-2)),
                Order("abandoned", SiteOrderStatuses.Closed, Start.AddDays(-1)),
                Order("sandbox", SiteOrderStatuses.Provisioned, Start, live: false));
            await platform.SaveChangesAsync();

            var orders = (await OverviewAsync()).Orders;

            // Newest first, and only this mode's
            Assert.Equal(["abandoned", "waiting", "claimed"], orders.Select(o => o.Identifier));
            Assert.Equal((true, true), (orders[2].Claimed, orders[2].Published));
            Assert.Equal((false, false), (orders[1].Claimed, orders[1].Published));
            Assert.Equal((SiteOrderStatuses.Closed, false, "I own it.com", 400_00, 20_00), (orders[0].Status, orders[0].Claimed, orders[0].DomainNote, orders[0].SetupCents, orders[0].RecurringCents));
            Assert.DoesNotContain("sam@example.com", orders[0].ToString());
        }

        [Fact]
        public async Task A_sites_bills_are_listed_newest_first()
        {
            platform.SitePayments.AddRange(
                Payment("harbor-pine", "in_1", 420_00, Start.AddDays(-40)),
                Payment("harbor-pine", "in_2", 20_00, Start.AddDays(-10), refunded: 5_00),
                Payment("other", "in_3", 20_00, Start),
                Payment("harbor-pine", "in_4", 20_00, Start, live: false));
            await platform.SaveChangesAsync();

            var bills = await new GetSitePaymentsQueryHandler(platform, Billing()).Handle(new GetSitePaymentsQuery(" Harbor-Pine "), default);

            Assert.Equal(["INV-in_2", "INV-in_1"], bills.Select(b => b.Number));
            Assert.Equal((20_00, 5_00, "https://invoice.stripe.example/in_2"), (bills[0].AmountPaidCents, bills[0].RefundedCents, bills[0].InvoiceUrl));
        }

        [Fact]
        public async Task An_order_waiting_for_a_person_can_be_tried_again()
        {
            var order = new SiteOrder
            {
                SiteOrderId = Guid.NewGuid(), PlanKey = "pro", Interval = "monthly", SiteName = "Stuck", Identifier = "stuck", OwnerName = "Sam", OwnerEmail = "s@example.com",
                Status = SiteOrderStatuses.NeedsAttention, Attempts = 6, TokenHash = "A", InviteCodeHash = "B", IsLive = true, CreatedByUserId = "seed", ModifiedByUserId = "seed",
            };
            platform.SiteOrders.Add(order);
            await platform.SaveChangesAsync();
            var handler = new RetrySiteOrderCommandHandler(platform, queue, Options.Create(settings), clock);

            await handler.Handle(new RetrySiteOrderCommand(order.SiteOrderId), default);

            Assert.Equal(0, order.Attempts);
            Assert.Equal(new TenantJobMessage(Seller, TenantJobCatalog.SiteOrderSettle), Assert.Single(queue.Sent));

            order.Status = SiteOrderStatuses.Provisioned;
            await platform.SaveChangesAsync();
            await Assert.ThrowsAsync<ConflictException>(() => handler.Handle(new RetrySiteOrderCommand(order.SiteOrderId), default));
            await Assert.ThrowsAsync<NotFoundException>(() => handler.Handle(new RetrySiteOrderCommand(Guid.NewGuid()), default));
        }

        // ---- The weekly summary

        [Fact]
        public async Task The_weekly_summary_says_what_came_in_and_what_is_outstanding_and_stays_quiet_with_nothing_to_say()
        {
            Task<bool> SendAsync() => new SendBillingSummaryCommandHandler(Billing(), platform, clock, mailer,
                Mock.Of<ITenantSettings<ResendSettings>>(r => r.Value == new ResendSettings { ToEmailAddress = Inbox })).Handle(new SendBillingSummaryCommand(), default);

            Assert.False(await SendAsync());
            Assert.Empty(mailer.Sent);

            await SiteAsync("monthly-site", status: SubscriptionStatuses.Active);
            await SiteAsync("late-site", status: SubscriptionStatuses.PastDue);
            foreach (var mark in new[] { "monthly-site", "late-site" })
            {
                platform.SitePayments.Add(Payment(mark, $"in_{mark}", 420_00, mark == "monthly-site" ? Start.AddDays(-2) : Start.AddDays(-20)));
            }
            await platform.SaveChangesAsync();

            Assert.True(await SendAsync());

            var summary = Assert.Single(mailer.Sent);
            Assert.Equal((Inbox, "Billing this week: $420 in"), (summary.To, summary.Subject));
            Assert.Contains("Paid in: $420 across 1 payment.", summary.TextBody);
            Assert.Contains("Sites paying now: 2, bringing in $40 a month.", summary.TextBody);
            Assert.Contains("- late-site: A payment failed.", summary.TextBody);
            Assert.DoesNotContain("test mode", summary.TextBody);

            var enqueued = await new EnqueueBillingSummaryCommandHandler(queue, Options.Create(settings), gateway).Handle(new EnqueueBillingSummaryCommand(), default);
            Assert.True(enqueued);
            Assert.Equal(new TenantJobMessage(Seller, TenantJobCatalog.SiteBillingSummary), Assert.Single(queue.Sent));
        }

        // ---- Small things

        [Fact]
        public void The_back_office_is_for_platform_admins_only()
        {
            foreach (var request in new[] { typeof(GetBillingOverviewQuery), typeof(GetSitePaymentsQuery), typeof(SetSiteComplimentaryCommand), typeof(RetrySiteOrderCommand) })
            {
                Assert.NotEmpty(request.GetCustomAttributes(typeof(RequiresPlatformAdminAttribute), false));
            }
        }

        [Fact]
        public void The_jobs_are_only_ever_queued_on_request_and_need_no_module()
        {
            foreach (var (key, type) in new[] { (TenantJobCatalog.SiteBillingSync, typeof(SyncSiteBillingCommand)), (TenantJobCatalog.SiteBillingSummary, typeof(SendBillingSummaryCommand)) })
            {
                var job = TenantJobCatalog.Find(key)!;
                Assert.Null(job.Module);
                Assert.True(job.OnRequest);
                Assert.IsType(type, job.CreateRequest());
            }
        }

        [Theory]
        [InlineData("""{"data":{"object":{"object":"subscription","id":"sub_1","customer":"cus_1"}}}""", "cus_1", "sub_1")]
        [InlineData("""{"data":{"object":{"object":"invoice","id":"in_1","customer":"cus_1","subscription":"sub_1"}}}""", "cus_1", "sub_1")]
        [InlineData("""{"data":{"object":{"object":"invoice","id":"in_1","customer":"cus_1","parent":{"subscription_details":{"subscription":"sub_2"}}}}}""", "cus_1", "sub_2")]
        [InlineData("""{"data":{"object":{"object":"charge","id":"ch_1","customer":"cus_1"}}}""", "cus_1", null)]
        [InlineData("""{"data":{"object":{"object":"dispute","id":"dp_1","charge":"ch_1"}}}""", null, null)]
        [InlineData("""{"data":{"object":{"object":"invoice","customer":{"id":"cus_1"},"subscription":42}}}""", null, null)]
        [InlineData("""{"data":{}}""", null, null)]
        [InlineData("not json", null, null)]
        public void An_events_subject_is_read_from_its_body_whichever_version_wrote_it(string payload, string? customer, string? subscription) =>
            Assert.Equal((customer, subscription), StripeBillingGateway.Subject(payload));

        [Theory]
        [InlineData("month", "monthly")]
        [InlineData("year", "yearly")]
        [InlineData("week", null)]
        [InlineData(null, null)]
        public void Stripes_periods_are_said_in_this_librarys_words(string? stripe, string? expected) =>
            Assert.Equal(expected, StripeBillingGateway.IntervalOf(stripe));

        private SitePayment Payment(string site, string invoice, int cents, DateTimeOffset? paidAt, int refunded = 0, bool disputed = false, string status = "paid", bool live = true) =>
            PlatformContext.Stamp(new SitePayment
            {
                TenantIdentifier = site, ProviderSubscriptionId = $"sub_{site}", ProviderInvoiceId = invoice, Number = $"INV-{invoice}", Status = status,
                AmountDueCents = cents, AmountPaidCents = status == "paid" ? cents : 0, RefundedCents = refunded, IsDisputed = disputed,
                InvoicedAt = paidAt ?? Start, PaidAt = paidAt, InvoiceUrl = $"https://invoice.stripe.example/{invoice}", IsLive = live,
            }, "seed", Start);

        // ---- Stand-ins

        private sealed class Clock : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = Start;
            public override DateTimeOffset GetUtcNow() => Now;
        }

        private sealed class Gateway : StubBillingGateway
        {
            public string? FailFor { get; set; }
            public int Reads { get; set; }
            public DateTimeOffset? ChargesSince { get; private set; }
            public BillingEvent? Event { get; set; }
            public Dictionary<string, SubscriptionState?> Subscriptions { get; } = [];
            public Dictionary<string, List<InvoiceState>> Invoices { get; } = [];

            public override BillingEvent? ReadEvent(string payload, string? signature) => payload == "signed" ? Event : null;

            public override Task<SubscriptionState?> GetSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default)
            {
                if (subscriptionId == FailFor) throw new PaymentGatewayException("Stripe couldn't read a subscription.");
                Reads++;
                return Task.FromResult(Subscriptions.GetValueOrDefault(subscriptionId));
            }

            public override Task<IReadOnlyList<InvoiceState>> ListInvoicesAsync(string subscriptionId, DateTimeOffset chargesSince, CancellationToken cancellationToken = default)
            {
                ChargesSince = chargesSince;
                return Task.FromResult<IReadOnlyList<InvoiceState>>(Invoices.GetValueOrDefault(subscriptionId) ?? []);
            }
        }

        private sealed class Mailer : IEmailService
        {
            public List<OutgoingEmail> Sent { get; } = [];

            public Task SendAsync(OutgoingEmail email, CancellationToken cancellationToken = default)
            {
                Sent.Add(email);
                return Task.CompletedTask;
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
    }

    /// <summary>A billing gateway that does nothing, for a test to override the parts it is about</summary>
    public abstract class StubBillingGateway : IBillingGateway
    {
        public virtual bool IsConfigured => true;
        public bool IsLive { get; set; }
        public virtual Task<string> CreatePriceAsync(NewBillingPrice price, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public virtual Task SetPriceActiveAsync(string priceId, bool active, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public virtual Task<CheckoutPage> CreateSiteCheckoutAsync(NewSiteCheckout checkout, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public virtual Task<SiteCheckoutState> GetSiteCheckoutAsync(string checkoutId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public virtual Task<SiteCheckoutState> ExpireSiteCheckoutAsync(string checkoutId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public virtual BillingEvent? ReadEvent(string payload, string? signature) => null;
        public virtual Task<SubscriptionState?> GetSubscriptionAsync(string subscriptionId, CancellationToken cancellationToken = default) => Task.FromResult<SubscriptionState?>(null);
        public virtual Task<IReadOnlyList<InvoiceState>> ListInvoicesAsync(string subscriptionId, DateTimeOffset chargesSince, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<InvoiceState>>([]);
    }
}
