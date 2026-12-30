using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// One automatic email a site sends: what starts it, how many days before or after, and its wording. A
    /// new step is off until its owner turns it on, and only things that happen after that start it, so
    /// switching one on never mails people about the past.
    /// </summary>
    public class EmailStep : AuditableEntity
    {
        public const int MaxSubjectLength = 150;
        public const int MaxMessageLength = 4000;
        public const int MaxDays = 365;

        /// <summary>The most steps a site has. Each one is email a client receives.</summary>
        public const int MaxSteps = 20;

        public Guid StepId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>One of <see cref="Constants.EmailTriggers"/></summary>
        public string Trigger { get; set; }

        /// <summary>Days before or after what starts it. Not used by a trigger that sends at once.</summary>
        public int Days { get; set; }

        /// <summary>
        /// The one kind of session (its product) a before-a-session or after-a-session step is for. Null,
        /// the default, is every kind. Means nothing on any other trigger.
        /// </summary>
        public int? SessionProductId { get; set; }

        /// <summary>
        /// The one property an email about a stay is for. Null, the default, is every property. Where a
        /// property has one of its own, guests there get that one and not the general one. Means nothing on
        /// any other trigger.
        /// </summary>
        public Guid? StayPropertyId { get; set; }

        public bool Enabled { get; set; }

        /// <summary>When it was last turned on. Nothing that happened before this starts it.</summary>
        public DateTimeOffset? EnabledAt { get; set; }

        /// <summary>Plain text with {{tags}}, filled when the email is sent</summary>
        public string Subject { get; set; }

        /// <summary>
        /// The wording: a checked document (Features/RichText) as canonical JSON, whose tags are filled when the
        /// email is sent, or, from before there was an editor, plain text with {{tags}}. Never HTML.
        /// <see cref="MaxMessageLength"/> counts its words, not the JSON.
        /// </summary>
        public string Message { get; set; }

        public class Configuration : AuditableEntityConfiguration<EmailStep>
        {
            public override void Configure(EntityTypeBuilder<EmailStep> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.StepId);
                builder.Property(e => e.StepId).ValueGeneratedNever();

                builder.Property(e => e.Trigger).IsRequired().HasMaxLength(32);
                builder.Property(e => e.Subject).IsRequired().HasMaxLength(MaxSubjectLength);
                builder.Property(e => e.Message).IsRequired();

                builder.HasIndex(["TenantId", nameof(Trigger)]).HasDatabaseName("IX_EmailStep_Trigger");

                builder.IsMultiTenant();
                builder.ToTable("EmailStep");
            }
        }
    }

    /// <summary>
    /// The outbox for a site's automatic email: one row for each email that is due, was sent, or was let go.
    /// A row is written when its reason appears (a booking, an inquiry) and sent by the sweep when its time
    /// comes, after checking the reason still holds. The wording is filled when it is sent, so a link in it
    /// is never stored.
    /// </summary>
    public class StudioEmail : AuditableEntity
    {
        public Guid StudioEmailId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>The step that asked for it</summary>
        public Guid StepId { get; set; }

        /// <summary>The step's trigger when the row was written, kept so the list still reads right if the step is deleted</summary>
        public string Trigger { get; set; }

        /// <summary>
        /// What makes this email the only one of its kind: the step and the thing that started it. Unique per
        /// site, so working out what is due twice never mails anyone twice.
        /// </summary>
        public string DedupeKey { get; set; }

        public Guid? ContactId { get; set; }
        public Guid? BookingId { get; set; }
        public Guid? InquiryId { get; set; }

        /// <summary>A contract, an invoice payment, a stay or a shop's order, for the triggers about those</summary>
        public Guid? RefId { get; set; }

        public string ToEmail { get; set; }
        public string ToName { get; set; }

        public DateTimeOffset DueAt { get; set; }

        /// <summary>One of <see cref="Constants.StudioEmailStatuses"/></summary>
        public string Status { get; set; }

        /// <summary>Why it was let go or could not be sent, in words for the owner</summary>
        public string? Note { get; set; }

        /// <summary>The subject as it was sent</summary>
        public string? Subject { get; set; }

        public DateTimeOffset? SentAt { get; set; }

        /// <summary>Days running the site's email for the day was used up when this was due</summary>
        public int DaysRefused { get; set; }
        public DateOnly? RefusedOn { get; set; }

        public class Configuration : AuditableEntityConfiguration<StudioEmail>
        {
            public override void Configure(EntityTypeBuilder<StudioEmail> builder)
            {
                base.Configure(builder);

                builder.HasKey(k => k.StudioEmailId);
                builder.Property(e => e.StudioEmailId).ValueGeneratedNever();

                builder.Property(e => e.Trigger).IsRequired().HasMaxLength(32);
                builder.Property(e => e.DedupeKey).IsRequired().HasMaxLength(120);
                builder.Property(e => e.ToEmail).IsRequired().HasMaxLength(320);
                builder.Property(e => e.ToName).IsRequired().HasMaxLength(100);
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16);
                builder.Property(e => e.Note).HasMaxLength(300);
                builder.Property(e => e.Subject).HasMaxLength(200);

                builder.HasIndex(["TenantId", nameof(DedupeKey)]).IsUnique().HasDatabaseName("AK_StudioEmail_Dedupe");
                // What the sweep reads: what is waiting, soonest first
                builder.HasIndex(["TenantId", nameof(Status), nameof(DueAt)]).HasDatabaseName("IX_StudioEmail_Due");

                builder.IsMultiTenant();
                builder.ToTable("StudioEmail");
            }
        }
    }
}

