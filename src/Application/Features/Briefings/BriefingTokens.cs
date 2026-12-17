using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Elysian.Application.Features.Payments;

namespace Elysian.Application.Features.Briefings
{
    /// <summary>
    /// A briefing's public id, the stop links' tokens and the address codes. None is made from anything else, and none
    /// is ever logged: requests that carry one say only their own name.
    /// </summary>
    public static partial class BriefingTokens
    {
        /// <summary>128 random bits, 22 characters of base64url: a briefing's address, which gives no access by itself</summary>
        public static string NewPublicId() =>
            Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        public static bool IsPublicId(string? id) => id != null && PublicIdShape().IsMatch(id);

        [GeneratedRegex("^[A-Za-z0-9_-]{22}$")]
        private static partial Regex PublicIdShape();

        /// <summary>A stop link's token: 256 random bits, 43 characters. Only its hash is kept.</summary>
        public static string NewStopToken() => BookingLinkTokens.New();

        public static string HashStopToken(string token) => BookingLinkTokens.Hash(token);

        public static bool IsStopToken(string? token) => BookingLinkTokens.IsWellFormed(token);

        /// <summary>Six digits</summary>
        public static string NewCode() => RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");

        private const string CodePurpose = "elysian.briefing-address-code.v1";

        /// <summary>
        /// A code's hash for the person, the address and the site, with a salt of its own: "{salt}{hash}" in hex. The
        /// hash covers the address, so a code sent to one address proves nothing about another.
        /// </summary>
        public static string HashCode(string tenant, string userId, string email, string code)
        {
            var salt = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            return salt + CodeDigest(salt, tenant, userId, email, code);
        }

        public static bool CodeMatches(string? stored, string tenant, string userId, string email, string code)
        {
            if (stored is not { Length: 96 } || code.Length != 6) return false;
            var salt = stored[..32];
            return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(stored[32..]),
                Encoding.ASCII.GetBytes(CodeDigest(salt, tenant, userId, email, code)));
        }

        private static string CodeDigest(string salt, string tenant, string userId, string email, string code) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{CodePurpose}\n{tenant}\n{userId}\n{email}\n{code}\n{salt}"))).ToLowerInvariant();
    }
}
