using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Services.Market
{
    /// <summary>
    /// Puts the API key on every Finnhub request, in the X-Finnhub-Token header. Finnhub also accepts it as a
    /// ?token= query parameter, but a URL ends up in logs and telemetry, so a request that carries one is refused
    /// rather than sent.
    /// </summary>
    public class FinnhubTokenHandler(IOptions<FinnhubSettings> settings) : DelegatingHandler
    {
        public const string HeaderName = "X-Finnhub-Token";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var key = settings.Value.ApiKey;
            if (string.IsNullOrWhiteSpace(key))
            {
                throw new InvalidOperationException("The market data key isn't set (FinnhubSettings:ApiKey).");
            }
            if (request.RequestUri?.Query.Contains("token=", StringComparison.OrdinalIgnoreCase) == true)
            {
                throw new InvalidOperationException("A market data request carried its key in the URL; it goes in the header only.");
            }

            request.Headers.Remove(HeaderName);
            request.Headers.Add(HeaderName, key);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
