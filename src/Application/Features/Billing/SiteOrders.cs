using System.Net;
using System.Security.Cryptography;
using System.Text;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Platform.Commands;
using Elysian.Application.Features.Samples;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.Billing
{
    /// <summary>
    /// The token in a buyer's own link to their order, and the invite code that link leads to. The code is
    /// worked out from the token, so the page that holds the link can show the way in to the site without the
    /// backend ever keeping the code: of both, only hashes are stored.
    /// </summary>
    public static class SiteOrderTokens
    {
        private const string Alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZ23456789";

        public static string New() => BookingLinkTokens.New();

        public static string Hash(string token) => BookingLinkTokens.Hash(token);

        public static bool IsWellFormed(string? token) => BookingLinkTokens.IsWellFormed(token);

        /// <summary>An invite code in the usual shape ("K7QF-2MXD-9RTA-HB4W"), the same every time for the same token</summary>
        public static string InviteCode(string token)
        {
            var bytes = SHA256.HashData(Encoding.UTF8.GetBytes($"elysian.site-order-invite.v1\n{token}"));
            var builder = new StringBuilder(19);
            for (var i = 0; i < 16; i++)
            {
                if (i > 0 && i % 4 == 0)
                {
                    builder.Append('-');
                }
                builder.Append(Alphabet[bytes[i] % Alphabet.Length]);
            }
            return builder.ToString();
        }
    }

    public record SignupPlanModel(string Key, string Name, int SetupCents, int MonthlyCents, int YearlyCents);

    /// <param name="Open">Whether whoever asked may buy a site: sign-up is open to all, or they hold the owner's private link</param>
    /// <param name="TestMode">Payments are in Stripe's sandbox: nothing bought is real</param>
    /// <param name="AddressSuffix">What follows a site's name in its address, e.g. ".example.com"; null when sites get no address of their own</param>
    public record SignupStateModel(bool Open, bool TestMode, string? AddressSuffix, IReadOnlyList<SignupPlanModel> Plans);

    /// <param name="Identifier">The name as it would be kept: lowercase, trimmed</param>
    /// <param name="Address">The address the site would have; null when the name can't be used or sites get none</param>
    /// <param name="Problem">Why the name can't be used, in words for the person choosing it; null when it can</param>
    public record SiteAddressModel(bool Available, string Identifier, string? Address, string? Problem);

    /// <param name="CheckoutUrl">Where to send the buyer to pay</param>
    public record StartedSiteOrder(string CheckoutUrl)
    {
        public override string ToString() => nameof(StartedSiteOrder);
    }

    public static class SiteOrderStates
    {
        /// <summary>Not paid yet; its payment page may still be open</summary>
        public const string Paying = "paying";

        /// <summary>Paid, and the site is being made, or is waiting for a person to finish making it. The payment is safe either way.</summary>
        public const string Making = "making";

        public const string Ready = "ready";

        /// <summary>Never paid, and can't be now</summary>
        public const string Closed = "closed";
    }

    /// <param name="State">One of <see cref="SiteOrderStates"/></param>
    /// <param name="ClaimUrl">Where the buyer signs in and takes ownership of the site; null until it exists</param>
    /// <param name="Kind">One of SiteOrderKinds: a new site bought, or a bill paid for one that exists</param>
    /// <param name="Once">A bill paid once, which nothing renews</param>
    public record SiteOrderModel(string State, string SiteName, string? Address, string? ClaimUrl, string Email, string Kind = SiteOrderKinds.Signup, bool Once = false)
    {
        // The link is a way in to the site
        public override string ToString() => $"{nameof(SiteOrderModel)} {{ State = {State} }}";
    }

    /// <summary>
    /// Buying a site: the sign-up, its payment page, and making the site once it is paid. Every request about
    /// it arrives as the one tenant whose site sells sites (<see cref="BillingSettings.SignupTenant"/>), and
    /// the queued work runs as that tenant too, so its own email settings send what a buyer is emailed.
    ///
    /// A payment makes exactly one site. Stripe is asked directly whether an order is paid, an order's state
    /// is checked on every save so only one request can take it from paid to made, and each step of making
    /// the site can be done again without doing it twice.
    /// </summary>
    public class SiteOrders(PlatformContext platform, IOptions<BillingSettings> billingOptions, IOptions<StripeSettings> stripeOptions,
        TimeProvider timeProvider, ILogger<SiteOrders> logger, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        IRequestHandler<CreateTenantCommand, CreatedTenant> createTenant, IBillingGateway? gateway = null, IEmailService? emailService = null,
        ITenantSettings<ResendSettings>? resendSettings = null, IOptions<PlatformDomainSettings>? domains = null, IEdgeHostMap? hostMap = null,
        SiteTemplateCatalog? templates = null)
    {
        /// <summary>Recorded as who made a site that a payment made</summary>
        public const string Actor = "site-order";

        /// <summary>An order left "being made" this long was abandoned part way (a restart), and is picked up again</summary>
        public static readonly TimeSpan Abandoned = TimeSpan.FromMinutes(10);

        private BillingSettings Settings => billingOptions.Value;

        public bool ProviderReady => gateway is { IsConfigured: true };

        public bool IsLive => gateway is { IsLive: true };

        /// <summary>Closed, preview or open (<see cref="BillingSettings"/>). Closed whenever the platform has no payment key.</summary>
        public string Mode => ProviderReady ? Settings.Mode(IsLive) : BillingSettings.Closed;

        /// <summary>
        /// Refuses a request that didn't arrive as the tenant whose site sells sites, as if there were no
        /// such address: every other site's Worker reaches the same backend.
        /// </summary>
        public void EnsureSignupTenant()
        {
            if (!Settings.IsSignupTenant(multiTenantContextAccessor.MultiTenantContext?.TenantInfo?.Identifier))
            {
                throw new NotFoundException("Page", "sign-up");
            }
        }

        // ---- Who may buy

        public async Task<bool> MayBuyAsync(string? previewKey, CancellationToken cancellationToken)
        {
            switch (Mode)
            {
                case BillingSettings.Open:
                    return true;
                case BillingSettings.Preview:
                    if (!SiteOrderTokens.IsWellFormed(previewKey))
                    {
                        return false;
                    }

                    var newest = await platform.SignupPreviewKeys.AsNoTracking()
                        .OrderByDescending(k => k.SignupPreviewKeyId)
                        .Select(k => k.KeyHash)
                        .FirstOrDefaultAsync(cancellationToken);
                    return newest != null && CryptographicOperations.FixedTimeEquals(
                        Encoding.ASCII.GetBytes(newest), Encoding.ASCII.GetBytes(SiteOrderTokens.Hash(previewKey!)));
                default:
                    return false;
            }
        }

        /// <summary>The plans that can be bought now: offered, and with a price at the provider for each of their amounts</summary>
        public async Task<List<BillingPlanModel>> PlansAsync(CancellationToken cancellationToken) =>
            (await BillingPlanReader.ReadAsync(platform, gateway, cancellationToken)).Where(p => p.IsOffered && p.AtProvider).ToList();

        /// <param name="platformKey">The kind of site being bought. None named is photography, as the form always meant.</param>
        public async Task<SignupStateModel> StateAsync(string? previewKey, CancellationToken cancellationToken, string? platformKey = null)
        {
            var kind = SitePlanCatalog.PlatformOf(platformKey);
            var open = await MayBuyAsync(previewKey, cancellationToken);
            // Only its own kind's plans: a photographer's form never lists the stays plan, nor the other way round
            var plans = open ? (await PlansAsync(cancellationToken)).Where(p => string.Equals(p.Platform, kind, StringComparison.OrdinalIgnoreCase)).ToList() : [];
            return new SignupStateModel(open, ProviderReady && !IsLive, open ? AddressSuffix(kind) : null,
                plans.Select(p => new SignupPlanModel(p.Key, p.Name, p.SetupCents, p.MonthlyCents, p.YearlyCents)).ToList());
        }

        // ---- The site's name

        private string? AddressFor(string identifier, string? platformKey = null) => domains?.Value.AddressFor(SitePlanCatalog.PlatformOf(platformKey), identifier);

        private string? AddressSuffix(string? platformKey = null)
        {
            const string probe = "site-name-probe";
            var address = AddressFor(probe, platformKey);
            return address != null && address.StartsWith(probe, StringComparison.Ordinal) ? address[probe.Length..] : null;
        }

        /// <param name="except">An order that may hold the name itself</param>
        /// <param name="platformKey">The kind of site, which decides the address shown. A name is one site's whatever its kind.</param>
        public async Task<SiteAddressModel> CheckAddressAsync(string? name, CancellationToken cancellationToken, Guid? except = null, string? platformKey = null)
        {
            var identifier = TenantIdentifiers.Normalize(name);
            if (!TenantIdentifiers.IsWellFormed(identifier))
            {
                return new SiteAddressModel(false, identifier, null, "Use 3 to 63 lowercase letters, digits and dashes, starting and ending with a letter or digit.");
            }
            if (TenantIdentifiers.IsReserved(identifier))
            {
                return new SiteAddressModel(false, identifier, null, "That name is reserved. Please choose another.");
            }

            var now = timeProvider.GetUtcNow();
            var taken = await platform.Tenants.AnyAsync(t => t.Identifier == identifier, cancellationToken)
                || await platform.Merchants.IgnoreQueryFilters().AnyAsync(m => m.MerchantIdentifier == identifier, cancellationToken)
                // Somebody is paying for it right now, or has paid and is waiting for it
                || await platform.SiteOrders.AnyAsync(o => o.Identifier == identifier && o.SiteOrderId != except
                    && (o.Status == SiteOrderStatuses.Provisioning || o.Status == SiteOrderStatuses.NeedsAttention
                        || (o.Status == SiteOrderStatuses.Pending && o.HoldEndsAt > now)), cancellationToken);

            return taken
                ? new SiteAddressModel(false, identifier, null, "That name is taken. Please choose another.")
                : new SiteAddressModel(true, identifier, AddressFor(identifier, platformKey), null);
        }

        /// <summary>A template's key as it is kept: trimmed and lowercase; null when none was chosen</summary>
        public static string? TemplateKeyOf(string? template) =>
            string.IsNullOrWhiteSpace(template) ? null : template.Trim().ToLowerInvariant();

        /// <summary>"Jane" of "Jane Doe", for "Hi, I'm Jane"</summary>
        private static string? FirstNameOf(string name) => name.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();

        // ---- Starting

        /// <summary>Records the order, holds its name and makes its payment page</summary>
        /// <returns>The order and the token of the buyer's link to it, which is kept nowhere else</returns>
        public async Task<(SiteOrder Order, string Token, string CheckoutUrl)> StartAsync(StartSiteOrderCommand request, CancellationToken cancellationToken)
        {
            var plan = (await PlansAsync(cancellationToken)).FirstOrDefault(p => string.Equals(p.Key, request.Plan?.Trim(), StringComparison.OrdinalIgnoreCase))
                ?? throw Invalid(nameof(request.Plan), "That plan can't be bought right now. Please choose another.");
            var interval = BillingIntervals.Find(request.Interval)!;
            // The plan says what kind of site is being bought
            var kind = plan.Platform;
            var photography = string.Equals(kind, PlatformNames.Photography, StringComparison.OrdinalIgnoreCase);

            var address = await CheckAddressAsync(request.Identifier, cancellationToken, platformKey: kind);
            if (!address.Available)
            {
                throw Invalid(nameof(request.Identifier), address.Problem!);
            }

            var live = IsLive;
            var prices = await platform.BillingPrices.AsNoTracking()
                .Where(p => p.PlanKey == plan.Key && p.IsLive == live && p.RetiredAt == null)
                .ToListAsync(cancellationToken);
            var recurringCents = interval == BillingIntervals.Yearly ? plan.YearlyCents : plan.MonthlyCents;
            var recurring = prices.FirstOrDefault(p => p.Kind == interval && p.AmountCents == recurringCents)
                ?? throw Invalid(nameof(request.Plan), "That plan can't be bought right now. Please choose another.");
            var setup = plan.SetupCents > 0 ? prices.FirstOrDefault(p => p.Kind == BillingPriceKinds.Setup && p.AmountCents == plan.SetupCents) : null;

            var now = timeProvider.GetUtcNow();
            var token = SiteOrderTokens.New();
            var order = PlatformContext.Stamp(new SiteOrder
            {
                SiteOrderId = Guid.NewGuid(),
                PlanKey = plan.Key,
                Interval = interval,
                SiteName = request.SiteName!.Trim(),
                Identifier = address.Identifier,
                OwnerName = request.Name!.Trim(),
                OwnerEmail = request.Email!.Trim(),
                DomainNote = string.IsNullOrWhiteSpace(request.DomainNote) ? null : request.DomainNote.Trim(),
                // Asked for without saying which is still asked for: the host has usual ones. What is
                // photographed is a photographer's to say: any other kind of site has one set of samples,
                // and whether there is one at all is decided when the site is made (CreateTenantCommand).
                SampleSpecialty = !request.Samples ? null : photography ? (request.Specialty?.Trim().ToLowerInvariant() ?? string.Empty) : string.Empty,
                City = !request.Samples || string.IsNullOrWhiteSpace(request.City) ? null : request.City.Trim(),
                TemplateKey = TemplateKeyOf(request.Template),
                Status = SiteOrderStatuses.Pending,
                TokenHash = SiteOrderTokens.Hash(token),
                InviteCodeHash = InviteCodes.Hash(SiteOrderTokens.InviteCode(token)),
                IsLive = live,
                SetupCents = plan.SetupCents,
                RecurringCents = recurringCents,
                // Whole seconds, because that is what the payment page's own end is given in
                HoldEndsAt = DateTimeOffset.FromUnixTimeSeconds(now.AddMinutes(Math.Clamp(Settings.HoldMinutes, 30, 24 * 60)).ToUnixTimeSeconds()),
                TermsAcceptedAt = now,
            }, Actor, now);
            platform.SiteOrders.Add(order);
            // Saved first, so the name is held before anyone can be sent to pay for it
            await platform.SaveChangesAsync(cancellationToken);

            try
            {
                var page = await gateway!.CreateSiteCheckoutAsync(new NewSiteCheckout(order.SiteOrderId, plan.Key, order.Identifier,
                    recurring.ProviderPriceId, setup?.ProviderPriceId, order.OwnerEmail,
                    $"{Settings.Page(SiteOrderLinks.DonePath)}?{SiteOrderLinks.OrderParameter}={token}",
                    $"{Settings.Page(SiteOrderLinks.StartPath)}?{SiteOrderLinks.CancelledParameter}={token}",
                    order.HoldEndsAt), cancellationToken);

                order.CheckoutId = page.Id;
                await platform.SaveChangesAsync(cancellationToken);
                return (order, token, page.Url);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogError(ex, "Order {Order}: its payment page could not be made", order.SiteOrderId);
                Close(order, now);
                await platform.SaveChangesAsync(cancellationToken);
                throw Invalid(nameof(request.Plan), "The payment page couldn't be opened. Please try again in a moment.");
            }
        }

        // ---- Finding and showing

        public async Task<SiteOrder?> FindAsync(string? token, CancellationToken cancellationToken)
        {
            if (!SiteOrderTokens.IsWellFormed(token))
            {
                return null;
            }

            var hash = SiteOrderTokens.Hash(token!);
            return await platform.SiteOrders.FirstOrDefaultAsync(o => o.TokenHash == hash, cancellationToken);
        }

        public SiteOrderModel Model(SiteOrder order, string token) => new(
            order.Status switch
            {
                SiteOrderStatuses.Pending or SiteOrderStatuses.Offered => SiteOrderStates.Paying,
                SiteOrderStatuses.Provisioned => SiteOrderStates.Ready,
                SiteOrderStatuses.Closed => SiteOrderStates.Closed,
                _ => SiteOrderStates.Making,
            },
            order.SiteName,
            order.Status == SiteOrderStatuses.Provisioned ? order.Address : null,
            // A site that already exists has its owner already: there is nothing to claim
            order.Status == SiteOrderStatuses.Provisioned && order.Kind != SiteOrderKinds.Bill
                ? SiteOrderLinks.Claim(stripeOptions.Value.AdminAppUrl, SiteOrderTokens.InviteCode(token))
                : null,
            order.OwnerEmail,
            order.Kind,
            order.Interval == BillingIntervals.Once);

        // ---- Settling

        /// <summary>
        /// Brings one order level with what Stripe says, and carries on with whatever of making its site is
        /// still to do. Safe to call at any time and as often as anyone likes.
        /// </summary>
        /// <exception cref="PaymentGatewayException">Stripe couldn't be asked; nothing was changed</exception>
        public async Task SettleAsync(SiteOrder order, CancellationToken cancellationToken)
        {
            // An order made in the other mode (sandbox or live) is not this deployment's to settle
            if (!ProviderReady || order.IsLive != IsLive)
            {
                return;
            }

            var now = timeProvider.GetUtcNow();
            switch (order.Status)
            {
                case SiteOrderStatuses.Pending:
                    if (order.CheckoutId == null)
                    {
                        // Its payment page was never made
                        if (order.HoldEndsAt <= now)
                        {
                            Close(order, now);
                            await SaveAsync(order, cancellationToken);
                        }
                        return;
                    }

                    var state = await gateway!.GetSiteCheckoutAsync(order.CheckoutId, cancellationToken);
                    if (state.Status == SiteCheckoutStatus.Open && order.HoldEndsAt <= now)
                    {
                        // Past its end and Stripe hasn't closed it yet. Closing it is what settles a payment
                        // landing in this same moment: Stripe answers "paid" if it won.
                        state = await gateway.ExpireSiteCheckoutAsync(order.CheckoutId, cancellationToken);
                    }

                    if (state.Status == SiteCheckoutStatus.Paid)
                    {
                        await ProvisionAsync(order, state, cancellationToken);
                    }
                    else if (state.Status == SiteCheckoutStatus.Closed)
                    {
                        Close(order, now);
                        await SaveAsync(order, cancellationToken);
                    }
                    return;

                case SiteOrderStatuses.Offered when order.OfferEndsAt <= now:
                    // A bill nobody paid, past the life of its link
                    Close(order, now);
                    await SaveAsync(order, cancellationToken);
                    return;

                case SiteOrderStatuses.NeedsAttention when order.Attempts < Settings.MaxAttempts:
                case SiteOrderStatuses.Provisioning when order.ModifiedAt <= now - Abandoned:
                    await ProvisionAsync(order, null, cancellationToken);
                    return;

                case SiteOrderStatuses.Provisioned when order.InviteEmailedAt == null && order.Attempts < Settings.MaxAttempts:
                    order.Attempts++;
                    await EmailOwnerAsync(order, null, cancellationToken);
                    return;

                case SiteOrderStatuses.Provisioned when order.InviteRemindedAt == null && order.InviteEmailedAt <= now - ReminderAfter:
                    await RemindOwnerAsync(order, cancellationToken);
                    return;
            }
        }

        /// <summary>
        /// The buyer went back without paying: the payment page is closed and the name is free. If they had
        /// in fact paid, Stripe says so and the site is made instead.
        /// </summary>
        /// <exception cref="PaymentGatewayException">Stripe couldn't be asked; nothing was changed</exception>
        public async Task CancelAsync(SiteOrder order, CancellationToken cancellationToken)
        {
            if (order.Status != SiteOrderStatuses.Pending || !ProviderReady || order.IsLive != IsLive)
            {
                return;
            }

            var state = order.CheckoutId == null
                ? new SiteCheckoutState(SiteCheckoutStatus.Closed)
                : await gateway!.ExpireSiteCheckoutAsync(order.CheckoutId, cancellationToken);

            if (state.Status == SiteCheckoutStatus.Paid)
            {
                await ProvisionAsync(order, state, cancellationToken);
            }
            else if (state.Status == SiteCheckoutStatus.Closed)
            {
                Close(order, timeProvider.GetUtcNow());
                await SaveAsync(order, cancellationToken);
            }
        }

        /// <summary>
        /// A payment page that was not paid ends a sign-up. It does not end a bill: the bill goes back to
        /// waiting for its link to be used again, until the link's own life runs out.
        /// </summary>
        private void Close(SiteOrder order, DateTimeOffset now)
        {
            if (order.Kind == SiteOrderKinds.Bill && order.OfferEndsAt > now)
            {
                order.Status = SiteOrderStatuses.Offered;
                order.CheckoutId = null;
            }
            else
            {
                order.Status = SiteOrderStatuses.Closed;
                order.ClosedAt = now;
            }
            order.ModifiedAt = now;
            order.ModifiedByUserId = Actor;
        }

        // ---- A bill for a site that already exists

        /// <summary>
        /// Makes a payment page for a bill, each time its link is used: a payment page lasts a day at most
        /// and a bill has to last longer. A page left open from an earlier visit is closed first, so a bill
        /// can only ever be paid once.
        /// </summary>
        /// <exception cref="PaymentGatewayException">Stripe couldn't be asked</exception>
        public async Task<string> StartBillAsync(SiteOrder order, string token, CancellationToken cancellationToken)
        {
            if (order.Kind != SiteOrderKinds.Bill)
            {
                throw new NotFoundException("Bill", "that link");
            }
            if (!ProviderReady || order.IsLive != IsLive)
            {
                throw Invalid("Bill", "This link can't be used right now.");
            }

            if (order.Status == SiteOrderStatuses.Pending)
            {
                await CancelAsync(order, cancellationToken);
            }

            var now = timeProvider.GetUtcNow();
            if (order.Status == SiteOrderStatuses.Offered && order.OfferEndsAt <= now)
            {
                Close(order, now);
                await SaveAsync(order, cancellationToken);
            }
            if (order.Status != SiteOrderStatuses.Offered)
            {
                throw Invalid("Bill", order.Status == SiteOrderStatuses.Closed
                    ? "This link has run out. Please ask for a new one."
                    : "This has already been paid. Thank you.");
            }

            var plan = SitePlanCatalog.Find(order.PlanKey);
            order.CheckoutCount++;
            order.HoldEndsAt = DateTimeOffset.FromUnixTimeSeconds(now.AddMinutes(Math.Clamp(Settings.HoldMinutes, 30, 24 * 60)).ToUnixTimeSeconds());
            var page = await gateway!.CreateBillCheckoutAsync(new NewBillCheckout(order.SiteOrderId, order.CheckoutCount, plan?.Key ?? "custom", plan?.Name ?? "Custom",
                order.Identifier, order.Interval, order.RecurringCents, order.SetupCents, order.OwnerEmail,
                $"{Settings.Page(SiteOrderLinks.DonePath)}?{SiteOrderLinks.OrderParameter}={token}",
                $"{Settings.Page(SiteOrderLinks.PayPath)}?{SiteOrderLinks.BillParameter}={token}",
                order.HoldEndsAt, order.Description), cancellationToken);

            order.Status = SiteOrderStatuses.Pending;
            order.CheckoutId = page.Id;
            order.ModifiedAt = now;
            await platform.SaveChangesAsync(cancellationToken);
            return page.Url;
        }

        /// <summary>
        /// What paying a bill once does: the payment is written down beside the site's others, where it can be
        /// seen and given back. The site, its plan and how it is paid for are left exactly as they are.
        /// </summary>
        private async Task ApplyOnceAsync(SiteOrder order, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var paymentId = order.ProviderPaymentId ?? throw new InvalidOperationException("Stripe named no payment for it.");
            if (!await platform.SitePayments.AnyAsync(p => p.ProviderInvoiceId == paymentId, cancellationToken))
            {
                platform.SitePayments.Add(PlatformContext.Stamp(new SitePayment
                {
                    TenantIdentifier = order.Identifier,
                    ProviderInvoiceId = paymentId,
                    Status = "paid",
                    AmountDueCents = order.SetupCents,
                    AmountPaidCents = order.SetupCents,
                    Reason = SiteBilling.OnceReason,
                    Description = order.Description,
                    InvoicedAt = order.CreatedAt,
                    PaidAt = order.PaidAt ?? now,
                    IsLive = order.IsLive,
                }, Actor, now));
            }
            order.TenantIdentifier = order.Identifier;
        }

        /// <summary>
        /// What a paid bill does to its site: the plan it was for, if it was for one, no longer marked as
        /// free, and back on the web if it was off for not being paid. The site's own content is not touched.
        /// </summary>
        private async Task ApplyBillAsync(SiteOrder order, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var identifier = order.Identifier;
            var tenant = await platform.Tenants.FirstOrDefaultAsync(t => t.Identifier == identifier, cancellationToken)
                ?? throw new InvalidOperationException($"The site {identifier} no longer exists.");

            if (SitePlanCatalog.Find(order.PlanKey) is { } plan)
            {
                await SitePlans.ApplyAsync(platform, identifier, plan, order.ProviderSubscriptionId, Actor, now, cancellationToken);
            }

            foreach (var mark in await platform.SiteSubscriptions
                .Where(s => s.TenantIdentifier == identifier && s.Kind == SiteBillingKinds.Complimentary).ToListAsync(cancellationToken))
            {
                mark.IsDeleted = true;
                mark.ModifiedAt = now;
                mark.ModifiedByUserId = Actor;
            }

            var took = await platform.SiteSubscriptions.Where(s => s.TenantIdentifier == identifier && s.SuspendedByBilling).ToListAsync(cancellationToken);
            if (took.Count > 0 && tenant.Status == TenantStatusNames.Suspended)
            {
                tenant.Status = TenantStatusNames.Active;
            }
            foreach (var row in took)
            {
                row.SuspendedByBilling = false;
            }

            order.TenantIdentifier = identifier;
            order.Address = await platform.TenantDomains.AsNoTracking()
                .Where(d => d.TenantId == tenant.Id && d.IsPrimary).Select(d => d.Host).FirstOrDefaultAsync(cancellationToken);
        }

        /// <summary>Saves an order, or finds that another request got there first and reads what it left</summary>
        /// <returns>False when another request changed the order first</returns>
        private async Task<bool> SaveAsync(SiteOrder order, CancellationToken cancellationToken)
        {
            try
            {
                await platform.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateConcurrencyException)
            {
                await platform.Entry(order).ReloadAsync(cancellationToken);
                return false;
            }
        }

        // ---- Making the site

        /// <param name="paid">What Stripe said when it was found paid; null when it was found paid on an earlier try</param>
        private async Task ProvisionAsync(SiteOrder order, SiteCheckoutState? paid, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var orderId = order.SiteOrderId;

            // Taking the order: of two requests that find it paid at once, one save wins and makes the site
            order.Status = SiteOrderStatuses.Provisioning;
            order.PaidAt ??= now;
            order.ProviderCustomerId ??= paid?.CustomerId;
            order.ProviderSubscriptionId ??= paid?.SubscriptionId;
            order.ProviderPaymentId ??= paid?.PaymentId;
            order.Attempts++;
            order.ModifiedAt = now;
            order.ModifiedByUserId = Actor;
            if (!await SaveAsync(order, cancellationToken))
            {
                return;
            }

            string? emailCode = null;
            try
            {
                if (order.Kind == SiteOrderKinds.Bill)
                {
                    if (order.TenantIdentifier == null && order.Interval == BillingIntervals.Once)
                    {
                        await ApplyOnceAsync(order, now, cancellationToken);
                    }
                    else if (order.TenantIdentifier == null)
                    {
                        await ApplyBillAsync(order, now, cancellationToken);
                    }
                }
                else if (order.TenantIdentifier == null)
                {
                    var plan = SitePlanCatalog.Find(order.PlanKey)
                        ?? throw new InvalidOperationException($"There is no plan named {order.PlanKey} any more.");
                    var storage = await platform.BillingPlans.AsNoTracking()
                        .Where(p => p.PlanKey == plan.Key).Select(p => p.StorageQuotaGb).FirstOrDefaultAsync(cancellationToken);

                    // The template was there when they ordered. Should a release have taken it away since, the
                    // site they paid for is still made, on the platform's default, rather than left unmade.
                    var template = order.TemplateKey;
                    if (template != null && templates?.Latest(template, plan.Platform) == null)
                    {
                        logger.LogWarning("Order {Order}: the template {Template} it asked for is gone, so the site gets the default", orderId, template);
                        template = null;
                    }

                    string? address;
                    try
                    {
                        var created = await createTenant.Handle(new CreateTenantCommand(order.Identifier, order.SiteName, plan.Platform, RuntimeNames.Cloud,
                            Template: template,
                            Samples: order.SampleSpecialty is { } specialty ? new SampleAsk(specialty, FirstNameOf(order.OwnerName), order.City) : null)
                        {
                            Paid = new PaidSite(order.InviteCodeHash, plan.Modules, order.ProviderSubscriptionId, storage,
                                Math.Max(1, Settings.InviteLifetimeDays), Actor),
                        }, cancellationToken);
                        emailCode = created.OwnerInviteCode;
                        address = created.Address;
                    }
                    catch (ConflictException) when (IsOurs(order))
                    {
                        // Made by an earlier try that was cut off before it could say so
                        var identifier = order.Identifier;
                        address = await platform.TenantDomains.AsNoTracking()
                            .Where(d => d.IsPrimary && platform.Tenants.Any(t => t.Id == d.TenantId && t.Identifier == identifier))
                            .Select(d => d.Host).FirstOrDefaultAsync(cancellationToken);
                    }

                    order.TenantIdentifier = order.Identifier;
                    order.Address = address;
                }

                order.Status = SiteOrderStatuses.Provisioned;
                order.ProvisionedAt ??= now;
                order.Problem = null;

                // The record of what pays for the site, saved with it and marked to be brought level with Stripe
                var subscriptionId = order.ProviderSubscriptionId;
                if (subscriptionId != null && !await platform.SiteSubscriptions.AnyAsync(s => s.ProviderSubscriptionId == subscriptionId, cancellationToken))
                {
                    platform.SiteSubscriptions.Add(SiteBilling.From(order, now));
                }
                await platform.SaveChangesAsync(cancellationToken);
                logger.LogInformation("Order {Order}: made the site {Tenant}", orderId, order.TenantIdentifier);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Order {Order} is paid, and its site {Identifier} could not be made", orderId, order.Identifier);

                // Whatever was half built is dropped, so that saving the order doesn't save it too
                platform.ChangeTracker.Clear();
                var failed = await platform.SiteOrders.FirstAsync(o => o.SiteOrderId == orderId, cancellationToken);
                failed.Status = SiteOrderStatuses.NeedsAttention;
                failed.Problem = Problem(ex);
                failed.ModifiedAt = now;
                await platform.SaveChangesAsync(cancellationToken);
                await TellPlatformOwnerAsync(failed, made: false, cancellationToken);
                return;
            }

            // The site exists whether or not these arrive: the buyer's own page shows the way in, and an
            // email that wasn't sent is tried again by the sweep
            if (order.Interval == BillingIntervals.Once)
            {
                // Nothing about the site changed, and Stripe sends its payer the receipt
            }
            else if (order.Kind == SiteOrderKinds.Bill)
            {
                // Its modules or its status may have changed, and the Worker that serves it reads both at the edge
                if (hostMap != null)
                {
                    try
                    {
                        await hostMap.SyncAsync(order.Identifier, cancellationToken);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        logger.LogError(ex, "Order {Order}: the bill for {Tenant} is paid, but the edge could not be told", orderId, order.Identifier);
                    }
                }
            }
            else
            {
                await EmailOwnerAsync(order, emailCode, cancellationToken);
            }
            await TellPlatformOwnerAsync(order, made: true, cancellationToken);
        }

        /// <summary>Whether the site that has this order's name is the one this order made: it carries the order's invite</summary>
        private bool IsOurs(SiteOrder order)
        {
            var identifier = order.Identifier;
            var hash = order.InviteCodeHash;
            return platform.TenantInvites.IgnoreQueryFilters().Any(i => i.CodeHash == hash
                && platform.Tenants.Any(t => t.Id == i.TenantId && t.Identifier == identifier));
        }

        /// <summary>What went wrong, for the platform's owner. A validation message is already in plain words; anything else is named by its kind.</summary>
        private static string Problem(Exception ex)
        {
            var text = ex switch
            {
                CustomValidationException validation => string.Join(" ", validation.Errors.Values.SelectMany(v => v)),
                ConflictException conflict => conflict.Message,
                _ => $"{ex.GetType().Name}: {ex.Message}",
            };
            return text.Length > 1000 ? text[..1000] : text;
        }

        // ---- Emails

        /// <param name="code">An invite code made with the site; null to make a new one, which is what a second try does</param>
        private async Task EmailOwnerAsync(SiteOrder order, string? code, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            try
            {
                if (emailService == null)
                {
                    throw new InvalidOperationException("This host has no email service.");
                }

                if (code == null)
                {
                    var identifier = order.TenantIdentifier;
                    var tenantId = await platform.Tenants.AsNoTracking().Where(t => t.Identifier == identifier).Select(t => t.Id).FirstAsync(cancellationToken);
                    code = InviteCodes.Generate();
                    platform.TenantInvites.Add(PlatformContext.Stamp(new TenantInvite
                    {
                        TenantId = tenantId!,
                        CodeHash = InviteCodes.Hash(code),
                        Role = Domain.Security.RoleNames.Owner,
                        ExpiresAt = now.AddDays(Math.Max(1, Settings.InviteLifetimeDays)),
                    }, Actor, now));
                    await platform.SaveChangesAsync(cancellationToken);
                }

                var replyTo = resendSettings?.Value.ToEmailAddress;
                await emailService.SendAsync(SiteOrderEmails.Welcome(order, SiteOrderLinks.Claim(stripeOptions.Value.AdminAppUrl, code),
                    Math.Max(1, Settings.InviteLifetimeDays), string.IsNullOrWhiteSpace(replyTo) ? null : replyTo), cancellationToken);

                order.InviteEmailedAt = now;
                order.ModifiedAt = now;
                await platform.SaveChangesAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Order {Order}: the site {Tenant} is made, but its owner could not be emailed the way in", order.SiteOrderId, order.TenantIdentifier);
                try
                {
                    order.Problem = "The site is made, but its owner could not be emailed. Their own page shows the way in.";
                    await platform.SaveChangesAsync(cancellationToken);
                }
                catch (Exception saving) when (saving is not OperationCanceledException)
                {
                    logger.LogError(saving, "Order {Order}: that could not be recorded either", order.SiteOrderId);
                }
            }
        }

        private TimeSpan ReminderAfter => TimeSpan.FromDays(Math.Max(1, Settings.InviteReminderDays));

        /// <summary>
        /// Some days after a site was made and nobody has signed in to it: its buyer is sent the way in again,
        /// once. Whatever happens it is not tried twice, so nobody is written to over and over.
        /// </summary>
        private async Task RemindOwnerAsync(SiteOrder order, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var identifier = order.TenantIdentifier;
            var tenantId = await platform.Tenants.AsNoTracking().Where(t => t.Identifier == identifier).Select(t => t.Id).FirstOrDefaultAsync(cancellationToken);
            var claimed = tenantId == null
                || await platform.TenantMemberships.AnyAsync(m => m.TenantId == tenantId && m.Subject != null, cancellationToken);

            order.InviteRemindedAt = now;
            order.ModifiedAt = now;
            await platform.SaveChangesAsync(cancellationToken);
            if (claimed || emailService == null)
            {
                return;
            }

            try
            {
                var code = InviteCodes.Generate();
                platform.TenantInvites.Add(PlatformContext.Stamp(new TenantInvite
                {
                    TenantId = tenantId!,
                    CodeHash = InviteCodes.Hash(code),
                    Role = Domain.Security.RoleNames.Owner,
                    ExpiresAt = now.AddDays(Math.Max(1, Settings.InviteLifetimeDays)),
                }, Actor, now));
                await platform.SaveChangesAsync(cancellationToken);

                var replyTo = resendSettings?.Value.ToEmailAddress;
                await emailService.SendAsync(SiteOrderEmails.Reminder(order, SiteOrderLinks.Claim(stripeOptions.Value.AdminAppUrl, code),
                    Math.Max(1, Settings.InviteLifetimeDays), string.IsNullOrWhiteSpace(replyTo) ? null : replyTo), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Order {Order}: the owner of {Tenant} could not be reminded that it is waiting", order.SiteOrderId, order.TenantIdentifier);
            }
        }

        /// <summary>Once for a site that was made, and once for one that could not be. Never why an order fails.</summary>
        private async Task TellPlatformOwnerAsync(SiteOrder order, bool made, CancellationToken cancellationToken)
        {
            try
            {
                var to = resendSettings?.Value.ToEmailAddress;
                if (emailService == null || string.IsNullOrWhiteSpace(to) || (!made && order.AlertedAt != null))
                {
                    return;
                }

                await emailService.SendAsync(SiteOrderEmails.ForPlatformOwner(order, to, made), cancellationToken);
                if (!made)
                {
                    order.AlertedAt = timeProvider.GetUtcNow();
                    await platform.SaveChangesAsync(cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Order {Order}: the platform's owner could not be told", order.SiteOrderId);
            }
        }

        // ---- The queue's side

        /// <summary>The orders with something to settle that nobody's page is asking about</summary>
        public IQueryable<SiteOrder> Due(DateTimeOffset now) => Due(platform, now, IsLive, Settings);

        /// <summary>The same question for the sweep, which runs outside any tenant and has no service to ask</summary>
        public static IQueryable<SiteOrder> Due(PlatformContext platform, DateTimeOffset now, bool live, BillingSettings settings)
        {
            var max = settings.MaxAttempts;
            var abandoned = now - Abandoned;
            var remind = now - TimeSpan.FromDays(Math.Max(1, settings.InviteReminderDays));
            return platform.SiteOrders.Where(o => o.IsLive == live && (
                (o.Status == SiteOrderStatuses.Pending && o.HoldEndsAt <= now)
                || (o.Status == SiteOrderStatuses.Offered && o.OfferEndsAt <= now)
                || (o.Status == SiteOrderStatuses.NeedsAttention && o.Attempts < max)
                || (o.Status == SiteOrderStatuses.Provisioning && o.ModifiedAt <= abandoned)
                || (o.Status == SiteOrderStatuses.Provisioned && o.InviteEmailedAt == null && o.Attempts < max)
                || (o.Status == SiteOrderStatuses.Provisioned && o.InviteRemindedAt == null && o.InviteEmailedAt <= remind)));
        }

        public static CustomValidationException Invalid(string field, string message) => new([new ValidationFailure(field, message)]);
    }

    /// <summary>The addresses a buyer is sent to: pages of the site that sells sites, and the admin app's invite page</summary>
    public static class SiteOrderLinks
    {
        public const string StartPath = "/start/";
        public const string DonePath = "/start/done/";

        /// <summary>Carries the order's token to the page a buyer lands on after paying</summary>
        public const string OrderParameter = "order";

        /// <summary>Carries it back to the sign-up page when they went back without paying</summary>
        public const string CancelledParameter = "cancelled";

        /// <summary>Where a bill's link leads: a page that shows what is owed and sends its payer on to pay</summary>
        public const string PayPath = "/start/pay/";

        /// <summary>Carries a bill's token to that page</summary>
        public const string BillParameter = "bill";

        /// <summary>Carries the owner's preview key to the sign-up page</summary>
        public const string PreviewParameter = "signup";

        public static string Claim(string adminAppUrl, string code) => $"{adminAppUrl.TrimEnd('/')}/invite?code={Uri.EscapeDataString(code)}";
    }

    public static class SiteOrderEmails
    {
        private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

        public static string Dollars(int cents) => cents % 100 == 0 ? $"${cents / 100:N0}" : $"${cents / 100m:N2}";

        /// <summary>Plain lines as an email's HTML, each one its own paragraph and nothing in them trusted</summary>
        public static string Paragraphs(IEnumerable<string> lines) =>
            $"<div style=\"font-family: Arial, sans-serif; font-size: 15px; line-height: 1.5;\">{string.Join("", lines.Select(l => $"<p>{Encode(l)}</p>"))}</div>";

        public static OutgoingEmail Welcome(SiteOrder order, string claimUrl, int days, string? replyTo)
        {
            var site = order.Address == null ? null : TenantHosts.Url(order.Address);
            var text = $"""
                Hi {order.OwnerName},

                Thank you. Your site, {order.SiteName}, has been made.

                Sign in and make it yours:
                {claimUrl}

                That link works once, for the next {days} days. Sign in with any email address you like; the site becomes yours when you open the link.
                {(site == null ? "" : $"\nYour site's address is {site}. It stays out of search results until you first publish it.\n")}
                Stripe sends your receipt separately. If you get stuck, reply to this email.
                """;

            var html = $"""
                <div style="font-family: Arial, sans-serif; font-size: 15px; line-height: 1.5; color: #1f2933;">
                  <p>Hi {Encode(order.OwnerName)},</p>
                  <p>Thank you. Your site, <strong>{Encode(order.SiteName)}</strong>, has been made.</p>
                  <p><a href="{Encode(claimUrl)}" style="display: inline-block; padding: 10px 18px; background: #1f4fd8; color: #ffffff; text-decoration: none; border-radius: 6px;">Sign in and make it yours</a></p>
                  <p>That link works once, for the next {days} days. Sign in with any email address you like; the site becomes yours when you open the link.</p>
                  {(site == null ? "" : $"<p>Your site's address is <a href=\"{Encode(site)}\">{Encode(site)}</a>. It stays out of search results until you first publish it.</p>")}
                  <p>Stripe sends your receipt separately. If you get stuck, reply to this email.</p>
                </div>
                """;

            return new OutgoingEmail(order.OwnerEmail, $"Your site {order.SiteName} is ready", html, text, ReplyTo: replyTo);
        }

        public static OutgoingEmail Reminder(SiteOrder order, string claimUrl, int days, string? replyTo)
        {
            var lines = new List<string>
            {
                $"Hi {order.OwnerName},",
                $"Your site, {order.SiteName}, is made and waiting for you. Nobody has signed in to it yet.",
                $"Sign in and make it yours: {claimUrl}",
                $"That link works once, for the next {days} days. Sign in with any email address you like.",
                "If you get stuck, reply to this email.",
            };
            return new OutgoingEmail(order.OwnerEmail, $"Your site {order.SiteName} is waiting for you", Paragraphs(lines), string.Join("\n\n", lines), ReplyTo: replyTo);
        }

        public static OutgoingEmail Bill(SiteOrder order, string url, int days)
        {
            if (order.Interval == BillingIntervals.Once)
            {
                var once = new List<string>
                {
                    $"Hi {order.OwnerName},",
                    $"Here is a bill for your site, {order.SiteName}: {Dollars(order.SetupCents)} for {order.Description}.",
                    $"Pay here: {url}",
                    $"You pay by card on a page run by Stripe. It is charged once and doesn't renew. The link works for the next {days} days.",
                    "Questions? Reply to this email.",
                };
                return new OutgoingEmail(order.OwnerEmail, $"A bill for your site {order.SiteName}", Paragraphs(once), string.Join("\n\n", once));
            }

            var period = order.Interval == BillingIntervals.Yearly ? "year" : "month";
            var lines = new List<string>
            {
                $"Hi {order.OwnerName},",
                $"Here is the link to start paying for your site, {order.SiteName}: {Dollars(order.RecurringCents)} a {period}{(order.SetupCents > 0 ? $", plus {Dollars(order.SetupCents)} once with the first payment" : "")}.",
                $"Pay here: {url}",
                $"You pay by card on a page run by Stripe, and it renews each {period} until you cancel. The link works for the next {days} days.",
                "Questions? Reply to this email.",
            };
            return new OutgoingEmail(order.OwnerEmail, $"Paying for your site {order.SiteName}", Paragraphs(lines), string.Join("\n\n", lines));
        }

        public static OutgoingEmail ForPlatformOwner(SiteOrder order, string to, bool made)
        {
            if (order.Kind == SiteOrderKinds.Bill && made)
            {
                var billed = new List<string>
                {
                    $"The bill for {order.SiteName} ({order.Identifier}) was paid by {order.OwnerEmail}.",
                    order.Interval == BillingIntervals.Once
                        ? $"Paid: {Dollars(order.SetupCents)} once, for {order.Description}{(order.IsLive ? "" : " (test mode, not real money)")}."
                        : $"Paid: {Dollars(order.RecurringCents)} each {(order.Interval == BillingIntervals.Yearly ? "year" : "month")}{(order.SetupCents > 0 ? $" plus {Dollars(order.SetupCents)} once" : "")}{(order.IsLive ? "" : " (test mode, not real money)")}.",
                };
                return new OutgoingEmail(to, $"Bill paid: {order.SiteName}", Paragraphs(billed), string.Join("\n\n", billed), ReplyTo: order.OwnerEmail);
            }

            var paid = $"{order.PlanKey}, {order.Interval}: {Dollars(order.RecurringCents)}{(order.SetupCents > 0 ? $" plus {Dollars(order.SetupCents)} setup" : "")}{(order.IsLive ? "" : " (test mode, not real money)")}";
            var lines = new List<string>
            {
                made ? $"A site was bought and made: {order.SiteName} ({order.Identifier})." : $"A site was paid for and could NOT be made: {order.SiteName} ({order.Identifier}).",
                $"Bought by {order.OwnerName}, {order.OwnerEmail}.",
                $"Paid: {paid}.",
            };
            if (order.Address != null) lines.Add($"Address: {TenantHosts.Url(order.Address)}");
            if (!string.IsNullOrWhiteSpace(order.DomainNote)) lines.Add($"About a domain, they wrote: {order.DomainNote}");
            if (!made)
            {
                lines.Add($"What went wrong: {order.Problem}");
                lines.Add("It is tried again every few minutes. The payment is in Stripe; nothing is lost, and nobody is charged twice.");
            }

            return new OutgoingEmail(to,
                made ? $"New site: {order.SiteName}" : $"Needs attention: {order.SiteName} is paid and has no site",
                Paragraphs(lines),
                string.Join("\n\n", lines),
                ReplyTo: order.OwnerEmail);
        }
    }
}
