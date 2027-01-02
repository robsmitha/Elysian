using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Context
{
    /// <summary>
    /// Reads data that belongs to the platform, not to a tenant. <see cref="ElysianContext"/> fixes its tenant
    /// when it's created, so it can't be touched before the request's tenant is known; this context has no
    /// tenant and is safe to use while working out who the caller is, and for the few jobs that span tenants.
    /// The tables are created by
    /// ElysianContext's migrations. Nothing here is audited automatically, so code that writes sets the audit columns.
    /// </summary>
    public class PlatformContext(DbContextOptions<PlatformContext> options) : DbContext(options)
    {
        public DbSet<EdgeClient> EdgeClients { get; set; }

        // What a site costs: platform-wide, with no tenant
        public DbSet<BillingPlan> BillingPlans { get; set; }
        public DbSet<BillingPrice> BillingPrices { get; set; }

        // Someone buying a site, which has no tenant until it is paid
        public DbSet<SiteOrder> SiteOrders { get; set; }
        public DbSet<SignupPreviewKey> SignupPreviewKeys { get; set; }

        // How each site is paid for, and each bill
        public DbSet<SiteSubscription> SiteSubscriptions { get; set; }
        public DbSet<SitePayment> SitePayments { get; set; }
        public DbSet<BillingAction> BillingActions { get; set; }
        public DbSet<Merchant> Merchants { get; set; }
        public DbSet<MerchantType> MerchantTypes { get; set; }
        public DbSet<ElysianTenantInfo> Tenants { get; set; }
        public DbSet<TenantDomain> TenantDomains { get; set; }
        public DbSet<TenantInvite> TenantInvites { get; set; }
        public DbSet<TenantMembership> TenantMemberships { get; set; }
        public DbSet<TenantModule> TenantModules { get; set; }

        // Payments, read across tenants: an event from Stripe names an account and nothing else, and the
        // sweep looks for whichever tenants have a payment or a calendar event waiting
        public DbSet<PaymentAccount> PaymentAccounts { get; set; }
        public DbSet<SessionBooking> SessionBookings { get; set; }

        /// <summary>Stays, read across tenants only to find the sites with a guest's hold that has run out</summary>
        public DbSet<StayBooking> StayBookings { get; set; }

        /// <summary>A shop's orders, read across tenants only to find the sites with one whose time to pay has run out, or that nobody has accepted</summary>
        public DbSet<ShopOrder> ShopOrders { get; set; }
        public DbSet<ShopOrderChange> ShopOrderChanges { get; set; }

        /// <summary>Emails to a site's mailing list, read across tenants to find the sites with one still going out</summary>
        public DbSet<Mailing> Mailings { get; set; }

        // Market data: public facts about symbols, shared by every tenant and holding nothing about a person
        // (see Domain/Data/MarketData.cs)
        public DbSet<MarketDataEntry> MarketData { get; set; }
        public DbSet<MarketClose> MarketCloses { get; set; }
        public DbSet<MarketBar> MarketBars { get; set; }
        public DbSet<MarketBreadthDay> MarketBreadthDays { get; set; }
        public DbSet<MarketSplit> MarketSplits { get; set; }
        public DbSet<MarketDividend> MarketDividends { get; set; }
        public DbSet<MarketHistorySymbol> MarketHistorySymbols { get; set; }
        public DbSet<MarketHistoryDay> MarketHistoryDays { get; set; }
        public DbSet<MarketApiCall> MarketApiCalls { get; set; }
        public DbSet<MarketEarningsEstimate> MarketEarningsEstimates { get; set; }
        public DbSet<MarketEarningsResult> MarketEarningsResults { get; set; }
        public DbSet<MarketShortInterest> MarketShortInterests { get; set; }

        // Public facts about Congress, shared by every tenant and holding nothing about a person or a trade
        // (robsmitha.com docs/congress-trades-plan.md)
        public DbSet<CongressMember> CongressMembers { get; set; }
        public DbSet<CongressMemberTerm> CongressMemberTerms { get; set; }
        public DbSet<CongressSourceRun> CongressSourceRuns { get; set; }
        public DbSet<CongressBill> CongressBills { get; set; }
        public DbSet<CongressVote> CongressVotes { get; set; }
        public DbSet<CongressVoteCast> CongressVoteCasts { get; set; }
        public DbSet<CongressCommittee> CongressCommittees { get; set; }
        public DbSet<CongressCommitteeSeat> CongressCommitteeSeats { get; set; }
        public DbSet<LobbyingReport> LobbyingReports { get; set; }
        public DbSet<LobbyingReportBill> LobbyingReportBills { get; set; }
        public DbSet<LobbyingFetch> LobbyingFetches { get; set; }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyConfiguration(new MarketDataEntry.Configuration());
            modelBuilder.ApplyConfiguration(new MarketClose.Configuration());
            modelBuilder.ApplyConfiguration(new MarketBar.Configuration());
            modelBuilder.ApplyConfiguration(new MarketBreadthDay.Configuration());
            modelBuilder.ApplyConfiguration(new MarketSplit.Configuration());
            modelBuilder.ApplyConfiguration(new MarketDividend.Configuration());
            modelBuilder.ApplyConfiguration(new MarketHistorySymbol.Configuration());
            modelBuilder.ApplyConfiguration(new MarketHistoryDay.Configuration());
            modelBuilder.ApplyConfiguration(new MarketApiCall.Configuration());
            modelBuilder.ApplyConfiguration(new MarketEarningsEstimate.Configuration());
            modelBuilder.ApplyConfiguration(new MarketEarningsResult.Configuration());
            modelBuilder.ApplyConfiguration(new MarketShortInterest.Configuration());
            modelBuilder.ApplyConfiguration(new CongressMember.Configuration());
            modelBuilder.ApplyConfiguration(new CongressMemberTerm.Configuration());
            modelBuilder.ApplyConfiguration(new CongressSourceRun.Configuration());
            modelBuilder.ApplyConfiguration(new CongressBill.Configuration());
            modelBuilder.ApplyConfiguration(new CongressVote.Configuration());
            modelBuilder.ApplyConfiguration(new CongressVoteCast.Configuration());
            modelBuilder.ApplyConfiguration(new CongressCommittee.Configuration());
            modelBuilder.ApplyConfiguration(new CongressCommitteeSeat.Configuration());
            modelBuilder.ApplyConfiguration(new LobbyingReport.Configuration());
            modelBuilder.ApplyConfiguration(new LobbyingReportBill.Configuration());
            modelBuilder.ApplyConfiguration(new LobbyingFetch.Configuration());

            modelBuilder.ApplyConfiguration(new EdgeClient.Configuration());
            modelBuilder.Entity<EdgeClient>().HasQueryFilter(e => !e.IsDeleted);

            modelBuilder.ApplyConfiguration(new BillingPlan.Configuration());
            modelBuilder.Entity<BillingPlan>().HasQueryFilter(e => !e.IsDeleted);
            modelBuilder.ApplyConfiguration(new BillingPrice.Configuration());
            modelBuilder.Entity<BillingPrice>().HasQueryFilter(e => !e.IsDeleted);
            modelBuilder.ApplyConfiguration(new SiteOrder.Configuration());
            modelBuilder.Entity<SiteOrder>().HasQueryFilter(e => !e.IsDeleted);
            modelBuilder.ApplyConfiguration(new SignupPreviewKey.Configuration());
            modelBuilder.Entity<SignupPreviewKey>().HasQueryFilter(e => !e.IsDeleted);
            modelBuilder.ApplyConfiguration(new SiteSubscription.Configuration());
            modelBuilder.Entity<SiteSubscription>().HasQueryFilter(e => !e.IsDeleted);
            modelBuilder.ApplyConfiguration(new SitePayment.Configuration());
            modelBuilder.Entity<SitePayment>().HasQueryFilter(e => !e.IsDeleted);
            modelBuilder.ApplyConfiguration(new BillingAction.Configuration());
            modelBuilder.Entity<BillingAction>().HasQueryFilter(e => !e.IsDeleted);

            // The tenant store's table, so a new tenant and everything it needs are saved in one transaction
            modelBuilder.Entity<ElysianTenantInfo>(builder =>
            {
                builder.HasKey(t => t.Id);
                builder.Property(t => t.Id).HasMaxLength(64);
                builder.Property(t => t.Identifier).HasMaxLength(450);
                builder.Property(t => t.Platform).HasMaxLength(64);
                builder.Property(t => t.Runtime).HasMaxLength(64);
                builder.Property(t => t.Status).HasMaxLength(64);
                builder.Property(t => t.TemplateKey).HasMaxLength(64);
                builder.Property(t => t.PaymentsMode).HasMaxLength(16);
                builder.Property(t => t.PaymentsModeChangedBy).HasMaxLength(256);
                builder.Property(t => t.SandboxOf).HasMaxLength(64);
                builder.Property(t => t.SandboxState).HasMaxLength(16);
                builder.ToTable("TenantInfo");
            });

            modelBuilder.ApplyConfiguration(new MerchantType.Configuration());
            modelBuilder.Entity<MerchantType>().HasQueryFilter(e => !e.IsDeleted);
            modelBuilder.ApplyConfiguration(new Merchant.Configuration());
            modelBuilder.Entity<Merchant>().HasQueryFilter(e => !e.IsDeleted);

            // Tenant-owned tables read across tenants on purpose: finding a person's sites, redeeming an invite
            modelBuilder.Entity<TenantMembership>(builder =>
            {
                TenantMembership.Configuration.ConfigureColumns(builder);
                builder.HasQueryFilter(e => !e.IsDeleted);
            });
            modelBuilder.Entity<TenantModule>(builder =>
            {
                TenantModule.Configuration.ConfigureColumns(builder);
                builder.HasQueryFilter(e => !e.IsDeleted);
            });
            modelBuilder.Entity<TenantInvite>(builder =>
            {
                TenantInvite.Configuration.ConfigureColumns(builder);
                builder.HasQueryFilter(e => !e.IsDeleted);
            });
            // A host is looked up before its tenant is known, and must be unique across all of them
            modelBuilder.Entity<TenantDomain>(builder =>
            {
                TenantDomain.Configuration.ConfigureColumns(builder);
                builder.HasQueryFilter(e => !e.IsDeleted);
            });

            modelBuilder.Entity<PaymentAccount>(builder =>
            {
                PaymentAccount.Configuration.ConfigureColumns(builder);
                builder.HasQueryFilter(e => !e.IsDeleted);
            });
            modelBuilder.Entity<Mailing>(builder =>
            {
                Mailing.Configuration.ConfigureColumns(builder);
                builder.HasQueryFilter(e => !e.IsDeleted);
            });
            modelBuilder.Entity<SessionBooking>(builder =>
            {
                SessionBooking.Configuration.ConfigureColumns(builder);
                builder.HasQueryFilter(e => !e.IsDeleted);
            });
            modelBuilder.Entity<StayBooking>(builder =>
            {
                StayBooking.Configuration.ConfigureColumns(builder);
                builder.HasQueryFilter(e => !e.IsDeleted);
            });
            modelBuilder.Entity<ShopOrder>(builder =>
            {
                ShopOrder.Configuration.ConfigureColumns(builder);
                // Its lines are the tenant's own: this context reads the order's row and nothing under it
                builder.Ignore(e => e.Lines);
                builder.HasQueryFilter(e => !e.IsDeleted);
            });
            modelBuilder.Entity<ShopOrderChange>(ShopOrderChange.Configuration.ConfigureColumns);

            base.OnModelCreating(modelBuilder);
        }

        public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            await FollowInSandboxesAsync(cancellationToken);
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }

        /// <summary>
        /// A site's sandbox has the site's own status and add-ons. Whatever changes them on the site changes them
        /// on its sandbox in the same save, here, so no command that suspends a site or sells it something has to
        /// remember that there are two, and the two can't differ.
        /// </summary>
        private async Task FollowInSandboxesAsync(CancellationToken cancellationToken)
        {
            var sites = ChangeTracker.Entries<ElysianTenantInfo>()
                .Where(e => e.State == EntityState.Modified && e.Entity.SandboxOf == null
                    && (e.Property(t => t.Status).IsModified || e.Property(t => t.DeleteAfter).IsModified))
                .Select(e => e.Entity).ToList();
            var modules = ChangeTracker.Entries<TenantModule>()
                .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                .Select(e => (e.Entity, Gone: e.State == EntityState.Deleted)).ToList();
            if (sites.Count == 0 && modules.Count == 0)
            {
                return;
            }

            var ids = sites.Select(s => s.Id).Concat(modules.Select(m => m.Entity.TenantId)).Distinct().ToList();
            var sandboxes = await Tenants.Where(t => t.SandboxOf != null && ids.Contains(t.SandboxOf)).ToListAsync(cancellationToken);
            foreach (var sandbox in sandboxes)
            {
                if (sites.FirstOrDefault(s => s.Id == sandbox.SandboxOf) is { } site)
                {
                    (sandbox.Status, sandbox.DeleteAfter) = (site.Status, site.DeleteAfter);
                }

                var changed = modules.Where(m => m.Entity.TenantId == sandbox.SandboxOf).ToList();
                if (changed.Count == 0)
                {
                    continue;
                }
                var own = await TenantModules.Where(m => m.TenantId == sandbox.Id).ToListAsync(cancellationToken);
                foreach (var (module, gone) in changed)
                {
                    var row = own.FirstOrDefault(m => string.Equals(m.ModuleKey, module.ModuleKey, StringComparison.OrdinalIgnoreCase));
                    if (gone || module.IsDeleted)
                    {
                        if (row != null)
                        {
                            TenantModules.Remove(row);
                        }
                        continue;
                    }
                    if (row == null)
                    {
                        row = Stamp(new TenantModule { TenantId = sandbox.Id!, ModuleKey = module.ModuleKey }, module.ModifiedByUserId ?? "system", module.ModifiedAt);
                        TenantModules.Add(row);
                    }
                    row.Status = module.Status;
                }
            }
        }

        /// <summary>
        /// Fills the audit columns ElysianContext would fill by itself
        /// </summary>
        public static T Stamp<T>(T entity, string actor, DateTimeOffset now) where T : Elysian.Domain.Seedwork.AuditableEntity
        {
            entity.CreatedByUserId = actor;
            entity.CreatedAt = now;
            entity.ModifiedByUserId = actor;
            entity.ModifiedAt = now;
            return entity;
        }
    }
}
