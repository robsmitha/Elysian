namespace Elysian.Application.Interfaces
{
    /// <summary>
    /// The payment provider, as the platform uses it: one platform account, and under it an account for each
    /// tenant that takes payments. Calls fail with <see cref="PaymentGatewayException"/>.
    /// </summary>
    public interface IPaymentGateway
    {
        /// <summary>
        /// False when the platform has no key: nothing below may be called
        /// </summary>
        bool IsConfigured { get; }

        /// <summary>
        /// False when the platform is running with a sandbox or test key
        /// </summary>
        bool IsLive { get; }

        /// <summary>
        /// Makes the tenant's account and returns its id. The account can do nothing until its owner has been
        /// through onboarding. Each call makes a new account: the caller keeps the id and never asks twice.
        /// </summary>
        Task<string> CreateAccountAsync(NewPaymentAccount account, CancellationToken cancellationToken = default);

        /// <summary>
        /// A single-use address at the provider where the account's owner gives what is still needed. It
        /// works once and for a few minutes: make a new one each time.
        /// </summary>
        /// <param name="returnUrl">Where they are sent when they finish or leave. It says nothing about whether they finished.</param>
        /// <param name="refreshUrl">Where they are sent when the address has expired or was already used</param>
        Task<string> CreateOnboardingLinkAsync(string accountId, string returnUrl, string refreshUrl,
            CancellationToken cancellationToken = default);

        /// <summary>
        /// What the account can do right now. Null when the provider has no such account under this platform.
        /// </summary>
        Task<PaymentAccountStatus?> GetAccountAsync(string accountId, CancellationToken cancellationToken = default);
    }

    /// <param name="TenantIdentifier">Stored on the account, so it can be traced back from the provider's dashboard</param>
    /// <param name="DisplayName">The business's name, as the platform knows it. The owner can change it during onboarding.</param>
    public record NewPaymentAccount(string TenantIdentifier, string DisplayName, string? ContactEmail);

    /// <param name="CanTakePayments">Card payments are active</param>
    /// <param name="NeedsInformation">Something is due from the owner now, or overdue</param>
    public record PaymentAccountStatus(bool CanTakePayments, bool NeedsInformation);

    /// <summary>
    /// The provider refused a call or couldn't be reached. The message is for logs, never for a visitor.
    /// </summary>
    public class PaymentGatewayException(string message, Exception? innerException = null) : Exception(message, innerException);
}
