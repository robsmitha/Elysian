using System.Net.Http.Headers;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Services.CongressTrades
{
    /// <summary>
    /// Puts Bargo's key on every request as Authorization: Bearer. Bargo also accepts it as ?token= in the URL, but
    /// a URL ends up in logs and telemetry, so a request that carries a key in its address is refused rather than
    /// sent. The key only goes to www.bargo.ai over https, whatever BaseUrl says.
    /// </summary>
    public class BargoKeyHandler(IOptions<BargoSettings> settings) : DelegatingHandler
    {
        public const string Host = "www.bargo.ai";

        private static readonly string[] KeyParameters = ["token=", "api_key=", "apikey=", "key="];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = settings.Value.ApiKey;
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new BargoKeyException("The congressional trades key isn't set (BargoSettings:ApiKey).");
            }
            if (request.RequestUri is not { Scheme: "https" } uri || !string.Equals(uri.Host, Host, StringComparison.OrdinalIgnoreCase))
            {
                throw new BargoKeyException("A congressional trades request was going somewhere other than Bargo's address; the key wasn't sent.");
            }
            if (KeyParameters.Any(p => uri.Query.Contains(p, StringComparison.OrdinalIgnoreCase)))
            {
                throw new BargoKeyException("A congressional trades request carried a key in the URL; it goes in the header only.");
            }
            if (request.Headers.Authorization != null || request.Headers.Contains("X-Api-Key"))
            {
                throw new BargoKeyException("A congressional trades request already carried a key; only this handler adds it.");
            }

            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>The handler's own refusals: their messages are ours and carry no key</summary>
    public class BargoKeyException(string message) : InvalidOperationException(message);
}
