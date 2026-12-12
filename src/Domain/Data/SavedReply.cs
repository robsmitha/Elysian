using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A reply the photographer keeps to use again in the inbox: a name to find it by and its words. The
    /// words are plain text; putting one into a reply only fills the box, and nothing is sent until they
    /// press Send.
    /// </summary>
    public class SavedReply : AuditableEntity
    {
        public const int MaxPerSite = 30;
        public const int MaxNameLength = 60;

        public Guid SavedReplyId { get; set; }

        /// <summary>Set by the tenant filter on save</summary>
        public string TenantId { get; set; }

        public string Name { get; set; }
        public string Body { get; set; }

        public class Configuration : AuditableEntityConfiguration<SavedReply>
        {
            public override void Configure(EntityTypeBuilder<SavedReply> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.SavedReplyId);
                builder.Property(e => e.SavedReplyId).ValueGeneratedNever();
                builder.Property(e => e.Name).IsRequired().HasMaxLength(MaxNameLength);
                builder.Property(e => e.Body).IsRequired().HasMaxLength(StudioInquiryMessage.MaxBodyLength);
                builder.HasIndex(["TenantId", "Name"]).HasDatabaseName("IX_SavedReply_Name");

                builder.IsMultiTenant();
                builder.ToTable("SavedReply");
            }
        }
    }
}
