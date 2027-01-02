using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;

namespace Elysian.Application.Features.Sandbox
{
    /// <summary>
    /// What happens to each of a site's tables when its sandbox is made or started over. Every table in
    /// <see cref="RowLevelSecurity.ProtectedTables"/> is in exactly one of these lists, and a test fails until a
    /// new one is, so nothing is left out of a sandbox, or let into one, because nobody thought of it.
    /// </summary>
    public static class SandboxTables
    {
        /// <summary>
        /// Copied, in an order where what a row points at comes before it. How a site is set up and what it
        /// sells; never who bought it.
        /// </summary>
        public static readonly IReadOnlyList<Type> Copied =
        [
            // Photos and words
            typeof(Story), typeof(Photo), typeof(Placement), typeof(Post), typeof(Testimonial),
            typeof(SiteManifest), typeof(SiteContentDraft), typeof(SiteContentVersion), typeof(MailingListSettings), typeof(TenantContactEmail),
            // A shop
            typeof(BusinessLocation), typeof(ShopSupplier), typeof(ShopCategory), typeof(ShopItem), typeof(ShopVariant), typeof(ShopItemPhoto),
            typeof(ShopLocation), typeof(ShopSetting), typeof(ShopDeliveryZone), typeof(ShopDiscount), typeof(ShopStock),
            // Stays
            typeof(StayProperty), typeof(StayPropertyPhoto), typeof(StayRate), typeof(StayNightPrice), typeof(StayExtra), typeof(StayCode),
            // Sessions to book, and a studio's own templates
            typeof(Product), typeof(ProductSession),
            typeof(ContractTemplate), typeof(EmailStep), typeof(SavedReply),
            // Only some sections, and not all of each (SandboxCopier)
            typeof(TenantSetting),
        ];

        /// <summary>
        /// Empty in a new sandbox, and emptied when it is started over: what customers, guests and clients do,
        /// and what follows from it
        /// </summary>
        public static readonly IReadOnlyList<string> StartsEmpty =
        [
            "ShopAppointmentSlot", "ShopCount", "ShopCountEntry", "ShopDispute", "ShopImport", "ShopImportPhoto", "ShopImportRow", "ShopOfferUse", "ShopOrder",
            "ShopOrderChange", "ShopOrderEvent", "ShopOrderLine", "ShopOrderLink", "ShopParcel", "ShopParcelLine", "ShopPayment", "ShopPurchase", "ShopPurchaseLine",
            "ShopReceipt", "ShopReceiptLine", "ShopRefund", "ShopReturnCase", "ShopReturnLine", "ShopSequence", "ShopSlot", "ShopStockMove", "ShopStockWatch",
            "StayBlock", "StayBooking", "StayBookingLink", "StayChange", "StayCharge", "StayClean", "StayCleanPhoto", "StayCleaner", "StayMessage", "StayNight",
            "StayPayment", "StayRefund", "StayReview",
            // ProductImage names a file the real site would lose if it were deleted here. Sessions use photos now.
            "SessionBooking", "BookingPayment", "SandboxCalendarEvent", "ProductImage",
            "ClientGallery", "ClientGalleryActivity", "ClientGalleryArchive", "ClientGalleryComment", "ClientGalleryContact", "ClientGalleryDailyStat",
            "ClientGalleryDownload", "ClientGalleryDownloadGrant", "ClientGalleryEmail", "ClientGalleryEmailTemplate", "ClientGalleryFavorite",
            "ClientGalleryFavoriteList", "ClientGalleryFolder", "ClientGalleryMedia", "ClientGalleryPreset", "ClientGallerySet", "ClientGalleryVisitor", "ClientGalleryWatermark",
            "ClientLink", "Contract", "ContractSignature", "Invoice", "InvoiceCheckout", "InvoicePayment", "StudioContact", "StudioEmail", "StudioInquiry",
            "StudioInquiryMessage", "EmailNote", "TestimonialRequest", "Mailing", "MailingRecipient", "Subscriber", "UserAuditLog",
        ];

        /// <summary>
        /// A way in to something real: a service's tokens, other sites' calendars, a feed read with them. Never in
        /// a sandbox at all.
        /// </summary>
        public static readonly IReadOnlyList<string> Never = ["OAuthState", "OAuthToken", "InstagramPost", "StayFeed", "TenantInvite", "TenantMembership"];

        /// <summary>
        /// The sandbox's own, and kept when it is started over: its address, its add-ons (which follow its
        /// site's), who has signed in to it, the day's count of its emails, and the owner's own Stripe sandbox
        /// account, which would be a chore to connect again
        /// </summary>
        public static readonly IReadOnlyList<string> Kept = ["TenantDomain", "TenantModule", "TenantEmailCount", "PaymentAccount", "User"];

        /// <summary>Of a site that no sandbox is made for: the finance, markets and assistant side of a site with its own code</summary>
        public static readonly IReadOnlyList<string> NotForSites =
        [
            "AssistantAction", "AssistantConversation", "AssistantDraft", "AssistantMessage", "AssistantUsage", "AssistantUserSetting", "AssistantWatch",
            "BacktestRun", "BankTransaction", "BillTracking", "Briefing", "BriefingCorrection", "BriefingFeedback", "BriefingMute", "BriefingSent", "BriefingSettings",
            "BriefingStopToken", "BriefingTopic", "BriefingUsage", "Budget", "BudgetAccessItem", "BudgetCategory", "BudgetExcludedTransaction", "BudgetMonth",
            "BudgetTarget", "CategoryRule", "CongressMemberMatch", "CongressTrade", "CongressTradeLink", "CongressTradeSync", "LobbyingClientMatch", "Debt", "DebtPlan",
            "DebtPlanPayment", "FinancialAccount", "FinancialCategory", "GoalContribution", "IncomePayment", "IncomeSource", "IncomeStream", "InstitutionAccessItem",
            "InstitutionAccessItemUser", "InvestmentHolding", "InvestmentSettings", "ManagedUser", "NotificationSettings", "PaydaySettings", "PaydayStep",
            "PlaidWebhookEvent", "SavedView", "SavingsGoal", "ScanList", "ScanListSymbol", "ScanOverview", "ScanReading", "ScanRun", "ScanSettings", "Scanner",
            "ScannerVersion", "Signal", "SignalContext", "SignalMark", "SignalOutcome", "StockNote", "StockNoteReading", "StockNoteVersion", "SyncLease", "SyncRun",
            "TransactionCategory", "TransactionSplit", "WatchListItem",
        ];

        /// <summary>What starting over empties: everything but what is kept</summary>
        public static IReadOnlyList<string> Emptied => [.. RowLevelSecurity.ProtectedTables.Except(Kept, StringComparer.Ordinal)];
    }
}
