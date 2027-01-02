using Elysian.Domain.Data;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Finbuckle.MultiTenant.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.Extensions.DependencyInjection;

namespace Elysian.Infrastructure.Context
{
    public partial class ElysianContext : MultiTenantDbContext
    {
        public ElysianContext(IMultiTenantContextAccessor multiTenantContextAccessor) : base(multiTenantContextAccessor)
        {
        }

        public ElysianContext(IMultiTenantContextAccessor multiTenantContextAccessor, DbContextOptions<ElysianContext> options) 
            : base(multiTenantContextAccessor, options)
        {

        }

        public DbSet<AssistantUsage> AssistantUsages { get; set; }
        public DbSet<AssistantAction> AssistantActions { get; set; }
        public DbSet<BankTransaction> BankTransactions { get; set; }
        public DbSet<BillTracking> BillTrackings { get; set; }
        public DbSet<Budget> Budgets { get; set; }
        public DbSet<BudgetAccessItem> BudgetAccessItems { get; set; }
        public DbSet<BudgetCategory> BudgetCategories { get; set; }
        public DbSet<BudgetExcludedTransaction> BudgetExcludedTransactions { get; set; }
        public DbSet<BudgetMonth> BudgetMonths { get; set; }
        public DbSet<BudgetTarget> BudgetTargets { get; set; }
        public DbSet<CategoryRule> CategoryRules { get; set; }
        public DbSet<ClientGallery> ClientGalleries { get; set; }
        public DbSet<ClientGallerySet> ClientGallerySets { get; set; }
        public DbSet<ClientGalleryMedia> ClientGalleryMedia { get; set; }
        public DbSet<ClientGalleryContact> ClientGalleryContacts { get; set; }
        public DbSet<ClientGalleryVisitor> ClientGalleryVisitors { get; set; }
        public DbSet<ClientGalleryDownload> ClientGalleryDownloads { get; set; }
        public DbSet<ClientGalleryDownloadGrant> ClientGalleryDownloadGrants { get; set; }
        public DbSet<ClientGalleryArchive> ClientGalleryArchives { get; set; }
        public DbSet<ClientGalleryEmail> ClientGalleryEmails { get; set; }
        public DbSet<ClientGalleryEmailTemplate> ClientGalleryEmailTemplates { get; set; }
        public DbSet<ClientGalleryActivity> ClientGalleryActivities { get; set; }
        public DbSet<ClientGalleryDailyStat> ClientGalleryDailyStats { get; set; }
        public DbSet<ClientGalleryFavoriteList> ClientGalleryFavoriteLists { get; set; }
        public DbSet<ClientGalleryFavorite> ClientGalleryFavorites { get; set; }
        public DbSet<ClientGalleryComment> ClientGalleryComments { get; set; }
        public DbSet<ClientGalleryPreset> ClientGalleryPresets { get; set; }
        public DbSet<ClientGalleryFolder> ClientGalleryFolders { get; set; }
        public DbSet<ClientGalleryWatermark> ClientGalleryWatermarks { get; set; }
        public DbSet<FinancialAccount> FinancialAccounts { get; set; }
        public DbSet<FinancialCategory> FinancialCategories { get; set; }
        public DbSet<IncomeSource> IncomeSources { get; set; }
        public DbSet<IncomeStream> IncomeStreams { get; set; }
        public DbSet<NotificationSettings> NotificationSettings { get; set; }
        public DbSet<Debt> Debts { get; set; }
        public DbSet<EdgeClient> EdgeClients { get; set; }
        public DbSet<BillingPlan> BillingPlans { get; set; }
        public DbSet<BillingPrice> BillingPrices { get; set; }
        public DbSet<SiteOrder> SiteOrders { get; set; }
        public DbSet<SignupPreviewKey> SignupPreviewKeys { get; set; }
        public DbSet<SiteSubscription> SiteSubscriptions { get; set; }
        public DbSet<SitePayment> SitePayments { get; set; }
        public DbSet<BillingAction> BillingActions { get; set; }
        public DbSet<DebtPlan> DebtPlans { get; set; }
        public DbSet<DebtPlanPayment> DebtPlanPayments { get; set; }
        public DbSet<PaydaySettings> PaydaySettings { get; set; }
        public DbSet<PaydayStep> PaydaySteps { get; set; }
        public DbSet<AssistantDraft> AssistantDrafts { get; set; }
        public DbSet<AssistantUserSetting> AssistantUserSettings { get; set; }
        public DbSet<AssistantConversation> AssistantConversations { get; set; }
        public DbSet<AssistantMessage> AssistantMessages { get; set; }
        public DbSet<AssistantWatch> AssistantWatches { get; set; }
        public DbSet<SavedView> SavedViews { get; set; }
        public DbSet<SavingsGoal> SavingsGoals { get; set; }
        public DbSet<SessionBooking> SessionBookings { get; set; }
        public DbSet<GoalContribution> GoalContributions { get; set; }
        public DbSet<SyncLease> SyncLeases { get; set; }
        public DbSet<IncomePayment> IncomePayments { get; set; }
        public DbSet<InstagramPost> InstagramPosts { get; set; }
        public DbSet<InstitutionAccessItem> InstitutionAccessItems { get; set; }
        public DbSet<InstitutionAccessItemUser> InstitutionAccessItemUsers { get; set; }
        public DbSet<ManagedUser> ManagedUsers { get; set; }
        public DbSet<Merchant> Merchants { get; set; }
        public DbSet<MerchantType> MerchantTypes { get; set; }
        public DbSet<OAuthState> OAuthStates { get; set; }
        public DbSet<OAuthToken> OAuthTokens { get; set; }
        public DbSet<PaymentAccount> PaymentAccounts { get; set; }
        public DbSet<BookingPayment> BookingPayments { get; set; }
        public DbSet<Photo> Photos { get; set; }
        public DbSet<PlaidWebhookEvent> PlaidWebhookEvents { get; set; }
        public DbSet<Placement> Placements { get; set; }
        public DbSet<PriceType> PriceTypes { get; set; }
        public DbSet<Product> Products { get; set; }
        public DbSet<ProductImage> ProductImages { get; set; }
        public DbSet<ProductSession> ProductSessions { get; set; }
        public DbSet<ProductType> ProductTypes { get; set; }
        public DbSet<SiteContentDraft> SiteContentDrafts { get; set; }
        public DbSet<SiteContentVersion> SiteContentVersions { get; set; }
        public DbSet<SiteManifest> SiteManifests { get; set; }
        public DbSet<Story> Stories { get; set; }

