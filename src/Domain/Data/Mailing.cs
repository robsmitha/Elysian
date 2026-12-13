using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// An email a photographer writes to everyone on their mailing list. A draft until they send it; from
    /// then on its words are frozen and each person on the list has a <see cref="MailingRecipient"/>.
    /// </summary>
    public class Mailing : AuditableEntity
    {
        public const int MaxSubjectLength = 150;
        public const int MaxBodyLength = 5000;
        public const int MaxButtonLabelLength = 40;
        public const int MaxButtonUrlLength = 500;
        public const int MaxPhotoUrlLength = 500;
        public const int MaxPhotoAltLength = 300;

        /// <summary>How far ahead an email can be set to go out</summary>
        public const int MaxDaysAhead = 366;

        /// <summary>The most drafts and sent emails a site keeps</summary>
        public const int MaxPerSite = 500;

        public Guid MailingId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public string Subject { get; set; }

        /// <summary>
        /// The message: a checked document (Features/RichText) as canonical JSON, or, from before there was an
        /// editor, plain text. Never HTML. <see cref="MaxBodyLength"/> counts its words, not the JSON.
        /// </summary>
        public string Body { get; set; }

        public string? ButtonLabel { get; set; }

        /// <summary>An https address, checked when saved</summary>
        public string? ButtonUrl { get; set; }

        /// <summary>A photo from the site's own library, shown above the words; null for none</summary>
        public Guid? PhotoId { get; set; }

        /// <summary>
        /// Where that photo is, worked out when the email was saved: a versioned address, which never
        /// changes what it shows. Never taken from a browser.
        /// </summary>
        public string? PhotoUrl { get; set; }
        public string? PhotoAlt { get; set; }

        /// <summary>The blog post it tells the list about, when it was started from one</summary>
        public Guid? PostId { get; set; }

        /// <summary>When it is to go out, for one set to go out later</summary>
        public DateTimeOffset? SendAt { get; set; }

        /// <summary>One of <see cref="Constants.MailingStatuses"/></summary>
        public string Status { get; set; }

        /// <summary>The postal address in its footer, as it was when it was sent</summary>
        public string? PostalAddress { get; set; }

        /// <summary>How many people were on the list when it was sent</summary>
        public int Recipients { get; set; }

        public DateTimeOffset? SendRequestedAt { get; set; }

        /// <summary>When the last of it went out</summary>
        public DateTimeOffset? FinishedAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<Mailing>
        {
            public override void Configure(EntityTypeBuilder<Mailing> builder)
            {
                base.Configure(builder);
                ConfigureColumns(builder);
                builder.IsMultiTenant();
            }

            /// <summary>
            /// Shared with PlatformContext, which maps the same table without the tenant filter
            /// </summary>
            public static void ConfigureColumns(EntityTypeBuilder<Mailing> builder)
            {
                builder.HasKey(k => k.MailingId);
                builder.Property(e => e.MailingId).ValueGeneratedNever();
                builder.Property(e => e.TenantId).IsRequired().HasMaxLength(64);
                builder.Property(e => e.Subject).IsRequired().HasMaxLength(MaxSubjectLength);
                builder.Property(e => e.Body).IsRequired();
                builder.Property(e => e.ButtonLabel).HasMaxLength(MaxButtonLabelLength);
                builder.Property(e => e.ButtonUrl).HasMaxLength(MaxButtonUrlLength);
                builder.Property(e => e.PhotoUrl).HasMaxLength(MaxPhotoUrlLength);
                builder.Property(e => e.PhotoAlt).HasMaxLength(MaxPhotoAltLength);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16);
                builder.Property(e => e.PostalAddress).HasMaxLength(MailingListSettings.MaxPostalAddressLength);

                builder.HasIndex(["TenantId", nameof(Status)]).HasDatabaseName("IX_Mailing_Status");

                builder.ToTable("Mailing");
            }
        }
    }

    /// <summary>
    /// One person one email is going to. Written when the email is sent, so who gets it is who was on the
    /// list at that moment. Each has a token of their own, which is the "leave the list" link in their copy:
    /// it works however old the email is.
    /// </summary>
    public class MailingRecipient : AuditableEntity
    {
        /// <summary>How many times a copy that couldn't be sent is tried before it is given up on</summary>
        public const int MaxAttempts = 3;

        public Guid MailingRecipientId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid MailingId { get; set; }

        public Guid SubscriberId { get; set; }

        /// <summary>SHA-256 of the token in this copy's link to leave the list, in hex</summary>
        public string TokenHash { get; set; }

        /// <summary>One of <see cref="Constants.MailingRecipientStatuses"/></summary>
        public string Status { get; set; }

        public int Attempts { get; set; }

        /// <summary>When it was handed to the email provider. Counted against the site's day.</summary>
        public DateTimeOffset? SentAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<MailingRecipient>
        {
            public override void Configure(EntityTypeBuilder<MailingRecipient> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.MailingRecipientId);
                builder.Property(e => e.MailingRecipientId).ValueGeneratedNever();
                builder.Property(e => e.TokenHash).IsRequired().HasMaxLength(64);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16);

                // Nobody gets the same email twice
                builder.HasIndex(["TenantId", nameof(MailingId), nameof(SubscriberId)]).IsUnique().HasDatabaseName("AK_MailingRecipient_Subscriber");
                builder.HasIndex(["TenantId", nameof(Status), nameof(SentAt)]).HasDatabaseName("IX_MailingRecipient_Status");
                builder.HasIndex(["TokenHash", "TenantId"]).HasDatabaseName("IX_MailingRecipient_Token");

                builder.IsMultiTenant();
                builder.ToTable("MailingRecipient");
            }
        }
    }
}

namespace Elysian.Domain.Constants
{
    public static class MailingStatuses
    {
        public const string Draft = "draft";

        /// <summary>Set to go out at a time that hasn't come. Who gets it is decided when it does.</summary>
        public const string Scheduled = "scheduled";

        /// <summary>Sent by the photographer and still going out: a long list takes more than a day</summary>
        public const string Sending = "sending";

        public const string Sent = "sent";
    }

    public static class MailingRecipientStatuses
    {
        public const string Queued = "queued";
        public const string Sent = "sent";

        /// <summary>It couldn't be sent, after every try</summary>
        public const string Failed = "failed";

        /// <summary>They left the list before their copy went out</summary>
        public const string Skipped = "skipped";
    }
}
