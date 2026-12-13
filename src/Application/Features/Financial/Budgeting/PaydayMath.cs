using Elysian.Application.Features.Financial.Models;
using Elysian.Domain.Constants;

namespace Elysian.Application.Features.Financial.Budgeting
{
    /// <summary>A card that's paid back to $0 each payday. Carried is the part left over from before the last payday.</summary>
    public record PaydayCard(int AccountId, string Name, decimal Owed, decimal Carried = 0);

    /// <summary>A debt being paid down: what's owed now, and its regular payment this month</summary>
    public record PaydayDebt(int DebtId, string Name, decimal Balance, decimal Monthly);

    /// <summary>A step already marked done, at the amount it had then</summary>
    public record PaydayDone(PaydayStepKind Kind, int RefId, decimal Amount, DateTimeOffset DoneAt);

    /// <summary>
    /// One payday. Checking is what the account holds once this paycheck is in and payments already made have left it;
    /// null when there's no balance to go by, and then nothing is held back. Done steps keep their amounts.
    /// </summary>
    public record PaydayInput(
        decimal TakeHome,
        /// <summary>1 for the month's first payday</summary>
        int Nth,
        /// <summary>Paydays that share the month's bills: 2 for biweekly. A later one is an extra paycheck.</summary>
        int PerMonth,
        decimal MonthlyBills,
        IReadOnlyList<PaydayCard> Cards,
        IReadOnlyList<PaydayDebt> Debts,
        decimal MonthlyGoals = 0,
        /// <summary>The debt that gets what's left; null sends it to savings</summary>
        int? ExtraDebtId = null,
        decimal? Checking = null,
        decimal BillsBeforeNext = 0,
        decimal Cushion = 0,
        IReadOnlyList<PaydayDone>? Done = null);

    /// <summary>A step: Amount is what to pay, and Short how much of the full amount this paycheck couldn't cover</summary>
    public record PaydayStepResult(PaydayStepKind Kind, int RefId, string Name, decimal Amount, decimal Short, decimal Carried, DateTimeOffset? DoneAt);

    /// <param name="HeldBack">Left over but kept in checking, so it doesn't drop below the cushion</param>
    /// <param name="Low">The least checking will hold before the next payday, after every step here and the bills due</param>
    public record PaydayResult(bool IsExtra, List<PaydayStepResult> Steps, decimal HeldBack, decimal? Low);

    /// <summary>
    /// Where a paycheck goes (robsmitha.com docs/payday-plan.md): the month's bills and debt payments in equal shares, the
    /// spending cards back to $0, and what's left to the debt charging the most interest, then savings. Pure: nothing here
    /// reads the database or the clock.
    /// </summary>
    public static class PaydayCalculator
    {
        /// <summary>How many paydays share a month's bills. Anything past this in a month is an extra paycheck.</summary>
        public static int PerMonth(PayFrequency frequency) => frequency switch
        {
            PayFrequency.Weekly => 4,
            PayFrequency.Monthly => 1,
            _ => 2
        };

        /// <summary>One payday's share of a monthly amount. The last one takes the odd cent, so the shares add up exactly.</summary>
        public static decimal Share(decimal monthly, int nth, int perMonth)
        {
            if (monthly <= 0 || nth > perMonth) return 0;
            var even = Math.Round(monthly / perMonth, 2, MidpointRounding.AwayFromZero);
            return nth == perMonth ? monthly - even * (perMonth - 1) : even;
        }

        public static PaydayResult Calculate(PaydayInput input)
        {
            var done = (input.Done ?? []).ToDictionary(d => (d.Kind, d.RefId));
            var steps = new List<PaydayStepResult>();
            // What's done came out of this paycheck first, whatever order the rest is worked out in
            var left = input.TakeHome - done.Values.Sum(d => d.Amount);

            void Add(PaydayStepKind kind, int refId, string name, decimal want, decimal carried = 0)
            {
                if (done.TryGetValue((kind, refId), out var d))
                {
                    steps.Add(new(kind, refId, name, d.Amount, 0, carried, d.DoneAt));
                    return;
                }
                want = Math.Max(0, want);
                if (want <= 0) return;
                var amount = Math.Min(want, Math.Max(0, left));
                left -= amount;
                steps.Add(new(kind, refId, name, amount, want - amount, carried, null));
            }

            Add(PaydayStepKind.Bills, 0, "Bills", Share(input.MonthlyBills, input.Nth, input.PerMonth));
            // Missing a debt's payment can cost its 0% rate, so it comes before the cards when money is short
            foreach (var d in input.Debts) Add(PaydayStepKind.Debt, d.DebtId, d.Name, Math.Min(d.Balance, Share(d.Monthly, input.Nth, input.PerMonth)));
            // Smallest first: when there isn't enough for both, one card gets back to $0
            foreach (var c in input.Cards.OrderBy(c => c.Owed)) Add(PaydayStepKind.Card, c.AccountId, c.Name, c.Owed, c.Carried);
            Add(PaydayStepKind.Goals, 0, "Savings goals", Share(input.MonthlyGoals, input.Nth, input.PerMonth));

            // Payments still to make, and the bills due before the next paycheck
            var toPay = steps.Where(s => s.DoneAt == null && s.Kind != PaydayStepKind.Bills).Sum(s => s.Amount);
            var low = input.Checking - toPay - input.BillsBeforeNext;
            var extra = Math.Max(0, left);
            var room = low is decimal l ? Math.Clamp(l - input.Cushion, 0, extra) : extra;
            // A cushion only holds money back when there's some left to hold
            var held = extra - room;
            var spendable = room;

            var target = input.ExtraDebtId is int wanted ? input.Debts.FirstOrDefault(d => d.DebtId == wanted) : null;
            if (target != null)
            {
                var id = target.DebtId;
                // Its regular payment above already takes some of the balance
                var regular = steps.Where(s => s.Kind == PaydayStepKind.Debt && s.RefId == id && s.DoneAt == null).Sum(s => s.Amount);
                Extra(PaydayStepKind.ExtraDebt, id, target.Name, Math.Min(spendable, Math.Max(0, target.Balance - regular)));
            }
            // Once the extra went to a debt that still owes money, nothing new turns up for savings
            var sentToDebt = target != null && done.ContainsKey((PaydayStepKind.ExtraDebt, target.DebtId));
            Extra(PaydayStepKind.Savings, 0, "Savings", sentToDebt ? 0 : spendable);

            // Steps that were done and no longer come up, such as the payment that finished a debt, still count and still show
            foreach (var d in done.Values.Where(d => !steps.Any(s => s.Kind == d.Kind && s.RefId == d.RefId)).ToList())
            {
                steps.Add(new(d.Kind, d.RefId, "", d.Amount, 0, 0, d.DoneAt));
            }

            void Extra(PaydayStepKind kind, int refId, string name, decimal amount)
            {
                if (done.TryGetValue((kind, refId), out var d))
                {
                    steps.Add(new(kind, refId, name, d.Amount, 0, 0, d.DoneAt));
                    return;
                }
                if (amount <= 0) return;
                spendable -= amount;
                steps.Add(new(kind, refId, name, amount, 0, 0, null));
            }

            var extraToPay = steps.Where(s => s.DoneAt == null && s.Kind is PaydayStepKind.ExtraDebt or PaydayStepKind.Savings).Sum(s => s.Amount);
            return new PaydayResult(
                IsExtra: input.Nth > input.PerMonth,
                Steps: steps.OrderBy(s => s.Kind).ToList(),
                HeldBack: held,
                Low: low - extraToPay);
        }
    }
}
