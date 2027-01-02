using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// One event on a sandbox's stand-in calendar. A site's sandbox never has a Google account, so what is booked
    /// there is kept here instead and the booking page can offer times. Only ever written in a sandbox.
    /// </summary>
    public class SandboxCalendarEvent
    {
        public Guid SandboxCalendarEventId { get; set; }

        public string TenantId { get; set; }

        /// <summary>The id the booking gave it, the same one Google would have been given</summary>
        public string EventId { get; set; }

        public string Summary { get; set; }
        public string Description { get; set; }
        public DateTimeOffset Start { get; set; }
        public DateTimeOffset End { get; set; }
        public bool Tentative { get; set; }

        /// <summary>The event's private properties, as JSON: what says which booking it is</summary>
        public string PropertiesJson { get; set; }

        /// <summary>Deleted. Kept, because Google refuses an id that was ever used and this must do the same.</summary>
        public bool IsGone { get; set; }

        public class Configuration : IEntityTypeConfiguration<SandboxCalendarEvent>
        {
            public void Configure(EntityTypeBuilder<SandboxCalendarEvent> builder)
            {
                builder.IsMultiTenant();
                builder.HasKey(e => e.SandboxCalendarEventId);
                builder.Property(e => e.SandboxCalendarEventId).ValueGeneratedNever();
                builder.Property(e => e.EventId).IsRequired().HasMaxLength(200);
                builder.Property(e => e.Summary).IsRequired().HasMaxLength(1000);
                builder.Property(e => e.Description).IsRequired();
                builder.Property(e => e.PropertiesJson).IsRequired();
                builder.HasIndex(e => new { e.TenantId, e.EventId }).IsUnique().HasDatabaseName("AK_SandboxCalendarEvent_EventId");
                builder.HasIndex(e => new { e.TenantId, e.Start });
                builder.ToTable("SandboxCalendarEvent");
            }
        }
    }
}
