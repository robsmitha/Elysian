using System.Net.Http.Headers;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Services.Market
{
    /// <summary>
    /// Puts the API key on every Massive request as Authorization: Bearer. Massive also accepts it as an ?apiKey=
    /// query parameter, but a URL ends up in logs and telemetry, so a request that carries one is refused rather
    /// than sent. The key only goes to the configured host over https.
    /// </summary>
    public class MassiveTokenHandler(IOptions<MassiveSettings> settings) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = settings.Value.ApiKey;
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new MassiveKeyException("The price history key isn't set (MassiveSettings:ApiKey).");
            }
            if (request.RequestUri?.Query.Contains("apikey=", StringComparison.OrdinalIgnoreCase) == true)
            {
                throw new MassiveKeyException("A price history request carried its key in the URL; it goes in the header only.");
            }
            var allowed = new Uri(settings.Value.BaseUrl);
            if (request.RequestUri is not { Scheme: "https" } uri || !string.Equals(uri.Host, allowed.Host, StringComparison.OrdinalIgnoreCase))
            {
                throw new MassiveKeyException("A price history request was going somewhere other than Massive's address; the key wasn't sent.");
            }

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>The handler's own refusals: their messages are ours and carry no key or symbol</summary>
    public class MassiveKeyException(string message) : InvalidOperationException(message);
}
