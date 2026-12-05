using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// One list of favorite photos that one visitor keeps in one client gallery. It belongs to the visitor's
    /// row, and so to their email address: the same address on another device is the same row and sees the
    /// same lists. Marked deleted when it is deleted; its photos are removed for good with it.
    /// </summary>
    public class ClientGalleryFavoriteList : AuditableEntity
    {
        public const int MaxNameLength = 60;
        public const int MaxMessageLength = 1000;

        /// <summary>What a visitor's first list is called</summary>
        public const string DefaultName = "My favorites";

        /// <summary>Made by the backend, never by the page</summary>
        public Guid ListId { get; set; }

        public Guid GalleryId { get; set; }
        public ClientGallery? Gallery { get; set; }

        /// <summary>
        /// The visitor row the list belongs to, which always has an email address. Not a key: visitors are
        /// removed for good with their gallery, after their lists.
        /// </summary>
        public Guid VisitorId { get; set; }

        public string Name { get; set; }

        /// <summary>The list a photo goes to when the page names none. One per visitor per gallery.</summary>
        public bool IsDefault { get; set; }

        /// <summary>
        /// Goes up when a photo is added or removed; not for a note or a new name. A ZIP of the list is
        /// reused only while this has not moved. Also what keeps two changes at the same moment apart:
        /// the second is refused by the database and worked out again.
        /// </summary>
        public int Version { get; set; }

        /// <summary>Null until the list is sent to the photographer; null again when the photographer reopens it</summary>
        public DateTimeOffset? SubmittedAt { get; set; }

        /// <summary>What the visitor wrote to the photographer when sending. Never logged.</summary>
        public string? SubmitMessage { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientGalleryFavoriteList>
        {
            public override void Configure(EntityTypeBuilder<ClientGalleryFavoriteList> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.ListId);
                builder.Property(e => e.ListId).ValueGeneratedNever();

                builder.Property(e => e.Name).IsRequired().HasMaxLength(MaxNameLength);
                builder.Property(e => e.SubmitMessage).HasMaxLength(MaxMessageLength);

                // A save that changes a list says what it read. If the list was changed or sent in between,
                // the save is refused and the handler starts again from what is there now.
                builder.Property(e => e.Version).IsConcurrencyToken();
                builder.Property(e => e.SubmittedAt).IsConcurrencyToken();

                // Two indexes on the same columns, so each is named: one default list per visitor, kept by
                // the database, and the visitor's lists
                builder.HasIndex(["GalleryId", "VisitorId"], "AK_ClientGalleryFavoriteList_Visitor_Default")
                    .IsUnique()
                    .HasFilter($"[{nameof(IsDefault)}] = 1 AND [{nameof(IsDeleted)}] = 0");
                builder.HasIndex(["GalleryId", "VisitorId"], "IX_ClientGalleryFavoriteList_Gallery_Visitor");
                builder.HasIndex(["GalleryId", "SubmittedAt"]).HasDatabaseName("IX_ClientGalleryFavoriteList_Gallery_SubmittedAt");

                builder.HasOne(b => b.Gallery)
                    .WithMany()
                    .HasForeignKey(b => b.GalleryId)
                    .OnDelete(DeleteBehavior.Restrict);

                builder.ToTable("ClientGalleryFavoriteList");
            }
        }
    }

    /// <summary>
    /// One photo in one list of favorites, with the visitor's note on it. Removed for good when the photo is
    /// un-favorited; never marked deleted. A photo can be in several lists, each with its own row and note.
    /// "Added" is <see cref="AuditableEntity.CreatedAt"/>.
    /// </summary>
    public class ClientGalleryFavorite : AuditableEntity
    {
        public const int MaxNoteLength = 500;

        public long FavoriteId { get; set; }

        public Guid GalleryId { get; set; }
        public ClientGallery? Gallery { get; set; }

        // Not keys: a list or a photo may be deleted first
        public Guid ListId { get; set; }
        public Guid MediaId { get; set; }

        /// <summary>What the visitor wrote about this photo, e.g. a retouching request. Never logged.</summary>
        public string? Note { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientGalleryFavorite>
        {
            public override void Configure(EntityTypeBuilder<ClientGalleryFavorite> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.FavoriteId);
                builder.Property(e => e.FavoriteId).ValueGeneratedOnAdd();

                builder.Property(e => e.Note).HasMaxLength(MaxNoteLength);

                // What makes a heart pressed twice one favorite
                builder.HasIndex(["ListId", "MediaId"]).IsUnique().HasDatabaseName("AK_ClientGalleryFavorite_List_Media");
                builder.HasIndex(["GalleryId", "MediaId"]).HasDatabaseName("IX_ClientGalleryFavorite_Gallery_Media");

                builder.HasOne(b => b.Gallery)
                    .WithMany()
                    .HasForeignKey(b => b.GalleryId)
                    .OnDelete(DeleteBehavior.Restrict);

                builder.ToTable("ClientGalleryFavorite");
            }
        }
    }

    /// <summary>
    /// One comment on one photo of a client gallery, by a visitor or by the photographer in reply. A thread
    /// is one visitor's comments on one photo with the photographer's replies, one level deep; nobody else
    /// ever reads it. "What a visitor may read" is one condition: <see cref="ThreadVisitorId"/> is theirs.
    /// "Written" is <see cref="AuditableEntity.CreatedAt"/>.
    /// </summary>
    public class ClientGalleryComment : AuditableEntity
    {
        public const int MaxTextLength = 1000;

        public Guid CommentId { get; set; }

        public Guid GalleryId { get; set; }
        public ClientGallery? Gallery { get; set; }

        // Not keys: a photo or a visitor may be deleted first
        public Guid MediaId { get; set; }

        /// <summary>
        /// The visitor whose conversation this is, on the visitor's comments and on the photographer's
        /// replies alike
        /// </summary>
        public Guid ThreadVisitorId { get; set; }

        /// <summary>Null for the first comment of a thread; otherwise that comment's id. One level only.</summary>
        public Guid? ParentId { get; set; }

        /// <summary>A reply written in the admin app. <see cref="AuditableEntity.CreatedByUserId"/> says who.</summary>
        public bool ByOwner { get; set; }

        /// <summary>The visitor's name at the time; null for the photographer</summary>
        public string? AuthorName { get; set; }

        /// <summary>The visitor's address at the time; null for the photographer</summary>
        public string? Email { get; set; }

        /// <summary>As typed, after trimming. Never logged, and never put in an email.</summary>
        public string Text { get; set; }

        public DateTimeOffset? EditedAt { get; set; }

        /// <summary>On the first comment of a thread only</summary>
        public DateTimeOffset? ResolvedAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientGalleryComment>
        {
            public override void Configure(EntityTypeBuilder<ClientGalleryComment> builder)
            {
                base.Configure(builder);

                builder.IsMultiTenant();

                builder.HasKey(k => k.CommentId);
                builder.Property(e => e.CommentId).ValueGeneratedNever();

                builder.Property(e => e.AuthorName).HasMaxLength(160);
                builder.Property(e => e.Email).HasMaxLength(320);
                builder.Property(e => e.Text).IsRequired().HasMaxLength(MaxTextLength);

                builder.HasIndex(["GalleryId", "ThreadVisitorId", "CreatedAt"]).HasDatabaseName("IX_ClientGalleryComment_Gallery_Visitor_CreatedAt");
                builder.HasIndex(["GalleryId", "MediaId"]).HasDatabaseName("IX_ClientGalleryComment_Gallery_Media");
                builder.HasIndex(["GalleryId", "CreatedAt"]).HasDatabaseName("IX_ClientGalleryComment_Gallery_CreatedAt");

                builder.HasOne(b => b.Gallery)
                    .WithMany()
                    .HasForeignKey(b => b.GalleryId)
                    .OnDelete(DeleteBehavior.Restrict);

                builder.ToTable("ClientGalleryComment");
            }
        }
    }
}
