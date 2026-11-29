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
using Microsoft.Extensions.Caching.Memory;
using Newtonsoft.Json.Linq;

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
    public record DepositPlan(PaymentAccount Account, int AmountCents);

    /// <summary>
    /// Whether a site takes a deposit online, and how much
    /// </summary>
    public class Deposits(PaymentConnections connections, ITenantSettings<BookingSettings> settings)
    {
        /// <summary>
        /// The deposit a booking of this session pays, or null when none is taken online: deposits are off,
        /// the site isn't offered payments, or its account can't take one right now. A booking then goes
        /// through as a request, as it always has.
        /// </summary>
        /// <param name="price">The session's price in dollars</param>
        public async Task<DepositPlan?> PlanAsync(decimal? price, bool isPriceFrom, CancellationToken cancellationToken)
        {
            if (!Wanted || Amount(settings.Value.DepositCents, price, isPriceFrom) is not int amount)
            {
                return null;
            }

            var account = await connections.FindAccountAsync(cancellationToken);
            return account is { DisconnectedAt: null, CanTakePayments: true } ? new DepositPlan(account, amount) : null;
        }

        /// <summary>
        /// The site's deposit, when one is taken online right now; null when none is. For telling visitors
        /// what to expect, so anything that goes wrong reading it is "none" and never an error.
        /// </summary>
        public async Task<int?> ActiveAmountAsync(CancellationToken cancellationToken)
        {
            if (!Wanted)
            {
                return null;
            }

            try
            {
                var account = await connections.FindAccountAsync(cancellationToken);
                return account is { DisconnectedAt: null, CanTakePayments: true } ? settings.Value.DepositCents : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        /// <summary>The owner has switched deposits on, and the site is offered payments</summary>
        private bool Wanted =>
            string.Equals(settings.Value.DepositMode, BookingDepositModes.Required, StringComparison.OrdinalIgnoreCase) && connections.Available;

        /// <summary>
        /// What a session's deposit comes to: the site's amount, or the session's own price when that is
        /// fixed and lower. Null when there is nothing sensible to charge.
        /// </summary>
        public static int? Amount(int depositCents, decimal? price, bool isPriceFrom)
        {
            var amount = depositCents;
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
    public record DepositSettingsModel(string Mode, int AmountCents, int MinCents = DepositLimits.MinCents, int MaxCents = DepositLimits.MaxCents)
    {
        public static DepositSettingsModel From(BookingSettings settings) =>
            new(string.Equals(settings.DepositMode, BookingDepositModes.Required, StringComparison.OrdinalIgnoreCase)
                    ? BookingDepositModes.Required
                    : BookingDepositModes.Off,
                settings.DepositCents is >= DepositLimits.MinCents and <= DepositLimits.MaxCents ? settings.DepositCents : 0);
    }

    [Authorize(Policy = PolicyNames.PhotoRead)]
    public record GetDepositSettingsQuery : IRequest<DepositSettingsModel>;

    public class GetDepositSettingsQueryHandler(ITenantSettings<BookingSettings> settings) : IRequestHandler<GetDepositSettingsQuery, DepositSettingsModel>
    {
        public Task<DepositSettingsModel> Handle(GetDepositSettingsQuery request, CancellationToken cancellationToken) =>
            Task.FromResult(DepositSettingsModel.From(settings.Value));
    }

    /// <summary>
    /// Switches online deposits on or off and sets the amount. Only an owner may: it decides whether the
    /// site's clients are charged. Bookings already made are not touched.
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

            var required = string.Equals(request.Mode, BookingDepositModes.Required, StringComparison.OrdinalIgnoreCase);
            if (!required && !string.Equals(request.Mode, BookingDepositModes.Off, StringComparison.OrdinalIgnoreCase))
            {
                throw Invalid(nameof(request.Mode), "Choose whether a deposit is taken when a client books.");
            }

            var amountGiven = request.AmountCents is >= DepositLimits.MinCents and <= DepositLimits.MaxCents;
            if (required && !amountGiven)
            {
                throw Invalid(nameof(request.AmountCents), "Enter a deposit between $1 and $5,000.");
            }

            if (required)
            {
                var account = await connections.FindAccountAsync(cancellationToken);
                if (account is not { DisconnectedAt: null, CanTakePayments: true })
                {
                    throw Invalid("Payments", "Your Stripe account can't take payments yet. Finish setting it up first.");
                }
            }

            var values = new Dictionary<string, JToken>
            {
                [nameof(BookingSettings.DepositMode)] = required ? BookingDepositModes.Required : BookingDepositModes.Off,
            };
            if (amountGiven)
            {
                values[nameof(BookingSettings.DepositCents)] = request.AmountCents!.Value;
            }

            await BookingSettingsWriter.WriteAsync(context, cache, multiTenantContextAccessor, values,
                "This site's booking settings can't be read, so nothing was changed.", cancellationToken);

            var saved = TenantSettingsSection.Overlay(settings.Value, new JObject(values.Select(v => new JProperty(v.Key, v.Value))).ToString(), BookingSettings.SectionName);
            return DepositSettingsModel.From(saved);
        }

        private static CustomValidationException Invalid(string field, string message) => new([new ValidationFailure(field, message)]);
    }
}
