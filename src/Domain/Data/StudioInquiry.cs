using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A message sent through a site's contact form, kept so it can be read, answered and found again. It is
    /// written before the photographer is emailed about it, so a message is never lost with an email.
    ///
    /// Everything a visitor typed is here as they typed it: plain text, never to be drawn as HTML or logged.
    /// </summary>
    public class StudioInquiry : AuditableEntity
    {
        public Guid InquiryId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>
        /// Who sent it (<see cref="StudioContact"/>). Null when the contact couldn't be made; the message
        /// still stands on its own.
        /// </summary>
        public Guid? ContactId { get; set; }

        public string Name { get; set; }
        public string Email { get; set; }
        public string? Phone { get; set; }
        public string Subject { get; set; }
        public string? Message { get; set; }
        public string? ReferralSource { get; set; }
        public string? SocialHandle { get; set; }

        /// <summary>
        /// It read like a sales pitch. It is kept and shown all the same, marked.
        /// </summary>
        public bool IsSpam { get; set; }
        public string? SpamReason { get; set; }

        /// <summary>
        /// One of <see cref="Constants.StudioInquiryStatuses"/>
        /// </summary>
        public string Status { get; set; }

        public DateTimeOffset ReceivedAt { get; set; }

        /// <summary>
        /// When the photographer was emailed about it. Null when that email couldn't be sent, so the inbox
        /// can say the message arrived without one.
        /// </summary>
        public DateTimeOffset? OwnerEmailedAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<StudioInquiry>
        {
            public override void Configure(EntityTypeBuilder<StudioInquiry> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.InquiryId);
                builder.Property(e => e.InquiryId).ValueGeneratedNever();

                builder.Property(e => e.Name).IsRequired().HasMaxLength(100);
                builder.Property(e => e.Email).IsRequired().HasMaxLength(320);
                builder.Property(e => e.Phone).HasMaxLength(30);
                builder.Property(e => e.Subject).IsRequired().HasMaxLength(200);
                builder.Property(e => e.Message).HasMaxLength(5000);
                builder.Property(e => e.ReferralSource).HasMaxLength(200);
                builder.Property(e => e.SocialHandle).HasMaxLength(100);
                builder.Property(e => e.SpamReason).HasMaxLength(400);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16);

                // The inbox reads a site's messages by where they stand, newest first
                builder.HasIndex(["TenantId", "Status", "ReceivedAt"]).HasDatabaseName("IX_StudioInquiry_Status");
                // A contact's history
                builder.HasIndex(["TenantId", "ContactId"]).HasDatabaseName("IX_StudioInquiry_Contact");

                builder.IsMultiTenant();
                builder.ToTable("StudioInquiry");
            }
        }
    }

    /// <summary>
    /// A reply the photographer sent to an inquiry from the admin app. The client's answer to it goes to the
    /// photographer's own email and is not kept here.
    /// </summary>
    public class StudioInquiryMessage : AuditableEntity
    {
        public const int MaxBodyLength = 5000;

        public Guid MessageId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid InquiryId { get; set; }

        /// <summary>
        /// What the photographer wrote, as plain text
        /// </summary>
        public string Body { get; set; }

        public DateTimeOffset SentAt { get; set; }

        /// <summary>
        /// The email provider's id for it. Null when it went to the local mailbox.
        /// </summary>
        public string? EmailId { get; set; }

        public class Configuration : AuditableEntityConfiguration<StudioInquiryMessage>
        {
            public override void Configure(EntityTypeBuilder<StudioInquiryMessage> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.MessageId);
                builder.Property(e => e.MessageId).ValueGeneratedNever();
                builder.Property(e => e.Body).IsRequired().HasMaxLength(MaxBodyLength);
                builder.Property(e => e.EmailId).HasMaxLength(100);

                builder.HasIndex(["TenantId", "InquiryId"]).HasDatabaseName("IX_StudioInquiryMessage_Inquiry");

                builder.IsMultiTenant();
                builder.ToTable("StudioInquiryMessage");
            }
        }
    }
}
