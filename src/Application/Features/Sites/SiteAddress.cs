using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Sites
{
    public static class SiteAddress
    {
        /// <summary>
        /// "https://www.example.com": the address the current site answers at, its primary one first, or null
        /// for a site with none yet. What a link in an email to a client starts with.
        /// </summary>
        public static async Task<string?> PrimaryUrlAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            var host = await context.TenantDomains.AsNoTracking()
                .Where(d => d.Status == TenantDomainStatuses.Active)
                .OrderByDescending(d => d.IsPrimary).ThenBy(d => d.Host)
                .Select(d => d.Host)
                .FirstOrDefaultAsync(cancellationToken);
            return host == null ? null : TenantHosts.Url(host);
        }

        /// <summary>The site's address, or a stand-in for a site with none: only for a test email's button</summary>
        public static async Task<string> PrimaryUrlOrSampleAsync(this ElysianContext context, CancellationToken cancellationToken) =>
            await context.PrimaryUrlAsync(cancellationToken) ?? "https://example.com";
    }
}
