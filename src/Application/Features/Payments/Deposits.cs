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
    public record DepositPlan(PaymentAccount Account, int AmountCents);

    /// <summary>
    /// What a site asks for online right now
    /// </summary>
    /// <param name="Mode"><see cref="BookingDepositModes.Required"/> or <see cref="BookingDepositModes.AfterApproval"/></param>
    /// <param name="SiteCents">The site's amount; a session may have its own</param>
    public record ActiveDeposit(string Mode, int SiteCents);

    /// <summary>
    /// Whether a site takes a deposit online, and how much.
    ///
    /// Every question here is asked for the public or for a preview. A site that is offered payments but not
    /// yet live answers "none" to the public, whatever its owner has set; a preview (a visitor holding the
    /// site's preview key, or a booking that was made by one) gets the answer the public will get once the
    /// site is live.
    /// </summary>
    public class Deposits(PaymentConnections connections, ITenantSettings<BookingSettings> settings)
    {
        /// <summary>The site's visitors are asked for deposits</summary>
        public bool Live => connections.Live;

        /// <summary>
        /// Whether this is the key of the site's preview link. Never true on a site that isn't offered
        /// payments, or has no link.
        /// </summary>
        public bool Opens(string? previewKey)
        {
            var stored = settings.Value.PaymentsPreviewKeyHash;
            if (!connections.Available || string.IsNullOrWhiteSpace(stored) || !BookingLinkTokens.IsWellFormed(previewKey))
            {
                return false;
            }

            return CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(BookingLinkTokens.Hash(previewKey!)), Encoding.ASCII.GetBytes(stored.Trim().ToLowerInvariant()));
        }

        /// <summary>
        /// The deposit a booking of this session pays to book, or null when none is: deposits aren't required
        /// to book, the site isn't offered payments, or its account can't take one right now. A booking then
        /// goes through as a request, as it always has.
        /// </summary>
        /// <param name="price">The session's price in dollars</param>
        /// <param name="sessionDepositCents">The session's own deposit, when it has one</param>
        /// <param name="preview">Asked for a preview, not for the public</param>
        public Task<DepositPlan?> PlanAsync(decimal? price, bool isPriceFrom, int? sessionDepositCents, bool preview, CancellationToken cancellationToken) =>
            ModeFor(preview) == BookingDepositModes.Required ? PlanForAsync(price, isPriceFrom, sessionDepositCents, cancellationToken) : Task.FromResult<DepositPlan?>(null);

        /// <summary>
        /// The deposit a client is sent a link to pay once the photographer approves, in either mode: a
        /// request on a site that takes a deposit to book (one whose deposit couldn't be taken) can be
        /// approved the same way. Null when deposits are off or can't be taken right now.
        /// </summary>
        /// <param name="preview">The booking was made through the preview link</param>
        public Task<DepositPlan?> PlanForApprovalAsync(decimal? price, bool isPriceFrom, int? sessionDepositCents, bool preview, CancellationToken cancellationToken) =>
            ModeFor(preview) != BookingDepositModes.Off ? PlanForAsync(price, isPriceFrom, sessionDepositCents, cancellationToken) : Task.FromResult<DepositPlan?>(null);

        private async Task<DepositPlan?> PlanForAsync(decimal? price, bool isPriceFrom, int? sessionDepositCents, CancellationToken cancellationToken)
        {
            if (Amount(settings.Value.DepositCents, price, isPriceFrom, sessionDepositCents) is not int amount)
            {
                return null;
            }

            var account = await connections.FindAccountAsync(cancellationToken);
            return account is { DisconnectedAt: null, CanTakePayments: true } ? new DepositPlan(account, amount) : null;
        }

        /// <summary>
        /// What the site asks for online right now; null when nothing is. For telling visitors what to
        /// expect, so anything that goes wrong reading it is "none" and never an error.
        /// </summary>
        /// <param name="preview">Asked for a preview, not for the public</param>
        public async Task<ActiveDeposit?> ActiveAsync(bool preview, CancellationToken cancellationToken)
        {
            var mode = ModeFor(preview);
            if (mode == BookingDepositModes.Off)
            {
                return null;
            }

            try
            {
                var account = await connections.FindAccountAsync(cancellationToken);
                return account is { DisconnectedAt: null, CanTakePayments: true } ? new ActiveDeposit(mode, settings.Value.DepositCents) : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                return null;
            }
        }

        /// <summary>
        /// How deposits work, as one of <see cref="BookingDepositModes"/>: what the owner has set, on a live
        /// site or for a preview. <see cref="BookingDepositModes.Off"/> on a site that isn't offered
        /// payments, and for the public of one that isn't live yet.
        /// </summary>
        public string ModeFor(bool preview) => connections.Available && (connections.Live || preview)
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
    /// <param name="IsLive">The site's visitors are asked for deposits. False: these settings are kept and only a preview uses them.</param>
    /// <param name="HasPreviewLink">A preview link has been made for the site. The link itself is shown once, when it is made.</param>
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
    /// Makes the site's payments preview link: the site's booking page with a key in its address. Whoever
    /// opens it sees and books with deposits as the owner has them set; everyone else sees the site as it
    /// was. A link made before stops working, so making a new one is also how an old one is taken back.
    /// Only an owner may: a booking made through it can be charged a deposit.
    /// </summary>
    [Authorize(Policy = PolicyNames.MemberWrite)]
    public record CreatePaymentsPreviewLinkCommand : IRequest<PaymentsPreviewLinkModel>;

    public class CreatePaymentsPreviewLinkCommandHandler(ElysianContext context, IMemoryCache cache, PaymentConnections connections,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor)
        : IRequestHandler<CreatePaymentsPreviewLinkCommand, PaymentsPreviewLinkModel>
    {
        public async Task<PaymentsPreviewLinkModel> Handle(CreatePaymentsPreviewLinkCommand request, CancellationToken cancellationToken)
        {
            connections.EnsureAvailable();

            var host = await context.TenantDomains.AsNoTracking()
                .Where(d => d.IsPrimary && d.Status == Domain.Platforms.TenantDomainStatuses.Active)
                .Select(d => d.Host)
                .FirstOrDefaultAsync(cancellationToken);
            var page = BookingLinks.SessionPage(host, BookingLinks.ListPath, string.Empty)
                ?? throw new CustomValidationException([new ValidationFailure("Payments", "This site has no address of its own yet, so there is nowhere for a preview link to lead.")]);

            var key = BookingLinkTokens.New();
            await BookingSettingsWriter.WriteAsync(context, cache, multiTenantContextAccessor,
                new Dictionary<string, JToken> { [nameof(BookingSettings.PaymentsPreviewKeyHash)] = BookingLinkTokens.Hash(key) },
                "This site's booking settings can't be read, so no link was made.", cancellationToken);

            return new PaymentsPreviewLinkModel($"{page}?{BookingLinks.PreviewParameter}={key}");
        }
    }
}
