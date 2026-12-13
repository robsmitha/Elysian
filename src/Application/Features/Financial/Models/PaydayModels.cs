using System.Text.Json.Serialization;
using Elysian.Domain.Constants;

namespace Elysian.Application.Features.Financial.Models
{
    public record PaydayStepModel(
        [property: JsonConverter(typeof(JsonStringEnumConverter))] PaydayStepKind Kind,
        /// <summary>The card's account id or the debt's id; 0 for the other steps</summary>
        int RefId,
        string Name,
        /// <summary>What to pay. A done step keeps the amount it had then.</summary>
        decimal Amount,
        /// <summary>How much of the full amount this paycheck couldn't cover</summary>
        decimal Short,
        /// <summary>Cards: the part left over from before the last payday</summary>
        decimal Carried,
        bool Done,
        DateTimeOffset? DoneAt,
        /// <summary>Not marked done, but a payment of this size is already on the account</summary>
        bool LooksPaid,
        /// <summary>Marked done days ago, and no matching payment has shown up since</summary>
        bool NotSeen);

    public record PaydayPlanModel(
        DateOnly Payday,
        DateOnly PreviousPayday,
        DateOnly NextPayday,
        /// <summary>1 for the month's first payday</summary>
        int Nth,
        /// <summary>An extra paycheck: the month's bills and debt payments are already covered by the others</summary>
        bool IsExtra,
        decimal TakeHome,
        /// <summary>The deposit has been seen; until then the amount is the usual one</summary>
        bool Received,
        List<PaydayStepModel> Steps,
        bool AllDone,
        /// <summary>Left over but kept in checking, so it doesn't drop below the cushion</summary>
        decimal HeldBack,
        /// <summary>The least checking should hold before the next payday; null without a balance</summary>
        decimal? CheckingLow,
        /// <summary>Bills expected to leave checking before the next payday</summary>
        decimal BillsBeforeNext);

    public record PaydayCardModel(int FinancialAccountId, string Name, decimal Balance,
        /// <summary>Posted charges since the last payday, less refunds</summary>
        decimal ChargedSince,
        /// <summary>Still owed from before the last payday</summary>
        decimal Carried,
        /// <summary>Charges that haven't posted; they wait for the next payday</summary>
        decimal Pending,
        DateTimeOffset? BalanceAsOf, bool IsStale);

    public record PaydayCheckingModel(int FinancialAccountId, string Name, decimal? Balance, DateTimeOffset? BalanceAsOf, bool IsStale, decimal Cushion,
        /// <summary>The least it should hold before the next paycheck; below Cushion is a warning. It's Balance, less the next three, plus ToCome</summary>
        decimal? Low,
        /// <summary>Checked off, or pending at the bank, and not out of the balance yet</summary>
        decimal OnTheWay,
        /// <summary>Payday steps that aren't checked off</summary>
        decimal ToPay,
        /// <summary>Bills due before the next payday that haven't been charged</summary>
        decimal BillsDue,
        /// <summary>This payday's deposit, when it hasn't arrived</summary>
        decimal ToCome);

    /// <summary>Something to finish before the numbers can be trusted. Code says what; RefId which card or debt.</summary>
    public record PaydaySetupModel(string Code, string Message, int? RefId = null);

    public record PaydayModel(
        DateOnly Today,
        /// <summary>The payday to act on now: the latest one, until its steps are done and a few days have passed. Null between paydays.</summary>
        PaydayPlanModel? Current,
        /// <summary>The payday to come, as it looks so far</summary>
        PaydayPlanModel? Next,
        List<PaydayCardModel> Cards,
        PaydayCheckingModel? Checking,
        /// <summary>Where what's left goes: a debt's name, or null for savings</summary>
        string? ExtraTo,
        List<PaydaySetupModel> Setup);

    /// <summary>Marks a step done at the amount the page showed, or takes the mark off</summary>
    public record PaydayStepSave(DateOnly Payday, [property: JsonConverter(typeof(JsonStringEnumConverter))] PaydayStepKind Kind, int RefId, decimal Amount, bool Done);

    public record PaydayAccountModel(int FinancialAccountId, string Name, string Type, string? Subtype,
        [property: JsonConverter(typeof(JsonStringEnumConverter))] CardJob? CardJob, decimal? Balance);

    public record PaydayCategoryModel(int CategoryId, string Name, string? Icon,
        [property: JsonConverter(typeof(JsonStringEnumConverter))] CategoryGroup Group, decimal Target, int? PaidFromAccountId, int? DueDay, decimal? MonthlyLimit);

    public record PaydaySettingsModel(
        DateOnly StartDate,
        decimal Cushion,
        /// <summary>The account chosen by hand; null when it's picked from the deposits</summary>
        int? CheckingAccountId,
        /// <summary>The account in use either way</summary>
        int? CheckingInUseId,
        bool PauseGoals,
        List<PaydayAccountModel> Accounts,
        /// <summary>Every category in use, with the month's target</summary>
        List<PaydayCategoryModel> Categories,
        /// <summary>The amount each regular payday sets aside for bills</summary>
        decimal BillsPerPayday,
        List<PaydaySetupModel> Setup);

    public record SavePaydaySettingsModel(decimal Cushion, int? CheckingAccountId, bool PauseGoals);

    /// <summary>How a category is paid. All three are replaced together; null clears one.</summary>
    public record CategoryPlanModel(int CategoryId, int? PaidFromAccountId, int? DueDay, decimal? MonthlyLimit);

    /// <summary>One month's bottom line</summary>
    public record MoneyMonthModel(int Year, int Month, decimal Income, decimal Spending, decimal DebtPaid,
        /// <summary>Moved into savings accounts</summary>
        decimal Saved,
        /// <summary>Income less spending and debt payments, whether or not it went to savings</summary>
        decimal LeftOver,
        /// <summary>Spending as a whole percent of income; null with no income</summary>
        int? SpendingPercent, bool IsPartial);

    /// <summary>A debt's deadline, such as the day a 0% rate ends, and what meets it</summary>
    public record DebtDeadlineModel(int DebtId, DateOnly PayoffBy, bool Missed, decimal StillOwed,
        /// <summary>The smallest whole-dollar monthly payment that meets it; null when none can</summary>
        decimal? Needed);

    /// <summary>A debt's balance at the start of a month (or today, for the last one)</summary>
    public record DebtBalancePointModel(DateOnly Date, int DebtId, decimal Balance);

    /// <summary>How the payday plan pays debts (DebtPlanModel.Payday)</summary>
    public record PaydayDebtModel(
        /// <summary>Debts in the plan; spending cards aren't</summary>
        List<int> DebtIds,
        /// <summary>The debt that gets what's left on payday; null when none charges interest</summary>
        int? ExtraDebtId,
        /// <summary>What's expected to be left over this month and go to it</summary>
        decimal ExtraThisMonth,
        /// <summary>Regular debt payments this month</summary>
        decimal RegularThisMonth,
        decimal InterestThisYear,
        List<DebtDeadlineModel> Deadlines,
        List<DebtBalancePointModel> Balances);
}
