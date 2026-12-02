using System.Text.Json.Serialization;
using Elysian.Application.Features.Financial.Budgeting;
using Elysian.Domain.Constants;

namespace Elysian.Application.Features.Financial.Models
{
    /// <summary>
    /// The paycheck the plan is laid out on: the person's main income stream, or one they entered. NextPayday is any
    /// payday of the schedule; the rest follow from Frequency.
    /// </summary>
    public record PaycheckPayModel(
        int? IncomeStreamId,
        string Name,
        [property: JsonConverter(typeof(JsonStringEnumConverter))] PayFrequency Frequency,
        DateOnly NextPayday,
        decimal TakeHome);

    /// <summary>A monthly bill in step 2: a Fixed category and what it takes each month</summary>
    public record PlanBillModel(int CategoryId, string Name, decimal Amount);

    /// <summary>A bill the app found in recurring charges that isn't on the list yet</summary>
    public record BillSuggestionModel(int CategoryId, string Name, decimal Amount, string Detail);

    public record PlanCategoryModel(int CategoryId, string Name, [property: JsonConverter(typeof(JsonStringEnumConverter))] CategoryGroup Group);

    /// <summary>
    /// The plan as Build a plan edits it (robsmitha.com docs/paycheck-plan.md): the pay schedule, each debt's payoff
    /// settings (replaced together, null clears one, as SaveDebtPayoffSettings does), the dated payments (the whole list),
    /// the plan's shared monthly amount, and the monthly bills. Anything null is what's saved.
    /// </summary>
    public class PaycheckPlanInput
    {
        public PaycheckPayModel? Pay { get; set; }
        public decimal? MonthlyAmount { get; set; }
        public List<DebtPayoffSettingsModel>? Debts { get; set; }
        public List<DebtPaymentModel>? Payments { get; set; }
        public List<PlanBillModel>? Bills { get; set; }
    }

    /// <summary>One debt in the plan, with when it's clear and, when it has a deadline, the least payment that meets it</summary>
    public record PaycheckDebtModel(
        int DebtId,
        string Name,
        decimal Balance,
        decimal Apr,
        decimal MinimumPayment,
        decimal? PromoApr,
        DateOnly? PromoEndsOn,
        DateOnly? StartMonth,
        DateOnly? PayoffBy,
        decimal? PlannedPayment,
        decimal? ExpectedMonthlyCharges,
        /// <summary>The payday what's owed reaches $0</summary>
        DateOnly? ClearedOn,
        /// <summary>The month the monthly schedule pays it off</summary>
        DateOnly? PaidOffMonth,
        /// <summary>The least monthly payment that meets PayoffBy, from the solver</summary>
        decimal? LeastOnTime,
        /// <summary>Still owed after PayoffBy under this plan; null when it's met or there's no deadline</summary>
        decimal? StillOwedAtDeadline);

    /// <summary>The plan worked out paycheck by paycheck (steps 1 and 2)</summary>
    public record PaycheckPreviewModel(
        PaycheckPayModel? Pay,
        decimal MonthlyAmount,
        [property: JsonConverter(typeof(JsonStringEnumConverter))] DebtStrategy Strategy,
        List<PaycheckDebtModel> Debts,
        List<DebtPaymentModel> Payments,
        List<PlanBillModel> Bills,
        decimal MonthlyBills,
        List<PaycheckRow> Rows,
        List<PaycheckMilestone> Milestones,
        /// <summary>A typical paycheck once only monthly payments are left</summary>
        PaycheckRow? Steady,
        /// <summary>The first regular paycheck after the last debt</summary>
        PaycheckRow? Free,
        /// <summary>The payday of the last debt payment: debt-free after it</summary>
        DateOnly? LastPayment,
        decimal TotalInterest,
        bool NeverPaysOff,
        List<string> Warnings);

    /// <summary>
    /// What Build a plan opens with: the saved plan as an input to edit, its preview, bills the app found, the categories
    /// a bill can be, and whether anything is saved yet.
    /// </summary>
    public record PaycheckPlanModel(
        PaycheckPlanInput Saved,
        PaycheckPreviewModel Preview,
        List<BillSuggestionModel> Suggestions,
        List<PlanCategoryModel> Categories,
        /// <summary>A pay schedule the app found but nothing has saved yet, to confirm</summary>
        bool PayIsGuess,
        /// <summary>True once a plan has been saved: a debt has payoff settings or dated payments</summary>
        bool HasPlan);
}
