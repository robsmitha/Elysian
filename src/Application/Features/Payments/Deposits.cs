using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Newtonsoft.Json.Linq;
using System.Security.Cryptography;
using System.Text;

namespace Elysian.Application.Features.Payments
{
    public static class DepositLimits
    {
        /// <summary>$1</summary>
        public const int MinCents = 100;

        /// <summary>$5,000</summary>
        public const int MaxCents = 500_000;
    }

    /// <summary>
    /// A deposit that will be taken for a booking, and the account it goes to
    /// </summary>
    /// <param name="Test">A test deposit: the account is the platform's practice account, and it is paid in the sandbox</param>
    public record DepositPlan(PaymentAccount Account, int AmountCents, bool Test = false);

    /// <summary>
    /// What a site asks for online right now
    /// </summary>
    /// <param name="Mode"><see cref="BookingDepositModes.Required"/> or <see cref="BookingDepositModes.AfterApproval"/></param>
    /// <param name="SiteCents">The site's amount; a session may have its own</param>
    public record ActiveDeposit(string Mode, int SiteCents);

    /// <summary>
    /// Whether a site takes a deposit online, and how much.
    ///
    /// Every question here is asked for the public or for a test. A site whose payments are in sandbox
    /// answers "none" to the public, whatever its owner has set; a test (a visitor holding the site's test
    /// key, or a booking that was made by one) gets the answer the public will get once the site is live,
    /// and pays it in the sandbox, on the platform's practice account, with a test card.
    /// </summary>
    public class Deposits(PaymentConnections connections, ITenantSettings<BookingSettings> settings)
    {
        /// <summary>The site's visitors are asked for deposits</summary>
        public bool Live => connections.Live;

        /// <summary>
        /// Whether a visitor holding this key is the owner trying payments out: the site's payments are in
        /// sandbox, the platform's sandbox is set up, and the key is the site's own. Decided once, when a
        /// booking is made; after that the booking's own mark says what it is, never the key.
        /// With no sandbox to pay in, a key opens nothing and its holder is a visitor like any other: a real
        /// card is never charged for a test.
        /// </summary>
        public bool Tests(string? testKey) => connections.CanTest && Opens(testKey);

        /// <summary>
        /// Whether this is the key of the site's test link. Never true on a site that isn't offered
        /// payments, or has no link.
        /// </summary>
        public bool Opens(string? previewKey) => connections.Available && KeyOpens(settings.Value.PaymentsPreviewKeyHash, previewKey);

        /// <summary>Whether a key is the one a stored hash was made from. Compared in constant time; an empty hash matches nothing.</summary>
        public static bool KeyOpens(string? storedHash, string? key)
        {
            if (string.IsNullOrWhiteSpace(storedHash) || !BookingLinkTokens.IsWellFormed(key))
            {
                return false;
            }

            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(BookingLinkTokens.Hash(key!)), Encoding.ASCII.GetBytes(storedHash.Trim().ToLowerInvariant()));
        }

        /// <summary>
        /// The deposit a booking of this session pays to book, or null when none is: deposits aren't required
        /// to book, the site isn't offered payments, or its account can't take one right now. A booking then
        /// goes through as a request, as it always has.
        /// </summary>
        /// <param name="price">The session's price in dollars</param>
        /// <param name="sessionDepositCents">The session's own deposit, when it has one</param>
        /// <param name="test">Asked for a test, not for the public</param>
        public Task<DepositPlan?> PlanAsync(decimal? price, bool isPriceFrom, int? sessionDepositCents, bool test, CancellationToken cancellationToken) =>
            ModeFor(test) == BookingDepositModes.Required ? PlanForAsync(price, isPriceFrom, sessionDepositCents, test, cancellationToken) : Task.FromResult<DepositPlan?>(null);

