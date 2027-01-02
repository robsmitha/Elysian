using Elysian.Application.Exceptions;
using Elysian.Application.Interfaces;
using Elysian.Domain.Platforms;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Platform.Commands
{
    /// <summary>
    /// Switches a site's payments between sandbox and live. It is about payments only: the site is public
    /// either way.
    ///
    /// To live: the site's visitors are asked for payments from the next request on, into the owner's own
    /// Stripe account. Refused until that account can take a payment, because a live site with no account
    /// would quietly take none. Everything made while testing is then removed and the owner is told, by a
    /// job queued for the site.
    ///
    /// Back to sandbox: the site's visitors stop being asked at once. Real payments already made stay as
    /// they are and are still followed (refunds, a deposit to give back); nothing is removed.
    /// </summary>
    /// <param name="Mode">One of <see cref="PaymentsModes"/></param>
    [RequiresPlatformAdmin]
    public record SetTenantPaymentsModeCommand(string? Identifier, string? Mode) : IRequest;

    public class SetTenantPaymentsModeCommandValidator : AbstractValidator<SetTenantPaymentsModeCommand>
    {
        public SetTenantPaymentsModeCommandValidator()
        {
            RuleFor(v => v.Identifier).NotEmpty().WithMessage("Choose a site.");
            RuleFor(v => v.Mode).Must(m => Mode(m) != null).WithMessage("Choose sandbox or live.");
        }

        public static string? Mode(string? mode) =>
            new[] { PaymentsModes.Sandbox, PaymentsModes.Live }.FirstOrDefault(m => string.Equals(m, mode?.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public class SetTenantPaymentsModeCommandHandler(PlatformContext platform, IPaymentGateway gateway, IClaimsPrincipalAccessor claimsPrincipalAccessor,
        TimeProvider timeProvider, ITenantJobQueue? jobs = null, ILogger<SetTenantPaymentsModeCommandHandler>? logger = null)
        : IRequestHandler<SetTenantPaymentsModeCommand>
    {
        public const string NotReady = "This site's own Stripe account can't take a payment yet, so its visitors would have no way to pay. Its owner connects it and finishes setting it up under Integrations first.";

        public async Task Handle(SetTenantPaymentsModeCommand request, CancellationToken cancellationToken)
        {
            var identifier = TenantIdentifiers.Normalize(request.Identifier);
            var tenant = await platform.Tenants.FirstOrDefaultAsync(t => t.Identifier == identifier && t.SandboxOf == null, cancellationToken)
                ?? throw new NotFoundException("Site", identifier);
            if (tenant.Status == TenantStatusNames.Deleting)
            {
                throw new ConflictException("This site is being deleted, so its payments can't be changed.");
            }

            var mode = SetTenantPaymentsModeCommandValidator.Mode(request.Mode)!;
            if (mode == PaymentsModes.Normalize(tenant.PaymentsMode))
            {
                return;
            }

            if (mode == PaymentsModes.Live)
            {
                // The site's own account, of the kind the platform's key can use, connected and able to take a payment
                var live = gateway.IsLive;
                var ready = gateway.IsConfigured && await platform.PaymentAccounts.AsNoTracking()
                    .AnyAsync(a => a.TenantId == tenant.Id && a.IsLive == live && a.DisconnectedAt == null && a.CanTakePayments, cancellationToken);
                if (!ready)
                {
                    throw new ConflictException(NotReady);
                }
            }

            tenant.PaymentsMode = mode;
            tenant.PaymentsModeChangedAt = timeProvider.GetUtcNow();
            tenant.PaymentsModeChangedBy = claimsPrincipalAccessor.UserId ?? "system";
            if (mode == PaymentsModes.Live)
            {
                tenant.PaymentsLiveRequestedAt = null;
            }
            await platform.SaveChangesAsync(cancellationToken);
            logger?.LogInformation("Payments on {Tenant} were switched to {Mode}", identifier, mode);

            if (mode == PaymentsModes.Live && jobs != null)
            {
                try
                {
                    // Clears out what was made while testing, and tells the owner
                    await jobs.EnqueueAsync(new TenantJobMessage(identifier, TenantJobCatalog.PaymentsWentLive), cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // The switch stands. Tests left behind are still marked as tests, and can be removed from the admin app.
                    logger?.LogError(ex, "Payments on {Tenant} went live, and the job that clears its tests couldn't be queued", identifier);
                }
            }
        }
    }
}
