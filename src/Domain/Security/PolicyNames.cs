using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace Elysian.Domain.Security
{
    public static class PolicyNames
    {
        public const string BudgetRead = "budget.read";
        public const string BudgetWrite = "budget.write";
        public const string BudgetDelete = "budget.delete";

        public const string CodeRead = "code.read";
        public const string CodeWrite = "code.write";
        public const string CodeDelete = "code.delete";

        public const string IncomeRead = "income.read";
        public const string IncomeWrite = "income.write";
        public const string IncomeDelete = "income.delete";

        public const string PhotoRead = "photo.read";
        public const string PhotoWrite = "photo.write";
        public const string PhotoDelete = "photo.delete";

        /// <summary>
        /// Client galleries: seeing them, making and changing them, and deleting them
        /// </summary>
        public const string DeliveryRead = "delivery.read";
        public const string DeliveryWrite = "delivery.write";
        public const string DeliveryDelete = "delivery.delete";

        /// <summary>
        /// The people a site deals with and what they wrote in: seeing them, changing and answering them,
        /// and removing them
        /// </summary>
        public const string ClientRead = "client.read";
        public const string ClientWrite = "client.write";
        public const string ClientDelete = "client.delete";

        public const string ProductRead = "product.read";
        public const string ProductWrite = "product.write";
        public const string ProductDelete = "product.delete";

        public const string UserRead = "user.read";
        public const string UserWrite = "user.write";
        public const string UserDelete = "user.delete";

        public const string MemberRead = "member.read";
        public const string MemberWrite = "member.write";

        /// <summary>
        /// A site's own colours, wording and links: reading them, editing the draft, and making it live
        /// </summary>
        public const string SiteRead = "site.read";
        public const string SiteWrite = "site.write";
        public const string SitePublish = "site.publish";

        /// <summary>
        /// A shop's orders: seeing them and the order desk, moving one along (and saying something has run out or
        /// that a location has stopped taking orders), and giving money back. The first two are what someone
        /// behind the counter needs and all they get; a refund is for whoever also looks after the site.
        /// </summary>
        public const string OrderRead = "order.read";
        public const string OrderWrite = "order.write";
        public const string OrderRefund = "order.refund";

        private static readonly Dictionary<string, (int Level, string[] Policies)> roleHierarchy = new(StringComparer.OrdinalIgnoreCase)
        {
            { RoleNames.Authenticated, (1,[CodeRead, CodeWrite, CodeDelete]) },
            // Someone who works the order desk of a shop: its orders and nothing else of the site
            { RoleNames.Staff, (10,[OrderRead, OrderWrite]) },
            { RoleNames.MerchantAdmin, (100,[ProductRead, ProductWrite, ProductDelete, PhotoRead, PhotoWrite, PhotoDelete, BudgetRead, BudgetWrite, BudgetDelete, IncomeRead, IncomeWrite, IncomeDelete, SitePublish]) },
            // Membership roles. An owner sits just above merchantAdmin, so it gets everything that role has
            // plus managing who else belongs to the site.
            // An editor can prepare a site's content; making it live is the owner's call
            { RoleNames.Editor, (50,[ProductRead, ProductWrite, PhotoRead, PhotoWrite, PhotoDelete, SiteRead, SiteWrite, DeliveryRead, DeliveryWrite, DeliveryDelete, ClientRead, ClientWrite, ClientDelete, OrderRefund]) },
            { RoleNames.Owner, (110,[MemberRead, MemberWrite]) },
            { RoleNames.SystemAdmin, (int.MaxValue,[UserRead, UserWrite, UserDelete]) }
        };

        public static List<string> GetDefaultPolicies(List<string> roles)
        {
            var userLevel = roles
                .Where(roleHierarchy.ContainsKey)
                .Select(role => roleHierarchy[role].Level)
                .DefaultIfEmpty(0)
                .Max();

            var policies = roleHierarchy
                .Where(kv => kv.Value.Level <= userLevel)
                .SelectMany(kv => kv.Value.Policies)
                .Distinct()
                .ToList();

            return policies;
        }
    }
}