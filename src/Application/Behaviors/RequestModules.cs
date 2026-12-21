using Elysian.Domain.Platforms;
using System.Collections.Concurrent;
using System.Reflection;

namespace Elysian.Application.Behaviors
{
    /// <summary>
    /// Works out which module a request belongs to. A request takes the module of its feature folder
    /// (Elysian.Application.Features.{Feature}), so a new request in a gated feature is gated without anyone
    /// remembering to mark it; <see cref="RequiresModuleAttribute"/> overrides that for a single request.
    /// </summary>
    public static class RequestModules
    {
        private const string FeaturesNamespace = "Elysian.Application.Features.";

        /// <summary>
        /// Feature folder to module. A null module means the feature is core and open to every tenant.
        /// Every feature folder must be listed; a test fails when one isn't.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string?> FeatureModules = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["Assistant"] = ModuleNames.Assistant,
            ["Billing"] = null,
            ["Booking"] = ModuleNames.Booking,
            // Market briefings are made from the investments pages' own data, for the same people
            ["Briefings"] = ModuleNames.Investments,
            ["ClientGalleries"] = ModuleNames.Delivery,
            ["CloudStorage"] = null,
            ["Code"] = ModuleNames.Code,
            ["Congress"] = ModuleNames.Congress,
            // Members' stock trades are licensed to one person: private, beside investments, never the public congress module
            ["CongressTrades"] = ModuleNames.Investments,
            ["Contact"] = null,
            ["ContentManagement"] = null,
            ["Financial"] = ModuleNames.Finance,
            ["GoogleCalendar"] = ModuleNames.Booking,
            ["Instagram"] = ModuleNames.Instagram,
            ["Investments"] = ModuleNames.Investments,
            ["Members"] = null,
            ["Payments"] = ModuleNames.Booking,
            ["Merchants"] = null,
            ["Photos"] = ModuleNames.Photos,
            // Market scanners run over the investments pages' stocks, for the same people
            ["Scanners"] = ModuleNames.Investments,
            ["Placements"] = ModuleNames.Photos,
            // Part of every site drawn with a template: what it is filled with before its owner's own work is
            ["Samples"] = null,
            ["SiteContent"] = null,
            ["Sites"] = null,
            ["Platform"] = null,
            ["Stories"] = ModuleNames.Photos,
            ["Studio"] = ModuleNames.Studio,
            // Contracts are part of the studio, the client's signing page included: the site is read from the address
            ["Contracts"] = ModuleNames.Studio,
            ["Invoices"] = ModuleNames.Studio,
            ["ClientPortal"] = ModuleNames.Studio,
            ["Testimonials"] = null,
            // Part of every site, like the contact form: off until its owner turns it on
            ["MailingList"] = null,
            // Posts are made of the site's photos, so the blog comes with them
            ["Blog"] = ModuleNames.Photos,
            ["UserManagement"] = null,
        };

        private static readonly ConcurrentDictionary<Type, string?> cache = new();

        public static string? For(Type requestType) => cache.GetOrAdd(requestType, Resolve);

        /// <summary>
        /// The feature folder a type lives in, or null when it's outside Features
        /// </summary>
        public static string? FeatureOf(Type type)
        {
            var ns = type.Namespace;
            if (ns == null || !ns.StartsWith(FeaturesNamespace, StringComparison.Ordinal))
            {
                return null;
            }

            var rest = ns[FeaturesNamespace.Length..];
            var dot = rest.IndexOf('.');
            return dot < 0 ? rest : rest[..dot];
        }

        private static string? Resolve(Type requestType)
        {
            var attribute = requestType.GetCustomAttribute<RequiresModuleAttribute>();
            if (attribute != null)
            {
                return attribute.Module;
            }

            var feature = FeatureOf(requestType);
            return feature != null && FeatureModules.TryGetValue(feature, out var module) ? module : null;
        }
    }
}
