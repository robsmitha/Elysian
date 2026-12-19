using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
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
    public record PaymentConnectionModel(bool Available, string State, bool NeedsInformation, bool TestMode, DateTimeOffset? LastCheckedAt)
    {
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
    public class PaymentConnections(ElysianContext context, IPaymentGateway gateway, IOptions<StripeSettings> options,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider)
    {
        public ElysianTenantInfo Tenant => multiTenantContextAccessor.MultiTenantContext.TenantInfo!;

        public bool Available => gateway.IsConfigured && options.Value.Allows(Tenant.Identifier);

        /// <summary>
        /// The site's visitors are asked for deposits. False on a site that is offered payments and not
        /// switched on for the public yet: its owner can set everything up, and only a booking made through
        /// the preview link is treated as one that takes a deposit.
        /// </summary>
        public bool Live => gateway.IsConfigured && options.Value.AllowsLive(Tenant.Identifier);

        public void EnsureAvailable()
        {
            if (!Available)
            {
                throw new CustomValidationException([new ValidationFailure("Payments", "Payments aren't available for this site yet.")]);
            }
        }

        /// <summary>
        /// The site's account for the mode the platform is running in. An account made with a sandbox key is
        /// never used with a live one, and the other way round.
        /// </summary>
        public Task<PaymentAccount?> FindAccountAsync(CancellationToken cancellationToken) =>
            context.PaymentAccounts.FirstOrDefaultAsync(a => a.IsLive == gateway.IsLive, cancellationToken);

        public PaymentConnectionModel Model(PaymentAccount? account)
        {
            if (!Available)
            {
                return PaymentConnectionModel.Unavailable;
            }

            var testMode = !gateway.IsLive;
            if (account == null || account.DisconnectedAt != null)
            {
                return new PaymentConnectionModel(true, PaymentConnectionStates.NotConnected, false, testMode, null);
            }

            var state = account.CanTakePayments ? PaymentConnectionStates.Ready
                : account.ReadyAt != null ? PaymentConnectionStates.Restricted
                : PaymentConnectionStates.SetupIncomplete;
            return new PaymentConnectionModel(true, state, account.NeedsInformation, testMode, account.LastCheckedAt);
        }

        /// <summary>
        /// Asks Stripe what the account can do and keeps the answer. Returns false when Stripe no longer has
        /// the account (closed by its owner, or cut loose from the platform): it is then marked disconnected.
        /// </summary>
        public async Task<bool> RefreshAsync(PaymentAccount account, CancellationToken cancellationToken)
        {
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
                ? connections.Model(await connections.FindAccountAsync(cancellationToken))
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

            var account = await connections.FindAccountAsync(cancellationToken);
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
                var account = await connections.FindAccountAsync(cancellationToken);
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

            var account = await connections.FindAccountAsync(cancellationToken);
            if (account is { DisconnectedAt: null })
            {
                account.DisconnectedAt = timeProvider.GetUtcNow();
                await context.SaveChangesAsync(cancellationToken);
                logger.LogInformation("{Tenant} stopped using its payment account", connections.Tenant.Identifier);

                // Connecting again later must not quietly start charging clients: deposits are switched on again by hand
                await BookingSettingsWriter.WriteAsync(context, cache, multiTenantContextAccessor,
                    new Dictionary<string, JToken> { [nameof(BookingSettings.DepositMode)] = BookingDepositModes.Off },
                    "This site's booking settings can't be read, so deposits couldn't be switched off.", cancellationToken);
            }

            return connections.Model(account);
        }
    }
}
