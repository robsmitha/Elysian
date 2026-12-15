using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Services.Economy
{
    /// <summary>
    /// Adds FRED's key to the URL as the very last step before a request leaves: the one place a key goes in a URL
    /// (FRED's version 1 has no other way; see docs/investments-data-plan.md, Phase 6). Everything before this
    /// handler, and every log line, sees the URL without it. The key only goes to api.stlouisfed.org over https, so
    /// a wrong BaseUrl can't send it anywhere else.
    /// </summary>
    public class FredKeyHandler(IOptions<FredSettings> settings) : DelegatingHandler
    {
        public const string Host = "api.stlouisfed.org";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = settings.Value.ApiKey;
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new FredKeyException("The economy data key isn't set (FredSettings:ApiKey).");
            }
            if (request.RequestUri is not { Scheme: "https", Host: Host } uri)
            {
                throw new FredKeyException("An economy data request was going somewhere other than FRED's address; the key wasn't sent.");
            }
            if (uri.Query.Contains("api_key=", StringComparison.OrdinalIgnoreCase))
            {
                throw new FredKeyException("An economy data request already carried a key; only this handler adds it.");
            }

            var keyless = uri;
            request.RequestUri = new Uri(uri + (uri.Query.Length > 0 ? "&" : "?") + "api_key=" + Uri.EscapeDataString(key));
            try
            {
                return await base.SendAsync(request, cancellationToken);
            }
            finally
            {
                // Whatever reads the request afterwards (the response's RequestMessage) sees it without the key
                request.RequestUri = keyless;
            }
        }
    }

    /// <summary>The handler's own refusals: their messages are ours and carry no key</summary>
    public class FredKeyException(string message) : InvalidOperationException(message);
}
