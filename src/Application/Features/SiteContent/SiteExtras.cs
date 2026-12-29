using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elysian.Application.Features.Blog;
using Elysian.Application.Features.Business;
using Elysian.Application.Features.Contact;
using Elysian.Application.Features.MailingList;
using Elysian.Application.Features.Samples;
using Elysian.Application.Features.Shop;
using Elysian.Application.Features.Stays;
using Elysian.Application.Interfaces;
using Elysian.Application.Features.Testimonials;
using Elysian.Infrastructure.Context;

namespace Elysian.Application.Features.SiteContent
{
    /// <summary>Which of the things a site's own pages link to are switched on right now. Nothing else about the site.</summary>
    /// <param name="Clients">The site has the Clients add-on, so a client can sign in to their page</param>
    /// <param name="Blog">There is at least one published post</param>
    /// <param name="MailingList">The mailing list is open to new people</param>
    public sealed record SiteFeatures(bool Clients, bool Blog, bool MailingList);

    /// <summary>A post as a list of posts shows it: everything but its words</summary>
    public sealed record PublishedPostSummary(string Slug, string Title, string? Excerpt, DateTimeOffset PublishedAt,
        [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] PublishedPhoto? Cover);

    /// <summary>
    /// What a site with its own code is given at the edge, in one document (<c>EdgeKeys.Extras</c>). The
    /// posts' words are kept beside it, under <see cref="Version"/>.
    /// </summary>
    public sealed record SiteExtrasHead(string Tenant, int Version, SiteFeatures Features, PublishedSignup? Signup,
        IReadOnlyList<PublishedTestimonial> Testimonials, IReadOnlyList<PublishedPostSummary> Posts);

    /// <summary>
    /// What a site's published content carries besides its owner's wording: the testimonials that are shown
    /// and the invitation to join the mailing list. Each has its own page in the admin app and its own
    /// table; the edge draws pages from one document, so they ride in it. A site with none of them publishes
    /// exactly the document it did before any of them existed.
    /// </summary>
    public static class SiteExtras
    {
        /// <summary><paramref name="contentJson"/> with today's extras in it, and no others</summary>
        /// <param name="samples">Whether samples are among them; left out, when visitors may see the site's</param>
        public static async Task<string> WithExtrasAsync(this ElysianContext context, string contentJson, CancellationToken cancellationToken, bool? samples = null)
        {
            var json = SiteTestimonials.WithTestimonials(contentJson, await context.ShownAsync(cancellationToken, samples));
            json = MailingLists.WithSignup(json, await context.SignupAsync(cancellationToken));
            json = Posts.WithBlog(json, await context.PublishedAsync(cancellationToken, samples));
            json = PublishedStayProperties.WithStays(json, await context.PublishedStaysAsync(cancellationToken));
            json = PublishedBusinesses.WithBusiness(json, await context.PublishedBusinessAsync(cancellationToken));
            var catalog = (await context.PublishedShopAsync(cancellationToken)).Catalog;
            var ways = catalog.Items.Count > 0 ? await context.OrderWaysAsync(cancellationToken) : [];
            json = PublishedCatalogs.WithCatalog(json, catalog, ways, await context.TipWaysAsync(ways, cancellationToken));
            json = ContactEmails.WithContactForm(json, await context.FormHiddenAsync(cancellationToken));
            return await context.WithSampleFieldsAsync(json, cancellationToken);
        }

        /// <summary>
        /// Writes one version where the edge can read it: the content, and beside it the blog's posts when
        /// there are any. Both are written before anything points at the version. Every publish goes through
        /// here, so the two can't be written apart.
        /// </summary>
        public static async Task WriteVersionWithExtrasAsync(this ISiteContentEdge edge, ElysianContext context, string tenantIdentifier, int version,
            string templateKey, int templateVersion, string json, CancellationToken cancellationToken)
        {
            var blog = await context.PublishedAsync(cancellationToken);
            if (blog.Posts.Count > 0)
            {
                await edge.WriteBlogAsync(tenantIdentifier, version, blog.ToJson(), cancellationToken);
            }
            // A stays site's properties, the same way: there before the version that says they are
            var stays = await context.PublishedStaysAsync(cancellationToken);
            if (stays.Properties.Count > 0)
            {
                await edge.WriteStaysAsync(tenantIdentifier, version, stays.ToJson(), cancellationToken);
            }
            // And a local business's locations
            var business = await context.PublishedBusinessAsync(cancellationToken);
            if (business.Locations.Count > 0)
            {
                await edge.WriteBusinessAsync(tenantIdentifier, version, business.ToJson(), cancellationToken);
            }
            // And a shop's things for sale: each changed item's page, then the list that names them
            await edge.WriteShopAsync(context, tenantIdentifier, version, cancellationToken);
            await edge.WriteVersionAsync(tenantIdentifier, version, templateKey, templateVersion, json, cancellationToken);
        }

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        /// <summary>
        /// Today's extras for a site with its own code: the document its Worker reads, the posts in full
        /// (null when there are none), and a mark made from both that changes when anything in them does.
        /// </summary>
        public static async Task<(SiteExtrasHead Head, string? BlogJson, string Mark)> ExtrasAsync(this ElysianContext context, string tenantIdentifier, bool hasClients,
            int version, CancellationToken cancellationToken)
        {
            var blog = await context.PublishedAsync(cancellationToken);
            var signup = await context.SignupAsync(cancellationToken);
            var head = new SiteExtrasHead(tenantIdentifier, version, new SiteFeatures(hasClients, blog.Posts.Count > 0, signup != null), signup,
                await context.ShownAsync(cancellationToken),
                [.. blog.Posts.Select(p => new PublishedPostSummary(p.Slug, p.Title, p.Excerpt, p.PublishedAt, p.Cover))]);
            var blogJson = blog.Posts.Count > 0 ? blog.ToJson() : null;
            // The version is left out of the mark: the same extras under a new number are still the same
            var marked = JsonSerializer.Serialize(head with { Version = 0 }, Json) + "\n" + blogJson;
            return (head, blogJson, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(marked))).ToLowerInvariant());
        }

        public static string ToJson(this SiteExtrasHead head) => JsonSerializer.Serialize(head, Json);

        /// <summary>Whether two content documents say the same thing, however each is spaced</summary>
        public static bool Same(string a, string b)
        {
            try
            {
                return a == b || JsonNode.DeepEquals(JsonNode.Parse(a), JsonNode.Parse(b));
            }
            catch (System.Text.Json.JsonException)
            {
                return false;
            }
        }
    }
}
