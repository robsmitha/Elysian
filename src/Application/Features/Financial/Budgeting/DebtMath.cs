using System.Globalization;
using Elysian.Application.Features.Financial.Models;
using Elysian.Domain.Constants;

namespace Elysian.Application.Features.Financial.Budgeting
{
    /// <summary>
    /// A debt as the payoff schedule sees it. The last four are optional and change nothing when left out:
    /// StartMonth (only the minimum is paid before it), PayoffBy (a deadline to warn about), PlannedPayment (a fixed
    /// monthly payment from StartMonth, outside the shared monthly amount) and ExpectedCharges (new spending added
    /// each month until the debt is first paid off).
    /// </summary>
    public record DebtInput(int Id, string Name, decimal Balance, decimal Apr, decimal Minimum,
        decimal? PromoApr = null, DateOnly? PromoEndsOn = null, bool DeferredInterest = false,
        DateOnly? StartMonth = null, DateOnly? PayoffBy = null, decimal? PlannedPayment = null, decimal ExpectedCharges = 0);

    /// <summary>A one-off payment to one debt on a date, on top of the monthly amount</summary>
    public record DatedPayment(int DebtId, DateOnly Date, decimal Amount);

    /// <summary>
    /// Month-by-month payoff (plan §4.4): add a month's interest (rounded to the cent), pay every minimum, then put the
    /// rest on debts in strategy order. Freed-up minimums roll forward because the monthly amount stays the same.
    ///
    /// The agent-first plan (docs/agent-first-plan.md §3) adds four things, none of which change a schedule that doesn't
    /// use them: dated one-off payments, a start month per debt, a fixed planned payment per debt, and new charges on a
    /// card that's still being used.
    /// </summary>
    public static class DebtPayoffCalculator
    {
        public const int MaxMonths = 600;

        /// <summary>The rate for a month: the promo rate while the promo is still running at the start of the month (D9)</summary>
        public static decimal RateFor(DebtInput d, DateOnly month) =>
            d.PromoApr is decimal promo && d.PromoEndsOn is DateOnly end && month < end ? promo : d.Apr;

        private static DateOnly FirstOf(DateOnly d) => new(d.Year, d.Month, 1);

        /// <summary>True once payments beyond the minimum may go to this debt</summary>
        private static bool Started(DebtInput d, DateOnly month) => d.StartMonth is not DateOnly start || month >= FirstOf(start);

