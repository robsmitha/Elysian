using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Samples;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Testimonials
{
    /// <summary>One testimonial as the site's pages get it: the three pieces of text and nothing else</summary>
    /// <param name="Photo">Left out when there is none, so a site with no photos beside its testimonials publishes what it did before</param>
    public sealed record PublishedTestimonial(string Quote, string Name, string? Detail,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] Blog.PublishedPhoto? Photo = null,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)] bool Sample = false);

    /// <summary>What the photographer sees of one</summary>
    /// <param name="IsSample">Put there to show what one looks like; nobody said it</param>
    public sealed record TestimonialModel(Guid TestimonialId, string Quote, string Name, string? Detail, string Status, string Source,
        DateTimeOffset? SubmittedAt, DateTimeOffset CreatedAt, Guid? PhotoId = null, bool IsSample = false);

    /// <param name="OnSite">
    /// False when the change is saved and the site could not be updated just now, or has never been published:
    /// it then shows the next time the site is published.
    /// </param>
    public sealed record TestimonialsModel(IReadOnlyList<TestimonialModel> Items, IReadOnlyList<TestimonialRequestModel> Asked, bool OnSite, bool CanAsk);

    public sealed record TestimonialRequestModel(Guid RequestId, string Name, string Email, DateTimeOffset AskedAt, DateTimeOffset ExpiresAt);

    public static class SiteTestimonials
    {
        public const string NotFound = "That testimonial isn't here any more.";
        public const string TooMany = "Your site shows up to 24 testimonials. Hide one before showing another.";

        /// <summary>The key the published content carries them under</summary>
        public const string ContentKey = "testimonials";

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        /// <summary>Trimmed, with Windows line endings made plain and runs of blank lines cut to one</summary>
        public static string CleanQuote(string? quote)
        {
            var lines = SiteContentRules.NormalizeText(quote ?? string.Empty).Split('\n').Select(line => line.Trim());
            var kept = new List<string>();
            foreach (var line in lines)
            {
                if (line.Length > 0 || (kept.Count > 0 && kept[^1].Length > 0))
                {
                    kept.Add(line);
                }
            }
            return string.Join('\n', kept).Trim();
        }

        public static string? CleanLine(string? value) => string.IsNullOrWhiteSpace(value) ? null : string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

        /// <summary>The ones on the site, in the order the site shows them</summary>
        /// <param name="samples">Whether samples are among them; left out, when visitors may see the site's</param>
        public static async Task<List<PublishedTestimonial>> ShownAsync(this ElysianContext context, CancellationToken cancellationToken, bool? samples = null)
        {
            var withSamples = samples ?? await context.SamplesShownAsync(cancellationToken);
            // Where there isn't room for all of them it is the samples that go
            var shown = (await context.Testimonials.AsNoTracking()
                .Where(t => t.Status == TestimonialStatuses.Shown && (withSamples || !t.IsSample))
                .OrderBy(t => t.IsSample).ThenBy(t => t.SortOrder).ThenBy(t => t.CreatedAt)
                .Take(Testimonial.MaxShown)
                .Select(t => new { t.Quote, t.Name, t.Detail, t.PhotoId, t.IsSample, t.SortOrder, t.CreatedAt })
                .ToListAsync(cancellationToken))
                .OrderBy(t => t.SortOrder).ThenBy(t => t.CreatedAt).ToList();
            var ids = shown.Select(t => t.PhotoId).OfType<Guid>().Distinct().ToList();
            // A photo that has since been deleted, or isn't ready, is simply not drawn
            var photos = ids.Count == 0 ? []
                : (await context.Photos.AsNoTracking().Where(p => ids.Contains(p.PhotoId) && p.Status == PhotoStatus.Ready).ToListAsync(cancellationToken))
                    .Where(p => p.Version > 0 && p.Width > 0 && p.Height > 0 && p.VariantWidths.Count > 0)
                    .ToDictionary(p => p.PhotoId, p => new Blog.PublishedPhoto(p.PhotoId, p.Version, [.. p.VariantWidths.Order()], p.Width!.Value, p.Height!.Value, p.AltText));
            return [.. shown.Select(t => new PublishedTestimonial(t.Quote, t.Name, t.Detail, t.PhotoId is { } id && photos.TryGetValue(id, out var photo) ? photo : null, t.IsSample))];
        }

        /// <summary>
        /// Published content with these testimonials in it, and no others. With none, the key is left out, so a
        /// site that has never had one publishes exactly what it did before.
        /// </summary>
        public static string WithTestimonials(string contentJson, IReadOnlyList<PublishedTestimonial> shown)
        {
            // Content that has none and gets none is passed through untouched, byte for byte
            if (shown.Count == 0 && !contentJson.Contains($"\"{ContentKey}\"", StringComparison.Ordinal))
            {
                return contentJson;
            }
            var root = JsonNode.Parse(contentJson)!.AsObject();
            root.Remove(ContentKey);
            if (shown.Count > 0)
            {
                root[ContentKey] = JsonSerializer.SerializeToNode(shown, Json);
            }
            return root.ToJsonString(SiteTemplate.JsonOptions);
        }

        public static TestimonialModel ToModel(this Testimonial t) =>
            new(t.TestimonialId, t.Quote, t.Name, t.Detail, t.Status, t.Source, t.SubmittedAt, t.CreatedAt, t.PhotoId, t.IsSample);

        /// <summary>The email asking a client for a few words. The photographer's note is text they typed: encoded.</summary>
        public static OutgoingEmail AskEmail(string siteName, string to, string name, string link, string? note, string? replyTo)
        {
            static string Encode(string value) => WebUtility.HtmlEncode(value);
            const string font = "font-family: Arial, sans-serif; font-size: 15px; line-height: 1.5; color: #222222;";

            var first = name.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? name;
            var ask = "It was a pleasure working with you. If you have a minute, would you share a few words about how it went? It helps other people decide, and it means a lot to me.";
            var html = $"""
                <p style="{font}">Hi {Encode(first)},</p>
                {(string.IsNullOrWhiteSpace(note) ? $"""<p style="{font}">{Encode(ask)}</p>""" : $"""<p style="{font} white-space: pre-wrap;">{Encode(note.Trim())}</p>""")}
                <p style="{font}"><a href="{Encode(link)}" style="display: inline-block; padding: 10px 18px; background: #222222; color: #ffffff; text-decoration: none; border-radius: 4px;">Write a few words</a></p>
                <p style="font-family: Arial, sans-serif; font-size: 13px; color: #555555;">Nothing you write is shown on the site until {Encode(siteName)} has read it. The link works for {TestimonialRequest.DaysToAnswer} days.</p>
                <p style="{font}">{Encode(siteName)}</p>
                """;
            var text = $"Hi {first},\n\n{(string.IsNullOrWhiteSpace(note) ? ask : note.Trim())}\n\nWrite a few words: {link}\n\nNothing you write is shown on the site until {siteName} has read it. The link works for {TestimonialRequest.DaysToAnswer} days.\n\n{siteName}";

            return new OutgoingEmail(to, $"A few words about your session with {siteName}?", html, text, ReplyTo: replyTo);
        }

        /// <summary>The request a link's token opens, when it is still open: not answered, not expired</summary>
        public static async Task<TestimonialRequest?> OpenRequestAsync(this ElysianContext context, string? token, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (!BookingLinkTokens.IsWellFormed(token))
            {
                return null;
            }
            var hash = BookingLinkTokens.Hash(token!);
            var request = await context.TestimonialRequests.FirstOrDefaultAsync(r => r.TokenHash == hash, cancellationToken);
            return request == null || request.AnsweredAt != null || request.ExpiresAt <= now ? null : request;
        }
    }

    /// <summary>
    /// Puts what rides in the published content (<see cref="SiteExtras"/>: the testimonials that are shown,
    /// the mailing list's invitation) onto the live site. It makes a new version: the content visitors see
    /// now, with today's extras in it. The draft the owner may be editing is not touched and not published.
    ///
    /// A site with its own code has no published content to carry them. Its extras are written to the edge
    /// on their own (<c>EdgeKeys.Extras</c>), where the site's own Worker reads them, so "on your site"
    /// means the same thing on both kinds of site.
    /// </summary>
    public class SiteExtrasPublisher(ElysianContext context, PlatformContext platform, ISiteContentEdge edge,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, ILogger<SiteExtrasPublisher> logger,
        SiteTemplateCatalog? templates = null, SampleEdge? samples = null)
    {
        /// <returns>
        /// True when the site now shows them (or already did). False when it has never been published, is on a
        /// template this host doesn't have, or the edge could not be written: they then go out with the next publish.
        /// Never throws for those: the testimonial itself is saved.
        /// </returns>
        /// <param name="change">A change to make to the wording visitors see as well</param>
        public async Task<bool> PublishAsync(CancellationToken cancellationToken, Func<SiteContentDocument, SiteContentDocument>? change = null)
        {
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!;
            try
            {
                if (HasOwnCode(tenant))
                {
                    return await PublishOwnAsync(tenant, cancellationToken);
                }

                var live = await context.SiteContentVersions.AsNoTracking().OrderByDescending(v => v.Version).FirstOrDefaultAsync(cancellationToken);
                if (live == null)
                {
                    // Before its first publish a site with samples shows those, and they may just have changed
                    if (samples != null)
                    {
                        await samples.RefreshQuietlyAsync(cancellationToken);
                    }
                    return false;
                }

                var (contentJson, templateKey, templateVersion) = (live.Json, live.TemplateKey, live.TemplateVersion);
                if (templateKey != tenant.TemplateKey || templateVersion != tenant.TemplateVersion)
                {
                    // Published before the site changed template: it goes out again as one of the template it is on now
                    if (templates?.Find(tenant.TemplateKey, tenant.TemplateVersion) is not { } template)
                    {
                        return false;
                    }
                    contentJson = SiteTemplateChanger.Fitted(SiteContentDocument.FromJson(live.Json).Normalize(), template).ToJson();
                    (templateKey, templateVersion) = (template.Key, template.Version);
                }

                if (change != null)
                {
                    contentJson = change(SiteContentDocument.FromJson(contentJson).Normalize()).ToJson();
                }

                var json = await context.WithExtrasAsync(contentJson, cancellationToken);
                if (SiteExtras.Same(json, live.Json))
                {
                    // Saved as this before, and the edge never got it: the write failed part way. Given to it again.
                    var behind = await platform.Tenants.FirstOrDefaultAsync(t => t.Id == tenant.Id && t.ContentVersion < live.Version, cancellationToken);
                    if (behind != null)
                    {
                        await edge.WriteVersionWithExtrasAsync(context, tenant.Identifier!, live.Version, live.TemplateKey, live.TemplateVersion, live.Json, cancellationToken);
                        await edge.PointToVersionAsync(tenant.Identifier!, live.Version, cancellationToken);
                        behind.ContentVersion = live.Version;
                        await platform.SaveChangesAsync(cancellationToken);
                    }
                    return true;
                }
                if (json.Length > SiteContentDocument.MaxLength)
                {
                    return false;
                }

                var version = new SiteContentVersion { Version = live.Version + 1, Json = json, TemplateKey = templateKey, TemplateVersion = templateVersion };
                context.SiteContentVersions.Add(version);
                await context.SaveChangesAsync(cancellationToken);

                await edge.WriteVersionWithExtrasAsync(context, tenant.Identifier!, version.Version, version.TemplateKey, version.TemplateVersion, json, cancellationToken);
                await edge.PointToVersionAsync(tenant.Identifier!, version.Version, cancellationToken);

                var row = await platform.Tenants.FirstOrDefaultAsync(t => t.Id == tenant.Id, cancellationToken);
                if (row != null)
                {
                    row.ContentVersion = version.Version;
                    await platform.SaveChangesAsync(cancellationToken);
                }
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "A change for {Tenant} was saved but could not be put on the site", tenant.Identifier);
                return false;
            }
        }

        /// <summary>A site with its own code: not drawn with a shared template, so it has no published content</summary>
        private static bool HasOwnCode(ElysianTenantInfo tenant) =>
            string.IsNullOrEmpty(tenant.TemplateKey) && !string.Equals(tenant.Runtime, RuntimeNames.Cloud, StringComparison.OrdinalIgnoreCase);

        /// <summary>Whether the site has the Clients add-on right now, which its pages show a sign-in link for</summary>
        private Task<bool> HasClientsAsync(ElysianTenantInfo tenant, CancellationToken cancellationToken) =>
            platform.TenantModules.AsNoTracking().AnyAsync(m => m.TenantId == tenant.Id && m.ModuleKey == ModuleNames.Studio && m.Status != TenantModuleStatus.Suspended, cancellationToken);

        /// <summary>
        /// A site with its own code: writes today's extras to the edge under the next number. The number
        /// and the mark are recorded only after the edge has them, so a write that fails is tried again.
        /// </summary>
        private async Task<bool> PublishOwnAsync(ElysianTenantInfo tenant, CancellationToken cancellationToken)
        {
            var row = await platform.Tenants.FirstOrDefaultAsync(t => t.Id == tenant.Id, cancellationToken);
            if (row == null)
            {
                return false;
            }
            var version = (row.ExtrasVersion ?? 0) + 1;
            var (head, blogJson, mark) = await context.ExtrasAsync(tenant.Identifier!, await HasClientsAsync(tenant, cancellationToken), version, cancellationToken);
            if (row.ExtrasMark == mark)
            {
                return true;
            }

            await edge.WriteExtrasAsync(tenant.Identifier!, version, head.ToJson(), blogJson, cancellationToken);

            row.ExtrasVersion = version;
            row.ExtrasMark = mark;
            await platform.SaveChangesAsync(cancellationToken);
            return true;
        }

        /// <summary>
        /// For the job that runs every few minutes: puts a site with its own code back in step when its
        /// extras are not what the edge was last given (a write that failed, the Clients add-on given or
        /// taken away). A site drawn with a shared template is left as it is: it catches up when it is
        /// next published, as it always has.
        /// </summary>
        /// <returns>False only when it was out of step and still is</returns>
        public async Task<bool> CatchUpAsync(CancellationToken cancellationToken)
        {
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!;
            return !HasOwnCode(tenant) || await IsCurrentAsync(cancellationToken) || await PublishAsync(cancellationToken);
        }

        /// <summary>Whether the live site already shows exactly today's extras</summary>
        public async Task<bool> IsCurrentAsync(CancellationToken cancellationToken)
        {
            var tenant = multiTenantContextAccessor.MultiTenantContext.TenantInfo!;
            if (HasOwnCode(tenant))
            {
                var written = await platform.Tenants.AsNoTracking().Where(t => t.Id == tenant.Id).Select(t => t.ExtrasMark).FirstOrDefaultAsync(cancellationToken);
                var (_, _, mark) = await context.ExtrasAsync(tenant.Identifier!, await HasClientsAsync(tenant, cancellationToken), 0, cancellationToken);
                return written == mark;
            }
            var live = await context.SiteContentVersions.AsNoTracking().OrderByDescending(v => v.Version).Select(v => v.Json).FirstOrDefaultAsync(cancellationToken);
            return live != null && SiteExtras.Same(await context.WithExtrasAsync(live, cancellationToken), live);
        }
    }
}
