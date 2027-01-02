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
            ["Business"] = ModuleNames.Business,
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
            ["Sandbox"] = null,
            ["SiteContent"] = null,
            ["Sites"] = null,
            ["Platform"] = null,
            ["Shop"] = ModuleNames.Shop,
            ["Stays"] = ModuleNames.Stays,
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

        /// <summary>
        /// Features a second module opens as well as their own: a site with either may use them. Taking
        /// payments and keeping a calendar in step are the same work for a photographer's sessions and for a
        /// property's stays.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> AlsoOpenTo = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal)
        {
            // A business that books services may follow its calendar too
            ["GoogleCalendar"] = [ModuleNames.Stays, ModuleNames.Services],
            ["Payments"] = [ModuleNames.Stays, ModuleNames.Shop],
        };

        /// <summary>
        /// Features of the studio that only some kinds of site have (<see cref="PlatformDefinition.StudioParts"/>):
        /// a site of another kind is refused them though it has the module.
        /// </summary>
        public static readonly IReadOnlyDictionary<string, string> FeatureStudioParts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Contracts"] = StudioPartNames.Contracts,
            ["Invoices"] = StudioPartNames.Invoices,
            ["ClientPortal"] = StudioPartNames.ClientPortal,
        };

        /// <summary>The part of the studio a request belongs to, or null when it belongs to none that some sites lack</summary>
        public static string? StudioPartOf(Type requestType) =>
            FeatureOf(requestType) is { } feature && FeatureStudioParts.TryGetValue(feature, out var part) ? part : null;

        private static readonly ConcurrentDictionary<Type, IReadOnlyList<string>> cache = new();

        /// <summary>
        /// The module a request belongs to, or null when it is open to every tenant. Where a second module
        /// opens it too (<see cref="AnyOf"/>), this is still its own.
        /// </summary>
        public static string? For(Type requestType) => AnyOf(requestType).FirstOrDefault();

        /// <summary>
        /// The modules that open a request, its own first: a tenant with any one of them may send it. Empty
        /// when it is open to every tenant.
        /// </summary>
        public static IReadOnlyList<string> AnyOf(Type requestType) => cache.GetOrAdd(requestType, Resolve);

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

        private static IReadOnlyList<string> Resolve(Type requestType)
        {
            // The attribute names the one module, whatever the folder's would have been
            var attribute = requestType.GetCustomAttribute<RequiresModuleAttribute>();
            if (attribute != null)
            {
                return attribute.Module == null ? [] : [attribute.Module];
            }

            var feature = FeatureOf(requestType);
            if (feature == null || !FeatureModules.TryGetValue(feature, out var module) || module == null)
            {
                return [];
            }

            return AlsoOpenTo.TryGetValue(feature, out var also) ? [module, .. also] : [module];
        }
    }
}
