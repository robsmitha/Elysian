using System.Text.RegularExpressions;

namespace Elysian.Domain.Platforms
{
    /// <summary>
    /// How a host reaches a tenant's site
    /// </summary>
    public static class TenantDomainKinds
    {
        /// <summary>The tenant's own name under a platform's domain, e.g. friend.example-platform.com</summary>
        public const string Subdomain = "subdomain";

        /// <summary>A domain of the tenant's own, attached to the Worker that serves the site</summary>
        public const string Custom = "custom";

        public static readonly IReadOnlyList<string> All = [Subdomain, Custom];

        public static string? Find(string? kind) =>
            All.FirstOrDefault(k => string.Equals(k, kind?.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public static class TenantDomainStatuses
    {
        /// <summary>Recorded, but not yet answering: DNS or the certificate is still being set up</summary>
        public const string Pending = "pending";

        /// <summary>Answering for the site</summary>
        public const string Active = "active";

        public static readonly IReadOnlyList<string> All = [Pending, Active];

        public static string? Find(string? status) =>
            All.FirstOrDefault(s => string.Equals(s, status?.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// A tenant's host is stored once, in one spelling, so a lookup by the host of a request can be an exact
    /// match. It is a bare DNS name: never a URL, never with a port, and never an address the platform uses
    /// for itself.
    /// </summary>
    public static partial class TenantHosts
    {
        public const int MaxLength = 253;

        [GeneratedRegex("^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$")]
        private static partial Regex Label();

        /// <summary>
        /// Trimmed, lowercase, without the trailing dot a fully qualified name may carry. Anything that isn't
        /// already a bare host (a scheme, a path, a port) is left in, so <see cref="IsWellFormed"/> rejects it
        /// instead of a different host being stored than the one that was typed.
        /// </summary>
        public static string Normalize(string? host)
        {
            var value = (host ?? string.Empty).Trim().ToLowerInvariant();
            return value.EndsWith('.') ? value[..^1] : value;
        }

        /// <summary>
        /// At least two labels of letters, digits and dashes, each 1 to 63 long and not starting or ending with
        /// a dash, 253 characters in all, with a last label that isn't a number (so an IP address is not a host).
        /// Expects a normalized host.
        /// </summary>
        public static bool IsWellFormed(string? host)
        {
            if (string.IsNullOrEmpty(host) || host.Length > MaxLength)
            {
                return false;
            }

            var labels = host.Split('.');
            return labels.Length >= 2
                && labels.All(label => Label().IsMatch(label))
                && !labels[^1].All(char.IsAsciiDigit);
        }

        /// <summary>
        /// A subdomain host is the tenant's own identifier under a platform's domain, e.g. "friend.example.com"
        /// for the tenant "friend". Holding it to that keeps one tenant from taking another's name, or one the
        /// platform uses itself (identifiers can't be "manage", "images" and so on). Expects a normalized host.
        /// </summary>
        /// <summary>
        /// Where sites are served on a developer's own machine (the sites Worker under `wrangler dev`).
        /// A host may set another port when it starts.
        /// </summary>
        public static int LocalPort { get; set; } = 8789;

        /// <summary>
        /// Domains on a developer's machine that another Worker serves, on a port of its own: "stays.localhost"
        /// is 8791 when the stays Worker runs beside the photography one. A host sets the whole list once, when
        /// it starts; a site under any other local domain is on <see cref="LocalPort"/>.
        /// </summary>
        public static IReadOnlyDictionary<string, int> LocalPorts { get; set; } = new Dictionary<string, int>();

        private static int LocalPortFor(string host)
        {
            foreach (var (domain, port) in LocalPorts)
            {
                if (host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase))
                {
                    return port;
                }
            }
            return LocalPort;
        }

        /// <summary>
        /// True for a host that only a developer's machine has. ".localhost" is reserved and always means this
        /// machine, so no real site can ever have such an address.
        /// </summary>
        public static bool IsLocal(string? host) =>
            host != null && host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// A site's address as a link: https, always, except a site on a developer's own machine, which is
        /// served over plain http on <see cref="LocalPort"/>. Written here once so that an email, the admin app
        /// and a payment page all lead to the same place.
        /// </summary>
        public static string Url(string host) =>
            IsLocal(host) ? $"http://{host}:{LocalPortFor(host)}" : $"https://{host}";

        public static bool IsSubdomainOf(string host, string tenantIdentifier)
        {
            var labels = host.Split('.');
            return labels.Length >= 3 && labels[0] == tenantIdentifier;
        }
    }
}