        public static PayoffModel Simulate(IReadOnlyList<DebtInput> debts, decimal monthlyAmount, DebtStrategy strategy, DateOnly startMonth,
            IReadOnlyList<int>? customOrder = null, IReadOnlyList<DatedPayment>? payments = null)
        {
            startMonth = FirstOf(startMonth);
            var balances = debts.ToDictionary(d => d.Id, d => Math.Max(0, d.Balance));
            var paidOff = debts.ToDictionary(d => d.Id, d => d.Balance <= 0 ? (DateOnly?)startMonth.AddMonths(-1) : null);
            var schedule = new List<DebtMonthModel>();
            var warnings = new List<string>();
            var missed = new List<DeadlineMissModel>();
            var totalInterest = 0m;
            var deferredWarned = new HashSet<int>();
            var dated = (payments ?? []).Where(p => p.Amount > 0 && balances.ContainsKey(p.DebtId))
                .GroupBy(p => FirstOf(p.Date)).ToDictionary(g => g.Key, g => g.OrderBy(p => p.Date).ToList());

            // The shared amount covers the debts without a payment of their own
            var shared = debts.Where(d => d.PlannedPayment == null).ToList();
            var minimums = shared.Where(d => d.Balance > 0).Sum(d => d.Minimum);
            if (monthlyAmount < minimums)
            {
                warnings.Add($"{Money(monthlyAmount)} a month is less than the minimums ({Money(minimums)}). Some minimums would be missed.");
            }
            foreach (var d in debts.Where(d => d.Balance > 0 && d.Minimum < Interest(d.Balance, RateFor(d, startMonth))))
            {
                warnings.Add($"{d.Name}'s minimum ({Money(d.Minimum)}) doesn't cover its monthly interest ({Money(Interest(d.Balance, RateFor(d, startMonth)))}).");
            }

            var month = startMonth;
            while (balances.Values.Any(b => b > 0) && schedule.Count < MaxMonths)
            {
                var lines = new Dictionary<int, (decimal Start, decimal Interest, decimal Payment)>();
                foreach (var d in debts)
                {
                    var start = balances[d.Id];
                    var interest = start > 0 ? Interest(start, RateFor(d, month)) : 0;
                    // A card that's still in use takes new charges until it's first paid off; after that it's paid in full
                    var charges = d.ExpectedCharges > 0 && paidOff[d.Id] == null ? d.ExpectedCharges : 0;
                    balances[d.Id] = start + interest + charges;
                    totalInterest += interest;
                    lines[d.Id] = (start, interest, 0);
                }

                // One-off payments first: they're on top of the monthly amount
                foreach (var p in dated.GetValueOrDefault(month) ?? [])
                {
                    PayLine(p.DebtId, Math.Min(p.Amount, balances[p.DebtId]));
                }
                // A debt with its own payment: the minimum until its start month, then the planned amount
                foreach (var d in debts.Where(d => d.PlannedPayment != null))
                {
                    var due = Started(d, month) ? Math.Max(d.PlannedPayment!.Value, 0) : d.Minimum;
                    PayLine(d.Id, Math.Min(due, balances[d.Id]));
                }

                var order = Order(shared, balances, strategy, month, customOrder);
                var left = monthlyAmount;
                // Minimums first, in strategy order so a short month shorts the last ones
                foreach (var d in order)
                {
                    var pay = Math.Min(Math.Min(d.Minimum, balances[d.Id]), left);
                    Pay(d.Id, pay);
                }
                foreach (var d in order.Where(d => Started(d, month)))
                {
                    if (left <= 0) break;
                    Pay(d.Id, Math.Min(left, balances[d.Id]));
                }

                void Pay(int id, decimal amount)
                {
                    if (amount <= 0) return;
                    left -= amount;
                    PayLine(id, amount);
                }

                void PayLine(int id, decimal amount)
                {
                    if (amount <= 0) return;
                    balances[id] -= amount;
                    var l = lines[id];
                    lines[id] = (l.Start, l.Interest, l.Payment + amount);
                }

                foreach (var d in debts)
                {
                    if (balances[d.Id] <= 0.005m && paidOff[d.Id] == null)
                    {
                        balances[d.Id] = 0;
                        paidOff[d.Id] = month;
                    }
                    // Deferred interest: the promo ends this month with money still owed
                    if (d.DeferredInterest && d.PromoEndsOn is DateOnly end && end >= month && end < month.AddMonths(1)
                        && balances[d.Id] > 0 && deferredWarned.Add(d.Id))
                    {
                        warnings.Add($"{d.Name} will still owe {Money(balances[d.Id])} when its promo ends on {end.ToString("MMM d, yyyy", CultureInfo.InvariantCulture)}. With deferred interest, interest back to the start could be charged.");
                    }
                    // A deadline: still owing after the last payment of the deadline's month
                    if (d.PayoffBy is DateOnly by && FirstOf(by) == month && balances[d.Id] > 0)
                    {
                        missed.Add(new DeadlineMissModel(d.Id, by, balances[d.Id]));
                        warnings.Add($"{d.Name} would still owe {Money(balances[d.Id])} after {by.ToString("MMM yyyy", CultureInfo.InvariantCulture)}, its pay-off-by date.");
                    }
                }

                var debtLines = debts.Select(d => new DebtLineModel(d.Id, lines[d.Id].Start, lines[d.Id].Interest, lines[d.Id].Payment, balances[d.Id])).ToList();
                schedule.Add(new DebtMonthModel(month,
                    debtLines.Sum(l => l.Start), debtLines.Sum(l => l.Interest), debtLines.Sum(l => l.Payment), debtLines.Sum(l => l.End), debtLines));
                month = month.AddMonths(1);
            }

            var never = balances.Values.Any(b => b > 0);
            if (never)
            {
                warnings.Add($"At {Money(monthlyAmount)} a month these debts never get paid off. Interest grows faster than the payments.");
            }

            var summary = new PayoffSummaryModel(strategy, monthlyAmount, never ? MaxMonths : schedule.Count,
                never || schedule.Count == 0 ? null : schedule[^1].Month, totalInterest, never);
            return new PayoffModel(summary, paidOff, schedule, warnings, missed);
        }

