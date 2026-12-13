using System.Text.Json.Serialization;
using Elysian.Domain.Constants;

namespace Elysian.Application.Features.Financial.Models
{
    public class DebtModel
    {
        public int DebtId { get; set; }
        public string Name { get; set; } = "";
        /// <summary>"AMEX ••2210", or "entered by you"</summary>
        public string? Detail { get; set; }
        public int? FinancialAccountId { get; set; }
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public DebtSource Source { get; set; } = DebtSource.Manual;
        public decimal Balance { get; set; }
        public DateOnly? BalanceAsOf { get; set; }
        /// <summary>The bank needs attention, so the balance may be out of date</summary>
        public bool IsStale { get; set; }
        public decimal Apr { get; set; }
        public decimal MinimumPayment { get; set; }
        public int? DueDay { get; set; }
        public decimal? PromoApr { get; set; }
        public DateOnly? PromoEndsOn { get; set; }
        public bool IsDeferredInterest { get; set; }
        public bool DetailsConfirmed { get; set; }
        public bool IsActive { get; set; } = true;
        /// <summary>When the chosen strategy pays it off</summary>
        public DateOnly? PaidOffMonth { get; set; }
        // The four below are read-only here: SaveDebt leaves them alone so a page that doesn't know them can't clear
        // them. They're set with SaveDebtPayoffSettings (docs/agent-first-plan.md §3).
        /// <summary>Payments beyond the minimum start this month; null means now</summary>
        public DateOnly? StartMonth { get; set; }
        /// <summary>The deadline, for example the day a 0% rate ends</summary>
        public DateOnly? PayoffBy { get; set; }
        /// <summary>A fixed monthly payment from StartMonth, outside the plan's shared amount</summary>
        public decimal? PlannedPayment { get; set; }
        /// <summary>New spending expected on this card each month until it's first paid off</summary>
        public decimal? ExpectedMonthlyCharges { get; set; }
        /// <summary>A linked card's job; a pay-in-full card isn't a debt on the payday plan</summary>
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public CardJob? CardJob { get; set; }
        /// <summary>"credit" or "loan" for a linked one</summary>
        public string? AccountType { get; set; }
    }

    /// <summary>The per-debt settings the payoff planner edits. All four are replaced together; null clears one.</summary>
    public record DebtPayoffSettingsModel(int DebtId, DateOnly? StartMonth, DateOnly? PayoffBy, decimal? PlannedPayment, decimal? ExpectedMonthlyCharges);

    /// <summary>A one-off payment on a date. AmountHigh is set when the person gave a range ("$2,500–3,000").</summary>
    public class DebtPaymentModel
    {
        public int DebtPlanPaymentId { get; set; }
        public int DebtId { get; set; }
        public DateOnly Date { get; set; }
        public decimal Amount { get; set; }
        public decimal? AmountHigh { get; set; }
        public string? Note { get; set; }
    }

    /// <summary>A debt that still owes money after its pay-off-by month</summary>
    public record DeadlineMissModel(int DebtId, DateOnly PayoffBy, decimal StillOwed);

    /// <summary>The monthly payment that meets a debt's deadline: Payments of Payment, from First through Last</summary>
    public record SolvedPaymentModel(int DebtId, decimal Payment, DateOnly First, DateOnly Last, int Payments);

    public record DebtLineModel(int DebtId, decimal Start, decimal Interest, decimal Payment, decimal End);

    /// <summary>One month of the schedule: balances at the start, interest added, payments, balances after</summary>
    public record DebtMonthModel(DateOnly Month, decimal Start, decimal Interest, decimal Paid, decimal End, List<DebtLineModel> Debts);

    public record PayoffSummaryModel(
        [property: JsonConverter(typeof(JsonStringEnumConverter))] DebtStrategy Strategy,
        decimal MonthlyAmount,
        int Months,
        /// <summary>The month of the last payment</summary>
        DateOnly? DebtFreeMonth,
        decimal TotalInterest,
        bool NeverPaysOff);

    public record PayoffModel(PayoffSummaryModel Summary, Dictionary<int, DateOnly?> PaidOff, List<DebtMonthModel> Schedule, List<string> Warnings,
        /// <summary>Debts that miss their pay-off-by date under this schedule</summary>
        List<DeadlineMissModel>? Missed = null);

    public record DebtPlanSettingsModel(
        decimal MonthlyAmount,
        [property: JsonConverter(typeof(JsonStringEnumConverter))] DebtStrategy Strategy,
        List<int> CustomOrder,
        DateOnly StartDate);

