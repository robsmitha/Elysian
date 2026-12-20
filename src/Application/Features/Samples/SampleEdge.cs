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
        PlacementResolver? resolver = null, ISampleContentEdge? edge = null, IEdgeHostMap? hostMap = null)
    {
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
            new(state.Specialty, await SlotsAsync(template, cancellationToken), await CategoriesAsync(template, cancellationToken),
                await context.LiveSessions().AnyAsync(s => s.IsSample, cancellationToken));

        private static bool Same(EdgeSamples? a, EdgeSamples? b) =>
            a == null || b == null ? a == null && b == null
                : a.Specialty == b.Specialty && a.Sessions == b.Sessions && a.Starter == b.Starter && a.Slots.SequenceEqual(b.Slots) && a.Categories.SequenceEqual(b.Categories);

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
