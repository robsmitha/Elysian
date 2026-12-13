namespace Elysian.Domain.Constants
{
    /// <summary>One line of a payday's checklist (robsmitha.com docs/payday-plan.md), in the order the page shows them</summary>
    public enum PaydayStepKind
    {
        /// <summary>This paycheck's share of the month's bills. The money stays in checking.</summary>
        Bills,
        /// <summary>Pay a spending card back to $0</summary>
        Card,
        /// <summary>This paycheck's share of a debt's monthly payment</summary>
        Debt,
        /// <summary>This paycheck's share of the savings goals that aren't paused</summary>
        Goals,
        /// <summary>What's left, to the debt that charges the most interest</summary>
        ExtraDebt,
        /// <summary>What's left once no debt charges interest</summary>
        Savings
    }
}