        /// <summary>
        /// The smallest whole-dollar monthly payment that pays one debt off by its deadline, with everything else in the
        /// plan as given. Payments run from the debt's start month (or the schedule's) through the deadline's month, less
        /// <paramref name="bufferMonths"/>. Null when there's no deadline, or no month left to pay in.
        /// </summary>
        public static SolvedPaymentModel? Solve(IReadOnlyList<DebtInput> debts, int debtId, decimal monthlyAmount, DebtStrategy strategy, DateOnly startMonth,
            IReadOnlyList<int>? customOrder = null, IReadOnlyList<DatedPayment>? payments = null, int bufferMonths = 0)
        {
            startMonth = FirstOf(startMonth);
            var debt = debts.FirstOrDefault(d => d.Id == debtId);
            if (debt?.PayoffBy is not DateOnly by || debt.Balance <= 0) return null;
            var target = FirstOf(by).AddMonths(-Math.Max(0, bufferMonths));
            var first = debt.StartMonth is DateOnly s && FirstOf(s) > startMonth ? FirstOf(s) : startMonth;
            if (target < first) return null;
            var count = (target.Year - first.Year) * 12 + target.Month - first.Month + 1;

            bool OnTime(decimal payment)
            {
                var trial = debts.Select(d => d.Id == debtId ? d with { PlannedPayment = payment, PayoffBy = null } : d with { PayoffBy = null }).ToList();
                var run = Simulate(trial, monthlyAmount, strategy, startMonth, customOrder, payments);
                return run.PaidOff[debtId] is DateOnly paid && paid <= target;
            }

            // Whole dollars: the answer is at most the whole balance plus a month's interest and every month's charges
            decimal low = 0, high = Math.Ceiling(debt.Balance + Interest(debt.Balance, Math.Max(debt.Apr, debt.PromoApr ?? 0)) + debt.ExpectedCharges * count + 1);
            if (!OnTime(high)) return null;
            while (high - low > 1)
            {
                var mid = Math.Floor((low + high) / 2);
                if (OnTime(mid)) high = mid; else low = mid;
            }
            return new SolvedPaymentModel(debtId, high, first, target, count);
        }

        public static decimal Interest(decimal balance, decimal apr) => Math.Round(balance * apr / 1200m, 2, MidpointRounding.AwayFromZero);

        private static List<DebtInput> Order(IReadOnlyList<DebtInput> debts, Dictionary<int, decimal> balances, DebtStrategy strategy, DateOnly month, IReadOnlyList<int>? customOrder)
        {
            var open = debts.Where(d => balances[d.Id] > 0).ToList();
            // Avalanche uses each month's current rate, so a promo ending changes the order (D9)
            var avalanche = open.OrderByDescending(d => RateFor(d, month)).ThenBy(d => balances[d.Id]).ToList();
            return strategy switch
            {
                DebtStrategy.Snowball => open.OrderBy(d => balances[d.Id]).ThenByDescending(d => RateFor(d, month)).ToList(),
                DebtStrategy.Custom when customOrder != null =>
                    avalanche.OrderBy(d => customOrder.Contains(d.Id) ? customOrder.ToList().IndexOf(d.Id) : int.MaxValue).ToList(),
                _ => avalanche
            };
        }

        private static string Money(decimal amount) => amount.ToString("C2", CultureInfo.GetCultureInfo("en-US"));
    }
}
