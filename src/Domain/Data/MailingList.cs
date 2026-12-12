using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// Whether a site invites visitors to join its mailing list, and in what words. One per tenant. Off until
    /// the owner turns it on: a site that never does shows no trace of it.
    /// </summary>
    public class MailingListSettings : AuditableEntity
    {
        public const int MaxHeadingLength = 60;
        public const int MaxTextLength = 300;
        public const int MaxPostalAddressLength = 300;
        public const string DefaultHeading = "Stay in touch";
        public const string DefaultText = "Now and then I send news, open dates and offers. No spam, and you can leave whenever you like.";

        public int MailingListSettingsId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public bool Enabled { get; set; }

        public string Heading { get; set; }

        /// <summary>What joining means. It is what a subscriber agreed to, and is kept with each of them.</summary>
        public string Text { get; set; }

        /// <summary>
        /// The postal address printed at the foot of every email to the list, which the law asks of anyone
        /// who sends one. None until the photographer gives it, and nothing is sent to the list before then.
        /// </summary>
        public string? PostalAddress { get; set; }

        public class Configuration : AuditableEntityConfiguration<MailingListSettings>
        {
            public override void Configure(EntityTypeBuilder<MailingListSettings> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.MailingListSettingsId);
                builder.Property(e => e.Heading).IsRequired().HasMaxLength(MaxHeadingLength);
                builder.Property(e => e.Text).IsRequired().HasMaxLength(MaxTextLength);
                builder.Property(e => e.PostalAddress).HasMaxLength(MaxPostalAddressLength);

                builder.HasIndex(["TenantId"]).IsUnique().HasDatabaseName("AK_MailingListSettings_Tenant");

                builder.IsMultiTenant();
                builder.ToTable("MailingListSettings");
            }
        }
    }

    /// <summary>
    /// Someone who asked to join a site's mailing list. Nobody is on the list until they press the button in
    /// the email sent to the address they gave, so an address typed by someone else never joins.
    /// </summary>
    public class Subscriber : AuditableEntity
    {
        public const int MaxNameLength = 100;
        public const int MaxEmailLength = 320;

        /// <summary>How long the button in the confirmation email works</summary>
        public const int DaysToConfirm = 7;

        /// <summary>
        /// The most confirmation emails one address is ever sent while it waits, and the least time between
        /// two. The form sends email to whatever address is typed into it; this keeps it from being used to
        /// pester someone.
        /// </summary>
        public const int MaxConfirmEmails = 3;
        public const int MinutesBetweenConfirmEmails = 60;

        public Guid SubscriberId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>Trimmed and lower-cased. One row per address per tenant.</summary>
        public string Email { get; set; }

        public string? Name { get; set; }

        /// <summary>One of <see cref="Constants.SubscriberStatuses"/></summary>
        public string Status { get; set; }

        /// <summary>Where they joined, such as "site"</summary>
        public string Source { get; set; }

        /// <summary>The words shown beside the form when they joined: what they agreed to</summary>
        public string ConsentText { get; set; }

        /// <summary>
        /// SHA-256 of the token in their links, in hex. The same token confirms and, later, leaves: whoever
        /// holds an email sent to the address can do either, and nobody else.
        /// </summary>
        public string TokenHash { get; set; }

        public DateTimeOffset ConfirmSentAt { get; set; }

        public int ConfirmEmails { get; set; }

        public DateTimeOffset? ConfirmedAt { get; set; }

        public DateTimeOffset? LeftAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<Subscriber>
        {
            public override void Configure(EntityTypeBuilder<Subscriber> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.SubscriberId);
                builder.Property(e => e.SubscriberId).ValueGeneratedNever();

                builder.Property(e => e.Email).IsRequired().HasMaxLength(MaxEmailLength);
                builder.Property(e => e.Name).HasMaxLength(MaxNameLength);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Source).IsRequired().HasMaxLength(16);
                builder.Property(e => e.ConsentText).IsRequired().HasMaxLength(MailingListSettings.MaxTextLength);
                builder.Property(e => e.TokenHash).IsRequired().HasMaxLength(64);

                builder.HasIndex(["TenantId", nameof(Email)]).IsUnique().HasDatabaseName("AK_Subscriber_Email");
                builder.HasIndex(["TokenHash", "TenantId"]).HasDatabaseName("IX_Subscriber_Token");

                builder.IsMultiTenant();
                builder.ToTable("Subscriber");
            }
        }
    }
}
