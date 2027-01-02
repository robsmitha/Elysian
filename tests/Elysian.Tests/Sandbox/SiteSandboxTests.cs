using System.Reflection;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Platform.Commands;
using Elysian.Application.Features.Sandbox;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Payments;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Sandbox
{
    /// <summary>A site's sandbox: what it can never reach, and what follows the real site</summary>
    public sealed class SiteSandboxTests : IDisposable
    {
        private static readonly ElysianTenantInfo Site = new()
        {
            Id = "site-1", Identifier = "jane", Name = "Jane", Platform = PlatformNames.Shop, Runtime = RuntimeNames.Cloud, Status = TenantStatusNames.Active,
            PaymentsMode = PaymentsModes.Live, TemplateKey = "market", TemplateVersion = 1,
        };
        private static readonly ElysianTenantInfo Sandbox = Site with { Id = "sandbox-1", Identifier = "jane-sandbox", SandboxOf = Site.Id, SandboxState = SandboxStates.Ready, PaymentsMode = null };

        private readonly TestHost host = new();
        private readonly PlatformContext platform = new(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        private readonly List<TenantJobMessage> queued = [];

        public void Dispose()
        {
            platform.Dispose();
            host.Dispose();
        }

        private IMultiTenantContextAccessor<ElysianTenantInfo> In(ElysianTenantInfo tenant) => host.AsTenant(tenant).TenantAccessor;

        private async Task AddAsync(params ElysianTenantInfo[] tenants)
        {
            platform.Tenants.AddRange(tenants.Select(t => t with { }));
            await platform.SaveChangesAsync();
        }

        private async Task MemberAsync(string email, string role, string? tenant = null)
        {
            platform.TenantMemberships.Add(PlatformContext.Stamp(new TenantMembership { TenantId = tenant ?? Site.Id!, Subject = Guid.NewGuid().ToString(), Email = email, Role = role },
                "seed", DateTimeOffset.UtcNow));
            await platform.SaveChangesAsync();
        }

        // ---- Payments

        private static FakePaymentGateway LiveDoor() => new() { IsLive = true, Prefix = "cs_live_" };

        [Fact]
        public void A_sandbox_is_never_given_the_live_key()
        {
            var (live, sandbox) = (LiveDoor(), FakePaymentGateway.Sandbox());

            Assert.True(new TenantPaymentGateway(new FakePaymentGateways(live, sandbox), In(Site)).IsLive);
            Assert.False(new TenantPaymentGateway(new FakePaymentGateways(live, sandbox), In(Sandbox)).IsLive);
            Assert.True(new TenantPaymentGateway(new FakePaymentGateways(live, sandbox), In(Sandbox)).IsConfigured);
            // None set up, or a live key put where the sandbox's goes: nothing, and never the live one
            Assert.False(new TenantPaymentGateway(new FakePaymentGateways(live, null), In(Sandbox)).IsConfigured);
            Assert.False(new TenantPaymentGateway(new FakePaymentGateways(live, LiveDoor()), In(Sandbox)).IsConfigured);
        }

        [Fact]
        public async Task Nothing_a_sandbox_asks_of_Stripe_reaches_the_live_key()
        {
            var live = new Mock<IPaymentGateway>(MockBehavior.Strict);
            var sandbox = new Mock<IPaymentGateway>();
            sandbox.SetupGet(g => g.IsConfigured).Returns(true);
            var gateway = new TenantPaymentGateway(new FakePaymentGateways(live.Object, sandbox.Object), In(Sandbox));

            // Every method there is, by reflection: one added later is covered without anyone thinking of it
            var methods = typeof(IPaymentGateway).GetMethods();
            foreach (var method in methods)
            {
                var result = method.Invoke(gateway, [.. method.GetParameters().Select(p => p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)]);
                if (result is Task task) await task;
            }
            live.VerifyNoOtherCalls();
        }

        private PaymentConnections Connections(ElysianTenantInfo tenant, IPaymentGateway own, IPaymentGateway? sandbox, string practice = FakePaymentGateway.PracticeAccount)
        {
            var (context, accessor) = host.AsTenant(tenant);
            var gateways = new FakePaymentGateways(own, sandbox);
            return new PaymentConnections(context, new TenantPaymentGateway(gateways, accessor),
                Options.Create(new StripeSettings { SecretKey = "sk_test_placeholder", Tenants = "*", SandboxAccountId = practice }), accessor, TimeProvider.System, gateways);
        }

        [Fact]
        public async Task A_sandbox_takes_test_payments_from_the_start_into_the_practice_account()
        {
            var connections = Connections(Sandbox, LiveDoor(), FakePaymentGateway.Sandbox());

            Assert.True(connections.Live);
            Assert.False(connections.CanTest);
            var account = await connections.FindAccountAsync(default);
            Assert.Equal(FakePaymentGateway.PracticeAccount, account!.StripeAccountId);
            Assert.True(account.CanTakePayments);
            Assert.Null(await connections.FindOwnAccountAsync(default));
        }

        [Fact]
        public async Task A_sandbox_uses_its_owners_own_Stripe_sandbox_account_once_it_works_and_not_before()
        {
            var connections = Connections(Sandbox, LiveDoor(), FakePaymentGateway.Sandbox());
            var (context, _) = host.AsTenant(Sandbox);
            var own = new PaymentAccount { StripeAccountId = "acct_own", IsLive = false, CanTakePayments = false };
            context.PaymentAccounts.Add(own);
            await context.SaveChangesAsync();
            Assert.Equal(FakePaymentGateway.PracticeAccount, (await connections.FindAccountAsync(default))!.StripeAccountId);

            own.CanTakePayments = true;
            await context.SaveChangesAsync();
            Assert.Equal("acct_own", (await Connections(Sandbox, LiveDoor(), FakePaymentGateway.Sandbox()).FindAccountAsync(default))!.StripeAccountId);

            own.DisconnectedAt = DateTimeOffset.UtcNow;
            await context.SaveChangesAsync();
            Assert.Equal(FakePaymentGateway.PracticeAccount, (await Connections(Sandbox, LiveDoor(), FakePaymentGateway.Sandbox()).FindAccountAsync(default))!.StripeAccountId);
        }

        [Fact]
        public void A_sandbox_with_no_Stripe_sandbox_on_the_platform_takes_no_payments_at_all()
        {
            var connections = Connections(Sandbox, LiveDoor(), null);

            Assert.False(connections.Available);
            Assert.False(connections.Live);
            Assert.False(connections.Gateway(false).IsConfigured);
        }

        // ---- Emails

        private sealed class Mailer : IEmailService
        {
            public List<OutgoingEmail> Sent { get; } = [];
            public Task<string?> SendAsync(OutgoingEmail email, CancellationToken cancellationToken = default)
            {
                Sent.Add(email);
                return Task.FromResult<string?>($"id-{Sent.Count}");
            }
        }

        private static readonly OutgoingEmail Receipt = new("customer@example.com", "Your order", "<p>Thanks</p>", "Thanks")
        {
            ReplyTo = "shop@example.com", IdempotencyKey = "order-1",
        };

        [Fact]
        public async Task A_sandbox_emails_the_sites_own_people_and_nobody_else()
        {
            await MemberAsync("editor@example.com", RoleNames.Editor);
            await MemberAsync("owner@example.com", RoleNames.Owner);
            await MemberAsync("staff@example.com", RoleNames.Staff);
            await MemberAsync("someone-else@example.com", RoleNames.Owner, "another-site");
            var mailer = new Mailer();

            await new SandboxEmailService(mailer, platform, NullLogger<SandboxEmailService>.Instance, In(Sandbox)).SendAsync(Receipt);

            Assert.Equal(["owner@example.com", "editor@example.com"], mailer.Sent.Select(e => e.To));
            Assert.All(mailer.Sent, e =>
            {
                Assert.StartsWith("[Sandbox] ", e.Subject);
                Assert.Contains("customer@example.com", e.TextBody);
                Assert.Null(e.ReplyTo);
                Assert.Null(e.Headers);
            });
            Assert.Equal(2, mailer.Sent.Select(e => e.IdempotencyKey).Distinct().Count());
        }

        [Fact]
        public async Task A_sandbox_with_nobody_to_email_sends_nothing_and_a_real_site_is_left_alone()
        {
            var mailer = new Mailer();
            Assert.Null(await new SandboxEmailService(mailer, platform, NullLogger<SandboxEmailService>.Instance, In(Sandbox)).SendAsync(Receipt));
            Assert.Empty(mailer.Sent);

            await new SandboxEmailService(mailer, platform, NullLogger<SandboxEmailService>.Instance, In(Site)).SendAsync(Receipt);
            Assert.Same(Receipt, Assert.Single(mailer.Sent));
        }

        // ---- What is refused

        /// <summary>
        /// Every command in these areas is either refused in a sandbox or listed here on purpose, so a new way to
        /// connect something, invite somebody or change a bill can't be open in a sandbox unnoticed
        /// </summary>
        [Fact]
        public void Every_way_to_reach_something_real_is_refused_or_allowed_on_purpose()
        {
            string[] areas = ["Instagram", "GoogleCalendar", "Members", "Square"];
            string[] allowed =
            [
                // Reading what is connected, which in a sandbox is nothing
                "GetInstagramConnectionQuery", "GetGoogleCalendarConnectionQuery", "GetSquareConnectionQuery", "GetInstagramPostsQuery",
                // Lists the sites someone works on; it leaves sandboxes out
                "GetMyTenantsQuery",
                // Nothing to act on: a sandbox never has a connection
                "DisconnectInstagramCommand", "DisconnectGoogleCalendarCommand", "DisconnectSquareCommand", "SyncInstagramPostsCommand", "RefreshInstagramTokenCommand",
                // A job that isn't run for a sandbox
                "CheckGoogleCalendarHealthCommand",
                // Joins the site the invite was made for, whatever site is open
                "RedeemInviteCommand",
            ];
            var requests = typeof(SandboxBehavior<,>).Assembly.GetTypes()
                .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IBaseRequest).IsAssignableFrom(t)
                    && areas.Any(a => t.Namespace!.Contains($".Features.{a}") || t.Namespace.Contains($".Features.Shop.{a}")));

            var open = requests.Where(t => t.GetCustomAttribute<NotInSandboxAttribute>() == null).Select(t => t.Name).Except(allowed).Order().ToList();
            Assert.True(open.Count == 0, $"Mark [NotInSandbox], or allow here on purpose: {string.Join(", ", open)}");
        }

        [NotInSandbox("Square can't be connected")]
        private sealed record Refused : IRequest<string>;

        [Fact]
        public async Task A_refused_request_never_gets_to_its_handler_in_a_sandbox()
        {
            Task<string> Run(ElysianTenantInfo tenant) =>
                new SandboxBehavior<Refused, string>(In(tenant)).Handle(new Refused(), _ => Task.FromResult("ran"), default);

            Assert.Equal("Square can't be connected in your sandbox. Switch to Live to do this.", (await Assert.ThrowsAsync<ConflictException>(() => Run(Sandbox))).Message);
            Assert.Equal("ran", await Run(Site));
        }

        // ---- Following the site

        [Fact]
        public async Task A_sandbox_gets_its_sites_status_and_add_ons_in_the_same_save()
        {
            await AddAsync(Site, Sandbox, Site with { Id = "other", Identifier = "other" });
            var site = await platform.Tenants.SingleAsync(t => t.Id == Site.Id);
            var module = PlatformContext.Stamp(new TenantModule { TenantId = Site.Id!, ModuleKey = ModuleNames.Shop, Status = TenantModuleStatus.Active }, "admin", DateTimeOffset.UtcNow);
            platform.TenantModules.Add(module);
            (site.Status, site.DeleteAfter) = (TenantStatusNames.Suspended, DateTimeOffset.Parse("2027-02-01T00:00:00Z"));
            await platform.SaveChangesAsync();

            var sandbox = await platform.Tenants.AsNoTracking().SingleAsync(t => t.Id == Sandbox.Id);
            Assert.Equal((TenantStatusNames.Suspended, site.DeleteAfter), (sandbox.Status, sandbox.DeleteAfter));
            Assert.Equal(TenantModuleStatus.Active, (await platform.TenantModules.AsNoTracking().SingleAsync(m => m.TenantId == Sandbox.Id)).Status);
            Assert.Equal(TenantStatusNames.Active, (await platform.Tenants.AsNoTracking().SingleAsync(t => t.Id == "other")).Status);

            module.Status = TenantModuleStatus.Suspended;
            await platform.SaveChangesAsync();
            Assert.Equal(TenantModuleStatus.Suspended, (await platform.TenantModules.AsNoTracking().SingleAsync(m => m.TenantId == Sandbox.Id)).Status);

            platform.TenantModules.Remove(module);
            await platform.SaveChangesAsync();
            Assert.Empty(await platform.TenantModules.AsNoTracking().ToListAsync());
        }

        [Fact]
        public async Task A_sandbox_is_deleted_with_its_site_and_never_by_itself()
        {
            await AddAsync(Site with { Status = TenantStatusNames.Suspended }, Sandbox with { Status = TenantStatusNames.Suspended });
            DeleteTenantCommandHandler Handler() => new(platform, Queue(), null, null, Options.Create(new PlatformDeletionSettings { GraceDays = 14 }), TimeProvider.System);

            await Assert.ThrowsAsync<ConflictException>(() => Handler().Handle(new DeleteTenantCommand("jane-sandbox", "jane-sandbox", true), default));
            Assert.Empty(queued);

            await Handler().Handle(new DeleteTenantCommand("jane", "jane", true), default);
            Assert.Equal(["jane", "jane-sandbox"], queued.Where(m => m.Job == TenantJobCatalog.DeleteSite).Select(m => m.Tenant).Order());
        }

        [Fact]
        public async Task The_back_office_cant_treat_a_sandbox_as_a_site_of_its_own()
        {
            await AddAsync(Site, Sandbox);
            var (name, people) = (Sandbox.Identifier!, host.ClaimsPrincipalAccessor);

            await Assert.ThrowsAsync<NotFoundException>(() => new SetTenantStatusCommandHandler(platform).Handle(new SetTenantStatusCommand(name, TenantStatusNames.Suspended), default));
            await Assert.ThrowsAsync<NotFoundException>(() => new SetTenantModuleCommandHandler(platform, people, TimeProvider.System).Handle(new SetTenantModuleCommand(name, ModuleNames.Shop, true), default));
            await Assert.ThrowsAsync<NotFoundException>(() => new SetTenantPaymentsModeCommandHandler(platform, Mock.Of<IPaymentGateway>(), people, TimeProvider.System)
                .Handle(new SetTenantPaymentsModeCommand(name, PaymentsModes.Live), default));
            await Assert.ThrowsAsync<NotFoundException>(() => new Elysian.Application.Features.Billing.SetSiteComplimentaryCommandHandler(platform, people, TimeProvider.System)
                .Handle(new Elysian.Application.Features.Billing.SetSiteComplimentaryCommand(name, true), default));

            Assert.Equal(TenantStatusNames.Active, (await platform.Tenants.AsNoTracking().SingleAsync(t => t.Id == Sandbox.Id)).Status);
        }

        private ITenantJobQueue Queue()
        {
            var queue = new Mock<ITenantJobQueue>();
            queue.Setup(q => q.EnqueueAsync(It.IsAny<TenantJobMessage>(), It.IsAny<CancellationToken>()))
                .Returns((TenantJobMessage m, CancellationToken _) => { queued.Add(m); return Task.CompletedTask; });
            return queue.Object;
        }

        // ---- Making one

        private SiteSandboxReader Reader(ElysianTenantInfo tenant, string offered = "jane") =>
            new(platform, In(tenant), Options.Create(new SandboxSettings { Tenants = offered }), TimeProvider.System);

        private Task<SiteSandboxModel> PrepareAsync(string offered = "jane") =>
            new PrepareSandboxCommandHandler(platform, Reader(Site, offered), Queue(), TimeProvider.System, host.ClaimsPrincipalAccessor,
                Options.Create(new PlatformDomainSettings { Domains = new() { [PlatformNames.Shop] = "shop.example" } }), NullLogger<PrepareSandboxCommandHandler>.Instance)
                .Handle(new PrepareSandboxCommand(), default);

        private async Task SeedSiteAsync()
        {
            await AddAsync(Site);
            platform.Merchants.Add(PlatformContext.Stamp(new Merchant { MerchantIdentifier = "jane", Name = "Jane", Description = "Jane", WebsiteUrl = "", MerchantTypeId = 1 }, "seed", DateTimeOffset.UtcNow));
            platform.TenantModules.Add(PlatformContext.Stamp(new TenantModule { TenantId = Site.Id!, ModuleKey = ModuleNames.Shop, Status = TenantModuleStatus.Active }, "seed", DateTimeOffset.UtcNow));
            await platform.SaveChangesAsync();
        }

        [Fact]
        public async Task The_first_switch_makes_a_sandbox_and_the_next_finds_it()
        {
            await SeedSiteAsync();

            var made = await PrepareAsync();
            await PrepareAsync();

            Assert.Equal((true, "jane-sandbox", SandboxStates.Copying, "https://jane-sandbox.shop.example"), (made.Offered, made.Sandbox, made.State, made.Address));
            Assert.Equal(new TenantJobMessage("jane-sandbox", TenantJobCatalog.SandboxCopy), Assert.Single(queued));
            var sandbox = await platform.Tenants.AsNoTracking().SingleAsync(t => t.SandboxOf != null);
            Assert.Equal(Site.Id, sandbox.SandboxOf);
            // Whether the real site takes payments is the real site's
            Assert.Null(sandbox.PaymentsMode);
            Assert.Equal(ModuleNames.Shop, (await platform.TenantModules.AsNoTracking().SingleAsync(m => m.TenantId == sandbox.Id)).ModuleKey);

            (await platform.Tenants.SingleAsync(t => t.SandboxOf != null)).SandboxState = SandboxStates.Failed;
            await platform.SaveChangesAsync();
            Assert.Equal(SandboxStates.Copying, (await PrepareAsync()).State);
            Assert.Equal(2, queued.Count);
        }

        [Fact]
        public async Task A_site_that_is_not_offered_one_gets_none()
        {
            await SeedSiteAsync();

            await Assert.ThrowsAsync<ConflictException>(() => PrepareAsync(offered: ""));
            Assert.False((await Reader(Site, "").ModelAsync(default)).Offered);
            Assert.False(SiteSandboxes.CanHaveOne(Site with { Runtime = RuntimeNames.Custom }));
            Assert.False(SiteSandboxes.CanHaveOne(Sandbox));
        }

        [Fact]
        public async Task Only_a_sandbox_can_be_started_over()
        {
            await AddAsync(Site, Sandbox);
            Task<SiteSandboxModel> Over(ElysianTenantInfo tenant) =>
                new StartSandboxOverCommandHandler(platform, Reader(tenant), Queue(), TimeProvider.System).Handle(new StartSandboxOverCommand(), default);

            await Assert.ThrowsAsync<ConflictException>(() => Over(Site));
            Assert.Empty(queued);
            Assert.Equal(SandboxStates.Copying, (await Over(Sandbox)).State);
            Assert.Equal("jane-sandbox", Assert.Single(queued).Tenant);
        }

        [Fact]
        public void No_site_can_be_given_a_sandboxs_name()
        {
            Assert.True(TenantIdentifiers.IsReserved("jane-sandbox"));
            Assert.Equal(63, SiteSandboxes.IdentifierFor(new string('a', 63)).Length);
        }

        // ---- The tables

        [Fact]
        public void Every_tenant_table_has_been_thought_about()
        {
            var copied = SandboxTables.Copied.Select(t => host.Context.Model.FindEntityType(t)!.GetTableName()!).ToList();
            var all = copied.Concat(SandboxTables.StartsEmpty).Concat(SandboxTables.Never).Concat(SandboxTables.Kept).Concat(SandboxTables.NotForSites).ToList();

            Assert.Empty(all.GroupBy(t => t).Where(g => g.Count() > 1).Select(g => g.Key));
            var missing = RowLevelSecurity.ProtectedTables.Except(all).ToList();
            Assert.True(missing.Count == 0, $"Say in SandboxTables what a sandbox does with: {string.Join(", ", missing)}");
            Assert.Empty(all.Except(RowLevelSecurity.ProtectedTables));
        }

        // ---- The stand-in calendar

        [Fact]
        public async Task A_sandbox_keeps_its_own_calendar_and_never_asks_Google()
        {
            var (context, accessor) = host.AsTenant(Sandbox);
            var calendar = new TenantCalendarService(accessor, () => throw new InvalidOperationException("Google was asked"), new SandboxCalendarService(context));
            var start = DateTimeOffset.Parse("2027-03-01T15:00:00Z");
            var booking = new NewCalendarEvent("abc", "Portrait", "Jo", start, start.AddHours(1), "UTC", false, new Dictionary<string, string> { ["k"] = "v" });

            Assert.True(await calendar.CreateEventAsync(booking));
            Assert.False(await calendar.CreateEventAsync(booking));
            Assert.Single(await calendar.GetEventsAsync(start.AddHours(-1), start.AddHours(2)));
            Assert.Single(await calendar.GetTaggedEventsAsync(start.AddHours(-1), start.AddHours(2), "k", "v"));
            Assert.Empty(await calendar.GetEventsAsync(start.AddHours(1), start.AddHours(2)));
            Assert.True(await calendar.DeleteEventAsync("abc"));
            Assert.Empty(await calendar.GetEventsAsync(start.AddHours(-1), start.AddHours(2)));
            // As at Google: an id that was used stays used
            Assert.False(await calendar.CreateEventAsync(booking));
        }
    }
}
