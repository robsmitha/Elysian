using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Services
{
    /// <summary>
    /// The platform's own Stripe key and, beside it, its sandbox key. The sandbox is made only from a key
    /// Stripe itself marks as one ("sk_test_...", "rk_test_..."): anything else in that setting (a live key
    /// pasted by mistake, a Key Vault reference that didn't resolve) is treated as no sandbox at all, so a
    /// test payment can never reach a real card.
    ///
    /// Where the platform's own key is already a sandbox key (a developer's machine) and no other is given,
    /// that key is the sandbox too: everything there is practice already, and one setting fewer has to match.
    /// </summary>
    public class StripePaymentGateways : IPaymentGateways
    {
        public StripePaymentGateways(IPaymentGateway own, IOptions<StripeSettings> options, ILogger<StripePaymentGateways> logger)
        {
            Own = own;
            var settings = options.Value;
            if (string.IsNullOrWhiteSpace(settings.SandboxSecretKey))
            {
                Sandbox = own is { IsConfigured: true, IsLive: false } ? own : null;
                return;
            }

            if (!settings.SandboxKeyIsSafe)
            {
                // Never the key itself: only that what was given isn't one
                logger.LogError("Stripe:SandboxSecretKey is set but is not a sandbox key, so test payments are switched off");
                return;
            }

            Sandbox = StripePaymentGateway.ForSandbox(settings);
        }

        public IPaymentGateway Own { get; }

        public IPaymentGateway? Sandbox { get; }
    }
}
