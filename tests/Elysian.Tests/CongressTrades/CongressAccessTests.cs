using System.Reflection;
using System.Security.Claims;
using Elysian.Application.Behaviors;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.CongressTrades.Commands;
using Elysian.Application.Features.CongressTrades.Models;
using Elysian.Application.Features.CongressTrades.Queries;
using Elysian.Application.Features.Platform;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Identity;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using MediatR;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.CongressTrades
{
    /// <summary>
    /// Who may see the trades (docs/congress-trades-plan.md, "Access"): the data is one person's licence, so every
    /// request that returns trades, or anything worked out from them, needs budget.read and the investments module.
    /// Being signed in isn't enough.
    /// </summary>
    public sealed class CongressAccessTests : IDisposable
    {
        private readonly TestHost host = new();
        private readonly AuthSettings settings = new() { RoleSource = RoleSource.Membership };

        public CongressAccessTests()
        {
            host.Context.Merchants.Add(new Merchant { MerchantIdentifier = TestHost.Tenant.Identifier!, Name = "Test", Description = "Test", WebsiteUrl = "https://example.com" });
            host.Context.SaveChanges();
        }

        public void Dispose() => host.Dispose();

        /// <summary>The jobs run on the host's timer with no person: they carry no [Authorize] and no page can reach them</summary>
        private static readonly Type[] Jobs =
        [
            typeof(SaveCongressTradesCommand), typeof(SaveCongressRecordCommand), typeof(SaveCongressMembersCommand),
            typeof(SaveCongressVotesCommand), typeof(SaveCongressCommitteesCommand), typeof(SaveLobbyingCommand), typeof(SaveTradeLinksCommand),
        ];

        private static readonly Type[] Requests = typeof(GetCongressTradesPageQuery).Assembly.GetTypes()
            .Where(t => t.Namespace?.StartsWith("Elysian.Application.Features.CongressTrades", StringComparison.Ordinal) == true
                && t is { IsAbstract: false, IsInterface: false } && t.GetInterfaces().Contains(typeof(IBaseRequest)))
            .ToArray();

        [Fact]
        public void Every_request_a_page_can_send_needs_budget_read_or_write()
        {
            var pageRequests = Requests.Except(Jobs).ToList();
            Assert.Equal(6, pageRequests.Count);
            foreach (var request in pageRequests)
            {
                var policies = request.GetCustomAttributes<AuthorizeAttribute>().Select(a => a.Policy).ToList();
                Assert.True(policies.Contains(PolicyNames.BudgetRead) || policies.Contains(PolicyNames.BudgetWrite), $"{request.Name} needs budget.read or budget.write");
                if (request.Name.StartsWith("Save", StringComparison.Ordinal)) Assert.Contains(PolicyNames.BudgetWrite, policies);
            }
        }

        [Fact]
        public void The_jobs_are_only_queued_by_the_catalog_for_sites_with_investments()
        {
            foreach (var job in Jobs.Where(j => j != typeof(SaveCongressTradesCommand) && j != typeof(SaveCongressRecordCommand)))
            {
                Assert.DoesNotContain(TenantJobCatalog.All, d => d.CreateRequest().GetType() == job);
            }
            var record = TenantJobCatalog.Find(TenantJobCatalog.CongressRecord)!;
            Assert.Equal(ModuleNames.Investments, record.Module);
            Assert.IsType<SaveCongressRecordCommand>(record.CreateRequest());
        }

        [Fact]
        public void Every_request_in_the_folder_is_in_the_investments_module()
        {
            foreach (var request in Requests)
            {
                Assert.Equal(ModuleNames.Investments, RequestModules.For(request));
            }
        }

        [Fact]
        public void Nothing_outside_the_folder_and_the_data_layer_touches_trades()
        {
            var tradeTypes = new[] { typeof(CongressTrade), typeof(CongressTradeLink), typeof(CongressMemberMatch), typeof(LobbyingClientMatch) };
            var outside = typeof(CongressTrade).Assembly.GetTypes()
                .Where(t => t.Namespace != null
                    && !t.Namespace.StartsWith("Elysian.Application.Features.CongressTrades", StringComparison.Ordinal)
                    && !t.Namespace.StartsWith("Elysian.Domain.Data", StringComparison.Ordinal)
                    && !t.Namespace.StartsWith("Elysian.Infrastructure.Context", StringComparison.Ordinal)
                    && !t.Namespace.StartsWith("Elysian.Migrations", StringComparison.Ordinal))
                .Where(t => t.GetFields(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Any(f => Mentions(f.FieldType, tradeTypes))
                    || t.GetProperties(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).Any(p => Mentions(p.PropertyType, tradeTypes))
                    || t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
                        .Any(m => Mentions(m.ReturnType, tradeTypes) || m.GetParameters().Any(p => Mentions(p.ParameterType, tradeTypes))))
                .Select(t => t.FullName)
                .ToList();
            Assert.Empty(outside);
        }

        private static bool Mentions(Type type, Type[] targets) =>
            targets.Contains(type) || type.IsGenericType && type.GetGenericArguments().Any(a => Mentions(a, targets)) || type.IsArray && Mentions(type.GetElementType()!, targets);

        [Fact]
        public async Task Signed_out_is_refused()
        {
            var (handled, error) = await SendAsync(new ClaimsPrincipal());
            Assert.IsType<UnauthorizedAccessException>(error);
            Assert.False(handled);
        }

        [Fact]
        public async Task Signed_in_with_no_membership_is_refused()
        {
            var (handled, error) = await SendAsync(Person("stranger-1"));
            Assert.IsType<ForbiddenAccessException>(error);
            Assert.False(handled);
        }

        [Fact]
        public async Task An_editor_is_refused()
        {
            await AddMembershipAsync("editor-1", RoleNames.Editor);
            var (handled, error) = await SendAsync(Person("editor-1"));
            Assert.IsType<ForbiddenAccessException>(error);
            Assert.False(handled);
        }

        [Fact]
        public async Task An_owner_gets_through()
        {
            await AddMembershipAsync("owner-1", RoleNames.Owner);
            var (handled, error) = await SendAsync(Person("owner-1"));
            Assert.Null(error);
            Assert.True(handled);
        }

        [Fact]
        public async Task A_site_without_the_investments_module_is_refused_before_anything_runs()
        {
            var modules = new TenantModuleService(host.Context, host.TenantAccessor, new MemoryCache(new MemoryCacheOptions()),
                Options.Create(new ModuleSettings { Enforce = true }));
            host.Context.TenantModules.Add(new TenantModule { ModuleKey = ModuleNames.Finance, Status = TenantModuleStatus.Active });
            await host.Context.SaveChangesAsync();
            var handled = false;

            var error = await Assert.ThrowsAsync<ModuleNotEnabledException>(() =>
                new ModuleBehavior<GetCongressTradesPageQuery, CongressTradesPageModel>(modules)
                    .Handle(new GetCongressTradesPageQuery(), _ => { handled = true; return Task.FromResult(new CongressTradesPageModel()); }, CancellationToken.None));
            Assert.Equal(ModuleNames.Investments, error.Module);
            Assert.False(handled);
        }

        private async Task<(bool Handled, Exception? Error)> SendAsync(ClaimsPrincipal person)
        {
            var accessor = new ClaimsPrincipalAccessor { Principal = person };
            var identity = new IdentityService(host.Context, host.TenantAccessor, new Clock(DateTimeOffset.UtcNow), NullLogger<IdentityService>.Instance, Options.Create(settings));
            var handled = false;
            try
            {
                await new AuthorizationBehavior<GetCongressTradesPageQuery, CongressTradesPageModel>(accessor, identity)
                    .Handle(new GetCongressTradesPageQuery(), _ => { handled = true; return Task.FromResult(new CongressTradesPageModel()); }, CancellationToken.None);
                return (handled, null);
            }
            catch (Exception ex)
            {
                return (handled, ex);
            }
        }

        private async Task AddMembershipAsync(string subject, string role)
        {
            host.Context.TenantMemberships.Add(new TenantMembership { Subject = subject, Email = $"{subject}@example.com", Role = role });
            await host.Context.SaveChangesAsync();
        }

        private static ClaimsPrincipal Person(string subject)
        {
            var identity = new ClaimsIdentity(SignInClaims.ExternalIdProvider);
            identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, subject));
            identity.AddClaim(new Claim(ClaimTypes.Name, $"{subject}@example.com"));
            identity.AddClaim(new Claim(ClaimTypes.Email, $"{subject}@example.com"));
            identity.AddClaim(new Claim(SignInClaims.IdentityProvider, SignInClaims.ExternalIdProvider));
            return new ClaimsPrincipal(identity);
        }
    }
}
