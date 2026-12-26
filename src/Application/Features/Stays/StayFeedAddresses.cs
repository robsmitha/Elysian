using System.Net;
using System.Net.Sockets;

namespace Elysian.Application.Features.Stays
{
    /// <summary>
    /// Whether an address an owner typed may be fetched from the backend. Fetching what a person pasted in is
    /// a way to make the backend call things only it can reach: its own machine, the cloud's metadata
    /// service, a private network. So: https only, on the usual port, with no name or password in it, to a
    /// host that is a public name; and, when it is connected to, only to public addresses
    /// (<see cref="IsPublic"/>, checked by the fetcher at the moment of connecting, so a name that changes
    /// what it points at between the check and the call gains nothing).
    /// </summary>
    public static class StayFeedAddresses
    {
        public const string NotAnAddress = "That isn't a web address we can read. Paste the calendar address the other site gives you: it starts with https://.";
        public const string NotHttps = "A calendar address must start with https://.";
        public const string NotPublic = "That address can't be read from here.";
        public const string TooLong = "That address is too long.";

        /// <summary>What is wrong with an address, in words for the owner; null when it may be fetched</summary>
        public static string? Problem(string? url)
        {
            var value = url?.Trim();
            if (string.IsNullOrEmpty(value) || !Uri.TryCreate(value, UriKind.Absolute, out var uri))
            {
                return NotAnAddress;
            }
            if (value.Length > Domain.Data.StayFeed.MaxUrlLength)
            {
                return TooLong;
            }
            // Calendar apps hand out webcal:// for the same thing; an owner who pastes one means https
            if (uri.Scheme != Uri.UriSchemeHttps)
            {
                return uri.Scheme is "http" or "webcal" ? NotHttps : NotAnAddress;
            }
            if (!uri.IsDefaultPort || uri.UserInfo.Length > 0)
            {
                return NotPublic;
            }

            var host = uri.IdnHost.TrimEnd('.').ToLowerInvariant();
            if (host.Length == 0)
            {
                return NotAnAddress;
            }
            if (IPAddress.TryParse(host.Trim('[', ']'), out var literal))
            {
                return IsPublic(literal) ? null : NotPublic;
            }
            // A bare word, or a name only a private network knows
            if (!host.Contains('.') || LocalSuffixes.Any(s => host == s || host.EndsWith("." + s, StringComparison.Ordinal)))
            {
                return NotPublic;
            }
            return null;
        }

        /// <summary>The address as it is kept: trimmed, and webcal:// read as the https it stands for</summary>
        public static string Clean(string url)
        {
            var value = url.Trim();
            return value.StartsWith("webcal://", StringComparison.OrdinalIgnoreCase) ? "https://" + value["webcal://".Length..] : value;
        }

        /// <summary>The host alone, which is all of an address that is ever shown again or written to a log: the rest is the other site's secret</summary>
        public static string HostOf(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.Host : "";

        private static readonly string[] LocalSuffixes = ["localhost", "local", "internal", "lan", "home", "intranet", "corp", "home.arpa", "test", "invalid", "example"];

        /// <summary>
        /// Whether an address is one on the public internet: not this machine, not a private or shared
        /// network, not link-local (where cloud metadata lives), not multicast or reserved, and not any of
        /// those written as an IPv6 address.
        /// </summary>
        public static bool IsPublic(IPAddress address)
        {
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                var b = address.GetAddressBytes();
                return b[0] switch
                {
                    0 or 10 or 127 => false,
                    100 when b[1] is >= 64 and <= 127 => false,
                    169 when b[1] == 254 => false,
                    172 when b[1] is >= 16 and <= 31 => false,
                    192 when b[1] == 168 => false,
                    192 when b[1] == 0 && b[2] is 0 or 2 => false,
                    198 when b[1] is 18 or 19 => false,
                    198 when b[1] == 51 && b[2] == 100 => false,
                    203 when b[1] == 0 && b[2] == 113 => false,
                    >= 224 => false,
                    _ => true,
                };
            }

            if (address.AddressFamily != AddressFamily.InterNetworkV6)
            {
                return false;
            }
            if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.IPv6None) || address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal || address.IsIPv6SiteLocal
                || address.IsIPv6Multicast || address.IsIPv6UniqueLocal)
            {
                return false;
            }

            var v6 = address.GetAddressBytes();
            // 64:ff9b::/96 and 2002::/16 carry an IPv4 address inside them: judge that one
            if (v6[0] == 0x00 && v6[1] == 0x64 && v6[2] == 0xff && v6[3] == 0x9b)
            {
                return IsPublic(new IPAddress(v6[12..16]));
            }
            if (v6[0] == 0x20 && v6[1] == 0x02)
            {
                return IsPublic(new IPAddress(v6[2..6]));
            }
            // 2001:db8::/32 is for documentation
            return !(v6[0] == 0x20 && v6[1] == 0x01 && v6[2] == 0x0d && v6[3] == 0xb8);
        }
    }
}
