namespace Elysian.Application.Interfaces
{
    public interface IEmailService
    {
        /// <summary>
        /// Sends from <see cref="OutgoingEmail.From"/>, or the configured sender address when that's empty. Callers are responsible for HTML-encoding
        /// any untrusted values placed in <see cref="OutgoingEmail.HtmlBody"/>.
        /// </summary>
        /// <returns>The provider's id for the email, to find it by later; null when it went to the local mailbox</returns>
        Task<string?> SendAsync(OutgoingEmail email, CancellationToken cancellationToken = default);
    }

    /// <param name="From">Overrides the configured sender; must be on a domain verified with the email provider</param>
    public record OutgoingEmail(string To, string Subject, string HtmlBody, string TextBody, string? ReplyTo = null, string? From = null)
    {
        /// <summary>
        /// Extra headers, such as List-Unsubscribe on an email to a mailing list. Names and values are the
        /// caller's own, never text someone typed.
        /// </summary>
        public IReadOnlyDictionary<string, string>? Headers { get; init; }
    }
}
