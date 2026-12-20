using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Elysian.Application.Features.RichText;
using Elysian.Application.Features.Samples;
using Elysian.Application.Features.SiteContent;
using Elysian.Application.Features.Stories;
using Elysian.Application.Features.Testimonials;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Blog
{
    /// <summary>
    /// One piece of a post's body as it was kept before a body was one document: "text", "photo", "quote" or
    /// "button". Only read, never written: <see cref="Posts.BodyOf"/> turns a list of these into a document.
    /// </summary>
    internal sealed record PostBlock(string Type, string? Text = null, Guid? PhotoId = null, string? Caption = null, string? By = null,
        string? Label = null, string? Href = null);

    public sealed record PostSummaryModel(Guid PostId, string Slug, string Title, string Status, Guid? CoverPhotoId, DateTimeOffset? PublishedAt, DateTimeOffset ModifiedAt,
        DateTimeOffset? PublishAt = null, bool IsSample = false);

    /// <param name="OnSite">False when a change is saved and the live site doesn't show it yet</param>
    /// <param name="Address">The site's address, for a link to the post, or null for a site with none</param>
    public sealed record PostsModel(IReadOnlyList<PostSummaryModel> Items, bool OnSite, string? Address);

    /// <param name="Body">The post's words and photos as one document (Features/RichText, the "blog" kind), or null when it has none</param>
    public sealed record PostModel(Guid PostId, string Slug, string Title, string? Excerpt, Guid? CoverPhotoId, JsonElement? Body,
        string? SeoTitle, string? SeoDescription, string Status, DateTimeOffset? PublishedAt, DateTimeOffset ModifiedAt, bool OnSite, string? Address,
        DateTimeOffset? PublishAt = null, bool IsSample = false);

    /// <summary>A photo as a page needs it to draw an image with no layout shift</summary>
    public sealed record PublishedPhoto(Guid Id, int Version, IReadOnlyList<int> Widths, int Width, int Height, string? Alt);

    /// <param name="Body">
    /// The post's document with each photo's <c>attrs</c> replaced by what a page needs to draw it:
    /// <c>{ id, version, widths, width, height, alt, caption }</c>. Null when nothing in it can be shown.
    /// </param>
    /// <param name="Sample">A sample post, which its page says to search engines. Left out of everyone else's.</param>
    /// <param name="SampleCover">The sample photo to show it with, when it has no cover of its own</param>
    public sealed record PublishedPost(string Slug, string Title, string? Excerpt, DateTimeOffset PublishedAt, PublishedPhoto? Cover,
        string? SeoTitle, string? SeoDescription, JsonElement? Body,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Sample = false, string? SampleCover = null);

    /// <summary>Every published post of a site, newest first: what the edge draws the blog from</summary>
    public sealed record PublishedBlog(IReadOnlyList<PublishedPost> Posts);

    public static partial class Posts
    {
        public const string NotFound = "That post isn't here any more.";
        public const string TooMany = "Your site has 200 published posts, which is the most it can hold. Take one down before publishing another.";

        /// <summary>The key the published content says "there is a blog" under: how many posts, and a mark that changes when any of them does</summary>
        public const string ContentKey = "blog";

        public static readonly RichTextOptions BodyOptions = new(MaxLength: Post.MaxBodyLength, MaxPhotos: Post.MaxBodyPhotos);

        private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$")]
        private static partial Regex SlugPattern();

        public static bool IsSlug(string? slug) => !string.IsNullOrEmpty(slug) && slug.Length <= Post.MaxSlugLength && SlugPattern().IsMatch(slug);

        public static string SlugFrom(string title)
        {
            var slug = StorySlugs.FromTitle(title);
            return slug == "story" ? "post" : slug;
        }

        /// <summary><paramref name="slug"/>, or it with "-2", "-3"... when another post already has it</summary>
        public static async Task<string> UniqueSlugAsync(this ElysianContext context, string slug, Guid? exceptPostId, CancellationToken cancellationToken)
        {
            var taken = await context.Posts.Where(p => p.PostId != exceptPostId && (p.Slug == slug || p.Slug.StartsWith(slug + "-"))).Select(p => p.Slug).ToListAsync(cancellationToken);
            if (!taken.Contains(slug))
            {
                return slug;
            }
            for (var n = 2; ; n++)
            {
                var candidate = $"{slug}-{n}";
                if (!taken.Contains(candidate))
                {
                    return candidate;
                }
            }
        }

        /// <summary>
        /// A post's body as a document, or null when it has none. A post written before there was an editor
        /// has no <see cref="Post.Body"/>; its old blocks are read as the document they would have been.
        /// </summary>
        public static RichDoc? BodyOf(Post post) => post.Body != null ? RichText.RichText.Read(post.Body, RichTextPreset.Blog) : FromBlocks(post.BlocksJson);

        /// <summary>
        /// Old blocks as one document: a text block's paragraphs, a photo with its caption, a quote whose
        /// last line is who said it, a button. The marks a text block once had ("##", "**") stay as typed.
        /// </summary>
        internal static RichDoc? FromBlocks(string? blocksJson)
        {
            List<PostBlock?> blocks;
            try
            {
                blocks = string.IsNullOrWhiteSpace(blocksJson) ? [] : JsonSerializer.Deserialize<List<PostBlock?>>(blocksJson, Json) ?? [];
            }
            catch (JsonException)
            {
                return null;
            }
            static IEnumerable<JsonNode> Paragraphs(string? text) =>
                RichText.RichText.FromText(text)?.Root["content"]!.AsArray().Select(node => node!.DeepClone()) ?? [];

            var content = new JsonArray();
            foreach (var block in blocks.OfType<PostBlock>())
            {
                switch (block.Type)
                {
                    case "text":
                        foreach (var paragraph in Paragraphs(block.Text))
                        {
                            content.Add(paragraph);
                        }
                        break;
                    case "photo" when block.PhotoId is { } photoId:
                        content.Add(new JsonObject { ["type"] = "photo", ["attrs"] = new JsonObject { ["photoId"] = photoId.ToString(), ["caption"] = SiteTestimonials.CleanLine(block.Caption) } });
                        break;
                    case "quote":
                    {
                        var by = SiteTestimonials.CleanLine(block.By);
                        var quote = new JsonArray([.. Paragraphs(block.Text), .. Paragraphs(by == null ? null : $"- {by}")]);
                        if (quote.Count > 0)
                        {
                            content.Add(new JsonObject { ["type"] = "blockquote", ["content"] = quote });
                        }
                        break;
                    }
                    case "button":
                        content.Add(new JsonObject { ["type"] = "button", ["attrs"] = new JsonObject { ["label"] = SiteTestimonials.CleanLine(block.Label), ["href"] = block.Href?.Trim() } });
                        break;
                }
            }
            // Through the forgiving reader, so a block that could never be drawn is left out and the rest is canonical
            return RichText.RichText.Read(new JsonObject { ["type"] = "doc", ["content"] = content }.ToJsonString(RichText.RichText.Canonical), RichTextPreset.Blog);
        }

        public static PostSummaryModel ToSummary(this Post post) => new(post.PostId, post.Slug, post.Title, post.Status, post.CoverPhotoId, post.PublishedAt, post.ModifiedAt, post.PublishAt, post.IsSample);

        /// <summary>
        /// Every published post as the edge draws it, newest first. A photo that has since been deleted or
        /// isn't ready is left out of the body, so a page never shows a broken image.
        /// </summary>
        /// <param name="samples">Whether samples are among them; left out, when visitors may see the site's</param>
        public static async Task<PublishedBlog> PublishedAsync(this ElysianContext context, CancellationToken cancellationToken, bool? samples = null)
        {
            var withSamples = samples ?? await context.SamplesShownAsync(cancellationToken);
            // Where there isn't room for all of them it is the samples that go
            var posts = (await context.Posts.AsNoTracking()
                .Where(p => p.Status == PostStatuses.Published && p.PublishedAt != null && (withSamples || !p.IsSample))
                .OrderBy(p => p.IsSample).ThenByDescending(p => p.PublishedAt).ThenBy(p => p.Slug)
                .Take(Post.MaxPublished)
                .ToListAsync(cancellationToken))
                .OrderByDescending(p => p.PublishedAt).ThenBy(p => p.Slug, StringComparer.Ordinal).ToList();
            if (posts.Count == 0)
            {
                return new PublishedBlog([]);
            }

            var bodies = posts.ToDictionary(p => p.PostId, BodyOf);
            var photoIds = posts.Select(p => p.CoverPhotoId).OfType<Guid>().Concat(bodies.Values.SelectMany(RichText.RichText.PhotoIds)).Distinct().ToList();
            // Only this site's photos: the tenant filter leaves out everyone else's
            var photos = (await context.Photos.AsNoTracking().Where(p => photoIds.Contains(p.PhotoId) && p.Status == PhotoStatus.Ready).ToListAsync(cancellationToken))
                .Where(p => p.Version > 0 && p.Width > 0 && p.Height > 0 && p.VariantWidths.Count > 0)
                .ToDictionary(p => p.PhotoId, p => new PublishedPhoto(p.PhotoId, p.Version, [.. p.VariantWidths.Order()], p.Width!.Value, p.Height!.Value, p.AltText));
            PublishedPhoto? Photo(Guid? id) => id is { } known && photos.TryGetValue(known, out var photo) ? photo : null;

            return new PublishedBlog([.. posts.Select(post => new PublishedPost(post.Slug, post.Title, post.Excerpt, post.PublishedAt!.Value, Photo(post.CoverPhotoId),
                post.SeoTitle, post.SeoDescription, PublishedBody(bodies[post.PostId], photos), post.IsSample, post.SampleCover))]);
        }

        /// <summary>
        /// A body for a page: the same document, but a photo says where its renditions are and how large it
        /// is instead of naming a row, and one that can't be drawn is gone.
        /// </summary>
        internal static JsonElement? PublishedBody(RichDoc? doc, IReadOnlyDictionary<Guid, PublishedPhoto> photos)
        {
            if (doc == null)
            {
                return null;
            }
            var content = new JsonArray();
            // A photo is only ever a block of the document itself, never inside a list or a quote
            foreach (var block in doc.Root["content"]!.AsArray().OfType<JsonObject>())
            {
                if ((string?)block["type"] != "photo")
                {
                    content.Add(block.DeepClone());
                    continue;
                }
                if (!photos.TryGetValue(Guid.Parse((string)block["attrs"]!["photoId"]!), out var photo))
                {
                    continue;
                }
                var attrs = new JsonObject
                {
                    ["id"] = photo.Id.ToString(), ["version"] = photo.Version, ["widths"] = new JsonArray([.. photo.Widths.Select(width => (JsonNode)width)]),
                    ["width"] = photo.Width, ["height"] = photo.Height,
                };
                if (photo.Alt != null)
                {
                    attrs["alt"] = photo.Alt;
                }
                if ((string?)block["attrs"]!["caption"] is { Length: > 0 } caption)
                {
                    attrs["caption"] = caption;
                }
                content.Add(new JsonObject { ["type"] = "photo", ["attrs"] = attrs });
            }
            return content.Count == 0 ? null
                : JsonSerializer.Deserialize<JsonElement>(new JsonObject { ["type"] = "doc", ["content"] = content }.ToJsonString(RichText.RichText.Canonical));
        }

        public static string ToJson(this PublishedBlog blog) => JsonSerializer.Serialize(blog, Json);

        /// <summary>
        /// Published content that says whether there is a blog: how many posts, and a mark made from all of
        /// them, so changing one post makes a new version and the edge draws its pages again. With no posts
        /// the key is left out, so a site with no blog publishes exactly what it did before.
        /// </summary>
        public static string WithBlog(string contentJson, PublishedBlog blog)
        {
            if (blog.Posts.Count == 0 && !contentJson.Contains($"\"{ContentKey}\"", StringComparison.Ordinal))
            {
                return contentJson;
            }
            var root = JsonNode.Parse(contentJson)!.AsObject();
            root.Remove(ContentKey);
            if (blog.Posts.Count > 0)
            {
                var mark = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(blog.ToJson())))[..16].ToLowerInvariant();
                root[ContentKey] = new JsonObject { ["posts"] = blog.Posts.Count, ["rev"] = mark };
            }
            return root.ToJsonString(SiteTemplate.JsonOptions);
        }
    }
}
