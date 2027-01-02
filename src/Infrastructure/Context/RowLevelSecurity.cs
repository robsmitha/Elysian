using Microsoft.EntityFrameworkCore.Migrations;
using System.Text;

namespace Elysian.Infrastructure.Context
{
    /// <summary>
    /// The database's own tenant check, behind the query filters the application adds. Every tenant table has a
    /// filter predicate (which rows a connection can see) and a block predicate (which rows it can write),
    /// both comparing the row's TenantId with the tenant the connection declared in SESSION_CONTEXT.
    ///
    /// A table is either lenient or strict. Lenient lets a connection that hasn't declared a tenant see and
    /// write everything, so hosts on an Elysian from before this existed keep working. Strict gives such a
    /// connection nothing. A connection that has declared a tenant is held to it in both modes.
    ///
    /// Adding a tenant table: add it to <see cref="ProtectedTables"/> (a test fails until you do) and call
    /// <see cref="RowLevelSecurityMigrations.AddTenantRowLevelSecurity"/> in its migration. Dropping one, or
    /// altering its TenantId column: call <see cref="RowLevelSecurityMigrations.DropTenantRowLevelSecurity"/> first.
    /// </summary>
    public static class RowLevelSecurity
    {
        public const string Schema = "rls";
        public const string Policy = "TenantPolicy";
        public const string LenientFunction = "fn_TenantLenient";
        public const string StrictFunction = "fn_TenantStrict";

        /// <summary>
        /// SESSION_CONTEXT key holding the tenant a connection acts for
        /// </summary>
        public const string TenantIdKey = "TenantId";

        /// <summary>
        /// SESSION_CONTEXT key set by platform work that spans tenants on purpose: migrations, finding a
        /// person's sites, redeeming an invite, queuing a job per tenant
        /// </summary>
        public const string BypassKey = "TenantBypass";

        /// <summary>
        /// Every table with a TenantId column
        /// </summary>
        public static readonly IReadOnlyList<string> ProtectedTables =
        [
            "AssistantAction", "AssistantConversation", "AssistantDraft", "AssistantMessage", "AssistantUsage", "AssistantUserSetting", "AssistantWatch", "BacktestRun", "BankTransaction", "BillTracking", "BookingPayment", "BusinessLocation", "Briefing", "BriefingCorrection", "BriefingFeedback", "BriefingMute", "BriefingSent", "BriefingSettings", "BriefingStopToken", "BriefingTopic", "BriefingUsage", "Budget", "BudgetAccessItem",
            "BudgetCategory", "BudgetExcludedTransaction", "BudgetMonth", "BudgetTarget", "CategoryRule",
            "ClientGallery", "ClientGalleryActivity", "ClientGalleryArchive", "ClientGalleryComment", "ClientGalleryContact", "ClientGalleryDailyStat", "ClientGalleryDownload",
            "ClientGalleryDownloadGrant", "ClientGalleryEmail", "ClientGalleryEmailTemplate", "ClientGalleryFavorite", "ClientGalleryFavoriteList", "ClientGalleryFolder", "ClientGalleryMedia", "ClientGalleryPreset", "ClientGallerySet", "ClientGalleryVisitor", "ClientGalleryWatermark", "ClientLink", "CongressMemberMatch", "CongressTrade", "CongressTradeLink", "CongressTradeSync", "LobbyingClientMatch", "Contract", "ContractSignature", "ContractTemplate", "Debt",
            "DebtPlan", "DebtPlanPayment", "EmailNote", "EmailStep", "FinancialAccount", "FinancialCategory", "GoalContribution", "IncomePayment", "IncomeSource",
            "IncomeStream", "InstagramPost", "InstitutionAccessItem", "InstitutionAccessItemUser", "InvestmentHolding", "InvestmentSettings", "Invoice", "InvoiceCheckout", "InvoicePayment", "Mailing", "MailingListSettings", "MailingRecipient", "ManagedUser",
            "NotificationSettings", "OAuthState", "OAuthToken", "PaydaySettings", "PaydayStep", "PaymentAccount", "Photo", "Placement", "PlaidWebhookEvent", "Post", "Product",
            "ProductImage", "ProductSession", "SandboxCalendarEvent", "SavedReply", "SavedView", "SavingsGoal", "ScanList", "ScanListSymbol", "ScanOverview", "ScanReading", "ScanRun", "ScanSettings", "Scanner", "ScannerVersion", "SessionBooking", "ShopAppointmentSlot", "ShopCategory", "ShopCount", "ShopCountEntry", "ShopDeliveryZone", "ShopDiscount", "ShopDispute", "ShopImport", "ShopImportPhoto", "ShopImportRow", "ShopItem", "ShopItemPhoto", "ShopLocation", "ShopOfferUse", "ShopOrder", "ShopOrderChange", "ShopOrderEvent", "ShopOrderLine", "ShopOrderLink", "ShopParcel", "ShopParcelLine", "ShopPayment", "ShopPurchase", "ShopPurchaseLine", "ShopReceipt", "ShopReceiptLine", "ShopRefund", "ShopReturnCase", "ShopReturnLine", "ShopSequence", "ShopSetting", "ShopSlot", "ShopStock", "ShopStockMove", "ShopStockWatch", "ShopSupplier", "ShopVariant", "Signal", "SignalContext", "SignalMark", "SignalOutcome", "SiteContentDraft", "SiteContentVersion", "SiteManifest", "StayBlock", "StayBooking", "StayBookingLink", "StayChange", "StayCharge", "StayClean", "StayCleanPhoto", "StayCleaner", "StayCode", "StayExtra", "StayFeed", "StayMessage", "StayNight", "StayNightPrice", "StayPayment", "StayProperty", "StayPropertyPhoto", "StayRate", "StayRefund", "StayReview", "StockNote", "StockNoteReading", "StockNoteVersion", "Story", "StudioContact", "StudioEmail", "StudioInquiry", "StudioInquiryMessage", "SyncLease", "SyncRun", "TenantContactEmail",
            "Subscriber", "TenantDomain", "TenantEmailCount", "TenantInvite", "TenantMembership", "TenantModule", "TenantSetting", "Testimonial", "TestimonialRequest", "TransactionCategory", "TransactionSplit", "User",
            "UserAuditLog", "WatchListItem",
        ];

