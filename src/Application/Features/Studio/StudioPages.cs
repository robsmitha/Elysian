using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;

namespace Elysian.Application.Features.Studio
{
    /// <summary>
    /// What a part of the studio is on each kind of site: the address its emailed links lead to, and what it is
    /// called. A photographer's client signs a contract at /client/contract; a guest signs an agreement at
    /// /agreement; a shop's customer sees an invoice at /invoice. The addresses are drawn by the templates
    /// (elysian-platform, routes.ts in each kind's shared folder), which a test there holds to these.
    /// </summary>
    public static class StudioPages
    {
        /// <summary>The site a context is for, as every address and word here is chosen by. A photographer's when it says nothing.</summary>
        public static string PlatformKey(this ElysianContext context) => PlatformCatalog.Of((context.TenantInfo as ElysianTenantInfo)?.Platform).Key;

        /// <summary>Where a part's page is, from the site's own address</summary>
        /// <param name="part">One of <see cref="StudioPartNames"/></param>
        /// <param name="platform">The site's platform; a photographer's when it names none</param>
        public static string PathOf(string part, string? platform) => (part, PlatformCatalog.Of(platform).Key) switch
        {
            (StudioPartNames.Contracts, PlatformNames.Stays) => "/agreement",
            (StudioPartNames.Invoices, PlatformNames.Shop) => "/invoice",
            (StudioPartNames.Contracts, _) => "/client/contract",
            (StudioPartNames.Invoices, _) => "/client/invoice",
            (StudioPartNames.ClientPortal, _) => "/client",
            _ => throw new ArgumentOutOfRangeException(nameof(part), part, "No page is drawn for that part."),
        };

        /// <summary>The page of a part on the site a context is for</summary>
        public static string PagePath(this ElysianContext context, string part) => PathOf(part, context.PlatformKey());

        /// <summary>
        /// One of our own sentences about a contract, as this kind of site says it: a stay's owner and guest only
        /// ever read "agreement". Never given anything a person typed.
        /// </summary>
        public static string ContractWords(string sentence, string? platform) => PlatformCatalog.Of(platform).Key != PlatformNames.Stays ? sentence : sentence
            .Replace("A contract", "An agreement", StringComparison.Ordinal).Replace("a contract", "an agreement", StringComparison.Ordinal)
            .Replace("Contract", "Agreement", StringComparison.Ordinal).Replace("contract", "agreement", StringComparison.Ordinal);

        public static string ContractWords(this ElysianContext context, string sentence) => ContractWords(sentence, context.PlatformKey());
    }
}