        // Short-term stays (elysian-platform docs/plans/short-term-stays.md)
        public DbSet<StayProperty> StayProperties { get; set; }
        public DbSet<StayPropertyPhoto> StayPropertyPhotos { get; set; }
        public DbSet<StayRate> StayRates { get; set; }
        public DbSet<StayBooking> StayBookings { get; set; }
        public DbSet<StayBlock> StayBlocks { get; set; }
        public DbSet<StayNight> StayNights { get; set; }
        public DbSet<StayBookingLink> StayBookingLinks { get; set; }
        public DbSet<StayPayment> StayPayments { get; set; }
        public DbSet<StayRefund> StayRefunds { get; set; }
        public DbSet<StayFeed> StayFeeds { get; set; }
        public DbSet<StayNightPrice> StayNightPrices { get; set; }
        public DbSet<StayChange> StayChanges { get; set; }
        public DbSet<StayCharge> StayCharges { get; set; }
        public DbSet<StayMessage> StayMessages { get; set; }
        public DbSet<StayExtra> StayExtras { get; set; }
        public DbSet<StayCode> StayCodes { get; set; }
        public DbSet<StayReview> StayReviews { get; set; }
        public DbSet<StayCleaner> StayCleaners { get; set; }
        public DbSet<StayClean> StayCleans { get; set; }
        public DbSet<StayCleanPhoto> StayCleanPhotos { get; set; }

