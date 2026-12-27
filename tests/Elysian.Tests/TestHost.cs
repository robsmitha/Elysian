using System.Security.Claims;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Elysian.Tests
{
    /// <summary>
    /// An in-memory ElysianContext for one tenant, with the auditing interceptor and a signed in principal
    /// </summary>
    public sealed class TestHost : IDisposable
    {
        /// <summary>The site most tests run in. Its payments are live, so its visitors are asked for them; nothing in it is ever changed.</summary>
        public static readonly ElysianTenantInfo Tenant = new() { Id = "tenant-1", Identifier = "test", Name = "Test App", PaymentsMode = Elysian.Domain.Platforms.PaymentsModes.Live };

        /// <summary>The same site as a new one starts: its payments in sandbox. For a test that asks what its visitors, or its owner's test link, get.</summary>
        public static IMultiTenantContextAccessor<ElysianTenantInfo> InSandbox(string? platform = null) =>
            new FixedTenantAccessor(new ElysianTenantInfo { Id = Tenant.Id, Identifier = Tenant.Identifier, Name = Tenant.Name, Platform = platform });

        private readonly ServiceProvider serviceProvider;
        private readonly List<ElysianContext> otherTenants = [];
        private readonly TimeProvider clock;

        /// <param name="interceptor">An extra interceptor, e.g. to make a save fail the way the database would</param>
        /// <param name="clock">What rows are stamped by, when a test needs "created at" to follow its own clock; the system's otherwise</param>
        public TestHost(ClaimsPrincipal? principal = null, Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor? interceptor = null, TimeProvider? clock = null)
        {
            this.clock = clock ?? TimeProvider.System;
            var services = new ServiceCollection();
            services.AddMultiTenant<ElysianTenantInfo>().WithInMemoryStore();
            serviceProvider = services.BuildServiceProvider();

            serviceProvider.GetRequiredService<IMultiTenantContextSetter>().MultiTenantContext =
                new MultiTenantContext<ElysianTenantInfo>(Tenant);

            ClaimsPrincipalAccessor = new ClaimsPrincipalAccessor { Principal = principal ?? Principal("actor-swa-id", "admin@example.com") };
            TenantAccessor = serviceProvider.GetRequiredService<IMultiTenantContextAccessor<ElysianTenantInfo>>();

            var builder = new DbContextOptionsBuilder<ElysianContext>()
                .UseInMemoryDatabase(DatabaseName)
                .AddInterceptors(new AuditableEntityInterceptor(ClaimsPrincipalAccessor, this.clock));
            if (interceptor != null)
            {
                builder.AddInterceptors(interceptor);
            }
            var options = builder.Options;

            Context = new ElysianContext(serviceProvider.GetRequiredService<IMultiTenantContextAccessor>(), options);
        }

        public ElysianContext Context { get; }

        /// <summary>
        /// The in-memory database behind <see cref="Context"/>
        /// </summary>
        public string DatabaseName { get; } = Guid.NewGuid().ToString();

        /// <summary>
        /// Another connection to the same database, as a second request would have
        /// </summary>
        /// <param name="audited">True when the second request adds rows that are stamped with who made them</param>
        public ElysianContext OtherContext(bool audited = false)
        {
            var builder = new DbContextOptionsBuilder<ElysianContext>().UseInMemoryDatabase(DatabaseName);
            if (audited)
            {
                builder.AddInterceptors(new AuditableEntityInterceptor(ClaimsPrincipalAccessor, clock));
            }
            return new(serviceProvider.GetRequiredService<IMultiTenantContextAccessor>(), builder.Options);
        }

        /// <summary>
        /// The same database as another tenant sees it: a context and tenant accessor fixed to
        /// <paramref name="tenant"/>, for proving one tenant can't reach another's rows
        /// </summary>
        public (ElysianContext Context, IMultiTenantContextAccessor<ElysianTenantInfo> TenantAccessor) AsTenant(ElysianTenantInfo tenant)
        {
            // Not Finbuckle's own accessor: that one keeps the tenant in an AsyncLocal shared by every
            // provider, so setting a second tenant there would quietly change the first one's too
            var accessor = new FixedTenantAccessor(tenant);

            var options = new DbContextOptionsBuilder<ElysianContext>()
                .UseInMemoryDatabase(DatabaseName)
                .AddInterceptors(new AuditableEntityInterceptor(ClaimsPrincipalAccessor, clock))
                .Options;
            var context = new ElysianContext(accessor, options);
            otherTenants.Add(context);
            return (context, accessor);
        }

        private sealed class FixedTenantAccessor(ElysianTenantInfo tenant) : IMultiTenantContextAccessor<ElysianTenantInfo>, IMultiTenantContextAccessor
        {
            public IMultiTenantContext<ElysianTenantInfo> MultiTenantContext { get; } = new MultiTenantContext<ElysianTenantInfo>(tenant);

            IMultiTenantContext IMultiTenantContextAccessor.MultiTenantContext => (IMultiTenantContext)MultiTenantContext;
        }

        public ClaimsPrincipalAccessor ClaimsPrincipalAccessor { get; }
        public IMultiTenantContextAccessor<ElysianTenantInfo> TenantAccessor { get; }

        public static ClaimsPrincipal Principal(string userId, string userName, string identityProvider = "aad", params string[] roles)
        {
            var identity = new ClaimsIdentity(identityProvider);
            identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, userId));
            identity.AddClaim(new Claim(ClaimTypes.Name, userName));
            identity.AddClaim(new Claim("idp", identityProvider));
            identity.AddClaims((roles.Length == 0 ? ["authenticated"] : roles).Select(r => new Claim(ClaimTypes.Role, r)));
            return new ClaimsPrincipal(identity);
        }

        public static User User(int userId, string externalUserId, string userName, string identityProvider = "aad", params string[] policies) => new()
        {
            UserId = userId,
            ExternalUserId = externalUserId,
            UserName = userName,
            IdentityProvider = identityProvider,
            AccessControl = new AccessControl { Roles = [], Policies = [.. policies] }
        };

        public void Dispose()
        {
            Context.Dispose();
            serviceProvider.Dispose();
            otherTenants.ForEach(context => context.Dispose());
        }
    }
}
