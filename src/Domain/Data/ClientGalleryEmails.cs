using Elysian.Domain.Constants;
using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// One client-gallery email to one person: sent, refused, failed, or waiting for its time. A site's daily
    /// share is counted from these rows.
    /// </summary>
    public class ClientGalleryEmail : AuditableEntity
    {
        public Guid EmailId { get; set; }

        /// <summary>Null only for an email about the whole site: the day's summary to the photographer</summary>
        public Guid? GalleryId { get; set; }
        public ClientGallery? Gallery { get; set; }

        /// <summary>One of <see cref="ClientGalleryEmailKinds"/></summary>
        public string Kind { get; set; }

        public string ToEmail { get; set; }
        public string? ToName { get; set; }

        // Not keys: a contact, a visitor or a ZIP may be deleted first
        public Guid? ContactId { get; set; }
        public Guid? VisitorId { get; set; }
        public Guid? ArchiveId { get; set; }

        /// <summary>On the day's summary: the newest activity row it covers, so the next one starts after it</summary>
        public long? ThroughActivityId { get; set; }

        /// <summary>
        /// As written, tags not yet filled, until it is sent; then as sent. A verification's subject is kept
        /// with its code replaced by dots.
        /// </summary>
        public string Subject { get; set; }

        /// <summary>
        /// Until it is sent: the message as written, a checked document (Features/RichText) as canonical JSON
        /// with its tags not yet filled. Once sent: the plain words that person got. Null for a verification,
        /// so a code is never kept.
        /// </summary>
        public string? Message { get; set; }

        /// <summary>One of <see cref="ClientGalleryEmailStatuses"/></summary>
        public string Status { get; set; }

        /// <summary>When a scheduled email is to go</summary>
        public DateTimeOffset? DueAt { get; set; }
        public DateTimeOffset? SentAt { get; set; }

        /// <summary>The email provider's id for it</summary>
        public string? ProviderId { get; set; }

        public int Attempts { get; set; }
        public string? Error { get; set; }

        /// <summary>
        /// On a reminder: the closing date it is about. One reminder per contact per date, held by a unique index,
        /// so a job that runs twice writes one row, and a date that is moved gets a reminder of its own.
        /// </summary>
        public DateTimeOffset? ReminderFor { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientGalleryEmail>
        {
            public override void Configure(EntityTypeBuilder<ClientGalleryEmail> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.EmailId);
                builder.Property(e => e.EmailId).ValueGeneratedNever();

                builder.Property(e => e.Kind).IsRequired().HasMaxLength(24);
                builder.Property(e => e.ToEmail).IsRequired().HasMaxLength(320);
                builder.Property(e => e.ToName).HasMaxLength(160);
                builder.Property(e => e.Subject).IsRequired().HasMaxLength(200);
                builder.Property(e => e.Message);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16);
                builder.Property(e => e.ProviderId).HasMaxLength(100);
                builder.Property(e => e.Error).HasMaxLength(512);

                builder.HasIndex(["GalleryId", "CreatedAt"]).HasDatabaseName("IX_ClientGalleryEmail_Gallery_CreatedAt");
                // The scheduled emails that are due, and how many a site has sent today
                builder.HasIndex(["TenantId", "Status", "DueAt"]).HasDatabaseName("IX_ClientGalleryEmail_Tenant_Status_DueAt");
                builder.HasIndex(["TenantId", "SentAt"]).HasDatabaseName("IX_ClientGalleryEmail_Tenant_SentAt");
                // A reminder is written once for each contact and closing date, whoever writes it and however often.
                // Per gallery, and a gallery's id is never another site's, so no two sites' rows can meet here.
                builder.HasIndex(["GalleryId", "ContactId", "ReminderFor"])
                    .IsUnique()
                    .HasDatabaseName("AK_ClientGalleryEmail_Reminder")
                    .HasFilter($"[{nameof(Kind)}] = '{ClientGalleryEmailKinds.Reminder}' AND [{nameof(ReminderFor)}] IS NOT NULL");

                builder.HasOne(b => b.Gallery)
                    .WithMany()
                    .HasForeignKey(b => b.GalleryId)
                    .OnDelete(DeleteBehavior.Restrict);

                builder.ToTable("ClientGalleryEmail");
            }
        }
    }

    /// <summary>
    /// A site's own wording for one kind of client-gallery email, used by every gallery of the site. No row
    /// means the standard wording; going back to it deletes the row for good.
    /// </summary>
    public class ClientGalleryEmailTemplate : AuditableEntity
    {
        public int TemplateId { get; set; }

        /// <summary>One of <see cref="ClientGalleryEmailKinds"/></summary>
        public string Kind { get; set; }

        public string Subject { get; set; }

        /// <summary>A checked document (Features/RichText) as canonical JSON, or, from before there was an editor, plain text with {{tags}}</summary>
        public string Message { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientGalleryEmailTemplate>
        {
            public override void Configure(EntityTypeBuilder<ClientGalleryEmailTemplate> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.TemplateId);
                builder.Property(e => e.TemplateId).ValueGeneratedOnAdd();

                builder.Property(e => e.Kind).IsRequired().HasMaxLength(24);
                builder.Property(e => e.Subject).IsRequired().HasMaxLength(200);
                builder.Property(e => e.Message).IsRequired();

                builder.HasIndex(["TenantId", "Kind"]).IsUnique().HasDatabaseName("AK_ClientGalleryEmailTemplate_Tenant_Kind");

                builder.ToTable("ClientGalleryEmailTemplate");
            }
        }
    }
}