namespace Elysian.Domain.Constants
{
    /// <summary>What can start an automatic email</summary>
    public static class EmailTriggers
    {
        /// <summary>A message arrives through the contact form. Sent at once, at any hour.</summary>
        public const string InquiryReceived = "inquiry-received";

        /// <summary>Days before a confirmed session starts</summary>
        public const string SessionBefore = "session-before";

        /// <summary>Days after a confirmed session ends</summary>
        public const string SessionAfter = "session-after";

        /// <summary>Days after a contract was sent, while it is still unsigned</summary>
        public const string ContractUnsigned = "contract-unsigned";

        /// <summary>Days before a payment is due, while it is unpaid</summary>
        public const string PaymentDue = "payment-due";

        /// <summary>Days after a payment was due, while it is unpaid</summary>
        public const string PaymentLate = "payment-late";

        /// <summary>Days before the day a gallery asks for choices by, to its contacts who have not sent a list</summary>
        public const string ChoicesDue = "choices-due";

        /// <summary>Days before a confirmed stay's check-in</summary>
        public const string StayBefore = "stay-before";

        /// <summary>Days before a confirmed stay's checkout, once the guest has arrived</summary>
        public const string StayCheckout = "stay-checkout";

        /// <summary>Days after a confirmed stay's checkout</summary>
        public const string StayAfter = "stay-after";

        /// <summary>Days after a shop marks an order completed</summary>
        public const string OrderAfter = "order-after";

        /// <summary>Days before a paid appointment starts: at least two, because a reminder always goes the day before</summary>
        public const string AppointmentBefore = "appointment-before";

        /// <summary>Days after a paid appointment ends</summary>
        public const string AppointmentAfter = "appointment-after";

        /// <summary>The ones about a stay, which can each be for one property</summary>
        public static readonly string[] Stays = [StayBefore, StayCheckout, StayAfter];

        /// <summary>The ones about a shop's order or appointment</summary>
        public static readonly string[] Orders = [OrderAfter, AppointmentBefore, AppointmentAfter];

        public static readonly string[] All =
        [
            InquiryReceived, SessionBefore, SessionAfter, ContractUnsigned, PaymentDue, PaymentLate, ChoicesDue, .. Stays, .. Orders,
        ];
    }

    public static class StudioEmailStatuses
    {
        /// <summary>Waiting for its time</summary>
        public const string Pending = "pending";
        public const string Sent = "sent";

        /// <summary>Let go because its reason went away: the booking was declined, the contract was signed</summary>
        public const string Skipped = "skipped";
        public const string Failed = "failed";
    }
}
