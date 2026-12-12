using System.Text.Json.Nodes;
using Elysian.Application.Features.Blog;
using Elysian.Application.Features.MailingList;
using Elysian.Application.Interfaces;
using Elysian.Application.Features.Testimonials;
using Elysian.Infrastructure.Context;

namespace Elysian.Application.Features.SiteContent
{
    /// <summary>
    /// What a site's published content carries besides its owner's wording: the testimonials that are shown
    /// and the invitation to join the mailing list. Each has its own page in the admin app and its own
    /// table; the edge draws pages from one document, so they ride in it. A site with none of them publishes
    /// exactly the document it did before any of them existed.
    /// </summary>
    public static class SiteExtras
    {
        /// <summary><paramref name="contentJson"/> with today's extras in it, and no others</summary>
        public static async Task<string> WithExtrasAsync(this ElysianContext context, string contentJson, CancellationToken cancellationToken)
        {
            var json = SiteTestimonials.WithTestimonials(contentJson, await context.ShownAsync(cancellationToken));
            json = MailingLists.WithSignup(json, await context.SignupAsync(cancellationToken));
            return Posts.WithBlog(json, await context.PublishedAsync(cancellationToken));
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
            await edge.WriteVersionAsync(tenantIdentifier, version, templateKey, templateVersion, json, cancellationToken);
        }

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
