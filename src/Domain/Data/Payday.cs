using Elysian.Domain.Constants;
using Elysian.Domain.Seedwork;
using Finbuckle.MultiTenant;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Elysian.Domain.Data
{
    /// <summary>
    /// One per person: how their paydays work (robsmitha.com docs/payday-plan.md). Having this row is what puts someone on
    /// the payday plan: debt payments then come from each debt's own monthly payment plus what's left on payday, and the
    /// older shared monthly amount (<see cref="DebtPlan"/>) and dated payments are no longer used.
    /// </summary>
    public class PaydaySettings : AuditableEntity
    {
        public int PaydaySettingsId { get; set; }
        public string UserId { get; set; }
        /// <summary>The day it was set up. Paydays before it have no checklist, and charges before it aren't checked for the right card.</summary>
        public DateOnly StartDate { get; set; }
        /// <summary>The least that should ever be in checking</summary>
        public decimal Cushion { get; set; }
        /// <summary>Where the paycheck lands and bills are paid from; null picks it from the deposits. No foreign key: see FinancialCategory.PaidFromAccountId.</summary>
        public int? CheckingAccountId { get; set; }
        /// <summary>Savings goals wait while a debt charges interest, except ones marked to keep</summary>
        public bool PauseGoals { get; set; } = true;

        public class Configuration : AuditableEntityConfiguration<PaydaySettings>
        {
            public override void Configure(EntityTypeBuilder<PaydaySettings> builder)
            {
                base.Configure(builder);
                builder.HasKey(s => s.PaydaySettingsId);
                builder.Property(s => s.UserId).IsRequired().HasMaxLength(200);
                builder.Property(s => s.Cushion).HasColumnType("decimal(18,2)");
                builder.HasIndex(s => s.UserId).IsUnique();
                builder.ToTable("PaydaySettings").IsMultiTenant();
            }
        }
    }

    /// <summary>
    /// A step of one payday the person marked done, with the amount as it was then. Keeping the amount means a charge that
    /// posts late can't change what they already paid.
    /// </summary>
    public class PaydayStep : AuditableEntity
    {
        public int PaydayStepId { get; set; }
        public string UserId { get; set; }
        /// <summary>The scheduled payday</summary>
        public DateOnly Payday { get; set; }
        public PaydayStepKind Kind { get; set; }
        /// <summary>The card's account id or the debt's id; 0 for steps that aren't about one</summary>
        public int RefId { get; set; }
        public decimal Amount { get; set; }
        public DateTimeOffset DoneAt { get; set; }
        /// <summary>The debt was entered by hand, so marking this took the amount off its balance; undoing puts it back</summary>
        public bool TookOffBalance { get; set; }

        public class Configuration : AuditableEntityConfiguration<PaydayStep>
        {
            public override void Configure(EntityTypeBuilder<PaydayStep> builder)
            {
                base.Configure(builder);
                builder.HasKey(s => s.PaydayStepId);
                builder.Property(s => s.UserId).IsRequired().HasMaxLength(200);
                builder.Property(s => s.Kind).HasConversion<string>().HasMaxLength(16);
                builder.Property(s => s.Amount).HasColumnType("decimal(18,2)");
                // Two taps at once can't record the same payment twice
                builder.HasIndex(s => new { s.UserId, s.Payday, s.Kind, s.RefId }).IsUnique();
                builder.ToTable("PaydayStep").IsMultiTenant();
            }
        }
    }
}
