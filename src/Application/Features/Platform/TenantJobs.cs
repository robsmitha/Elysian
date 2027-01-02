using Elysian.Application.Features.Assistant.Commands;
using Elysian.Application.Features.Congress.Commands;
using Elysian.Application.Features.Financial.Commands;
using Elysian.Application.Features.GoogleCalendar.Commands;
using Elysian.Application.Features.Instagram.Commands;
using Elysian.Application.Features.Payments;
using Elysian.Domain.Platforms;
using MediatR;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Elysian.Application.Features.Platform
{
    /// <summary>
    /// Work that runs on a schedule for each tenant that has the module. A timer queues one message per tenant
    /// and a queue-triggered function runs each on its own, so a slow or failing tenant can't hold up the rest
    /// and each gets the queue's retries.
    /// </summary>
    /// <param name="Module">The module a tenant needs for the job to be queued for it; null runs it for every tenant</param>
    /// <param name="CreateRequest">The request that does the work, sent inside the tenant</param>
    /// <param name="OnRequest">Queued for one tenant by something that asked for it, never for every tenant on a timer</param>
    /// <param name="Also">Other modules the job is queued for as well: a tenant with any one of them gets it</param>
    public record TenantJobDefinition(string Key, string? Module, Func<IBaseRequest> CreateRequest, bool OnRequest = false, IReadOnlyList<string>? Also = null)
    {
        /// <summary>Talks to a service a sandbox never has, so it is never run in one</summary>
        public bool NotInSandbox { get; init; }

        /// <summary>Every module the job is queued for; empty when it runs for every tenant</summary>
        public IReadOnlyList<string> Modules => Module == null ? [] : Also == null ? [Module] : [Module, .. Also];
    }

    public static class TenantJobCatalog
    {
        public const string InstagramSync = "instagram-sync";
        public const string InstagramTokenRefresh = "instagram-token-refresh";
        public const string CalendarHealth = "calendar-health";

        /// <summary>The nightly catch-up of banks a webhook missed</summary>
        public const string BankSync = "bank-sync";
        public const string AssistantCleanup = "assistant-cleanup";
        public const string CongressRefresh = "congress-refresh";

        /// <summary>
        /// Investments: saves the day's close for every symbol the site's people hold, each weekday evening after
        /// the market closes. Queued several times an evening (<see cref="MarketClosesCron"/>); runs after the
        /// first that finishes make no calls.
        /// </summary>
        public const string MarketCloses = "market-closes";

        /// <summary>
        /// The host's timer for <see cref="MarketCloses"/>, in UTC: 20:30 to 23:30 on weekdays, which is after 4 PM
        /// in New York in summer and in winter
        /// </summary>
        public const string MarketClosesCron = "0 30 20-23 * * 1-5";

        /// <summary>
        /// Investments: keeps two years of daily closes, splits and dividends from Massive for every symbol the
        /// site's people hold or watch. Every 10 minutes (<see cref="MarketHistoryCron"/>); a run with nothing to do
        /// makes no calls.
        /// </summary>
        public const string MarketHistory = "market-history";

        /// <summary>The host's timer for <see cref="MarketHistory"/>, in UTC: every 10 minutes from 4 past, off the five-minute sweeps</summary>
        public const string MarketHistoryCron = "0 4-59/10 * * * *";

        /// <summary>
        /// Congress trades: saves the last 3 months of members' stock trades from the trade data provider, a week
        /// at a time, within its daily allowance (robsmitha.com docs/congress-trades-plan.md). Only for the sites in
        /// CongressTrades:Tenants, whatever has the module. Twice a day (<see cref="CongressTradesCron"/>).
        /// </summary>
        public const string CongressTrades = "congress-trades";

        /// <summary>The host's timer for <see cref="CongressTrades"/>, in UTC: 3:20 and 15:20, off the market jobs' minutes</summary>
        public const string CongressTradesCron = "0 20 3,15 * * *";

        /// <summary>
        /// Congress record: members, votes, committees and lobbying from public sources, then what ties each trade
        /// to its member's record (robsmitha.com docs/congress-trades-plan.md). Each step reads its source only when
        /// what it saved is old enough. Only for the sites in CongressTrades:Tenants. Hourly (<see cref="CongressRecordCron"/>).
        /// </summary>
        public const string CongressRecord = "congress-record";

        /// <summary>The host's timer for <see cref="CongressRecord"/>, in UTC: 40 past each hour, off the other jobs' minutes</summary>
        public const string CongressRecordCron = "0 40 * * * *";

        /// <summary>
        /// Market briefings (robsmitha.com docs/market-briefings-review.md): builds each person's digest in the half
        /// hour before its time, as the person, and at its time emails it or puts it on the page. Only for the sites
        /// in Briefings:Tenants. Every five minutes (<see cref="BriefingsDueCron"/>).
        /// </summary>
        public const string BriefingsDue = "briefings-due";

        /// <summary>The host's timer for <see cref="BriefingsDue"/>, in UTC: every five minutes from 1 past, off the quarter-hour sweeps</summary>
        public const string BriefingsDueCron = "0 1-59/5 * * * *";

        /// <summary>
        /// Market briefings: refreshes insiders' trades, the earnings of stocks reporting yesterday or today, and
        /// headlines when anyone has them on, before the morning digests and after the evening's filings. Only for
        /// the sites in Briefings:Tenants, and only when someone has briefings on.
        /// </summary>
        public const string MarketWatch = "market-watch";

        /// <summary>The morning timer for <see cref="MarketWatch"/>, in UTC: 10:15 and 11:15 on weekdays, one of which is 6:15 AM in New York</summary>
        public const string MarketWatchMorningCron = "0 15 10,11 * * 1-5";

        /// <summary>The evening timer for <see cref="MarketWatch"/>, in UTC: 0:45 and 1:45 every day, one of which is 8:45 PM in New York</summary>
        public const string MarketWatchEveningCron = "0 45 0,1 * * *";

        /// <summary>
        /// Market scanners (robsmitha.com docs/market-scanners-plan.md): once a trading day's bars are saved, moves each
        /// person's open signals forward by that day and looks for new ones. Only for the sites in Scanners:Tenants.
        /// Every 10 minutes (<see cref="MarketScanCron"/>); a run with no new day saved reads two small tables and stops.
        /// </summary>
        public const string MarketScan = "market-scan";

        /// <summary>The host's timer for <see cref="MarketScan"/>, in UTC: every 10 minutes from 7 past, three minutes after the history job starts</summary>
        public const string MarketScanCron = "0 7-59/10 * * * *";

        /// <summary>The queued half of deleting a site (see DeleteTenantCommand)</summary>
        public const string DeleteSite = "delete-site";

        /// <summary>Settles a site's deposits with Stripe: queued by Stripe's events and by the sweep</summary>
        public const string PaymentSettle = "payment-settle";

        /// <summary>The daily look at each site's payment account</summary>
        public const string PaymentAccountCheck = "payment-account-check";

        /// <summary>Asks Stripe which of a site's deposits were refunded: queued when Stripe says one was</summary>
        public const string PaymentRefundCheck = "payment-refund-check";

        /// <summary>
        /// Settles the orders for new sites with Stripe: queued by Stripe's events and by the sweep, and only
        /// ever for the one tenant whose site sells sites, whose email settings send what a buyer is emailed
        /// </summary>
        public const string SiteOrderSettle = "site-order-settle";

        /// <summary>
        /// Brings the record of each site's subscription and bills level with Stripe: queued by Stripe's
        /// events and once a day, for the same one tenant
        /// </summary>
        public const string SiteBillingSync = "site-billing-sync";

        /// <summary>The weekly email to the platform's owner: money in, and what is outstanding</summary>
        public const string SiteBillingSummary = "site-billing-summary";

        /// <summary>Client galleries: finishes or clears uploads whose browser went away. Every quarter of an hour.</summary>
        public const string DeliverySweep = "delivery-sweep";

        /// <summary>Client galleries: sends the invitations whose time has come. Every quarter of an hour, three minutes after the sweep.</summary>
        public const string DeliveryMail = "delivery-mail";

        /// <summary>Client galleries: deletes expired ZIPs, gives up ones that never finished, forgets visitors who left no address. Nightly.</summary>
        public const string DeliveryNightly = "delivery-nightly";

        /// <summary>
        /// Client galleries: the day's summary to each site's photographer, when there is something to say.
        /// Once a day at 23:20 UTC (<see cref="DeliveryDigestCron"/>), the end of the UTC day, so it only
        /// ever uses email the day's codes and invitations did not need.
        /// </summary>
        public const string DeliveryDigest = "delivery-digest";

        /// <summary>The host's timer for <see cref="DeliveryDigest"/>, as an NCRONTAB expression in UTC</summary>
        public const string DeliveryDigestCron = "0 20 23 * * *";

        /// <summary>
        /// Client galleries: writes the day's reminders to the contacts of galleries that close soon. Once a day at
        /// 21:50 UTC (<see cref="DeliveryRemindersCron"/>); <see cref="DeliveryMail"/> sends them at its next run.
        /// </summary>
        public const string DeliveryReminders = "delivery-reminders";

        /// <summary>The host's timer for <see cref="DeliveryReminders"/>, as an NCRONTAB expression in UTC</summary>
        public const string DeliveryRemindersCron = "0 50 21 * * *";

        /// <summary>
        /// A studio's automatic email: writes the emails whose reason has appeared and sends the ones whose
        /// time has come. Every quarter of an hour, eight minutes past, clear of the gallery jobs.
        /// </summary>
        public const string StudioSweep = "studio-sweep";

        /// <summary>Puts scheduled blog posts on the site when their time comes. Every quarter of an hour.</summary>
        public const string BlogPublish = "blog-publish";

        /// <summary>Asks Stripe where the pages a site's clients are paying invoices on stand: queued when Stripe says something happened</summary>
        public const string InvoicePaymentSettle = "invoice-payment-settle";

        /// <summary>Sends the next of a site's emails to its mailing list: queued when one is sent, and by the sweep while one is still going out</summary>
        public const string MailingSend = "mailing-send";

        /// <summary>Asks Stripe which of a site's invoice payments were refunded: queued when Stripe says one was</summary>
        public const string InvoiceRefundCheck = "invoice-refund-check";

        /// <summary>Settles a stays site's held stays with Stripe: queued by Stripe's events and by the sweep</summary>
        public const string StayPaymentSettle = "stay-payment-settle";

        /// <summary>Asks Stripe which of a stays site's payments were refunded: queued when Stripe says one was</summary>
        public const string StayRefundCheck = "stay-refund-check";

        /// <summary>Keeps a stays site's published properties in step with today: the "from" price moves when a season ends. Hourly.</summary>
        public const string StayRefresh = "stay-refresh";

        /// <summary>Emails the link to pay the rest of a stay when its day is near, and says when one is overdue. Hourly.</summary>
        public const string StaySweep = "stay-sweep";

        /// <summary>Reads the other calendars a stays site's properties follow (Airbnb, Vrbo) and closes the nights reserved there. Every fifteen minutes.</summary>
        public const string StayFeeds = "stay-feeds";

        /// <summary>Fills a new site with the samples that were asked for: queued when the site is made</summary>
        /// <summary>Brings a shop's unpaid orders level with Stripe, lets go of the ones whose time ran out, and reminds the shop of one nobody accepted</summary>
        public const string ShopOrderSettle = "shop-order-settle";

        /// <summary>Forgets the rows of a shop's old imports, and sets one that stopped going again. Once a day (<see cref="ShopImportTidyCron"/>).</summary>
        public const string ShopImportTidy = "shop-import-tidy";

        /// <summary>The host's timer for <see cref="ShopImportTidy"/>, in UTC</summary>
        public const string ShopImportTidyCron = "0 25 9 * * *";

        /// <summary>
        /// Begins and ends a shop's sales, and ends its preorders, on their days (<see cref="ShopDatesCron"/>). Its
        /// pages are kept at the edge, so this is what puts a sale's price on them and in the cart together.
        /// </summary>
        public const string ShopDates = "shop-dates";

        /// <summary>The host's timer for <see cref="ShopDates"/>, in UTC: every quarter of an hour, a minute past, so midnight anywhere is soon after</summary>
        public const string ShopDatesCron = "0 1-59/15 * * * *";

        /// <summary>Emails a shop what has begun to run low, once a day at most (<see cref="ShopLowStockCron"/>)</summary>
        public const string ShopLowStock = "shop-low-stock";

        /// <summary>The host's timer for <see cref="ShopLowStock"/>, in UTC: 11:35, first thing in the morning in New York</summary>
        public const string ShopLowStockCron = "0 35 11 * * *";

        /// <summary>Tells people that what they waited for in a shop is back (<see cref="ShopBackInStockCron"/>)</summary>
        public const string ShopBackInStock = "shop-back-in-stock";

        /// <summary>The host's timer for <see cref="ShopBackInStock"/>, in UTC: every quarter of an hour, between the runs that keep orders level</summary>
        public const string ShopBackInStockCron = "0 9-59/15 * * * *";

        /// <summary>Brings a shop's record of refunds level with Stripe</summary>
        public const string ShopRefundCheck = "shop-refund-check";

        /// <summary>Reads the disputes on a shop's Stripe account</summary>
        public const string ShopDisputeCheck = "shop-dispute-check";

        public const string SampleContent = "sample-content";

        /// <summary>A site's payments were switched to live: removes what was made while testing and tells its owner. Queued by the switch.</summary>
        public const string PaymentsWentLive = "payments-went-live";

        /// <summary>An owner asked for live payments: emails the platform's people who is waiting. Queued for the platform's own site.</summary>
        public const string PaymentsLiveAsked = "payments-live-asked";

        /// <summary>Copies a site into its sandbox: queued for the sandbox when it is made and when it is started over</summary>
        public const string SandboxCopy = "sandbox-copy";

        public static readonly IReadOnlyList<TenantJobDefinition> All =
        [
            new(SandboxCopy, null, () => new Sandbox.CopySiteToSandboxCommand(), OnRequest: true),
            new(InstagramSync, ModuleNames.Instagram, () => new SyncInstagramPostsCommand()) { NotInSandbox = true },
            new(InstagramTokenRefresh, ModuleNames.Instagram, () => new RefreshInstagramTokenCommand()) { NotInSandbox = true },
            new(CalendarHealth, ModuleNames.Booking, () => new CheckGoogleCalendarHealthCommand(), Also: [ModuleNames.Stays, ModuleNames.Services]) { NotInSandbox = true },
            new(BankSync, ModuleNames.Finance, () => new QueueDueBankSyncsCommand()),
            new(AssistantCleanup, ModuleNames.Assistant, () => new CleanUpAssistantActionsCommand()),
            new(CongressRefresh, ModuleNames.Congress, () => new RefreshTrackedBillsCommand()),
            new(MarketCloses, ModuleNames.Investments, () => new Investments.Commands.SaveMarketClosesCommand()),
            new(MarketHistory, ModuleNames.Investments, () => new Investments.Commands.SaveMarketHistoryCommand()),
            new(CongressTrades, ModuleNames.Investments, () => new Features.CongressTrades.Commands.SaveCongressTradesCommand()),
            new(CongressRecord, ModuleNames.Investments, () => new Features.CongressTrades.Commands.SaveCongressRecordCommand()),
            new(BriefingsDue, ModuleNames.Investments, () => new Briefings.Commands.SendDueBriefingsCommand()),
            new(MarketWatch, ModuleNames.Investments, () => new Briefings.Commands.WatchMarketCommand()),
            new(MarketScan, ModuleNames.Investments, () => new Scanners.RunMarketScanCommand()),
            new(DeleteSite, null, () => new Commands.PurgeSiteCommand(), OnRequest: true),
            new(PaymentSettle, ModuleNames.Booking, () => new SettleBookingPaymentsCommand(), OnRequest: true),
            new(PaymentAccountCheck, ModuleNames.Booking, () => new CheckPaymentAccountCommand(), Also: [ModuleNames.Stays, ModuleNames.Shop]),
            new(PaymentRefundCheck, ModuleNames.Booking, () => new CheckBookingRefundsCommand(), OnRequest: true),
            new(SiteOrderSettle, null, () => new Billing.SettleSiteOrdersCommand(), OnRequest: true),
            new(SiteBillingSync, null, () => new Billing.SyncSiteBillingCommand(), OnRequest: true),
            new(SiteBillingSummary, null, () => new Billing.SendBillingSummaryCommand(), OnRequest: true),
            new(DeliverySweep, ModuleNames.Delivery, () => new ClientGalleries.Commands.SweepClientGalleryUploadsCommand()),
            new(DeliveryMail, ModuleNames.Delivery, () => new ClientGalleries.Commands.SendDueClientGalleryEmailsCommand()),
            new(DeliveryNightly, ModuleNames.Delivery, () => new ClientGalleries.Commands.RunClientGalleryNightlyCommand()),
            new(DeliveryDigest, ModuleNames.Delivery, () => new ClientGalleries.Commands.SendClientGalleryDigestCommand()),
            new(DeliveryReminders, ModuleNames.Delivery, () => new ClientGalleries.Commands.QueueClientGalleryRemindersCommand()),
            new(StudioSweep, ModuleNames.Studio, () => new Studio.Commands.RunStudioSweepCommand()),
            new(BlogPublish, ModuleNames.Photos, () => new Blog.PublishDuePostsCommand()),
            new(InvoicePaymentSettle, ModuleNames.Studio, () => new Invoices.SettleInvoicePaymentsCommand(), OnRequest: true),
            new(MailingSend, null, () => new MailingList.SendDueMailingsCommand(), OnRequest: true),
            new(InvoiceRefundCheck, ModuleNames.Studio, () => new Invoices.CheckInvoiceRefundsCommand(), OnRequest: true),
            new(SampleContent, null, () => new Samples.SeedSampleContentCommand(), OnRequest: true),
            new(PaymentsWentLive, null, () => new FinishGoingLiveCommand(), OnRequest: true),
            new(PaymentsLiveAsked, null, () => new TellPlatformLiveAskedCommand(), OnRequest: true),
            new(StayPaymentSettle, ModuleNames.Stays, () => new Stays.SettleStayPaymentsCommand(), OnRequest: true),
            new(StayRefundCheck, ModuleNames.Stays, () => new Stays.CheckStayRefundsCommand(), OnRequest: true),
            new(StayRefresh, ModuleNames.Stays, () => new Stays.RefreshStaySiteCommand()),
            new(StaySweep, ModuleNames.Stays, () => new Stays.RunStaySweepCommand()),
            new(StayFeeds, ModuleNames.Stays, () => new Stays.ReadStayFeedsCommand()),
            new(ShopImportTidy, ModuleNames.Shop, () => new Shop.TidyShopImportsCommand()),
            new(ShopDates, ModuleNames.Shop, () => new Shop.RunShopDatesCommand()),
            new(ShopLowStock, ModuleNames.Shop, () => new Shop.TellShopLowStockCommand()),
            new(ShopBackInStock, ModuleNames.Shop, () => new Shop.TellShopBackInStockCommand()),
            new(ShopOrderSettle, ModuleNames.Shop, () => new Shop.SettleShopOrdersCommand(), OnRequest: true),
            new(ShopRefundCheck, ModuleNames.Shop, () => new Shop.CheckShopRefundsCommand(), OnRequest: true),
            new(ShopDisputeCheck, ModuleNames.Shop, () => new Shop.CheckShopDisputesCommand(), OnRequest: true),
        ];

        public static TenantJobDefinition? Find(string? key) =>
            All.FirstOrDefault(j => string.Equals(j.Key, key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// The queue message. "tenant" is lowercase on the wire because the Functions queue trigger exposes a JSON
    /// message's properties as binding data, and hosts resolve the tenant from the one named "tenant".
    /// </summary>
    public record TenantJobMessage(
        [property: JsonPropertyName("tenant")] string Tenant,
        [property: JsonPropertyName("job")] string Job)
    {
        public const string QueueName = "tenant-jobs";

        public string Serialize() => JsonSerializer.Serialize(this);

        public static TenantJobMessage Deserialize(string body) =>
            JsonSerializer.Deserialize<TenantJobMessage>(body) is { Tenant.Length: > 0, Job.Length: > 0 } message
                ? message
                : throw new InvalidOperationException("The tenant job message has no tenant or job.");
    }
}
