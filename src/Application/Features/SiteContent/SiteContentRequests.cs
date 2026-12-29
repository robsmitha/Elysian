using Elysian.Application.Exceptions;
using Elysian.Application.Features.Samples;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.SiteContent
{
    /// <param name="Template">What the site's template lets its owner change; the editing screen is built from it</param>
    /// <param name="Draft">The content being edited. A site nobody has edited yet gets the template's defaults.</param>
    /// <param name="PublishedVersion">The version visitors see, or null when nothing has been published</param>
    /// <param name="HasUnpublishedChanges">The draft differs from what visitors see</param>
    /// <param name="Templates">The templates the site could be drawn with, the current one among them</param>
    /// <param name="TemplateChange">A change of template that is under way, or null</param>
    /// <param name="LogoUrl">Where the draft's logo can be looked at, or null when it has none</param>
    /// <param name="IconUrl">Where the draft's icon can be looked at, in its largest size, or null when it has none</param>
    public sealed record SiteContentModel(SiteTemplate Template, SiteContentDocument Draft, int? PublishedVersion,
        DateTimeOffset? PublishedAt, bool HasUnpublishedChanges, IReadOnlyList<SiteTemplateOption>? Templates = null,
        SiteTemplateChangeModel? TemplateChange = null, string? LogoUrl = null, string? IconUrl = null);

    public sealed record SiteContentPublishedModel(int Version, DateTimeOffset PublishedAt);

    public sealed record SitePreviewLinkModel(string Token, DateTimeOffset ExpiresAt);

    /// <param name="TemplateKey">The template the content belongs to, so whoever draws the preview uses the right one</param>
    /// <param name="Testimonials">The testimonials the site shows, which are no part of the draft: they ride with it so a preview has them too</param>
    /// <param name="Blog">The published posts, for the same reason</param>
    /// <param name="Samples">Which places show samples. An owner's preview always has them, whether or not visitors do yet.</param>
    public sealed record SiteContentPreviewModel(string TemplateKey, int TemplateVersion, SiteContentDocument Content,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<Testimonials.PublishedTestimonial>? Testimonials = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Blog.PublishedBlog? Blog = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        EdgeSamples? Samples = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Stays.PublishedStays? Stays = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Business.PublishedBusiness? Business = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        Shop.PublishedCatalog? Catalog = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        IReadOnlyList<string>? OrderWays = null);

    /// <summary>
    /// The current tenant's site content for editing: its template's schema, the draft, and what is live
    /// </summary>
    [Authorize(Policy = PolicyNames.SiteRead)]
    public record GetSiteContentQuery : IRequest<SiteContentModel>;

    public class GetSiteContentQueryHandler(ElysianContext context, SiteContentReader reader, SiteTemplateChanger? changer = null,
        IPlacementStore? store = null) : IRequestHandler<GetSiteContentQuery, SiteContentModel>
    {
        public async Task<SiteContentModel> Handle(GetSiteContentQuery request, CancellationToken cancellationToken)
        {
            var template = reader.Template();
            var draft = await reader.DraftAsync(template, cancellationToken);

            var published = await context.SiteContentVersions.AsNoTracking()
                .OrderByDescending(v => v.Version)
                .FirstOrDefaultAsync(cancellationToken);

            return new SiteContentModel(template, draft, published?.Version, published?.CreatedAt,
                // What was published carries the testimonials, the sign-up and the blog's mark beside the wording, so
                // the draft is given today's before the two are compared: without them a site that has any of the
                // three would look changed for ever
                HasUnpublishedChanges: published == null
                    || !(published.TemplateKey == template.Key && published.TemplateVersion == template.Version
                        ? SiteExtras.Same(published.Json, await context.WithExtrasAsync(draft.ToJson(), cancellationToken))
                        : await SiteTemplateChanger.ShowsAsync(published.Json, draft, template, json => context.WithExtrasAsync(json, cancellationToken))),
                Templates: changer?.Options() ?? [],
                TemplateChange: changer == null ? null : await changer.PendingAsync(cancellationToken),
                LogoUrl: draft.Logo == null || store == null
                    ? null
                    : store.GetPublicUrl(SiteLogoPaths.File(reader.Tenant.Identifier!, draft.Logo.Version, draft.Logo.Height)),
                IconUrl: draft.Icon == null || store == null
                    ? null
                    : store.GetPublicUrl(SiteIconPaths.File(reader.Tenant.Identifier!, draft.Icon.Version, draft.Icon.Size)));
        }
    }

    /// <summary>
    /// Saves the draft. It is checked against the site's template first, and nothing is stored when anything
    /// is wrong: each problem comes back against its field, e.g. "text.home.heading". Visitors see no change
    /// until the draft is published.
    /// </summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record SaveSiteContentDraftCommand(SiteContentDocument? Content) : IRequest<SiteContentDocument>;

    public class SaveSiteContentDraftCommandHandler(ElysianContext context, SiteContentReader reader, SiteManifestReader? manifests = null)
        : IRequestHandler<SaveSiteContentDraftCommand, SiteContentDocument>
    {
        public async Task<SiteContentDocument> Handle(SaveSiteContentDraftCommand request, CancellationToken cancellationToken)
        {
            var template = reader.Template();

            var row = await context.SiteContentDrafts.FirstOrDefaultAsync(cancellationToken);

            // The logo and the icon are not the editing screen's to send: whatever arrives, the stored ones are kept
            var kept = row == null ? null : SiteContentDocument.FromJson(row.Json);
            var content = SiteContentReader.Checked(request.Content?.WithLogo(kept?.Logo).WithIcon(kept?.Icon), template);

            if (row == null)
            {
                row = new SiteContentDraft();
                context.SiteContentDrafts.Add(row);
            }

            row.Json = content.ToJson();
            row.TemplateKey = template.Key;
            row.TemplateVersion = template.Version;
            await context.SaveChangesAsync(cancellationToken);

            // The site's manifest carries the owner's category names, which may just have changed
            manifests?.Invalidate();
            return content;
        }
    }

    /// <summary>
    /// Makes the draft what visitors see. Write first, switch second: the draft becomes a new numbered version,
    /// that version is written to the edge, and only then is the site pointed at it. If any step fails the
    /// previous version keeps serving, and publishing again makes a fresh version.
    ///
    /// Samples never go on a site by accident: while any are left, whoever publishes says what is to become
    /// of them, until they have once said to publish with them.
    /// </summary>
    /// <param name="Samples">"remove" takes what is left of them away first; "keep" publishes with them</param>
    [Authorize(Policy = PolicyNames.SitePublish)]
    public record PublishSiteContentCommand(string? Samples = null) : IRequest<SiteContentPublishedModel>
    {
        public const string RemoveSamples = "remove";
        public const string KeepSamples = "keep";
    }

    public class PublishSiteContentCommandHandler(ElysianContext context, PlatformContext platform, SiteContentReader reader,
        ISiteContentEdge edge, ILogger<PublishSiteContentCommandHandler> logger, SampleContentService? samples = null)
        : IRequestHandler<PublishSiteContentCommand, SiteContentPublishedModel>
    {
        public const string SamplesLeft = "Your site still has sample content. Choose whether to remove it or to publish with it.";

        public async Task<SiteContentPublishedModel> Handle(PublishSiteContentCommand request, CancellationToken cancellationToken)
        {
            var template = reader.Template();
            var tenant = reader.Tenant;

            // Checked again: the template may have moved on since the draft was saved
            var content = SiteContentReader.Checked(await reader.DraftAsync(template, cancellationToken), template);
            if (samples != null && await samples.SummaryAsync(cancellationToken) is { AskToPublish: true })
            {
                switch (request.Samples)
                {
                    case PublishSiteContentCommand.RemoveSamples:
                        await samples.RemoveAsync(null, republish: false, cancellationToken);
                        content = SiteContentReader.Checked(await reader.DraftAsync(template, cancellationToken), template);
                        break;
                    case PublishSiteContentCommand.KeepSamples:
                        await samples.KeepAsync(cancellationToken);
                        break;
                    default:
                        throw new ConflictException(SamplesLeft);
                }
            }
            // The testimonials that are shown go out with the wording: they are part of what the edge draws
            var json = await context.WithExtrasAsync(content.ToJson(), cancellationToken);
            if (json.Length > SiteContentDocument.MaxLength)
            {
                throw new ConflictException("Your wording and testimonials together are too long to publish. Shorten or hide a testimonial, then publish again.");
            }

            var last = await context.SiteContentVersions.MaxAsync(v => (int?)v.Version, cancellationToken) ?? 0;
            var version = new SiteContentVersion
            {
                Version = last + 1,
                Json = json,
                TemplateKey = template.Key,
                TemplateVersion = template.Version,
            };
            context.SiteContentVersions.Add(version);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // The unique index refused the number: someone else published at the same moment
                throw new ConflictException("The site was published a moment ago by someone else. Check the result, then publish again if it's still needed.");
            }

            await edge.WriteVersionWithExtrasAsync(context, tenant.Identifier!, version.Version, template.Key, template.Version, json, cancellationToken);
            await edge.PointToVersionAsync(tenant.Identifier!, version.Version, cancellationToken);

            // The record of which version is live. The edge already serves it, so a failure here is logged
            // and not thrown: the owner's publish worked.
            try
            {
                var row = await platform.Tenants.FirstOrDefaultAsync(t => t.Id == tenant.Id, cancellationToken);
                if (row != null)
                {
                    row.ContentVersion = version.Version;
                    await platform.SaveChangesAsync(cancellationToken);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Published site content version {Version} for {Tenant}, but could not record it on the tenant", version.Version, tenant.Identifier);
            }

            if (samples != null)
            {
                await samples.RefreshQuietlyAsync(cancellationToken);
            }
            return new SiteContentPublishedModel(version.Version, version.CreatedAt);
        }
    }

    /// <summary>
    /// Issues a short-lived token that opens the draft through <see cref="GetSiteContentPreviewQuery"/>, so an
    /// owner can look at unpublished changes on the public site without signing in there
    /// </summary>
    [Authorize(Policy = PolicyNames.SiteRead)]
    public record CreateSitePreviewLinkCommand : IRequest<SitePreviewLinkModel>;

    public class CreateSitePreviewLinkCommandHandler(SiteContentReader reader, ISitePreviewTokens tokens)
        : IRequestHandler<CreateSitePreviewLinkCommand, SitePreviewLinkModel>
    {
        public Task<SitePreviewLinkModel> Handle(CreateSitePreviewLinkCommand request, CancellationToken cancellationToken)
        {
            // Only a site with a template has anything to preview
            reader.Template();
            var (token, expiresAt) = tokens.Issue(reader.Tenant.Identifier!);
            return Task.FromResult(new SitePreviewLinkModel(token, expiresAt));
        }
    }

    /// <summary>
    /// Anonymous read of the current tenant's draft, for whoever holds an unexpired token from
    /// <see cref="CreateSitePreviewLinkCommand"/>. Hosts must not cache the response. A bad or expired token is
    /// "not found", with no hint of why.
    /// </summary>
    public record GetSiteContentPreviewQuery(string? Token) : IRequest<SiteContentPreviewModel>;

    public class GetSiteContentPreviewQueryHandler(SiteContentReader reader, ISitePreviewTokens tokens, SampleEdge? samples = null)
        : IRequestHandler<GetSiteContentPreviewQuery, SiteContentPreviewModel>
    {
        private const string NotFound = "This preview link is not valid or has expired.";

        public async Task<SiteContentPreviewModel> Handle(GetSiteContentPreviewQuery request, CancellationToken cancellationToken)
        {
            if (!tokens.IsValid(reader.Tenant.Identifier!, request.Token))
            {
                throw new NotFoundException(NotFound);
            }

            SiteTemplate template;
            try
            {
                template = reader.Template();
            }
            catch (ConflictException)
            {
                throw new NotFoundException(NotFound);
            }

            var shown = await reader.ShownTestimonialsAsync(cancellationToken);
            var blog = await reader.PublishedPostsAsync(cancellationToken);
            return new SiteContentPreviewModel(template.Key, template.Version, await reader.DraftAsync(template, cancellationToken), shown.Count > 0 ? shown : null,
                blog.Posts.Count > 0 ? blog : null,
                samples != null && await reader.SampleStateAsync(cancellationToken) is { On: true } state ? await samples.StateAsync(state, template, cancellationToken) : null,
                await reader.ListedStaysAsync(cancellationToken) is { Properties.Count: > 0 } stays ? stays : null,
                // A local business's locations and a shop's things for sale as they are now, saved or not yet published:
                // none of them is part of the draft, and a preview without them would show the site as it last went live
                await reader.ShownBusinessAsync(cancellationToken) is { Locations.Count: > 0 } business ? business : null,
                await reader.ShownCatalogAsync(cancellationToken) is { Items.Count: > 0 } catalog ? catalog : null,
                await reader.OrderWaysAsync(cancellationToken) is { Count: > 0 } ways ? ways : null);
        }
    }

    /// <summary>
    /// What the site content requests share: the current tenant, its template, and its draft
    /// </summary>
    public class SiteContentReader(ElysianContext context, SiteTemplateCatalog catalog,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor)
    {
        public ElysianTenantInfo Tenant => multiTenantContextAccessor.MultiTenantContext.TenantInfo!;

        /// <exception cref="ConflictException">The site has no template, or this host doesn't have its version</exception>
        public SiteTemplate Template()
        {
            var tenant = Tenant;
            if (string.IsNullOrEmpty(tenant.TemplateKey) || tenant.TemplateVersion == null)
            {
                throw new ConflictException("This site has its own code, not a shared template, so its colours and wording aren't edited here.");
            }

            return catalog.Find(tenant.TemplateKey, tenant.TemplateVersion)
                ?? throw new ConflictException($"This site uses the {tenant.TemplateKey} template, version {tenant.TemplateVersion}, which this host doesn't have.");
        }

        /// <summary>The testimonials the site shows, as its published content carries them, and its samples</summary>
        public async Task<List<Testimonials.PublishedTestimonial>> ShownTestimonialsAsync(CancellationToken cancellationToken) =>
            await Testimonials.SiteTestimonials.ShownAsync(context, cancellationToken, samples: true);

        /// <summary>The site's published posts, and its samples</summary>
        public async Task<Blog.PublishedBlog> PublishedPostsAsync(CancellationToken cancellationToken) =>
            await Blog.Posts.PublishedAsync(context, cancellationToken, samples: true);

        public Task<SampleState?> SampleStateAsync(CancellationToken cancellationToken) => context.SampleStateAsync(cancellationToken);

        /// <summary>A local business's shown locations, a shop's things for sale and the ways it takes orders: beside the draft, as the posts are</summary>
        public Task<Business.PublishedBusiness> ShownBusinessAsync(CancellationToken cancellationToken) => Business.PublishedBusinesses.PublishedBusinessAsync(context, cancellationToken);

        public async Task<Shop.PublishedCatalog> ShownCatalogAsync(CancellationToken cancellationToken) => (await Shop.PublishedCatalogs.PublishedShopAsync(context, cancellationToken)).Catalog;

        public Task<IReadOnlyList<string>> OrderWaysAsync(CancellationToken cancellationToken) => Shop.ShopOrdering.OrderWaysAsync(context, cancellationToken);

        /// <summary>A stays site's listed properties, which ride beside the draft as the posts do</summary>
        public Task<Stays.PublishedStays> ListedStaysAsync(CancellationToken cancellationToken) =>
            Stays.PublishedStayProperties.PublishedStaysAsync(context, cancellationToken);

        /// <summary>
        /// The stored draft, or the template's defaults when nothing has been saved. A draft saved under
        /// another template version is read as it is; saving or publishing checks it against the current one.
        /// </summary>
        public async Task<SiteContentDocument> DraftAsync(SiteTemplate template, CancellationToken cancellationToken)
        {
            var row = await context.SiteContentDrafts.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
            if (row != null)
            {
                return SiteContentDocument.FromJson(row.Json).Normalize();
            }

            var usual = SiteContentDocument.DefaultFor(template);
            // A stays site has no samples to bring its name with them. Until its owner words it, it is called
            // what it was named when it was made, which is the name its emails already carry, and never the
            // template's stand-in. A photographer's site is left exactly as it was.
            if (template.Platform == Elysian.Domain.Platforms.PlatformNames.Stays && FirstName(template) is { } name)
            {
                usual = new SiteContentDocument
                {
                    Theme = usual.Theme, Text = new Dictionary<string, string> { [NameField] = name }, Links = usual.Links, Categories = usual.Categories,
                };
            }
            return usual.Normalize();
        }

        public const string NameField = "site.name";

        /// <summary>The site's own name, when the template has somewhere for it and it fits there</summary>
        private string? FirstName(SiteTemplate template)
        {
            var name = SiteContentRules.NormalizeText(multiTenantContextAccessor.MultiTenantContext?.TenantInfo?.Name ?? string.Empty);
            return name.Length > 0 && !name.Contains('\n') && template.FindField(NameField) is { } field && SiteContentRules.TextProblem(field, name) == null ? name : null;
        }

        /// <summary>
        /// The content normalized, or a validation error listing everything wrong with it
        /// </summary>
        public static SiteContentDocument Checked(SiteContentDocument? content, SiteTemplate template)
        {
            if (content == null)
            {
                throw new CustomValidationException([new ValidationFailure("content", "There is no content to save.")]);
            }

            var normalized = content.Normalize();
            if (normalized.ToJson().Length > SiteContentDocument.MaxLength)
            {
                throw new CustomValidationException([new ValidationFailure("content", $"The content is larger than {SiteContentDocument.MaxLength / 1024} KB.")]);
            }

            var problems = normalized.Validate(template);
            if (problems.Count > 0)
            {
                throw new CustomValidationException(problems.Select(p => new ValidationFailure(p.Field, p.Message)));
            }
            return normalized;
        }
    }
}
