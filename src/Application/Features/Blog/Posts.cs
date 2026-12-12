using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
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
    /// One piece of a post's body. <see cref="Type"/> says which of the other values matter:
    /// "text" (<see cref="Text"/>: paragraphs, with a few marks the site's pages understand),
    /// "photo" (<see cref="PhotoId"/> from the site's library, and a <see cref="Caption"/>),
    /// "quote" (<see cref="Text"/> and who said it, <see cref="By"/>),
    /// "button" (<see cref="Label"/> and where it leads, <see cref="Href"/>).
    /// Everything is plain text. Nothing here is ever HTML.
    /// </summary>
    public sealed record PostBlock(string Type, string? Text = null, Guid? PhotoId = null, string? Caption = null, string? By = null,
        string? Label = null, string? Href = null);

    public sealed record PostSummaryModel(Guid PostId, string Slug, string Title, string Status, Guid? CoverPhotoId, DateTimeOffset? PublishedAt, DateTimeOffset ModifiedAt,
        DateTimeOffset? PublishAt = null);

    /// <param name="OnSite">False when a change is saved and the live site doesn't show it yet</param>
    /// <param name="Address">The site's address, for a link to the post, or null for a site with none</param>
    public sealed record PostsModel(IReadOnlyList<PostSummaryModel> Items, bool OnSite, string? Address);

    public sealed record PostModel(Guid PostId, string Slug, string Title, string? Excerpt, Guid? CoverPhotoId, IReadOnlyList<PostBlock> Blocks,
        string? SeoTitle, string? SeoDescription, string Status, DateTimeOffset? PublishedAt, DateTimeOffset ModifiedAt, bool OnSite, string? Address,
        DateTimeOffset? PublishAt = null);

    /// <summary>A photo as a page needs it to draw an image with no layout shift</summary>
    public sealed record PublishedPhoto(Guid Id, int Version, IReadOnlyList<int> Widths, int Width, int Height, string? Alt);

    public sealed record PublishedBlock(string Type, string? Text = null, PublishedPhoto? Photo = null, string? Caption = null, string? By = null,
        string? Label = null, string? Href = null);

    public sealed record PublishedPost(string Slug, string Title, string? Excerpt, DateTimeOffset PublishedAt, PublishedPhoto? Cover,
        string? SeoTitle, string? SeoDescription, IReadOnlyList<PublishedBlock> Blocks);

    /// <summary>Every published post of a site, newest first: what the edge draws the blog from</summary>
    public sealed record PublishedBlog(IReadOnlyList<PublishedPost> Posts);

    public static partial class Posts
    {
        public const string NotFound = "That post isn't here any more.";
        public const string TooMany = "Your site has 200 published posts, which is the most it can hold. Take one down before publishing another.";

        /// <summary>The key the published content says "there is a blog" under: how many posts, and a mark that changes when any of them does</summary>
        public const string ContentKey = "blog";

        public static readonly string[] BlockTypes = ["text", "photo", "quote", "button"];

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

        /// <summary>Where a button may lead: a page of this site ("/booking") or an https address</summary>
        public static bool IsLink(string? href)
        {
            if (string.IsNullOrWhiteSpace(href) || href.Length > 300 || href.Any(char.IsControl) || href.Any(char.IsWhiteSpace))
            {
                return false;
            }
            if (href.StartsWith('/'))
            {
                return !href.StartsWith("//") && !href.Contains('\\');
            }
            return Uri.TryCreate(href, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Host.Contains('.') && string.IsNullOrEmpty(uri.UserInfo);
        }

        /// <summary>What is wrong with a post's blocks, in words for the owner. Empty when they can be saved.</summary>
        public static IReadOnlyList<string> Problems(IReadOnlyList<PostBlock>? blocks)
        {
            var problems = new List<string>();
            if (blocks == null)
            {
                return problems;
            }
            if (blocks.Count > Post.MaxBlocks)
            {
                problems.Add($"A post can have up to {Post.MaxBlocks} blocks.");
            }
            foreach (var (block, index) in blocks.Select((b, i) => (b, i + 1)))
            {
                static bool Bad(string? value, bool lines) => (value ?? string.Empty).Any(c => char.IsControl(c) && !(lines && c is '\n' or '\r' or '\t'));
                if (block == null || !BlockTypes.Contains(block.Type))
                {
                    problems.Add($"Block {index} isn't a kind of block a post can have.");
                    continue;
                }
                if ((block.Text?.Length ?? 0) > Post.MaxBlockTextLength)
                {
                    problems.Add($"Block {index} is too long. Keep a block to {Post.MaxBlockTextLength:N0} characters, or split it in two.");
                }
                if (Bad(block.Text, true) || Bad(block.Caption, false) || Bad(block.By, false) || Bad(block.Label, false))
                {
                    problems.Add($"Block {index} has characters that can't be shown.");
                }
                if ((block.Caption?.Length ?? 0) > 200 || (block.By?.Length ?? 0) > 80 || (block.Label?.Length ?? 0) > 40)
                {
                    problems.Add($"Block {index} has a caption, a name or a button label that is too long.");
                }
                switch (block.Type)
                {
                    case "text" or "quote" when string.IsNullOrWhiteSpace(block.Text):
                        problems.Add($"Block {index} is empty. Write something in it or remove it.");
                        break;
                    case "photo" when block.PhotoId is null:
                        problems.Add($"Block {index} has no photo. Choose one or remove the block.");
                        break;
                    case "button" when string.IsNullOrWhiteSpace(block.Label):
                        problems.Add($"Block {index} is a button with no words on it.");
                        break;
                    case "button" when !IsLink(block.Href):
                        problems.Add($"Block {index} is a button that leads nowhere. Give it a page of your site, such as /booking, or an address that starts with https://.");
                        break;
                }
            }
            return problems;
        }

        /// <summary>Blocks as they are kept: only the values each kind uses, trimmed</summary>
        public static List<PostBlock> Clean(IReadOnlyList<PostBlock>? blocks) => [.. (blocks ?? []).Select(block => block.Type switch
        {
            "text" => new PostBlock("text", Text: SiteTestimonials.CleanQuote(block.Text)),
            "photo" => new PostBlock("photo", PhotoId: block.PhotoId, Caption: SiteTestimonials.CleanLine(block.Caption)),
            "quote" => new PostBlock("quote", Text: SiteTestimonials.CleanQuote(block.Text), By: SiteTestimonials.CleanLine(block.By)),
            _ => new PostBlock("button", Label: SiteTestimonials.CleanLine(block.Label), Href: block.Href!.Trim()),
        })];

        public static string ToJson(IReadOnlyList<PostBlock> blocks) => JsonSerializer.Serialize(blocks, Json);

        public static List<PostBlock> BlocksOf(Post post)
        {
            try
            {
                return JsonSerializer.Deserialize<List<PostBlock>>(post.BlocksJson, Json) ?? [];
            }
            catch (JsonException)
            {
                return [];
            }
        }

        public static PostSummaryModel ToSummary(this Post post) => new(post.PostId, post.Slug, post.Title, post.Status, post.CoverPhotoId, post.PublishedAt, post.ModifiedAt, post.PublishAt);

        /// <summary>
        /// Every published post as the edge draws it, newest first. A photo that has since been deleted or
        /// isn't ready is left out, block and all, so a page never shows a broken image.
        /// </summary>
        public static async Task<PublishedBlog> PublishedAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            var posts = await context.Posts.AsNoTracking()
                .Where(p => p.Status == PostStatuses.Published && p.PublishedAt != null)
                .OrderByDescending(p => p.PublishedAt).ThenBy(p => p.Slug)
                .Take(Post.MaxPublished)
                .ToListAsync(cancellationToken);
            if (posts.Count == 0)
            {
                return new PublishedBlog([]);
            }

            var bodies = posts.ToDictionary(p => p.PostId, BlocksOf);
            var photoIds = posts.Select(p => p.CoverPhotoId).Concat(bodies.Values.SelectMany(b => b).Select(b => b.PhotoId)).OfType<Guid>().Distinct().ToList();
            var photos = (await context.Photos.AsNoTracking().Where(p => photoIds.Contains(p.PhotoId) && p.Status == PhotoStatus.Ready).ToListAsync(cancellationToken))
                .Where(p => p.Version > 0 && p.Width > 0 && p.Height > 0 && p.VariantWidths.Count > 0)
                .ToDictionary(p => p.PhotoId, p => new PublishedPhoto(p.PhotoId, p.Version, [.. p.VariantWidths.Order()], p.Width!.Value, p.Height!.Value, p.AltText));
            PublishedPhoto? Photo(Guid? id) => id is { } known && photos.TryGetValue(known, out var photo) ? photo : null;

            return new PublishedBlog([.. posts.Select(post => new PublishedPost(post.Slug, post.Title, post.Excerpt, post.PublishedAt!.Value, Photo(post.CoverPhotoId),
                post.SeoTitle, post.SeoDescription,
                [.. bodies[post.PostId]
                    .Where(block => block.Type != "photo" || Photo(block.PhotoId) != null)
                    .Select(block => new PublishedBlock(block.Type, block.Text, Photo(block.PhotoId), block.Caption, block.By, block.Label, block.Href))]))]);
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
