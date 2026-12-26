using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// A key to a guest's own booking page: one for the browser they booked in, and one in each email they are
    /// sent. Every one keeps working for as long as the stay is kept, so the link in a confirmation still
    /// opens after a later email has gone out. Only the key's hash is kept; the key itself is in the guest's
    /// browser or inbox and nowhere here.
    /// </summary>
    public class StayBookingLink
    {
        public Guid StayBookingLinkId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid StayBookingId { get; set; }

        /// <summary>SHA-256 of the key, in hex</summary>
        public string TokenHash { get; set; }

        public DateTimeOffset CreatedAt { get; set; }

        public class Configuration : IEntityTypeConfiguration<StayBookingLink>
        {
            public void Configure(EntityTypeBuilder<StayBookingLink> builder)
            {
                builder.HasKey(k => k.StayBookingLinkId);
                builder.Property(e => e.StayBookingLinkId).ValueGeneratedNever();
                builder.Property(e => e.TokenHash).IsRequired().HasMaxLength(64);

                builder.HasIndex(e => e.TokenHash).IsUnique().HasDatabaseName("AK_StayBookingLink_Token");
                builder.HasIndex(["TenantId", nameof(StayBookingId)]).HasDatabaseName("IX_StayBookingLink_Booking");

                builder.ToTable("StayBookingLink");
                builder.IsMultiTenant();
            }
        }
    }
}
