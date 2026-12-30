using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// Wording a photographer keeps to start contracts from: a checked document (Features/RichText) as
    /// canonical JSON, with tags a contract fills, or, from before there was an editor, plain text. Never HTML.
    /// <see cref="MaxBodyLength"/> counts its words, not the JSON.
    /// </summary>
    public class ContractTemplate : AuditableEntity
    {
        public const int MaxNameLength = 100;
        public const int MaxBodyLength = 20000;
        public const int MaxTemplates = 30;

        public Guid TemplateId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public string Name { get; set; }
        public string Body { get; set; }

        /// <summary>
        /// A contract made from this template goes to whoever books a session, or a stay, by itself. At most
        /// one template has it on for each <see cref="StayPropertyId"/>, and one with none: on a
        /// photographer's site, which has no properties, that is at most one.
        /// </summary>
        public bool SendOnBooking { get; set; }

        /// <summary>The photographer's name as they sign each of those contracts: typed once, when this was switched on</summary>
        public string? SignAs { get; set; }

        /// <summary>When it was switched on. Sessions booked before then get no contract by themselves.</summary>
        public DateTimeOffset? SendOnBookingSince { get; set; }

        /// <summary>
        /// On a stays site, the one property these words are for: they take the place of the general ones
        /// there. Null for every property, and on every other kind of site.
        /// </summary>
        public Guid? StayPropertyId { get; set; }

        public class Configuration : AuditableEntityConfiguration<ContractTemplate>
        {
            public override void Configure(EntityTypeBuilder<ContractTemplate> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.TemplateId);
                builder.Property(e => e.TemplateId).ValueGeneratedNever();
                builder.Property(e => e.Name).IsRequired().HasMaxLength(MaxNameLength);
                builder.Property(e => e.Body).IsRequired();
                builder.Property(e => e.SignAs).HasMaxLength(Contract.MaxOwnerNameLength);
                builder.IsMultiTenant();
                builder.ToTable("ContractTemplate");
            }
        }
    }

    /// <summary>
    /// A contract between the photographer and one client. While it is a draft its words can change. Sending
    /// it freezes them: from then on <see cref="Body"/> and <see cref="BodyHash"/> are never written again,
    /// and a change is a new contract. What the client did when they signed is a <see cref="ContractSignature"/>.
    /// </summary>
    public class Contract : AuditableEntity
    {
        public const int MaxTitleLength = 150;
        public const int MaxOwnerNameLength = 100;

        /// <summary>Days a link to an unsigned contract works, and days a signed one can still be opened by its link</summary>
        public const int DaysToSign = 90;
        public const int DaysToKeepOpen = 365;

        public Guid ContractId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ContactId { get; set; }

        /// <summary>The booking it is about, if any</summary>
        public Guid? BookingId { get; set; }

        /// <summary>The stay it is about, on a stays site. A stay has at most one that isn't withdrawn, whatever sends them.</summary>
        public Guid? StayBookingId { get; set; }

        /// <summary>For a test stay: nobody agreed to anything, and it goes when the site's tests are cleared. It belongs to no contact.</summary>
        public bool IsTest { get; set; }

        public string Title { get; set; }

        /// <summary>
        /// The words: a checked document as canonical JSON (or, from before there was an editor, plain text).
        /// Frozen once sent, and never rewritten after that, whatever form it is in: <see cref="BodyHash"/> is of this string.
        /// </summary>
        public string Body { get; set; }

        /// <summary>SHA-256 of <see cref="Body"/> as it was sent, in hex. What both signatures are over.</summary>
        public string? BodyHash { get; set; }

        /// <summary>One of <see cref="Constants.ContractStatuses"/></summary>
        public string Status { get; set; }

        /// <summary>The client as they were when it was sent, kept with the contract</summary>
        public string? ClientName { get; set; }
        public string? ClientEmail { get; set; }

        /// <summary>The name the photographer signed with when sending it, and when</summary>
        public string? OwnerName { get; set; }
        public DateTimeOffset? SentAt { get; set; }

        public DateTimeOffset? ViewedAt { get; set; }
        public DateTimeOffset? SignedAt { get; set; }
        public DateTimeOffset? VoidedAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<Contract>
        {
            public const string StayIndex = "AK_Contract_Stay";

            public override void Configure(EntityTypeBuilder<Contract> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.ContractId);
                builder.Property(e => e.ContractId).ValueGeneratedNever();
                builder.Property(e => e.Title).IsRequired().HasMaxLength(MaxTitleLength);
                builder.Property(e => e.Body).IsRequired();
                builder.Property(e => e.BodyHash).HasMaxLength(64);
                // Checked as it is saved: a guest signing and a stay being cancelled at the same moment can't both win
                builder.Property(e => e.Status).IsRequired().HasMaxLength(16).IsConcurrencyToken();
                builder.Property(e => e.ClientName).HasMaxLength(100);
                builder.Property(e => e.ClientEmail).HasMaxLength(320);
                builder.Property(e => e.OwnerName).HasMaxLength(MaxOwnerNameLength);

                builder.HasIndex(["TenantId", nameof(ContactId)]).HasDatabaseName("IX_Contract_Contact");
                builder.HasIndex(["TenantId", nameof(Status), nameof(SentAt)]).HasDatabaseName("IX_Contract_Status");
                // One agreement for a stay at a time, however many sweeps run at once
                builder.HasIndex(["TenantId", nameof(StayBookingId)]).IsUnique().HasFilter($"[StayBookingId] IS NOT NULL AND [Status] <> '{Constants.ContractStatuses.Void}'")
                    .HasDatabaseName(StayIndex);

                builder.IsMultiTenant();
                builder.ToTable("Contract");
            }
        }
    }

    /// <summary>
    /// The record of a client signing a contract: who, the name they typed, when, from where, how their email
    /// was proven, and the hash of the words they signed. Written once and never changed.
    /// </summary>
    public class ContractSignature : AuditableEntity
    {
        public const int MaxNameLength = 100;
        public const int MaxDrawingLength = 40000;

        /// <summary>
        /// The signature the client drew, when they drew one: its strokes as whole-number points on a fixed
        /// canvas ("x y x y|x y x y"). Numbers only, so it can be drawn again and is never markup. The typed
        /// name is the signature either way; this is kept beside it.
        /// </summary>
        public string? Drawing { get; set; }

        public Guid SignatureId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        public Guid ContractId { get; set; }

        /// <summary>The full name the client typed as their signature</summary>
        public string Name { get; set; }

        /// <summary>The email address the link was sent to: opening it is the proof the signer reads that mailbox</summary>
        public string Email { get; set; }

        public DateTimeOffset SignedAt { get; set; }
        public string? IpAddress { get; set; }
        public string? UserAgent { get; set; }

        /// <summary>The sentence the client agreed to when they ticked the box</summary>
        public string Consent { get; set; }

        /// <summary>SHA-256 of the contract's words as signed, in hex. Equal to <see cref="Contract.BodyHash"/>.</summary>
        public string BodyHash { get; set; }

        public class Configuration : AuditableEntityConfiguration<ContractSignature>
        {
            public override void Configure(EntityTypeBuilder<ContractSignature> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.SignatureId);
                builder.Property(e => e.SignatureId).ValueGeneratedNever();
                builder.Property(e => e.Name).IsRequired().HasMaxLength(MaxNameLength);
                builder.Property(e => e.Email).IsRequired().HasMaxLength(320);
                builder.Property(e => e.IpAddress).HasMaxLength(64);
                builder.Property(e => e.UserAgent).HasMaxLength(400);
                builder.Property(e => e.Consent).IsRequired().HasMaxLength(300);
                builder.Property(e => e.Drawing).HasMaxLength(MaxDrawingLength);
                builder.Property(e => e.BodyHash).IsRequired().HasMaxLength(64);

                // One signature per contract: a second attempt to sign finds the first
                builder.HasIndex(["TenantId", nameof(ContractId)]).IsUnique().HasDatabaseName("AK_ContractSignature_Contract");

                builder.IsMultiTenant();
                builder.ToTable("ContractSignature");
            }
        }
    }

    /// <summary>
    /// A link emailed to a client that opens one thing: a contract, an invoice. Only the hash of its token is
    /// kept, so a link can't be rebuilt from here; a reminder makes a new one. A token is 256 random bits.
    /// </summary>
    public class ClientLink : AuditableEntity
    {
        public Guid LinkId { get; set; }

        /// <summary>
        /// Set by the tenant filter on save
        /// </summary>
        public string TenantId { get; set; }

        /// <summary>One of <see cref="Constants.ClientLinkKinds"/></summary>
        public string Kind { get; set; }

        /// <summary>The contract or the invoice it opens</summary>
        public Guid RefId { get; set; }

        public string TokenHash { get; set; }
        public DateTimeOffset ExpiresAt { get; set; }

        public class Configuration : AuditableEntityConfiguration<ClientLink>
        {
            public override void Configure(EntityTypeBuilder<ClientLink> builder)
            {
                base.Configure(builder);
                builder.HasKey(k => k.LinkId);
                builder.Property(e => e.LinkId).ValueGeneratedNever();
                builder.Property(e => e.Kind).IsRequired().HasMaxLength(16);
                builder.Property(e => e.TokenHash).IsRequired().HasMaxLength(64);

                builder.HasIndex(e => e.TokenHash).IsUnique().HasDatabaseName("AK_ClientLink_TokenHash");
                builder.HasIndex(["TenantId", nameof(Kind), nameof(RefId)]).HasDatabaseName("IX_ClientLink_Ref");

                builder.IsMultiTenant();
                builder.ToTable("ClientLink");
            }
        }
    }
}

namespace Elysian.Domain.Constants
{
    public static class ContractStatuses
    {
        public const string Draft = "draft";
        public const string Sent = "sent";

        /// <summary>The client has opened it and not yet signed</summary>
        public const string Viewed = "viewed";
        public const string Signed = "signed";

        /// <summary>Withdrawn before it was signed</summary>
        public const string Void = "void";
    }

    public static class ClientLinkKinds
    {
        public const string Contract = "contract";
        public const string Invoice = "invoice";

        /// <summary>Opens a client's own page: everything of theirs. Its RefId is the contact.</summary>
        public const string Portal = "portal";
    }
}