        /// <summary>
        /// Tables that belong to the platform or are shared reference data, so have no tenant to check
        /// </summary>
        public static readonly IReadOnlyList<string> UnprotectedTables =
        [
            "BillingAction", "BillingPlan", "BillingPrice", "EdgeClient", "Merchant", "MerchantType", "PriceType", "ProductType", "SignupPreviewKey",
            "SiteOrder", "SitePayment", "SiteSubscription", "UnitType",
            // Market data: public facts about stock symbols, the same for every tenant, holding nothing about a
            // person (MarketDataCatalogTests checks their columns)
            "MarketApiCall", "MarketBar", "MarketBreadthDay", "MarketClose", "MarketDataCache", "MarketDividend", "MarketEarningsEstimate", "MarketEarningsResult",
            "MarketHistoryDay", "MarketHistorySymbol", "MarketShortInterest", "MarketSplit",
            // Congress: public facts about members, votes, committees and lobbying, the same for every tenant (the
            // licensed trades are tenant tables; CongressCatalogTests checks these hold nothing about a person or a trade)
            "CongressBill", "CongressCommittee", "CongressCommitteeSeat", "CongressMember", "CongressMemberTerm", "CongressSourceRun", "CongressVote",
            "CongressVoteCast", "LobbyingFetch", "LobbyingReport", "LobbyingReportBill",
        ];

        public static string FunctionFor(bool strict) => strict ? StrictFunction : LenientFunction;

