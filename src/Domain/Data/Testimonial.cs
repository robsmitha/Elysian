using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// What a client said about working with the photographer. The ones that are shown are part of the site's
    /// published content, so they are drawn into its pages at the edge; nothing a client writes is shown
    /// until the photographer says so.
    /// </summary>
    public class Testimonial : AuditableEntity
    {
        public const int MaxQuoteLength = 1000;
        public const int MaxNameLength = 80;
        public const int MaxDetailLength = 80;

        /// <summary>The most a site shows. Keeps the published content small and the page short.</summary>
        public const int MaxShown = 24;

        public Guid TestimonialId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>Plain text. Line breaks are kept.</summary>
        public string Quote { get; set; }

        /// <summary>The name as it is shown, such as "Ana and Luis"</summary>
        public string Name { get; set; }

        /// <summary>A short line under the name, such as "Wedding, May 2026". Optional.</summary>
        public string? Detail { get; set; }

        /// <summary>A photo of the site's shown beside the words, chosen by the photographer. Null for none.</summary>
        public Guid? PhotoId { get; set; }

        /// <summary>One of <see cref="Constants.TestimonialStatuses"/></summary>
        public string Status { get; set; }

        /// <summary>One of <see cref="Constants.TestimonialSources"/></summary>
        public string Source { get; set; }

        /// <summary>Lowest first, among the ones shown</summary>
        public int SortOrder { get; set; }

        /// <summary>The <see cref="StudioContact"/> who wrote it, when it came from a request to one</summary>
        public Guid? ContactId { get; set; }

        /// <summary>The <see cref="TestimonialRequest"/> it answers, when a client wrote it</summary>
        public Guid? RequestId { get; set; }

        /// <summary>When the client sent it. Null for one the photographer typed in.</summary>
        public DateTimeOffset? SubmittedAt { get; set; }

        /// <summary>
        /// Put there to show what one looks like: nobody said it. Editing it makes it the photographer's own.
        /// Not counted towards <see cref="MaxShown"/>.
        /// </summary>
        public bool IsSample { get; set; }

        public class Configuration : AuditableEntityConfiguration<Testimonial>
        {
            public override void Configure(EntityTypeBuilder<Testimonial> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.TestimonialId);
                builder.Property(e => e.TestimonialId).ValueGeneratedNever();

                builder.Property(e => e.Quote).IsRequired().HasMaxLength(MaxQuoteLength);
                builder.Property(e => e.Name).IsRequired().HasMaxLength(MaxNameLength);
                builder.Property(e => e.Detail).HasMaxLength(MaxDetailLength);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Source).IsRequired().HasMaxLength(16);

                builder.HasIndex(["TenantId", nameof(Status), nameof(SortOrder)]).HasDatabaseName("IX_Testimonial_Status");

                builder.IsMultiTenant();
                builder.ToTable("Testimonial");
            }
        }
    }

    /// <summary>
    /// A link sent to a client asking for a few words. Whoever holds the link's token can write one
    /// testimonial, once, until it expires. Only the token's hash is kept.
    /// </summary>
    public class TestimonialRequest : AuditableEntity
    {
        /// <summary>How long a link can be answered for</summary>
        public const int DaysToAnswer = 60;

        public Guid RequestId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>SHA-256 of the token in the link, in hex</summary>
        public string TokenHash { get; set; }

        /// <summary>Who was asked, as the photographer knows them</summary>
        public string Name { get; set; }

        public string Email { get; set; }

        public Guid? ContactId { get; set; }

        public DateTimeOffset ExpiresAt { get; set; }

        /// <summary>When the client sent their words. A request is answered once.</summary>
        public DateTimeOffset? AnsweredAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<TestimonialRequest>
        {
            public override void Configure(EntityTypeBuilder<TestimonialRequest> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.RequestId);
                builder.Property(e => e.RequestId).ValueGeneratedNever();

                builder.Property(e => e.TokenHash).IsRequired().HasMaxLength(64);
                builder.Property(e => e.Name).IsRequired().HasMaxLength(StudioContact.MaxNameLength);
                builder.Property(e => e.Email).IsRequired().HasMaxLength(StudioContact.MaxEmailLength);

                builder.HasIndex(["TokenHash", "TenantId"]).IsUnique().HasDatabaseName("AK_TestimonialRequest_Token");

                builder.IsMultiTenant();
                builder.ToTable("TestimonialRequest");
            }
        }
    }
}
