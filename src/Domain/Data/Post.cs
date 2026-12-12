using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A blog post: a title, a cover photo and a body made of a few kinds of block. Not a <see cref="Story"/>,
    /// which is a set of photos under a portfolio category with no body. Published posts are written to the
    /// edge with the site's content, so their pages are drawn there with no script and no request here.
    /// </summary>
    public class Post : AuditableEntity
    {
        public const int MaxTitleLength = 120;
        public const int MaxSlugLength = 120;
        public const int MaxExcerptLength = 300;
        public const int MaxSeoTitleLength = 70;
        public const int MaxSeoDescriptionLength = 200;

        /// <summary>The most blocks in one post, and the most characters in one block's text</summary>
        public const int MaxBlocks = 60;
        public const int MaxBlockTextLength = 5000;

        /// <summary>The most posts a site has published at once. Keeps what the edge holds small.</summary>
        public const int MaxPublished = 200;

        public Guid PostId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>The last part of the post's address. Unique per tenant.</summary>
        public string Slug { get; set; }

        public string Title { get; set; }

        /// <summary>A sentence or two for the list of posts and for search results. Optional.</summary>
        public string? Excerpt { get; set; }

        /// <summary>A photo from the site's library, shown at the top of the post and in the list</summary>
        public Guid? CoverPhotoId { get; set; }

        /// <summary>The body: a JSON array of blocks (PostBlock). Never HTML.</summary>
        public string BlocksJson { get; set; }

        public string? SeoTitle { get; set; }

        public string? SeoDescription { get; set; }

        /// <summary>One of <see cref="Constants.PostStatuses"/></summary>
        public string Status { get; set; }

        /// <summary>When it was first published. Kept when it is taken down and put back, so its date doesn't jump.</summary>
        public DateTimeOffset? PublishedAt { get; set; }

        /// <summary>When a scheduled post is to go on the site. Null on a draft and once it is published.</summary>
        public DateTimeOffset? PublishAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<Post>
        {
            public override void Configure(EntityTypeBuilder<Post> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.PostId);
                builder.Property(e => e.PostId).ValueGeneratedNever();

                builder.Property(e => e.Slug).IsRequired().HasMaxLength(MaxSlugLength);
                builder.Property(e => e.Title).IsRequired().HasMaxLength(MaxTitleLength);
                builder.Property(e => e.Excerpt).HasMaxLength(MaxExcerptLength);
                builder.Property(e => e.BlocksJson).IsRequired();
                builder.Property(e => e.SeoTitle).HasMaxLength(MaxSeoTitleLength);
                builder.Property(e => e.SeoDescription).HasMaxLength(MaxSeoDescriptionLength);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16);

                builder.HasIndex(["TenantId", nameof(Slug)]).IsUnique().HasDatabaseName("AK_Post_Slug");
                builder.HasIndex(["TenantId", nameof(Status), nameof(PublishedAt)]).HasDatabaseName("IX_Post_Status");

                builder.IsMultiTenant();
                builder.ToTable("Post");
            }
        }
    }

    public static class PostStatuses
    {
        /// <summary>Only its owner sees it</summary>
        public const string Draft = "draft";

        /// <summary>On the site</summary>
        public const string Published = "published";

        /// <summary>Finished and waiting for its time (<see cref="Post.PublishAt"/>). Not on the site until then.</summary>
        public const string Scheduled = "scheduled";
    }
}