        /// <summary>
        /// Creates the schema, both predicate functions and the policy, with every table in
        /// <paramref name="tables"/> in lenient mode. Each statement is its own batch.
        /// </summary>
        public static IEnumerable<string> CreateSql(IEnumerable<string> tables)
        {
            yield return $"IF SCHEMA_ID(N'{Schema}') IS NULL EXEC(N'CREATE SCHEMA [{Schema}]');";

            yield return $"""
                CREATE FUNCTION [{Schema}].[{LenientFunction}](@TenantId nvarchar(64))
                RETURNS TABLE
                WITH SCHEMABINDING
                AS
                RETURN SELECT 1 AS [Allowed]
                WHERE CAST(SESSION_CONTEXT(N'{BypassKey}') AS bit) = 1
                   OR SESSION_CONTEXT(N'{TenantIdKey}') IS NULL
                   OR @TenantId = CAST(SESSION_CONTEXT(N'{TenantIdKey}') AS nvarchar(64));
                """;

            yield return $"""
                CREATE FUNCTION [{Schema}].[{StrictFunction}](@TenantId nvarchar(64))
                RETURNS TABLE
                WITH SCHEMABINDING
                AS
                RETURN SELECT 1 AS [Allowed]
                WHERE CAST(SESSION_CONTEXT(N'{BypassKey}') AS bit) = 1
                   OR @TenantId = CAST(SESSION_CONTEXT(N'{TenantIdKey}') AS nvarchar(64));
                """;

            var builder = new StringBuilder($"CREATE SECURITY POLICY [{Schema}].[{Policy}]");
            var separator = Environment.NewLine + "    ";
            foreach (var table in tables)
            {
                builder.Append(separator).Append(Predicates("ADD", table, strict: false));
                separator = "," + Environment.NewLine + "    ";
            }
            builder.AppendLine().Append("    WITH (STATE = ON, SCHEMABINDING = ON);");
            yield return builder.ToString();
        }

        public static IEnumerable<string> DropSql()
        {
            yield return $"DROP SECURITY POLICY IF EXISTS [{Schema}].[{Policy}];";
            yield return $"DROP FUNCTION IF EXISTS [{Schema}].[{LenientFunction}];";
            yield return $"DROP FUNCTION IF EXISTS [{Schema}].[{StrictFunction}];";
            yield return $"IF SCHEMA_ID(N'{Schema}') IS NOT NULL EXEC(N'DROP SCHEMA [{Schema}]');";
        }

        public static string AddTableSql(string table, bool strict = false) =>
            $"ALTER SECURITY POLICY [{Schema}].[{Policy}] {Predicates("ADD", table, strict)};";

        public static string DropTableSql(string table) =>
            $"ALTER SECURITY POLICY [{Schema}].[{Policy}] DROP FILTER PREDICATE ON [dbo].[{Name(table)}], DROP BLOCK PREDICATE ON [dbo].[{Name(table)}];";

        /// <summary>
        /// Switches a table between lenient and strict. Go strict only once no running host leaves the tenant undeclared.
        /// </summary>
        public static string SetModeSql(string table, bool strict) =>
            $"ALTER SECURITY POLICY [{Schema}].[{Policy}] {Predicates("ALTER", table, strict)};";

        private static string Predicates(string verb, string table, bool strict)
        {
            var function = $"[{Schema}].[{FunctionFor(strict)}]([TenantId])";
            return $"{verb} FILTER PREDICATE {function} ON [dbo].[{Name(table)}], {verb} BLOCK PREDICATE {function} ON [dbo].[{Name(table)}]";
        }

        /// <summary>
        /// Table names are compiled in, never user input; this only keeps a typo from becoming odd SQL
        /// </summary>
        private static string Name(string table) =>
            table.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') && table.Length > 0
                ? table
                : throw new ArgumentException($"'{table}' isn't a table name.", nameof(table));
    }

    public static class RowLevelSecurityMigrations
    {
        /// <summary>
        /// For the migration that creates a tenant table
        /// </summary>
        public static void AddTenantRowLevelSecurity(this MigrationBuilder migrationBuilder, string table, bool strict = false) =>
            migrationBuilder.Sql(RowLevelSecurity.AddTableSql(table, strict));

        /// <summary>
        /// Before dropping a tenant table or altering its TenantId column, which the policy otherwise blocks
        /// </summary>
        public static void DropTenantRowLevelSecurity(this MigrationBuilder migrationBuilder, string table) =>
            migrationBuilder.Sql(RowLevelSecurity.DropTableSql(table));

        public static void SetTenantRowLevelSecurityMode(this MigrationBuilder migrationBuilder, string table, bool strict) =>
            migrationBuilder.Sql(RowLevelSecurity.SetModeSql(table, strict));
    }
}
