using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A blog post: a title, a cover photo and a body of formatted words with photos among them. Not a <see cref="Story"/>,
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

        /// <summary>The most characters in a post's body, and the most photos</summary>
        public const int MaxBodyLength = 60000;
        public const int MaxBodyPhotos = 40;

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

        /// <summary>
        /// The body: one checked document (Features/RichText), as canonical JSON. Never HTML. Null on a post
        /// with no words yet, and on one written before there was an editor, whose body is in <see cref="BlocksJson"/>.
        /// </summary>
        public string? Body { get; set; }

        /// <summary>
        /// How a body was kept before it was one document: a JSON array of blocks. Read only while
        /// <see cref="Body"/> is null; "[]" on every post saved since.
        /// </summary>
        public string BlocksJson { get; set; }

        public string? SeoTitle { get; set; }

        public string? SeoDescription { get; set; }

        /// <summary>One of <see cref="Constants.PostStatuses"/></summary>
        public string Status { get; set; }

        /// <summary>When it was first published. Kept when it is taken down and put back, so its date doesn't jump.</summary>
        public DateTimeOffset? PublishedAt { get; set; }

        /// <summary>When a scheduled post is to go on the site. Null on a draft and once it is published.</summary>
        public DateTimeOffset? PublishAt { get; set; }

        /// <summary>
        /// Put there to show what a post looks like, and not yet made the owner's own by editing it. Not
        /// counted towards <see cref="MaxPublished"/>.
        /// </summary>
        public bool IsSample { get; set; }

        /// <summary>The sample photo a sample post is shown with: a key of the host's samples/photos.json</summary>
        public string? SampleCover { get; set; }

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
                builder.Property(e => e.SampleCover).HasMaxLength(64);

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
