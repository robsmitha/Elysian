using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Services.Edgar
{
    /// <summary>
    /// Sets the User-Agent the SEC requires as the request leaves, and sends it only to the SEC's own hosts over
    /// https: it carries a contact email. Without one set, nothing is sent (the SEC would refuse it anyway).
    /// </summary>
    public class EdgarUserAgentHandler(IOptions<EdgarSettings> settings) : DelegatingHandler
    {
        public static readonly IReadOnlySet<string> Hosts = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "www.sec.gov", "data.sec.gov" };

        /// <summary>
        /// A name and an email, as the SEC asks. An unresolved Key Vault reference (the secret not made yet) is the
        /// reference text itself, which must never go out.
        /// </summary>
        public static bool IsContact([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? userAgent) =>
            !string.IsNullOrEmpty(userAgent) && userAgent.Length <= 200
            && !userAgent.StartsWith("@Microsoft.KeyVault", StringComparison.OrdinalIgnoreCase)
            && userAgent.Split(' ', StringSplitOptions.RemoveEmptyEntries) is { Length: >= 2 } words
            && words.Any(w => w.IndexOf('@') > 0 && w.IndexOf('.', w.IndexOf('@')) > w.IndexOf('@') + 1)
            && userAgent.All(c => c >= ' ' && c < 127);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var userAgent = settings.Value.UserAgent?.Trim();
            if (!IsContact(userAgent))
            {
                throw new EdgarRefusedException("The SEC contact isn't set, or isn't a name and an email (EdgarSettings:UserAgent).");
            }
            if (request.RequestUri is not { Scheme: "https" } uri || !Hosts.Contains(uri.Host))
            {
                throw new EdgarRefusedException("A filings request was going somewhere other than the SEC; it wasn't sent.");
            }
            request.Headers.Remove("User-Agent");
            request.Headers.TryAddWithoutValidation("User-Agent", userAgent);
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>The handler's own refusals: their messages are ours and carry no contact</summary>
    public class EdgarRefusedException(string message) : InvalidOperationException(message);
}
