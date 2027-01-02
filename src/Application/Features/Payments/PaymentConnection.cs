using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Newtonsoft.Json.Linq;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.Payments
{
    public static class PaymentConnectionStates
    {
        /// <summary>No account, or the site stopped using the one it had</summary>
        public const string NotConnected = "NotConnected";

        /// <summary>An account exists, but its owner hasn't finished giving Stripe what it asks for</summary>
        public const string SetupIncomplete = "SetupIncomplete";

        /// <summary>Payments can be taken</summary>
        public const string Ready = "Ready";

        /// <summary>The account could take payments once and Stripe has since stopped it</summary>
        public const string Restricted = "Restricted";
    }

    /// <summary>
    /// A site's connection to its payment account, for the admin app. Holds nothing secret.
    /// </summary>
    /// <param name="Available">False when this site isn't offered payments (not set up on the platform, or not switched on for the site yet): nothing else is filled in and the admin app shows nothing</param>
    /// <param name="State">One of <see cref="PaymentConnectionStates"/></param>
    /// <param name="NeedsInformation">Stripe is waiting on something from the owner. With <see cref="PaymentConnectionStates.Ready"/>, payments still work for now. False with <see cref="PaymentConnectionStates.SetupIncomplete"/> or <see cref="PaymentConnectionStates.Restricted"/>: Stripe is checking what it was given.</param>
    /// <param name="TestMode">The platform is running with a sandbox key: no real money moves</param>
    /// <param name="LastCheckedAt">When Stripe was last asked</param>
    /// <param name="Mode">One of <see cref="PaymentsModes"/>: whether the site's visitors can pay by card. Only the platform's people change it.</param>
    /// <param name="CanTest">The site's payments are in sandbox and the platform's sandbox is set up: its test link takes test payments</param>
    /// <param name="LiveRequestedAt">When the owner last asked for payments to be switched on for their visitors; null once they are, or if they never asked</param>
    public record PaymentConnectionModel(bool Available, string State, bool NeedsInformation, bool TestMode, DateTimeOffset? LastCheckedAt,
        string Mode = PaymentsModes.Sandbox, bool CanTest = false, DateTimeOffset? LiveRequestedAt = null)
    {
        /// <summary>This is the site's sandbox: test payments work whatever the state, and an account here is one of Stripe's own sandbox accounts</summary>
        public bool InSandbox { get; init; }

        public static readonly PaymentConnectionModel Unavailable = new(false, PaymentConnectionStates.NotConnected, false, false, null);

        public bool CanTakePayments => Available && State == PaymentConnectionStates.Ready;
    }

    /// <summary>
    /// Where to send the owner to give Stripe what it needs. Single use, good for a few minutes.
    /// </summary>
    public record PaymentOnboardingModel(string Url)
    {
        // The address lets whoever opens it into the account's onboarding
        public override string ToString() => nameof(PaymentOnboardingModel);
    }

    /// <summary>
    /// What both the reads and the writes need: whether this site is offered payments, and its account
    /// </summary>
    /// <param name="gateways">Left out on a host with no sandbox: nothing is then tested, and nothing else changes</param>
    public class PaymentConnections(ElysianContext context, IPaymentGateway gateway, IOptions<StripeSettings> options,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider, IPaymentGateways? gateways = null)
    {
        public ElysianTenantInfo Tenant => multiTenantContextAccessor.MultiTenantContext.TenantInfo!;

        /// <summary>
        /// This is a site's sandbox, not a real site. Its payments always go through the platform's Stripe
        /// sandbox: it has no way to the live key, whatever else is set.
        /// </summary>
        public bool InSandbox => SiteSandboxes.IsSandbox(Tenant);

        public bool Available => InSandbox ? Sandbox != null : gateway.IsConfigured && options.Value.Allows(Tenant.Identifier);

        /// <summary>
        /// The site's visitors can pay by card: the people who run the platform have switched its payments
        /// to live. False on a site whose payments are in sandbox, which is where every site starts: its
        /// owner can set everything up, its visitors see the site exactly as one with no payments, and only
        /// a booking made through its test link is asked to pay, with a test card. Always true in a site's
        /// sandbox, where everyone pays with a test card: that is what it is for.
        /// </summary>
        public bool Live => Available && (InSandbox || PaymentsModes.IsLive(Tenant.PaymentsMode));

        /// <summary>
        /// The platform's sandbox, when it and its practice account are both set up. A gateway that says it
        /// takes real money is never the sandbox, whatever it was registered as.
        /// </summary>
        private IPaymentGateway? Sandbox =>
            gateways?.Sandbox is { IsConfigured: true, IsLive: false } sandbox && options.Value.PracticeAccountId != null ? sandbox : null;

        /// <summary>
        /// New test payments can be made on this site: its payments are in sandbox, and the platform's
        /// sandbox is set up. Never true on a live site, so nobody books a test on one by holding an old link.
        /// </summary>
        public bool CanTest => Available && !InSandbox && !PaymentsModes.IsLive(Tenant.PaymentsMode) && Sandbox != null;

        /// <summary>
        /// The door a payment goes through: the sandbox for a test, the platform's own key for everything
        /// else. A test with no sandbox to go to gets one that refuses everything, never the real one.
        /// </summary>
        public IPaymentGateway Gateway(bool test) => test || InSandbox ? Sandbox ?? NoPaymentGateway.Instance : gateway;

        /// <summary>
        /// The door a payment that was already started can be asked about through: the one it was made on,
        /// and only while that one still runs on the same kind of key. Null otherwise: the payment is then
        /// left alone, never asked about with the wrong key.
        /// </summary>
        /// <param name="isLive">What the payment's own record says about the key that made it</param>
        public IPaymentGateway? GatewayFor(bool test, bool isLive)
        {
            var door = Gateway(test);
            return door.IsConfigured && door.IsLive == isLive ? door : null;
        }

        /// <summary>
        /// The platform's practice account, which every site's test payments are made on. Never saved and
        /// never a site's own: it is only how a test payment says where it goes. Null with no sandbox.
        /// </summary>
        public PaymentAccount? PracticeAccount() => Sandbox == null ? null : new PaymentAccount
        {
            StripeAccountId = options.Value.PracticeAccountId!,
            IsLive = false,
            CanTakePayments = true,
            ReadyAt = timeProvider.GetUtcNow(),
        };

        /// <summary>The account a payment goes to: the practice account for a test, the site's own for everything else</summary>
        public async Task<PaymentAccount?> AccountAsync(bool test, CancellationToken cancellationToken) =>
            test ? PracticeAccount() : await FindAccountAsync(cancellationToken);

        /// <summary>Whether an account id is the practice account's: it is then nobody's own, and is never checked, refreshed or saved</summary>
        public bool IsPractice(string? stripeAccountId) =>
            options.Value.PracticeAccountId is { } practice && string.Equals(practice, stripeAccountId, StringComparison.Ordinal);

        public void EnsureAvailable()
        {
            if (!Available)
            {
                throw new CustomValidationException([new ValidationFailure("Payments", "Payments aren't available for this site yet.")]);
            }
        }

        /// <summary>
        /// The site's own account, for the kind of key the platform itself is running on. An account made
        /// with a sandbox key is never used with a live one, and the other way round.
        /// </summary>
        public Task<PaymentAccount?> FindOwnAccountAsync(CancellationToken cancellationToken)
        {
            var live = !InSandbox && gateway.IsLive;
            return context.PaymentAccounts.FirstOrDefaultAsync(a => a.IsLive == live, cancellationToken);
        }

        /// <summary>
        /// The account the site's payments go to: its own. In a site's sandbox that is the owner's own Stripe
        /// sandbox account when they have connected one and it works, and the practice account until then, so a
        /// sandbox can take a test payment from its first minute.
        /// </summary>
        public async Task<PaymentAccount?> FindAccountAsync(CancellationToken cancellationToken)
        {
            var own = await FindOwnAccountAsync(cancellationToken);
            return !InSandbox || own is { DisconnectedAt: null, CanTakePayments: true } ? own : PracticeAccount();
        }

        public PaymentConnectionModel Model(PaymentAccount? account)
        {
            if (!Available)
            {
                return PaymentConnectionModel.Unavailable;
            }

            var testMode = InSandbox || !gateway.IsLive;
            var mode = InSandbox ? PaymentsModes.Live : PaymentsModes.Normalize(Tenant.PaymentsMode);
            var asked = mode == PaymentsModes.Live ? null : Tenant.PaymentsLiveRequestedAt;
            if (account == null || account.DisconnectedAt != null)
            {
                return new PaymentConnectionModel(true, PaymentConnectionStates.NotConnected, false, testMode, null, mode, CanTest, asked) { InSandbox = InSandbox };
            }

            var state = account.CanTakePayments ? PaymentConnectionStates.Ready
                : account.ReadyAt != null ? PaymentConnectionStates.Restricted
                : PaymentConnectionStates.SetupIncomplete;
            return new PaymentConnectionModel(true, state, account.NeedsInformation, testMode, account.LastCheckedAt, mode, CanTest, asked) { InSandbox = InSandbox };
        }

        /// <summary>
        /// Asks Stripe what the account can do and keeps the answer. Returns false when Stripe no longer has
        /// the account (closed by its owner, or cut loose from the platform): it is then marked disconnected.
        /// </summary>
        public async Task<bool> RefreshAsync(PaymentAccount account, CancellationToken cancellationToken)
        {
            // The practice account is nobody's own: there is nothing to check, and nothing to save
            if (IsPractice(account.StripeAccountId))
            {
                return true;
            }

            var status = await gateway.GetAccountAsync(account.StripeAccountId, cancellationToken);
            var now = timeProvider.GetUtcNow();

            account.LastCheckedAt = now;
            if (status == null)
            {
                account.CanTakePayments = false;
                account.DisconnectedAt ??= now;
            }
            else
            {
                account.CanTakePayments = status.CanTakePayments;
                account.NeedsInformation = status.NeedsInformation;
                if (status.CanTakePayments)
                {
                    account.ReadyAt ??= now;
                }
            }

            await context.SaveChangesAsync(cancellationToken);
            return status != null;
        }
    }

    /// <summary>
    /// The connection as last known, without asking Stripe. Anyone who manages the site may see it.
    /// </summary>
    [Authorize(Policy = PolicyNames.PhotoRead)]
    public record GetPaymentConnectionQuery : IRequest<PaymentConnectionModel>;

    public class GetPaymentConnectionQueryHandler(PaymentConnections connections) : IRequestHandler<GetPaymentConnectionQuery, PaymentConnectionModel>
    {
        public async Task<PaymentConnectionModel> Handle(GetPaymentConnectionQuery request, CancellationToken cancellationToken) =>
            connections.Available
                ? connections.Model(await connections.FindOwnAccountAsync(cancellationToken))
                : PaymentConnectionModel.Unavailable;
    }

    /// <summary>
    /// Asks Stripe where the account stands now. Sent when the owner comes back from Stripe, whose return
    /// says nothing about whether they finished. If Stripe can't be reached, what was last known is returned.
    /// </summary>
    [Authorize(Policy = PolicyNames.MemberWrite)]
    public record CheckPaymentConnectionCommand : IRequest<PaymentConnectionModel>;

    public class CheckPaymentConnectionCommandHandler(PaymentConnections connections, ILogger<CheckPaymentConnectionCommandHandler> logger)
        : IRequestHandler<CheckPaymentConnectionCommand, PaymentConnectionModel>
    {
        public async Task<PaymentConnectionModel> Handle(CheckPaymentConnectionCommand request, CancellationToken cancellationToken)
        {
            if (!connections.Available)
            {
                return PaymentConnectionModel.Unavailable;
            }

            var account = await connections.FindOwnAccountAsync(cancellationToken);
            if (account is { DisconnectedAt: null })
            {
                try
                {
                    await connections.RefreshAsync(account, cancellationToken);
                }
                catch (PaymentGatewayException ex)
                {
                    logger.LogWarning(ex, "The payment account of {Tenant} couldn't be checked", connections.Tenant.Identifier);
                }
            }

            return connections.Model(account);
        }
    }

    /// <summary>
    /// The Connect button, and "finish setting up": makes the site's Stripe account if it has none, and
    /// returns a fresh address at Stripe for its owner to go to. Only an owner may send it, because whoever
    /// completes Stripe's onboarding is the one the site's money is paid to.
    /// </summary>
    [Authorize(Policy = PolicyNames.MemberWrite)]
    public record StartPaymentConnectionCommand : IRequest<PaymentOnboardingModel>;

    public class StartPaymentConnectionCommandHandler(ElysianContext context, PaymentConnections connections, IPaymentGateway gateway,
        IOptions<StripeSettings> options, ILogger<StartPaymentConnectionCommandHandler> logger)
        : IRequestHandler<StartPaymentConnectionCommand, PaymentOnboardingModel>
    {
        /// <summary>What the admin app's Integrations page is told when Stripe sends the owner back</summary>
        public const string ReturnedQuery = "open=payments&stripe=return";

        /// <summary>...and when the address had expired, so the page asks for a new one and goes straight back</summary>
        public const string ExpiredQuery = "open=payments&stripe=refresh";

        public async Task<PaymentOnboardingModel> Handle(StartPaymentConnectionCommand request, CancellationToken cancellationToken)
        {
            connections.EnsureAvailable();
            var tenant = connections.Tenant;

            try
            {
                var account = await connections.FindOwnAccountAsync(cancellationToken);
                if (account == null)
                {
                    // Saved before anything else happens, so a link that fails doesn't leave an account
                    // nobody knows about, to be made again on the next click
                    account = new PaymentAccount
                    {
                        StripeAccountId = await gateway.CreateAccountAsync(
                            new NewPaymentAccount(tenant.Identifier!, tenant.Name ?? tenant.Identifier!, await ContactEmailAsync(cancellationToken)),
                            cancellationToken),
                        IsLive = gateway.IsLive,
                    };
                    context.PaymentAccounts.Add(account);
                    await context.SaveChangesAsync(cancellationToken);
                    logger.LogInformation("Made a payment account for {Tenant}", tenant.Identifier);
                }
                else if (account.DisconnectedAt != null)
                {
                    // Connecting again picks the same account back up, if Stripe still has it
                    account.DisconnectedAt = null;
                    if (!await connections.RefreshAsync(account, cancellationToken))
                    {
                        throw new CustomValidationException([new ValidationFailure("Payments",
                            "The Stripe account this site used before has been closed. Please contact support to connect a new one.")]);
                    }
                }

                var page = $"{options.Value.AdminAppUrl.TrimEnd('/')}/s/{Uri.EscapeDataString(tenant.Identifier!)}/integrations";
                var url = await gateway.CreateOnboardingLinkAsync(account.StripeAccountId, $"{page}?{ReturnedQuery}", $"{page}?{ExpiredQuery}",
                    cancellationToken);
                return new PaymentOnboardingModel(url);
            }
            catch (PaymentGatewayException ex)
            {
                logger.LogError(ex, "Connecting payments failed for {Tenant}", tenant.Identifier);
                throw new CustomValidationException([new ValidationFailure("Payments",
                    "Stripe couldn't be reached just now. Please try again in a few minutes.")]);
            }
        }

        /// <summary>
        /// The address the site's owner confirmed, to start Stripe's form with. They can change it there.
        /// </summary>
        private async Task<string?> ContactEmailAsync(CancellationToken cancellationToken) =>
            await context.TenantContactEmails.AsNoTracking().Where(c => c.VerifiedAt != null).Select(c => c.Email).FirstOrDefaultAsync(cancellationToken);
    }

    /// <summary>
    /// Stops the site using its payment account. The account is the owner's and stays open at Stripe, with
    /// its payments and payouts; connecting again picks it back up.
    /// </summary>
    [Authorize(Policy = PolicyNames.MemberWrite)]
    public record DisconnectPaymentsCommand : IRequest<PaymentConnectionModel>;

    public class DisconnectPaymentsCommandHandler(ElysianContext context, PaymentConnections connections, TimeProvider timeProvider,
        IMemoryCache cache, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor,
        ILogger<DisconnectPaymentsCommandHandler> logger) : IRequestHandler<DisconnectPaymentsCommand, PaymentConnectionModel>
    {
        public async Task<PaymentConnectionModel> Handle(DisconnectPaymentsCommand request, CancellationToken cancellationToken)
        {
            connections.EnsureAvailable();

            var account = await connections.FindOwnAccountAsync(cancellationToken);
            if (account is { DisconnectedAt: null })
            {
                account.DisconnectedAt = timeProvider.GetUtcNow();
                await context.SaveChangesAsync(cancellationToken);
                logger.LogInformation("{Tenant} stopped using its payment account", connections.Tenant.Identifier);

                if (connections.InSandbox)
                {
                    // Nothing stops: test payments go back to the practice account
                    return connections.Model(account);
                }

                // Connecting again later must not quietly start charging clients: deposits are switched on again by hand
                await BookingSettingsWriter.WriteAsync(context, cache, multiTenantContextAccessor,
                    new Dictionary<string, JToken> { [nameof(BookingSettings.DepositMode)] = BookingDepositModes.Off },
                    "This site's booking settings can't be read, so deposits couldn't be switched off.", cancellationToken);
            }

            return connections.Model(account);
        }
    }
}