        // Local businesses (elysian-platform docs/plans/local-shops.md)
        public DbSet<BusinessLocation> BusinessLocations { get; set; }
        public DbSet<ShopCategory> ShopCategories { get; set; }
        public DbSet<ShopItem> ShopItems { get; set; }
        public DbSet<ShopVariant> ShopVariants { get; set; }
        public DbSet<ShopItemPhoto> ShopItemPhotos { get; set; }
        public DbSet<ShopSetting> ShopSettings { get; set; }
        public DbSet<ShopLocation> ShopLocations { get; set; }
        public DbSet<ShopDeliveryZone> ShopDeliveryZones { get; set; }
        public DbSet<ShopStock> ShopStock { get; set; }
        public DbSet<ShopStockMove> ShopStockMoves { get; set; }
        public DbSet<ShopImport> ShopImports { get; set; }
        public DbSet<ShopImportRow> ShopImportRows { get; set; }
        public DbSet<ShopImportPhoto> ShopImportPhotos { get; set; }
        public DbSet<ShopSupplier> ShopSuppliers { get; set; }
        public DbSet<ShopPurchase> ShopPurchases { get; set; }
        public DbSet<ShopPurchaseLine> ShopPurchaseLines { get; set; }
        public DbSet<ShopReceipt> ShopReceipts { get; set; }
        public DbSet<ShopReceiptLine> ShopReceiptLines { get; set; }
        public DbSet<ShopCount> ShopCounts { get; set; }
        public DbSet<ShopCountEntry> ShopCountEntries { get; set; }
        public DbSet<ShopStockWatch> ShopStockWatches { get; set; }
        public DbSet<ShopParcel> ShopParcels { get; set; }
        public DbSet<ShopParcelLine> ShopParcelLines { get; set; }
        public DbSet<ShopOrderChange> ShopOrderChanges { get; set; }
        public DbSet<ShopReturnCase> ShopReturnCases { get; set; }
        public DbSet<ShopReturnLine> ShopReturnLines { get; set; }
        public DbSet<ShopOfferUse> ShopOfferUses { get; set; }
        public DbSet<ShopSlot> ShopSlots { get; set; }
        public DbSet<ShopAppointmentSlot> ShopAppointmentSlots { get; set; }
        public DbSet<ShopDiscount> ShopDiscounts { get; set; }
        public DbSet<ShopSequence> ShopSequences { get; set; }
        public DbSet<ShopOrder> ShopOrders { get; set; }
        public DbSet<ShopOrderLine> ShopOrderLines { get; set; }
        public DbSet<ShopOrderEvent> ShopOrderEvents { get; set; }
        public DbSet<ShopOrderLink> ShopOrderLinks { get; set; }
        public DbSet<ShopPayment> ShopPayments { get; set; }
        public DbSet<ShopRefund> ShopRefunds { get; set; }
        public DbSet<ShopDispute> ShopDisputes { get; set; }
        public DbSet<StudioContact> StudioContacts { get; set; }
        public DbSet<SavedReply> SavedReplies { get; set; }
        public DbSet<StudioInquiry> StudioInquiries { get; set; }
        public DbSet<StudioInquiryMessage> StudioInquiryMessages { get; set; }
        public DbSet<Testimonial> Testimonials { get; set; }
        public DbSet<TestimonialRequest> TestimonialRequests { get; set; }
        public DbSet<MailingListSettings> MailingListSettings { get; set; }
        public DbSet<Subscriber> Subscribers { get; set; }
        public DbSet<Mailing> Mailings { get; set; }
        public DbSet<MailingRecipient> MailingRecipients { get; set; }
        public DbSet<Post> Posts { get; set; }
        public DbSet<EmailStep> EmailSteps { get; set; }
        public DbSet<EmailNote> EmailNotes { get; set; }
        public DbSet<StudioEmail> StudioEmails { get; set; }
        public DbSet<ContractTemplate> ContractTemplates { get; set; }
        public DbSet<Contract> Contracts { get; set; }
        public DbSet<ContractSignature> ContractSignatures { get; set; }
        public DbSet<ClientLink> ClientLinks { get; set; }
        public DbSet<Invoice> Invoices { get; set; }
        public DbSet<InvoicePayment> InvoicePayments { get; set; }
        public DbSet<InvoiceCheckout> InvoiceCheckouts { get; set; }
        public DbSet<SyncRun> SyncRuns { get; set; }
        public DbSet<InvestmentHolding> InvestmentHoldings { get; set; }
        public DbSet<WatchListItem> WatchListItems { get; set; }
        public DbSet<InvestmentSettings> InvestmentSettings { get; set; }

        // Market briefings: one person's, within a tenant (robsmitha.com docs/market-briefings-review.md)
        public DbSet<BriefingSettings> BriefingSettings { get; set; }
        public DbSet<Briefing> Briefings { get; set; }
        public DbSet<BriefingSent> BriefingSent { get; set; }
        public DbSet<BriefingCorrection> BriefingCorrections { get; set; }
        public DbSet<BriefingStopToken> BriefingStopTokens { get; set; }
        public DbSet<BriefingFeedback> BriefingFeedback { get; set; }
        public DbSet<BriefingMute> BriefingMutes { get; set; }
        public DbSet<StockNote> StockNotes { get; set; }
        public DbSet<StockNoteVersion> StockNoteVersions { get; set; }
        public DbSet<StockNoteReading> StockNoteReadings { get; set; }
        public DbSet<BriefingUsage> BriefingUsage { get; set; }
        public DbSet<BriefingTopic> BriefingTopics { get; set; }

