using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Elysian.Domain.Security
{
    public static class RoleNames
    {
        public const string SystemAdmin = "systemAdmin";
        public const string MerchantAdmin = "merchantAdmin";
        public const string Authenticated = "authenticated";

        // Roles a tenant membership carries
        public const string Owner = "owner";
        public const string Editor = "editor";

        /// <summary>Works a shop's order desk: sees and moves its orders, and nothing else of the site</summary>
        public const string Staff = "staff";
    }
}