    /// <summary>Planned vs. actual balance at the start of a month (D8), plus card payments found that month</summary>
    public record PlanVsActualModel(
        DateOnly Month,
        decimal Planned,
        decimal? Actual,
        decimal PaymentsFound,
        /// <summary>"Baseline", "OnTrack", "Ahead", "Behind"</summary>
        string Status,
        /// <summary>Planned − actual: positive is ahead</summary>
        decimal Difference,
        /// <summary>How much less than the plan's monthly amount was paid (finished months only)</summary>
        decimal? PaymentShortfall,
        // Net paydown (docs/agent-first-plan.md C5). PaymentsFound counts every payment, including the part that only
        // covered new charges; these say what actually came off the debt.
        /// <summary>New purchases on the plan's linked cards that month, net of refunds</summary>
        decimal NewCharges = 0,
        /// <summary>Interest and fees charged on them</summary>
        decimal Interest = 0,
        /// <summary>Payments less new charges, interest and balances moved in: what came off the debt</summary>
        decimal NetPaydown = 0,
        /// <summary>How much the plan meant the balance to fall that month</summary>
        decimal PlannedPaydown = 0,
        /// <summary>Planned paydown less net paydown, when the month is finished and fell short</summary>
        decimal? NetShortfall = null);

    public record DebtPlanModel(
        List<DebtModel> Debts,
        DebtPlanSettingsModel? Plan,
        /// <summary>The plan's amount, or the sum of minimums before a plan is saved</summary>
        decimal MonthlyAmount,
        decimal TotalBalance,
        decimal TotalMinimums,
        List<PayoffSummaryModel> Strategies,
        PayoffModel Selected,
        /// <summary>The selected strategy with the extra amount added, when one was asked for</summary>
        PayoffSummaryModel? WhatIf,
        List<PlanVsActualModel> History,
        /// <summary>Dated one-off payments from today on, soonest first</summary>
        List<DebtPaymentModel>? Payments = null,
        /// <summary>True when the plan uses something the Debt page's form can't show: a dated payment, a start month, a deadline, a planned payment or expected charges</summary>
        bool HasPlannerSettings = false,
        /// <summary>Set on the payday plan, where each debt has its own payment and what's left goes to the most expensive one</summary>
        PaydayDebtModel? Payday = null);

    public record SaveDebtPlanModel(decimal MonthlyAmount,
        [property: JsonConverter(typeof(JsonStringEnumConverter))] DebtStrategy Strategy,
        List<int>? CustomOrder);

    /// <summary>
    /// One debt in a what-if. A DebtId above zero starts from that saved debt and overrides whatever is set here; zero or
    /// below is a debt that doesn't exist yet (a balance transfer card, say) and needs a name and balance.
    /// A PlannedPayment of 0 means "no planned payment" for a debt that has one saved.
    /// </summary>
    public class SimulateDebtModel
    {
        public int DebtId { get; set; }
        public string? Name { get; set; }
        public decimal? Balance { get; set; }
        public decimal? Apr { get; set; }
        public decimal? MinimumPayment { get; set; }
        public decimal? PromoApr { get; set; }
        public DateOnly? PromoEndsOn { get; set; }
        public bool? IsDeferredInterest { get; set; }
        public DateOnly? StartMonth { get; set; }
        public DateOnly? PayoffBy { get; set; }
        public decimal? PlannedPayment { get; set; }
        public decimal? ExpectedMonthlyCharges { get; set; }
        /// <summary>Leave this saved debt out of the what-if</summary>
        public bool Exclude { get; set; }
    }

    /// <summary>Work out the payment that meets this debt's pay-off-by date, and use it in the schedule</summary>
    public record SolveRequestModel(int DebtId, int BufferMonths = 0);

    /// <summary>A what-if on the payoff plan. Everything left out comes from what's saved. Nothing is written.</summary>
    public class SimulateDebtPlanModel
    {
        public decimal? MonthlyAmount { get; set; }
        [JsonConverter(typeof(JsonStringEnumConverter))]
        public DebtStrategy? Strategy { get; set; }
        public List<int>? CustomOrder { get; set; }
        public List<SimulateDebtModel> Debts { get; set; } = [];
        /// <summary>Null uses the saved dated payments; a list replaces them</summary>
        public List<DebtPaymentModel>? Payments { get; set; }
        /// <summary>Use the high end of payment ranges</summary>
        public bool UseHighEnd { get; set; }
        public List<SolveRequestModel> Solve { get; set; } = [];
    }

    public record SimulatedDebtModel(int DebtId, string Name, decimal Balance, decimal Apr, decimal MinimumPayment, decimal? PromoApr, DateOnly? PromoEndsOn,
        DateOnly? StartMonth, DateOnly? PayoffBy, decimal? PlannedPayment, decimal? ExpectedMonthlyCharges, DateOnly? PaidOffMonth);

    public record SimulateDebtPlanResult(
        decimal MonthlyAmount,
        [property: JsonConverter(typeof(JsonStringEnumConverter))] DebtStrategy Strategy,
        List<SimulatedDebtModel> Debts,
        List<DebtPaymentModel> Payments,
        PayoffModel Payoff,
        List<SolvedPaymentModel> Solved,
        /// <summary>Debts asked to be solved that couldn't be: no deadline, or no month left before it</summary>
        List<int> Unsolved);
}
