using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Services.CongressTrades
{
    /// <summary>
    /// Puts a provider's key in a request header as the request leaves, only for the provider's own host over https.
    /// A request that already carries a key, in a header or in its address, is refused rather than sent.
    /// </summary>
    public abstract class HeaderKeyHandler : DelegatingHandler
    {
        private static readonly string[] KeyParameters = ["api_key=", "apikey=", "token=", "key="];

        protected abstract string Host { get; }
        protected abstract string What { get; }
        protected abstract string? Key { get; }

        /// <summary>Whether a request may go without a key (a source that serves anyone, more slowly)</summary>
        protected virtual bool KeyOptional => false;

        protected abstract void Add(HttpRequestMessage request, string key);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri is not { Scheme: "https" } uri || !string.Equals(uri.Host, Host, StringComparison.OrdinalIgnoreCase))
            {
                throw new SourceKeyException($"A {What} request was going somewhere other than its own address; the key wasn't sent.");
            }
            if (KeyParameters.Any(p => uri.Query.Contains(p, StringComparison.OrdinalIgnoreCase)))
            {
                throw new SourceKeyException($"A {What} request carried a key in its address; it goes in a header only.");
            }
            if (request.Headers.Authorization != null || request.Headers.Contains("X-Api-Key"))
            {
                throw new SourceKeyException($"A {What} request already carried a key; only this handler adds it.");
            }

            if (!string.IsNullOrWhiteSpace(Key))
            {
                Add(request, Key);
            }
            else if (!KeyOptional)
            {
                throw new SourceKeyException($"The {What} key isn't set.");
            }
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>Congress.gov: the key as X-Api-Key (api.data.gov's header), never as ?api_key=</summary>
    public class CongressGovKeyHandler(IOptions<CongressGovSettings> settings) : HeaderKeyHandler
    {
        protected override string Host => "api.congress.gov";
        protected override string What => "Congress.gov";
        protected override string? Key => settings.Value.ApiKey;
        protected override void Add(HttpRequestMessage request, string key) => request.Headers.Add("X-Api-Key", key);
    }

    /// <summary>LDA.gov: the key as "Authorization: Token …". LDA serves anyone, so a missing key only means its lower limit.</summary>
    public class LdaKeyHandler(IOptions<LdaSettings> settings) : HeaderKeyHandler
    {
        protected override string Host => "lda.gov";
        protected override string What => "LDA.gov";
        protected override string? Key => settings.Value.ApiKey;
        protected override bool KeyOptional => true;
        protected override void Add(HttpRequestMessage request, string key) =>
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Token", key);
    }

    /// <summary>A handler's own refusals: their messages are ours and carry no key</summary>
    public class SourceKeyException(string message) : InvalidOperationException(message);
}