        /// <summary>
        /// The deposit a client is sent a link to pay once the photographer approves, in either mode: a
        /// request on a site that takes a deposit to book (one whose deposit couldn't be taken) can be
        /// approved the same way. Null when deposits are off or can't be taken right now.
        /// </summary>
        /// <param name="test">The booking is a test booking</param>
        public Task<DepositPlan?> PlanForApprovalAsync(decimal? price, bool isPriceFrom, int? sessionDepositCents, bool test, CancellationToken cancellationToken) =>
            ModeFor(test) != BookingDepositModes.Off ? PlanForAsync(price, isPriceFrom, sessionDepositCents, test, cancellationToken) : Task.FromResult<DepositPlan?>(null);

        private async Task<DepositPlan?> PlanForAsync(decimal? price, bool isPriceFrom, int? sessionDepositCents, bool test, CancellationToken cancellationToken)
        {
            if (Amount(settings.Value.DepositCents, price, isPriceFrom, sessionDepositCents) is not int amount)
            {
                return null;
            }

            var account = await connections.AccountAsync(test, cancellationToken);
            return account is { DisconnectedAt: null, CanTakePayments: true } ? new DepositPlan(account, amount, test) : null;
        }

        /// <summary>
        /// What the site asks for online right now; null when nothing is. For telling visitors what to
        /// expect, so anything that goes wrong reading it is "none" and never an error.
        /// </summary>
        /// <param name="test">Asked for a test, not for the public</param>
        public async Task<ActiveDeposit?> ActiveAsync(bool test, CancellationToken cancellationToken)
        {
            var mode = ModeFor(test);
            if (mode == BookingDepositModes.Off)
            {
                return null;
            }

            try
            {
                var account = await connections.AccountAsync(test, cancellationToken);
                return account is { DisconnectedAt: null, CanTakePayments: true } ? new ActiveDeposit(mode, settings.Value.DepositCents) : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        /// <summary>
        /// How deposits work, as one of <see cref="BookingDepositModes"/>: what the owner has set, on a live
        /// site or for a test. <see cref="BookingDepositModes.Off"/> on a site that isn't offered
        /// payments, and for the public of one whose payments are in sandbox.
        /// </summary>
        public string ModeFor(bool test) => connections.Available && (connections.Live || test)
            ? BookingDepositModes.Normalize(settings.Value.DepositMode)
            : BookingDepositModes.Off;

        /// <summary>
        /// What a session's deposit comes to: its own amount if it has one, else the site's; or the session's
        /// price when that is fixed and lower. Null when there is nothing sensible to charge.
        /// </summary>
        public static int? Amount(int depositCents, decimal? price, bool isPriceFrom, int? sessionDepositCents = null)
        {
            var amount = sessionDepositCents ?? depositCents;
            if (!isPriceFrom && BookingRecords.ToCents(price) is int priceCents)
            {
                amount = Math.Min(amount, priceCents);
            }

            return amount is >= DepositLimits.MinCents and <= DepositLimits.MaxCents ? amount : null;
        }
    }

    /// <summary>
    /// A site's deposit settings, for the admin app
    /// </summary>
    /// <param name="Mode">One of <see cref="BookingDepositModes"/></param>
    /// <param name="AmountCents">0 when none has been set yet</param>
    /// <param name="IsLive">The site's visitors are asked for deposits. False: its payments are in sandbox, these settings are kept and only a test uses them.</param>
    /// <param name="HasPreviewLink">A test link has been made for the site. The link itself is shown once, when it is made.</param>
    public record DepositSettingsModel(string Mode, int AmountCents, int MinCents = DepositLimits.MinCents, int MaxCents = DepositLimits.MaxCents,
        bool IsLive = false, bool HasPreviewLink = false)
    {
        public static DepositSettingsModel From(BookingSettings settings, bool live) =>
            new(BookingDepositModes.Normalize(settings.DepositMode),
                settings.DepositCents is >= DepositLimits.MinCents and <= DepositLimits.MaxCents ? settings.DepositCents : 0,
                IsLive: live, HasPreviewLink: !string.IsNullOrWhiteSpace(settings.PaymentsPreviewKeyHash));
    }

    [Authorize(Policy = PolicyNames.PhotoRead)]
    public record GetDepositSettingsQuery : IRequest<DepositSettingsModel>;

    public class GetDepositSettingsQueryHandler(ITenantSettings<BookingSettings> settings, PaymentConnections connections)
        : IRequestHandler<GetDepositSettingsQuery, DepositSettingsModel>
    {
        public Task<DepositSettingsModel> Handle(GetDepositSettingsQuery request, CancellationToken cancellationToken) =>
            Task.FromResult(DepositSettingsModel.From(settings.Value, connections.Live));
    }

    /// <summary>
    /// Sets whether a deposit is taken online (to book, or once the photographer approves) and how much.
    /// Only an owner may: it decides whether the site's clients are charged. Bookings already made are not touched.
    /// </summary>
    /// <param name="Mode">One of <see cref="BookingDepositModes"/></param>
    /// <param name="AmountCents">Needed to switch deposits on. With them off, a valid amount is kept for next time.</param>
    [Authorize(Policy = PolicyNames.MemberWrite)]
    public record SaveDepositSettingsCommand(string? Mode, int? AmountCents) : IRequest<DepositSettingsModel>;

    public class SaveDepositSettingsCommandHandler(ElysianContext context, IMemoryCache cache, PaymentConnections connections,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, ITenantSettings<BookingSettings> settings)
        : IRequestHandler<SaveDepositSettingsCommand, DepositSettingsModel>
    {
        public async Task<DepositSettingsModel> Handle(SaveDepositSettingsCommand request, CancellationToken cancellationToken)
        {
            connections.EnsureAvailable();

            var mode = BookingDepositModes.Normalize(request.Mode);
            var required = mode != BookingDepositModes.Off;
            if (!required && !string.Equals(request.Mode, BookingDepositModes.Off, StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid(nameof(request.Mode), "Choose whether a deposit is taken online, and when.");
            }

            var amountGiven = request.AmountCents is >= DepositLimits.MinCents and <= DepositLimits.MaxCents;
            if (required && !amountGiven)
            {
                throw Invalid(nameof(request.AmountCents), "Enter a deposit between $1 and $5,000.");
            }

            // In sandbox there is nothing real to charge, so the owner can set deposits up and try them
            // before their own Stripe account is finished. Going live is refused until it is.
            if (required && connections.Live)
            {
                var account = await connections.FindAccountAsync(cancellationToken);
                if (account is not { DisconnectedAt: null, CanTakePayments: true })
                {
                    throw Invalid("Payments", "Your Stripe account can't take payments yet. Finish setting it up first.");
                }
            }

            var values = new Dictionary<string, JToken>
            {
                [nameof(BookingSettings.DepositMode)] = mode,
            };
            if (amountGiven)
            {
                values[nameof(BookingSettings.DepositCents)] = request.AmountCents!.Value;
            }

            await BookingSettingsWriter.WriteAsync(context, cache, multiTenantContextAccessor, values,
                "This site's booking settings can't be read, so nothing was changed.", cancellationToken);

            var saved = TenantSettingsSection.Overlay(settings.Value, new JObject(values.Select(v => new JProperty(v.Key, v.Value))).ToString(), BookingSettings.SectionName);
            return DepositSettingsModel.From(saved, connections.Live);
        }

        private static CustomValidationException Invalid(string field, string message) => new([new ValidationFailure(field, message)]);
    }

    /// <summary>
    /// The address that opens the site with deposits working as they will once it is live
    /// </summary>
    public record PaymentsPreviewLinkModel(string Url)
    {
        // The address holds the key
        public override string ToString() => nameof(PaymentsPreviewLinkModel);
    }

    /// <summary>
    /// Makes the site's test link: the site's booking page with a key in its address. While the site's
    /// payments are in sandbox, whoever opens it sees and books with payments as the owner has them set,
    /// and pays with a test card: nothing is charged. Everyone else sees the site as it was. A link made
    /// before stops working, so making a new one is also how an old one is taken back. Once the site is
    /// live the link opens nothing more than the site.
    /// </summary>
    [Authorize(Policy = PolicyNames.MemberWrite)]
    [Elysian.Domain.Platforms.NotInSandbox("A test link isn't needed")]
    public record CreatePaymentsPreviewLinkCommand : IRequest<PaymentsPreviewLinkModel>;

    public class CreatePaymentsPreviewLinkCommandHandler(ElysianContext context, IMemoryCache cache, PaymentConnections connections,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor)
        : IRequestHandler<CreatePaymentsPreviewLinkCommand, PaymentsPreviewLinkModel>
    {
        public const string IsLive = "Payments are live on your site, so there is nothing left to test: your visitors already pay for real.";
        public const string NoSandbox = "Test payments aren't switched on for your site yet. Please ask us to set them up.";
        public const string NoProperty = "List a place first, so there is a page to book a test stay on.";

        public async Task<PaymentsPreviewLinkModel> Handle(CreatePaymentsPreviewLinkCommand request, CancellationToken cancellationToken)
        {
            connections.EnsureAvailable();
            // A link that would open nothing isn't handed out: the owner is told why instead
            if (connections.Live)
            {
                throw new CustomValidationException([new ValidationFailure("Payments", IsLive)]);
            }
            if (!connections.CanTest)
            {
                throw new CustomValidationException([new ValidationFailure("Payments", NoSandbox)]);
            }

            var host = await context.TenantDomains.AsNoTracking()
                .Where(d => d.IsPrimary && d.Status == Domain.Platforms.TenantDomainStatuses.Active)
                .Select(d => d.Host)
                .FirstOrDefaultAsync(cancellationToken);

            // Where the link leads must be a page that books: on a stays site that is a place's own page
            var path = BookingLinks.ListPath;
            if (connections.Tenant.Platform == Domain.Platforms.PlatformNames.Stays)
            {
                var slug = await context.StayProperties.AsNoTracking()
                    .Where(p => p.Status == StayPropertyStatuses.Listed && !p.GalleryOnly)
                    // A place with a price first: one without can't be booked online, and its page runs no script to read the key
                    .OrderBy(p => p.NightlyRateCents > 0 ? 0 : 1).ThenBy(p => p.SortOrder).ThenBy(p => p.Name)
                    .Select(p => p.Slug)
                    .FirstOrDefaultAsync(cancellationToken)
                    ?? throw new CustomValidationException([new ValidationFailure("Payments", NoProperty)]);
                path = $"/stays/{slug}";
            }
            else if (connections.Tenant.Platform == Domain.Platforms.PlatformNames.Shop)
            {
                // A shop's link leads to its cart, the one page of its site that can keep the key. A site that
                // takes no orders yet has no cart, and is told what to switch on
                if (!await Shop.ShopOrdering.TakesOrdersAsync(context, cancellationToken))
                {
                    throw new CustomValidationException([new ValidationFailure("Payments", Shop.ShopLinks.NoCart)]);
                }
                path = Shop.ShopLinks.CartPath;
            }

            var page = BookingLinks.SessionPage(host, path, string.Empty)
                ?? throw new CustomValidationException([new ValidationFailure("Payments", "This site has no address of its own yet, so there is nowhere for a test link to lead.")]);

            var key = BookingLinkTokens.New();
            await BookingSettingsWriter.WriteAsync(context, cache, multiTenantContextAccessor,
                new Dictionary<string, JToken> { [nameof(BookingSettings.PaymentsPreviewKeyHash)] = BookingLinkTokens.Hash(key) },
                "This site's booking settings can't be read, so no link was made.", cancellationToken);

            return new PaymentsPreviewLinkModel($"{page}?{BookingLinks.PreviewParameter}={key}");
        }
    }
}
