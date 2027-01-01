using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>Someone who cleans for the owner. They have no login: each clean they are asked to do comes with a link of its own.</summary>
    public class StayCleaner : AuditableEntity
    {
        public const int MaxPerSite = 50;

        public Guid StayCleanerId { get; set; }

        /// <summary>Set by the tenant filter on save</summary>
        public string TenantId { get; set; }

        public string Name { get; set; }
        public string Email { get; set; }
        public string? Phone { get; set; }

        public class Configuration : AuditableEntityConfiguration<StayCleaner>
        {
            public override void Configure(EntityTypeBuilder<StayCleaner> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.StayCleanerId);
                builder.Property(e => e.StayCleanerId).ValueGeneratedNever();
                builder.Property(e => e.Name).IsRequired().HasMaxLength(80);
                builder.Property(e => e.Email).IsRequired().HasMaxLength(254);
                builder.Property(e => e.Phone).HasMaxLength(40);
                builder.IsMultiTenant();
                builder.ToTable("StayCleaner");
            }
        }
    }

    /// <summary>
    /// A clean or another job at a property on one day. One is added for each guest who leaves, wherever they
    /// booked, and follows the stay when it moves. What its cleaner is shown never says who stayed.
    /// </summary>
    public class StayClean : AuditableEntity
    {
        public const string BookingIndex = "AK_StayClean_Booking";
        public const string BlockIndex = "AK_StayClean_Block";
        public const int MaxNoteLength = 1000;

        public Guid StayCleanId { get; set; }

        /// <summary>Set by the tenant filter on save</summary>
        public string TenantId { get; set; }

        public Guid StayPropertyId { get; set; }

        /// <summary>The stay it follows; null for one after a stay booked elsewhere, or a job the owner added</summary>
        public Guid? StayBookingId { get; set; }

        /// <summary>The reservation on another site's calendar it follows</summary>
        public Guid? StayBlockId { get; set; }

        public DateOnly Day { get; set; }

        /// <summary>"Clean after a stay", or the owner's words for a job they added</summary>
        public string What { get; set; }

        public Guid? StayCleanerId { get; set; }

        /// <summary>One of <see cref="StayCleanStatuses"/>. Checked on every save.</summary>
        public string Status { get; set; }

        /// <summary>The list as it was when it was made, with what is ticked, as JSON</summary>
        public string? ChecklistJson { get; set; }

        /// <summary>The owner's words to whoever does it</summary>
        public string? Note { get; set; }

        /// <summary>The cleaner's words back: something broken, something used up. Untrusted.</summary>
        public string? CleanerNote { get; set; }

        /// <summary>SHA-256 of the key in the cleaner's link, in hex. A new key is made each time someone is asked.</summary>
        public string? TokenHash { get; set; }

        public DateTimeOffset? AskedAt { get; set; }
        public DateTimeOffset? StartedAt { get; set; }
        public DateTimeOffset? DoneAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<StayClean>
        {
            public override void Configure(EntityTypeBuilder<StayClean> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.StayCleanId);
                builder.Property(e => e.StayCleanId).ValueGeneratedNever();
                builder.Property(e => e.What).IsRequired().HasMaxLength(80);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();
                builder.Property(e => e.Note).HasMaxLength(MaxNoteLength);
                builder.Property(e => e.CleanerNote).HasMaxLength(MaxNoteLength);
                builder.Property(e => e.TokenHash).HasMaxLength(64);
                builder.HasIndex(["TenantId", nameof(Day)]).HasDatabaseName("IX_StayClean_Day");
                builder.HasIndex(e => e.TokenHash).IsUnique().HasFilter("[TokenHash] IS NOT NULL").HasDatabaseName("AK_StayClean_Token");
                // One for each guest who leaves, however many runs find them at once
                builder.HasIndex(["TenantId", nameof(StayBookingId)]).IsUnique().HasFilter("[StayBookingId] IS NOT NULL").HasDatabaseName(BookingIndex);
                builder.HasIndex(["TenantId", nameof(StayBlockId)]).IsUnique().HasFilter("[StayBlockId] IS NOT NULL").HasDatabaseName(BlockIndex);
                builder.IsMultiTenant();
                builder.ToTable("StayClean");
            }
        }
    }

    public static class StayCleanStatuses
    {
        /// <summary>Nobody has been asked yet</summary>
        public const string Open = "open";
        public const string Asked = "asked";
        public const string Accepted = "accepted";

        /// <summary>Who was asked can't. Somebody else has to be.</summary>
        public const string Declined = "declined";
        public const string Started = "started";
        public const string Done = "done";

        /// <summary>The stay it followed was called off, or the owner doesn't need it</summary>
        public const string Cancelled = "cancelled";
    }

    /// <summary>
    /// A photo a cleaner sent. Kept in the database, under the site's own security, and not with the site's
    /// photos: those are public. Made small in the cleaner's browser before it is sent.
    /// </summary>
    public class StayCleanPhoto
    {
        public const int MaxPerClean = 6;
        public const int MaxBytes = 800 * 1024;

        public Guid StayCleanPhotoId { get; set; }

        /// <summary>Set by the tenant filter on save</summary>
        public string TenantId { get; set; }

        public Guid StayCleanId { get; set; }
        public string ContentType { get; set; }
        public byte[] Content { get; set; }
        public DateTimeOffset SentAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<StayCleanPhoto>
        {
            public void Configure(EntityTypeBuilder<StayCleanPhoto> builder)
            {
                builder.HasKey(k => k.StayCleanPhotoId);
                builder.Property(e => e.StayCleanPhotoId).ValueGeneratedNever();
                builder.Property(e => e.ContentType).IsRequired().HasMaxLength(32);
                builder.Property(e => e.Content).IsRequired();
                builder.HasIndex(["TenantId", nameof(StayCleanId)]).HasDatabaseName("IX_StayCleanPhoto_Clean");
                builder.IsMultiTenant();
                builder.ToTable("StayCleanPhoto");
            }
        }
    }
}
