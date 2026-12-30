using System.Security.Cryptography;
using System.Text;
using Elysian.Application.Features.Blog;
using Elysian.Application.Features.Placements;
using Elysian.Application.Features.Placements.Models;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Samples
{
    /// <summary>
    /// Keeps the edge in step with which places on a site still show samples. Always worked out afresh from
    /// what the site has, so it can be run at any time and as often as anyone likes: after the site's images
    /// are published (which every change of a photo leads to), after a publish, and when a sample is edited or
    /// removed. For a site that never had samples it is one read.
    /// </summary>
    public class SampleEdge(ElysianContext context, PlatformContext platform, SiteTemplateCatalog templates,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, ILogger<SampleEdge> logger,
        PlacementResolver? resolver = null, ISampleContentEdge? edge = null, IEdgeHostMap? hostMap = null, SampleContentCatalog? catalogs = null)
    {
        private ElysianTenantInfo Tenant => multiTenantContextAccessor.MultiTenantContext.TenantInfo!;

        /// <summary>The made-up places a site of this one's kind can show. None for a photographer's.</summary>
        private IReadOnlyList<SamplePlace> Places => catalogs?.Of(Tenant.Platform).Places ?? [];

        /// <summary>For after something the owner did, which has been saved and has worked: a failure is logged, and the next run puts it right</summary>
        public async Task RefreshQuietlyAsync(CancellationToken cancellationToken)
        {
            try
            {
                await RefreshAsync(cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The edge could not be told about the samples of {Tenant}", multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier);
            }
        }

        public async Task RefreshAsync(CancellationToken cancellationToken)
        {
            var state = await context.SampleStateAsync(cancellationToken);
            if (state == null)
            {
                return;
            }

            // Read afresh: the site may have changed template since the request was resolved
            var id = multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Id;
            var row = await platform.Tenants.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
            if (row == null || !string.Equals(row.Runtime, RuntimeNames.Cloud, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            var noted = TenantSamples.Read(row.Samples);
            var published = await context.SiteContentVersions.AnyAsync(cancellationToken);
            EdgeSamples? now = null;
            if (state.On && (state.Live || !published) && templates.Find(row.TemplateKey, row.TemplateVersion) is { } template)
            {
                now = await StateAsync(state, template, cancellationToken) with
                {
                    Starter = published ? null : await StarterAsync(row, template, state, noted.Edge?.Starter, cancellationToken),
                };
            }

            if (!noted.Unsent && Same(noted.Edge, now))
            {
                return;
            }

            // One from the time before last, which no address can still be behind on
            if (edge != null && noted.Replaced is { } gone && gone != now?.Starter && gone != noted.Edge?.Starter)
            {
                await edge.RemoveStarterAsync(row.Identifier!, gone, cancellationToken);
            }
            var before = noted.Edge?.Starter;
            noted = noted with { Edge = now, Unsent = true, Replaced = before != now?.Starter ? before : null };

            // Saved as not sent, then sent, then saved as sent: cut off anywhere, the next run sends it again
            row.Samples = noted.ToJson();
            await platform.SaveChangesAsync(cancellationToken);
            if (hostMap != null)
            {
                await hostMap.SyncAsync(row.Identifier!, cancellationToken);
            }
            row.Samples = (noted with { Unsent = false }).ToJson();
            await platform.SaveChangesAsync(cancellationToken);
        }

        /// <summary>Which places on the site show samples, as a page needs to know it. With no starter: that is only for the edge.</summary>
        public async Task<EdgeSamples> StateAsync(SampleState state, SiteTemplate template, CancellationToken cancellationToken) =>
            new(state.Specialty, await SlotsAsync(template, cancellationToken),
                // A stays set has no galleries: its photos are its places'
                Places.Count > 0 ? [] : await CategoriesAsync(template, cancellationToken),
                await context.LiveSessions().AnyAsync(s => s.IsSample, cancellationToken),
                Places: await PlacesShownAsync(cancellationToken),
                Items: await ItemsShownAsync(cancellationToken));

        /// <summary>
        /// Whether the site still has the made-up places in place of its owner's: it is a stays site and lists
        /// none of its own. One listed place, and they are all gone: an owner's place is never shown among
        /// places that don't exist.
        /// </summary>
        public async Task<bool> PlacesLeftAsync(CancellationToken cancellationToken) =>
            Places.Count > 0 && !(IsShop
                // A local business's made-up location, the same way: gone as soon as it shows one of its own
                ? await context.BusinessLocations.AsNoTracking().AnyAsync(l => !l.IsHidden, cancellationToken)
                : await context.StayProperties.AsNoTracking().AnyAsync(p => p.Status == StayPropertyStatuses.Listed, cancellationToken));

        private bool IsShop => string.Equals(Tenant.Platform, PlatformNames.Shop, StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Whether visitors are shown the made-up things for sale: the site takes orders (a site that is only a
        /// website has no catalogue to fill), and has nothing of its own on sale for them to see. Before its
        /// first publish nothing of its owner's is on it, so they are shown; one item of its own on the site
        /// from then on, and they are all gone.
        /// </summary>
        private async Task<bool> ItemsShownAsync(CancellationToken cancellationToken) =>
            await TakesOrdersAsync(cancellationToken)
            && (!await context.SiteContentVersions.AnyAsync(cancellationToken) || !await context.ShopItems.AsNoTracking().AnyAsync(i => i.Status == ShopItemStatuses.Active, cancellationToken));

        /// <summary>
        /// Whether the site still has the made-up things for sale in place of its owner's: it takes orders and
        /// has put nothing of its own on sale. What its owner is told is still a sample.
        /// </summary>
        public async Task<bool> ItemsLeftAsync(CancellationToken cancellationToken) =>
            await TakesOrdersAsync(cancellationToken) && !await context.ShopItems.AsNoTracking().AnyAsync(i => i.Status == ShopItemStatuses.Active, cancellationToken);

        private async Task<bool> TakesOrdersAsync(CancellationToken cancellationToken)
        {
            if (!IsShop || (catalogs?.Of(Tenant.Platform).Items.Count ?? 0) == 0)
            {
                return false;
            }
            var id = Tenant.Id;
            return await platform.TenantModules.AsNoTracking().AnyAsync(m => m.TenantId == id && m.ModuleKey == ModuleNames.Shop && m.Status != TenantModuleStatus.Suspended, cancellationToken);
        }

        /// <summary>
        /// Whether visitors are shown the made-up places. Before a site's first publish nothing of its owner's
        /// is on it, a place they have listed included, so the made-up ones are; from then on, only while it
        /// lists none.
        /// </summary>
        private async Task<bool> PlacesShownAsync(CancellationToken cancellationToken) =>
            Places.Count > 0 && (!await context.SiteContentVersions.AnyAsync(cancellationToken) || await PlacesLeftAsync(cancellationToken));

        private static bool Same(EdgeSamples? a, EdgeSamples? b) =>
            a == null || b == null ? a == null && b == null
                : a.Specialty == b.Specialty && a.Sessions == b.Sessions && a.Places == b.Places && a.Items == b.Items && a.Starter == b.Starter && a.Slots.SequenceEqual(b.Slots) && a.Categories.SequenceEqual(b.Categories);

        /// <summary>The template's image slots that would otherwise show a plain frame, in its order</summary>
        public async Task<IReadOnlyList<string>> SlotsAsync(SiteTemplate template, CancellationToken cancellationToken)
        {
            var manifest = template.ManifestFor("Site", "https://site.invalid");
            return manifest == null || resolver == null || SiteManifestDocument.FromJson(manifest).Placements is not { } catalog ? []
                : [.. (await resolver.ResolveAsync(catalog, cancellationToken)).Where(slot => slot.Source == PlacementSource.Neutral).Select(slot => slot.Slot.Key)];
        }

        /// <summary>
        /// Categories with nothing of the owner's in them. One photo, or one published story, and it is theirs:
        /// their work is never shown among a stranger's.
        /// </summary>
        public async Task<IReadOnlyList<string>> CategoriesAsync(SiteTemplate template, CancellationToken cancellationToken)
        {
            var own = (await context.Photos.AsNoTracking().Where(p => p.Status == PhotoStatus.Ready && p.Version > 0).Select(p => p.Category).Distinct().ToListAsync(cancellationToken))
                .Concat(await context.Stories.AsNoTracking().Where(s => s.Status == StoryStatus.Published).Select(s => s.Category).Distinct().ToListAsync(cancellationToken))
                .ToHashSet(StringComparer.Ordinal);
            return [.. template.Categories.Select(c => c.Slug).Where(slug => !own.Contains(slug))];
        }

        /// <summary>
        /// Writes what the site shows before its first publish, under a name made from what it says, so one that
        /// hasn't changed isn't written again. Nothing points at it until this returns.
        /// </summary>
        private async Task<string?> StarterAsync(ElysianTenantInfo tenant, SiteTemplate template, SampleState state, string? current, CancellationToken cancellationToken)
        {
            if (edge == null || state.First == null)
            {
                return null;
            }
            // The site may have changed template since, before it was ever published
            var content = SiteTemplateChanger.Fitted(SiteContentDocument.FromJson(state.First).Normalize(), template);
            var json = await context.WithExtrasAsync(content.Normalize().ToJson(), cancellationToken, samples: true);
            if (string.Equals(tenant.Platform, PlatformNames.Stays, StringComparison.OrdinalIgnoreCase))
            {
                // Nothing of the owner's is on a site before its first publish, and a place is no exception: the
                // places it lists go out with that publish, as its wording does. Until then it shows the made-up ones.
                json = Stays.PublishedStayProperties.WithStays(json, Stays.PublishedStays.None);
            }
            if (string.Equals(tenant.Platform, PlatformNames.Shop, StringComparison.OrdinalIgnoreCase))
            {
                // The same for a local business: its own location goes out with its first publish
                json = Business.PublishedBusinesses.WithBusiness(json, Business.PublishedBusiness.None);
                json = Shop.PublishedCatalogs.WithCatalog(json, Shop.PublishedCatalog.None);
            }
            var blog = await context.PublishedAsync(cancellationToken, samples: true);
            var blogJson = blog.Posts.Count == 0 ? null : blog.ToJson();
            var name = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{template.Key}@{template.Version}\n{json}\n{blogJson}")))[..16].ToLowerInvariant();
            if (name != current)
            {
                await edge.WriteStarterAsync(tenant.Identifier!, name, template.Key, template.Version, json, blogJson, cancellationToken);
            }
            return name;
        }
    }
}