        // Market scanners: one person's, within a tenant (robsmitha.com docs/market-scanners-plan.md)
        public DbSet<Scanner> Scanners { get; set; }
        public DbSet<ScannerVersion> ScannerVersions { get; set; }
        public DbSet<ScanRun> ScanRuns { get; set; }
        public DbSet<BacktestRun> BacktestRuns { get; set; }
        public DbSet<SignalMark> SignalMarks { get; set; }
        public DbSet<SignalContext> SignalContexts { get; set; }
        public DbSet<ScanSettings> ScanSettings { get; set; }
        public DbSet<ScanReading> ScanReadings { get; set; }
        public DbSet<ScanOverview> ScanOverviews { get; set; }
        public DbSet<ScanList> ScanLists { get; set; }
        public DbSet<ScanListSymbol> ScanListSymbols { get; set; }
        public DbSet<Signal> Signals { get; set; }
        public DbSet<SignalOutcome> SignalOutcomes { get; set; }

        // Congress trades: licensed to one person, so tenant rows (robsmitha.com docs/congress-trades-plan.md)
        public DbSet<CongressTrade> CongressTrades { get; set; }
        public DbSet<CongressTradeSync> CongressTradeSyncs { get; set; }
        public DbSet<CongressMemberMatch> CongressMemberMatches { get; set; }
        public DbSet<LobbyingClientMatch> LobbyingClientMatches { get; set; }
        public DbSet<CongressTradeLink> CongressTradeLinks { get; set; }

        // Shared market data, with no tenant: declared here so the migrations create the tables. Requests read and
        // write them through PlatformContext.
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

        // Shared public facts about Congress (members, votes, committees, lobbying), read and written through PlatformContext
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
        public DbSet<TenantContactEmail> TenantContactEmails { get; set; }
        public DbSet<SandboxCalendarEvent> SandboxCalendarEvents { get; set; }
        public DbSet<TenantDomain> TenantDomains { get; set; }
        public DbSet<TenantEmailCount> TenantEmailCounts { get; set; }
        public DbSet<TenantInvite> TenantInvites { get; set; }
        public DbSet<TenantMembership> TenantMemberships { get; set; }
        public DbSet<TenantModule> TenantModules { get; set; }
        public DbSet<TenantSetting> TenantSettings { get; set; }
        public DbSet<TransactionCategory> TransactionCategories { get; set; }
        public DbSet<TransactionSplit> TransactionSplits { get; set; }
        public DbSet<UnitType> UnitTypes { get; set; }
        public DbSet<User> Users { get; set; }
        public DbSet<UserAuditLog> UserAuditLogs { get; set; }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            base.OnConfiguring(optionsBuilder);
        }

        /// <summary>
        /// The width of every tenant table's TenantId column. Finbuckle set it until version 10; it is kept here
        /// because the row-level-security predicates are bound to those columns, and widening them would mean
        /// dropping and recreating the policy on every tenant table.
        /// </summary>
        public const int TenantIdMaxLength = 64;

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyGlobalIsDeletedFilter();
            modelBuilder.ApplyConfigurationsFromAssembly(typeof(ElysianContext).Assembly);

            base.OnModelCreating(modelBuilder);

            // After the base call, which is where Finbuckle adds TenantId to each tenant table
            foreach (var tenantTable in modelBuilder.Model.GetEntityTypes().Where(e => e.IsMultiTenant()).ToList())
            {
                tenantTable.FindProperty("TenantId")?.SetMaxLength(TenantIdMaxLength);
            }
        }
    }
    public class ElysianContextFactory : IDesignTimeDbContextFactory<ElysianContext>
    {
        public ElysianContext CreateDbContext(string[] args)
        {
            var services = new ServiceCollection();
            services.AddMultiTenant<ElysianTenantInfo>().WithInMemoryStore();
            var serviceProvider = services.BuildServiceProvider();

            var multiTenantContextSetter = serviceProvider.GetRequiredService<IMultiTenantContextSetter>();
            multiTenantContextSetter.MultiTenantContext = new MultiTenantContext<ElysianTenantInfo>(new ElysianTenantInfo());

            var builder = new DbContextOptionsBuilder<ElysianContext>()
                .UseSqlServer("Server=(localdb)\\mssqllocaldb;Database=Elysian;Trusted_Connection=True;MultipleActiveResultSets=true")
                // Migrations are platform work: they must be able to touch every tenant's rows once tables are strict
                .AddInterceptors(new TenantSessionContextInterceptor(bypass: true));
            return new (
                multiTenantContextAccessor: serviceProvider.GetRequiredService<IMultiTenantContextAccessor>(),
                options: builder.Options);
        }
    }
}
