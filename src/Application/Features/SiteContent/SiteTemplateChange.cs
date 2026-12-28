using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Placements;
using Elysian.Application.Features.Placements.Models;
using Elysian.Application.Features.Sites;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Elysian.Domain.Platforms;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.SiteContent
{
    /// <summary>A template a site could be drawn with</summary>
    /// <param name="Current">The one the site is on now</param>
    /// <param name="Shapes">The shape each of its photo spots is cropped to, so a change can be looked at before it is made</param>
    /// <param name="Platform">The product line whose sites it draws: "photography", "stays"</param>
    public sealed record SiteTemplateOption(string Key, int Version, string Name, string? Description, bool Current,
        IReadOnlyList<SiteTemplateShape>? Shapes = null, string? Platform = null);

    /// <summary>The shape a template crops one photo spot to</summary>
    /// <param name="Key">The spot, the same in every template: "home-hero"</param>
    /// <param name="Label">What the spot is called: "Hero"</param>
    /// <param name="Ratio">Width over height</param>
    public sealed record SiteTemplateShape(string Key, string Label, double Ratio);

    /// <summary>A change of template that has been asked for and is not finished yet</summary>
    /// <param name="Failed">The last try at it failed, so it will not finish unless it is asked for again</param>
    public sealed record SiteTemplateChangeModel(string TemplateKey, int TemplateVersion, string TemplateName, DateTimeOffset RequestedAt,
        bool Failed = false);

    /// <summary>
    /// Moves a site from one shared template to another. Write first, switch second: the new template's reserved
    /// images are rendered to its own crops, under its own file names, while the old look goes on serving. Only
    /// when every one of them exists is the site pointed at the new template.
    ///
    /// What the owner wrote carries over, because templates share their field keys, and so do the photos picked
    /// for each spot. Colours and fonts belong to a template, so those fall back to the new template's own
    /// where it has no palette or font by the same name. What visitors see is carried over in the same way, as
    /// a new published version, so nothing is left to publish; what the owner hasn't published stays unpublished.
    ///
    /// The request is kept in the tenant's settings (section "TemplateChange") and carried by the queue message
    /// that renders the images, so nothing new is stored on the tenant until the change is complete.
    /// </summary>
    public class SiteTemplateChanger(ElysianContext context, PlatformContext platform, SiteTemplateCatalog catalog,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider? timeProvider = null,
        SiteManifestReader? manifests = null, IEdgeHostMap? hostMap = null, IPlacementPublishQueue? queue = null,
        ILogger<SiteTemplateChanger>? logger = null, ISiteContentEdge? contentEdge = null)
    {
        public const string Section = "TemplateChange";
        public const string PublishReason = "template-change";
        public const string SettledReason = "template-changed";

        private sealed record Pending(string? TemplateKey, int? TemplateVersion, DateTimeOffset? RequestedAt, bool Failed = false);

        private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

        private ElysianTenantInfo Tenant => multiTenantContextAccessor.MultiTenantContext.TenantInfo!;

        /// <summary>
        /// The templates a site can be drawn with: the newest version of each that ships its own image slots
        /// </summary>
        public IReadOnlyList<SiteTemplateOption> Options()
        {
            var tenant = Tenant;
            // Only its own platform's: a stays site is never offered a photographer's template. The template it
            // is on says which that is, as it does when the change is asked for.
            return [.. catalog.Choices(catalog.Latest(tenant.TemplateKey)?.Platform ?? tenant.Platform ?? PlatformNames.Photography)
                .Select(t => new SiteTemplateOption(t.Key, t.Version, t.Name, t.Description,
                    t.Key == tenant.TemplateKey && t.Version == tenant.TemplateVersion, Shapes(t), t.Platform))];
        }

        /// <summary>
        /// The template's photo spots and the shape each is cropped to, in its manifest's order
        /// </summary>
        private static IReadOnlyList<SiteTemplateShape> Shapes(SiteTemplate template)
        {
            // Read with placeholder names: only the spots and their shapes are wanted, and those are the template's own
            var manifest = SiteManifestDocument.FromJson(template.ManifestFor("Example", "https://example.invalid")!);
            var labels = manifest.Spots.ToDictionary(s => s.Key, s => s.Label, StringComparer.Ordinal);
            return [.. (manifest.Placements?.Slots ?? []).Select(s => new SiteTemplateShape(s.Key, labels.GetValueOrDefault(s.Key, s.Key), s.Ratio))];
        }

        /// <summary>
        /// The change under way, or null. One that names a template this host no longer has is no change.
        /// </summary>
        public async Task<SiteTemplateChangeModel?> PendingAsync(CancellationToken cancellationToken)
        {
            var row = await context.TenantSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Section == Section, cancellationToken);
            var pending = Read(row?.Json);
            var template = catalog.Find(pending?.TemplateKey, pending?.TemplateVersion);
            return template == null ? null : new SiteTemplateChangeModel(template.Key, template.Version, template.Name, pending!.RequestedAt ?? default, pending.Failed);
        }

        /// <summary>
        /// Records the change and queues the rendering of the new template's images. Asking again replaces
        /// what was asked before, which is also how a change that got stuck is started again.
        /// </summary>
        public async Task<SiteTemplateChangeModel> RequestAsync(SiteTemplate target, CancellationToken cancellationToken)
        {
            if (queue == null)
            {
                throw new ConflictException("This host can't render a template's images, so a site's template can't be changed here.");
            }

            var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
            await StoreAsync(new Pending(target.Key, target.Version, now), cancellationToken);
            try
            {
                await queue.SendAsync(new PlacementPublishMessage(Tenant.Identifier!, PublishReason, TemplateKey: target.Key, TemplateVersion: target.Version),
                    cancellationToken: cancellationToken);
            }
            catch
            {
                // Nothing is coming to finish it, so it must not look as if something were
                await FailAsync(target.Key, target.Version, CancellationToken.None);
                throw;
            }
            return new SiteTemplateChangeModel(target.Key, target.Version, target.Name, now);
        }

        public Task ClearAsync(CancellationToken cancellationToken) => StoreAsync(null, cancellationToken);

        /// <summary>
        /// Says that the change will not finish by itself, so the owner is told and can ask again or choose
        /// another. Does nothing when that change is no longer the one asked for. Never throws: it is called while
        /// another failure is being dealt with, and that one is the one to report.
        /// </summary>
        public async Task FailAsync(string templateKey, int templateVersion, CancellationToken cancellationToken)
        {
            try
            {
                // Whatever the failed step left half done must not be saved along with this
                context.ChangeTracker.Clear();
                var row = await context.TenantSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Section == Section, cancellationToken);
                if (Read(row?.Json) is { } pending && pending.TemplateKey == templateKey && pending.TemplateVersion == templateVersion)
                {
                    await StoreAsync(pending with { Failed = true }, cancellationToken);
                }
            }
            catch (Exception ex)
            {
                logger?.LogError(ex, "{Tenant} could not be told that its change to {Template}@{Version} failed", Tenant.Identifier, templateKey, templateVersion);
            }
        }

        /// <summary>
        /// Whether the site's record already names the template it is changing to, with the edge still to be told.
        /// Such a change can only be finished: visitors would otherwise be left with a look the site is no longer on.
        /// </summary>
        public async Task<bool> IsHalfDoneAsync(CancellationToken cancellationToken) =>
            await PendingAsync(cancellationToken) is { } pending && pending.TemplateKey == Tenant.TemplateKey && pending.TemplateVersion == Tenant.TemplateVersion;

        /// <summary>
        /// The reserved image slots of a template the site is moving to, or null when this host doesn't have it
        /// </summary>
        public PlacementCatalog? CatalogFor(string templateKey, int templateVersion)
        {
            var json = catalog.Find(templateKey, templateVersion)?.ManifestFor(Tenant.Name ?? Tenant.Identifier!, "https://site.invalid");
            return json == null ? null : SiteManifestDocument.FromJson(json).Placements;
        }

        /// <summary>
        /// Points the site at the template, once its images exist. Does nothing when that change is no longer
        /// the one asked for. Safe to run twice: every step sets what is already set.
        /// </summary>
        /// <returns>Whether the site is now on the template</returns>
        public async Task<bool> CompleteAsync(string templateKey, int templateVersion, CancellationToken cancellationToken)
        {
            var tenant = Tenant;
            var pending = await PendingAsync(cancellationToken);
            var target = catalog.Find(templateKey, templateVersion);
            if (target == null || pending == null || pending.TemplateKey != templateKey || pending.TemplateVersion != templateVersion)
            {
                logger?.LogWarning("{Tenant} is no longer changing to {Template}@{Version}; left as it is", tenant.Identifier, templateKey, templateVersion);
                return false;
            }

            // 1. The draft, so it can be saved and published under the new template straight away
            var draft = await context.SiteContentDrafts.FirstOrDefaultAsync(cancellationToken);
            if (draft != null)
            {
                draft.Json = Fitted(SiteContentDocument.FromJson(draft.Json).Normalize(), target).ToJson();
                draft.TemplateKey = target.Key;
                draft.TemplateVersion = target.Version;
            }

            //    With it, what visitors see: the live wording as a version of the new template. Left under the old
            //    one it would look as if there were changes to publish, and testimonials and posts could not join it.
            var live = await PublishedForAsync(target, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);

            // 2. The record of which template the site is on: what the admin app and the next publish read
            var row = await platform.Tenants.FirstOrDefaultAsync(t => t.Id == tenant.Id, cancellationToken)
                ?? throw new InvalidOperationException($"Tenant {tenant.Identifier} is missing, so its template can't be changed.");
            row.TemplateKey = target.Key;
            row.TemplateVersion = target.Version;
            await platform.SaveChangesAsync(cancellationToken);
            manifests?.Invalidate();

            // 3. The edge, which is what visitors see. If this fails the message is retried and gets here again.
            //    The version is written before the record names it, and then one write moves visitors to both the
            //    new template and the version made for it.
            if (live != null)
            {
                await contentEdge!.WriteVersionWithExtrasAsync(context, tenant.Identifier!, live.Version, live.TemplateKey, live.TemplateVersion, live.Json, cancellationToken);
                row.ContentVersion = live.Version;
                await platform.SaveChangesAsync(cancellationToken);
            }
            if (hostMap != null)
            {
                await hostMap.SyncAsync(tenant.Identifier!, cancellationToken);
            }

            await ClearAsync(cancellationToken);

            // A photo picked while the images were being rendered would otherwise wait for the next change
            if (queue != null)
            {
                try
                {
                    await queue.SendAsync(new PlacementPublishMessage(tenant.Identifier!, SettledReason), cancellationToken: cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger?.LogWarning(ex, "{Tenant} changed template, but a follow-up publish of its images could not be queued", tenant.Identifier);
                }
            }

            logger?.LogInformation("{Tenant} is now drawn with {Template}@{Version}", tenant.Identifier, target.Key, target.Version);
            return true;
        }

        /// <summary>
        /// The live version as one of the new template's, added to the context and not yet saved. On a second run
        /// it is the one the first made. Null when the site has never been published: it stays unpublished.
        /// </summary>
        private async Task<SiteContentVersion?> PublishedForAsync(SiteTemplate target, CancellationToken cancellationToken)
        {
            var live = await context.SiteContentVersions.AsNoTracking().OrderByDescending(v => v.Version).FirstOrDefaultAsync(cancellationToken);
            if (live == null || contentEdge == null)
            {
                return null;
            }
            if (live.TemplateKey == target.Key && live.TemplateVersion == target.Version)
            {
                return live;
            }

            var json = await context.WithExtrasAsync(Fitted(SiteContentDocument.FromJson(live.Json).Normalize(), target).ToJson(), cancellationToken);
            if (json.Length > SiteContentDocument.MaxLength)
            {
                // Too long with today's testimonials: visitors go on seeing the version they have, drawn with the new template
                logger?.LogWarning("{Tenant} changed template, but its live content is too long to publish again", Tenant.Identifier);
                return null;
            }

            var version = new SiteContentVersion { Version = live.Version + 1, Json = json, TemplateKey = target.Key, TemplateVersion = target.Version };
            context.SiteContentVersions.Add(version);
            return version;
        }

        /// <summary>
        /// Whether visitors see exactly this draft, when what is published was made with another template than the
        /// site is on now: a site that changed before a change published its content again. The new template draws
        /// the old version, and a palette or font it doesn't have shows as its first, as it does in the draft. An
        /// accent chosen against the old palette is still drawn, though, so that one is a difference.
        /// </summary>
        /// <param name="withExtras">Adds today's testimonials and the like, which a published version carries and a draft doesn't</param>
        public static async Task<bool> ShowsAsync(string publishedJson, SiteContentDocument draft, SiteTemplate template, Func<string, Task<string>> withExtras)
        {
            var published = SiteContentDocument.FromJson(publishedJson).Normalize();
            var fitted = Fitted(published, template);
            return published.Theme.Accent == fitted.Theme.Accent
                && SiteExtras.Same(fitted.ToJson(), draft.ToJson())
                && SiteExtras.Same(publishedJson, await withExtras(published.ToJson()));
        }

        /// <summary>
        /// The content as the new template can hold it. A palette or font the template doesn't have becomes
        /// its first; an accent chosen against another palette goes with that palette.
        /// </summary>
        public static SiteContentDocument Fitted(SiteContentDocument content, SiteTemplate target)
        {
            var keepsPalette = target.FindPalette(content.Theme.Palette) != null;
            var fitted = new SiteContentDocument
            {
                Theme = new SiteContentTheme(
                    keepsPalette ? content.Theme.Palette : target.Palettes[0].Key,
                    keepsPalette ? content.Theme.Accent : null,
                    target.FindFont(content.Theme.Font) != null ? content.Theme.Font : target.Fonts[0].Key),
                Text = content.Text,
                // Formatting goes only where the new template has a formatted field of that name; its plain words stay either way
                Rich = content.Rich?.Where(r => target.FindField(r.Key)?.Type == SiteTemplateFieldTypes.RichText).ToDictionary(r => r.Key, r => r.Value) is { Count: > 0 } rich ? rich : null,
                Links = content.Links,
                Categories = content.Categories,
                Logo = content.Logo,
                Icon = content.Icon,
            };

            return fitted.Validate(target).Any(p => p.Field == "theme.accent")
                ? new SiteContentDocument { Theme = fitted.Theme with { Accent = null }, Text = fitted.Text, Rich = fitted.Rich, Links = fitted.Links, Categories = fitted.Categories, Logo = fitted.Logo, Icon = fitted.Icon }
                : fitted;
        }

        private async Task StoreAsync(Pending? pending, CancellationToken cancellationToken)
        {
            var row = await context.TenantSettings.FirstOrDefaultAsync(s => s.Section == Section, cancellationToken);
            if (row == null)
            {
                if (pending == null)
                {
                    return;
                }
                row = new TenantSetting { Section = Section };
                context.TenantSettings.Add(row);
            }

            row.Json = pending == null ? "{}" : JsonSerializer.Serialize(pending, JsonOptions);
            await context.SaveChangesAsync(cancellationToken);
        }

        private static Pending? Read(string? json)
        {
            if (string.IsNullOrWhiteSpace(json))
            {
                return null;
            }
            try
            {
                return JsonSerializer.Deserialize<Pending>(json, JsonOptions);
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }

    /// <summary>
    /// Starts moving the site to another template, or to a newer version of its own. The site keeps its
    /// current look until the new one's images are ready, usually within a minute or two; the editing screen
    /// shows the change as under way until then.
    /// </summary>
    /// <param name="Template">Key of the template to move to, e.g. "gallery"</param>
    [Authorize(Policy = PolicyNames.SitePublish)]
    public record ChangeSiteTemplateCommand(string? Template) : IRequest<SiteTemplateChangeModel>;

    public class ChangeSiteTemplateCommandHandler(SiteContentReader reader, SiteTemplateCatalog catalog, SiteTemplateChanger changer)
        : IRequestHandler<ChangeSiteTemplateCommand, SiteTemplateChangeModel>
    {
        public async Task<SiteTemplateChangeModel> Handle(ChangeSiteTemplateCommand request, CancellationToken cancellationToken)
        {
            // Only a site that is on a template can move to another
            var current = reader.Template();

            // One of its own platform's: the template it is on says which that is
            var target = catalog.Latest(request.Template?.Trim().ToLowerInvariant(), current.Platform);
            if (target?.ManifestJson == null)
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.Template), "Choose one of the templates.")]);
            }
            if (target.Key == current.Key && target.Version == current.Version && !await changer.IsHalfDoneAsync(cancellationToken))
            {
                throw new ConflictException($"This site already uses the {target.Name} template.");
            }

            return await changer.RequestAsync(target, cancellationToken);
        }
    }

    /// <summary>
    /// Gives up a change of template that hasn't finished. The site stays as it is. If the change completes
    /// in the same moment, it stands; and one that has already moved the site's record is finished instead.
    /// </summary>
    [Authorize(Policy = PolicyNames.SitePublish)]
    public record CancelSiteTemplateChangeCommand : IRequest;

    public class CancelSiteTemplateChangeCommandHandler(SiteContentReader reader, SiteTemplateChanger changer) : IRequestHandler<CancelSiteTemplateChangeCommand>
    {
        public async Task Handle(CancelSiteTemplateChangeCommand request, CancellationToken cancellationToken)
        {
            var current = reader.Template();
            if (await changer.IsHalfDoneAsync(cancellationToken))
            {
                await changer.CompleteAsync(current.Key, current.Version, cancellationToken);
                return;
            }
            await changer.ClearAsync(cancellationToken);
        }
    }
    /// <summary>
    /// The templates a new site can be created on, for the platform's own screens. Outside any tenant, so
    /// none is marked as current.
    /// </summary>
    [RequiresPlatformAdmin]
    public record GetSiteTemplatesQuery : IRequest<List<SiteTemplateOption>>;

    public class GetSiteTemplatesQueryHandler(SiteTemplateCatalog catalog) : IRequestHandler<GetSiteTemplatesQuery, List<SiteTemplateOption>>
    {
        public Task<List<SiteTemplateOption>> Handle(GetSiteTemplatesQuery request, CancellationToken cancellationToken) =>
            Task.FromResult(catalog.Choices()
                .Select(t => new SiteTemplateOption(t.Key, t.Version, t.Name, t.Description, Current: false, Platform: t.Platform))
                .ToList());
    }
}
