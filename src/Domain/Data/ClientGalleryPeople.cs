using Elysian.Domain.Constants;
using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// Someone the photographer has named for a client gallery: who invitations go to, and who counts as
    /// "on the contact list" when downloads are for contacts only. Stands on its own; there is no client table.
    /// </summary>
    public class ClientGalleryContact : AuditableEntity
    {
        public const int MaxPerGallery = 200;

        public Guid ContactId { get; set; }

        public Guid GalleryId { get; set; }
        public ClientGallery? Gallery { get; set; }

        public string Name { get; set; }

        /// <summary>Trimmed and lower case, so it compares with what a visitor types</summary>
        public string Email { get; set; }
        public string? Phone { get; set; }

        /// <summary>One of <see cref="ClientGalleryContactRoles"/></summary>
        public string Role { get; set; } = ClientGalleryContactRoles.Client;

        /// <summary>
        /// The booking the contact came from, when there is one. Not a key: a booking may be deleted first.
        /// </summary>
        public Guid? SessionBookingId { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientGalleryContact>
        {
            public override void Configure(EntityTypeBuilder<ClientGalleryContact> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.ContactId);
                builder.Property(e => e.ContactId).ValueGeneratedNever();

                builder.Property(e => e.Name).IsRequired().HasMaxLength(160);
                builder.Property(e => e.Email).IsRequired().HasMaxLength(320);
                builder.Property(e => e.Phone).HasMaxLength(40);
                builder.Property(e => e.Role).IsRequired().HasMaxLength(16);

                builder.HasIndex(["GalleryId", "Email"])
                    .IsUnique()
                    .HasDatabaseName("AK_ClientGalleryContact_Gallery_Email")
                    .HasFilter($"[{nameof(IsDeleted)}] = 0");

                builder.HasOne(b => b.Gallery)
                    .WithMany()
                    .HasForeignKey(b => b.GalleryId)
                    .OnDelete(DeleteBehavior.Restrict);

                builder.ToTable("ClientGalleryContact");
            }
        }
    }

    /// <summary>
    /// One visitor of one client gallery, once something needed remembering about them: an email address,
    /// a code sent to it, wrong tries, or simply that they were seen. Their token carries <see cref="VisitorId"/>.
    /// There is one row per email address per gallery, so a person who types the same address on another
    /// device is the same visitor, with the same download count.
    ///
    /// An address and a browser are never stored: only <see cref="AddressHash"/>, a keyed hash of both.
    /// </summary>
    public class ClientGalleryVisitor : AuditableEntity
    {
        public Guid VisitorId { get; set; }

        public Guid GalleryId { get; set; }
        public ClientGallery? Gallery { get; set; }

        /// <summary>Null until they give one. Typed, not checked: see <see cref="IsContact"/> for checked.</summary>
        public string? Email { get; set; }
        public string? Name { get; set; }
        public DateTimeOffset? RegisteredAt { get; set; }

        public DateTimeOffset FirstSeenAt { get; set; }

        /// <summary>Written at most once a UTC day</summary>
        public DateTimeOffset LastSeenAt { get; set; }

        /// <summary>
        /// Hex of a keyed hash of the tenant, the gallery, the visitor's address and their browser. Finds the
        /// row of a visitor who has no token yet, so their wrong tries can be counted.
        /// </summary>
        public string? AddressHash { get; set; }

        /// <summary>
        /// Has proven a contact's address at least once. For the photographer's list; the right itself is
        /// checked against the contact list every time it is used.
        /// </summary>
        public bool IsContact { get; set; }

        /// <summary>Of the six-digit code emailed to prove an address; never the code</summary>
        public string? CodeHash { get; set; }
        public DateTimeOffset? CodeExpiresAt { get; set; }
        public DateTimeOffset? CodeSentAt { get; set; }
        public int CodeFailedAttempts { get; set; }

        /// <summary>Wrong access codes and PINs in a row</summary>
        public int WrongTries { get; set; }

        /// <summary>Until then every try is refused, right or wrong</summary>
        public DateTimeOffset? LockedUntil { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientGalleryVisitor>
        {
            public override void Configure(EntityTypeBuilder<ClientGalleryVisitor> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.VisitorId);
                builder.Property(e => e.VisitorId).ValueGeneratedNever();

                builder.Property(e => e.Email).HasMaxLength(320);
                builder.Property(e => e.Name).HasMaxLength(160);
                builder.Property(e => e.AddressHash).HasMaxLength(64);
                builder.Property(e => e.CodeHash).HasMaxLength(64);

                builder.HasIndex(["GalleryId", "Email"])
                    .IsUnique()
                    .HasDatabaseName("AK_ClientGalleryVisitor_Gallery_Email")
                    .HasFilter($"[{nameof(Email)}] IS NOT NULL AND [{nameof(IsDeleted)}] = 0");
                builder.HasIndex(["GalleryId", "AddressHash"]).HasDatabaseName("IX_ClientGalleryVisitor_Gallery_AddressHash");
                builder.HasIndex(["GalleryId", "LastSeenAt"]).HasDatabaseName("IX_ClientGalleryVisitor_Gallery_LastSeenAt");

                builder.HasOne(b => b.Gallery)
                    .WithMany()
                    .HasForeignKey(b => b.GalleryId)
                    .OnDelete(DeleteBehavior.Restrict);

                builder.ToTable("ClientGalleryVisitor");
            }
        }
    }
}
