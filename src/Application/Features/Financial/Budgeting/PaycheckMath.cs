using System.Globalization;
using Elysian.Application.Features.Financial.Models;
using Elysian.Domain.Constants;

namespace Elysian.Application.Features.Financial.Budgeting
{
    /// <summary>A payday and what it brings in</summary>
    public record Payday(DateOnly Date, decimal TakeHome);

    /// <summary>One debt's share of a paycheck: what it gets, the card charges that landed, and what's owed after</summary>
    public record PaycheckDebtLine(int DebtId, decimal Payment, decimal Charges, decimal OwedAfter);

    /// <summary>
    /// One paycheck in the plan. Phase is "payoff" (a month with payments on set days), "steady" (paying debts by the
    /// month) or "free" (debt-free). Extra is a third paycheck in a month: it carries no bills or monthly debt payment.
    /// </summary>
    public record PaycheckRow(DateOnly Date, decimal TakeHome, bool Extra, string Phase, decimal ToDebt, decimal Bills, decimal Left,
        List<PaycheckDebtLine> Lines, List<string> Notes);

    /// <summary>Something worth saying between two paychecks. Kind is "cleared", "halfway", "debtfree" or "promo".</summary>
    public record PaycheckMilestone(DateOnly After, string Kind, int? DebtId, string Title, string Text, bool Warning);

    public record PaycheckResult(
        PayoffModel Payoff,
        List<PaycheckRow> Rows,
        List<PaycheckMilestone> Milestones,
        /// <summary>The payday each debt is first paid off (owed reaches $0), by debt id</summary>
        Dictionary<int, DateOnly?> ClearedOn,
        /// <summary>A typical paycheck once only monthly payments are left</summary>
        PaycheckRow? Steady,
        /// <summary>The first regular paycheck after the last debt is paid off</summary>
        PaycheckRow? Free);

    /// <summary>
    /// The plan paycheck by paycheck (robsmitha.com docs/paycheck-plan.md §2, §3). The monthly payoff engine
    /// (<see cref="DebtPayoffCalculator"/>) decides what each debt gets each month; this lays that out on paydays:
    /// <list type="bullet">
    /// <item>A payment on a set day goes on that payday.</item>
    /// <item>The rest of a month's payment, and the month's bills, are split in half across its two regular paychecks
    /// (decision D2). A third paycheck in a month is extra and carries neither.</item>
    /// <item>A card still taking charges (expected monthly charges) gets the month's charges on the month's first
    /// payday, as the monthly engine adds them at the start of the month, through the month it's paid off. Those
    /// charges are already in the bills, so they come out of the bills while that card is being paid down: its
    /// payment covers them.</item>
    /// <item>What's owed after each payday is walked day by day (interest at the rate for that month), and a payment
    /// past $0 leaves a credit the next charges use.</item>
    /// </list>
    /// </summary>
    public static class PaycheckCalculator
    {
        public const int MaxRows = 160;

        private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

        private static DateOnly FirstOf(DateOnly d) => new(d.Year, d.Month, 1);

        public static PaycheckResult Calculate(IReadOnlyList<Payday> paydays, DateOnly today, IReadOnlyList<DebtInput> debts,
            IReadOnlyList<DatedPayment> dated, decimal monthlyAmount, DebtStrategy strategy, IReadOnlyList<int>? order, decimal monthlyBills)
        {
            var month0 = FirstOf(today);
            var run = DebtPayoffCalculator.Simulate(debts, monthlyAmount, strategy, month0, order, dated);
            var schedule = run.Schedule.ToDictionary(m => m.Month);
            var names = debts.ToDictionary(d => d.Id, d => d.Name);
            var lastMonth = run.Summary.NeverPaysOff || run.Summary.DebtFreeMonth == null ? (DateOnly?)null : run.Summary.DebtFreeMonth;

            // Which paydays are a month's first two (regular) and which are extra, counting earlier ones in the month too
            var all = paydays.GroupBy(p => p.Date).Select(g => new Payday(g.Key, g.Sum(p => p.TakeHome))).OrderBy(p => p.Date).ToList();
            var position = all.GroupBy(p => FirstOf(p.Date)).SelectMany(g => g.Select((p, i) => (p.Date, i))).ToDictionary(x => x.Date, x => x.i);
            var upcoming = all.Where(p => p.Date >= today).ToList();
            bool IsExtra(DateOnly d) => position[d] >= 2;

            // Where each month's non-dated payment lands: its regular paydays still to come, else any payday left in it
            var datedByMonth = dated.Where(p => p.Amount > 0).GroupBy(p => (FirstOf(p.Date), p.DebtId)).ToDictionary(g => g.Key, g => g.Sum(p => p.Amount));
            var share = new Dictionary<(DateOnly Date, int DebtId), decimal>();
            foreach (var (month, row) in schedule)
            {
                var targets = upcoming.Where(p => FirstOf(p.Date) == month && !IsExtra(p.Date)).ToList();
                if (targets.Count == 0) targets = upcoming.Where(p => FirstOf(p.Date) == month).ToList();
                if (targets.Count == 0) targets = upcoming.Where(p => FirstOf(p.Date) > month).Take(1).ToList();
                if (targets.Count == 0) continue;
                foreach (var line in row.Debts)
                {
                    var rest = Math.Max(0, line.Payment - datedByMonth.GetValueOrDefault((month, line.DebtId)));
                    if (rest <= 0) continue;
                    var each = Math.Round(rest / targets.Count, 2);
                    for (var k = 0; k < targets.Count; k++)
                    {
                        var amount = k == targets.Count - 1 ? rest - each * (targets.Count - 1) : each;
                        var key = (targets[k].Date, line.DebtId);
                        share[key] = share.GetValueOrDefault(key) + amount;
                    }
                }
            }

            bool Charging(DebtInput d, DateOnly month) =>
                d.ExpectedCharges > 0 && (run.PaidOff.GetValueOrDefault(d.Id) is not DateOnly paid || paid >= month) && d.Balance > 0;

            var balances = debts.ToDictionary(d => d.Id, d => Math.Max(0, d.Balance));
            var clearedOn = debts.ToDictionary(d => d.Id, d => d.Balance <= 0 ? (DateOnly?)today : null);
            var paidTo = debts.ToDictionary(d => d.Id, _ => 0m);
            var halfway = new Dictionary<int, DateOnly>();
            var lastPaymentOn = new Dictionary<int, DateOnly>();
            var rows = new List<PaycheckRow>();
            var last = today;
            foreach (var p in upcoming)
            {
                var month = FirstOf(p.Date);
                var extra = IsExtra(p.Date);
                var firstThisMonth = upcoming.First(x => FirstOf(x.Date) == month).Date == p.Date;
                var lines = new List<PaycheckDebtLine>();
                foreach (var d in debts)
                {
                    var payment = dated.Where(x => x.DebtId == d.Id && x.Date == p.Date).Sum(x => x.Amount) + share.GetValueOrDefault((p.Date, d.Id));
                    var charges = firstThisMonth && Charging(d, month) ? d.ExpectedCharges : 0;
                    var rate = DebtPayoffCalculator.RateFor(d, month);
                    var interest = Math.Max(0, balances[d.Id]) * rate / 100m / 365m * (p.Date.DayNumber - last.DayNumber);
                    balances[d.Id] = Math.Round(balances[d.Id] + interest + charges - payment, 2);
                    if (payment > 0)
                    {
                        paidTo[d.Id] += payment;
                        lastPaymentOn[d.Id] = p.Date;
                    }
                    if (clearedOn[d.Id] == null && d.Balance > 0 && balances[d.Id] <= 0.5m) clearedOn[d.Id] = p.Date;
                    if (!halfway.ContainsKey(d.Id) && d.Balance >= 1000 && paidTo[d.Id] >= d.Balance / 2) halfway[d.Id] = p.Date;
                    if (payment > 0 || charges > 0 || balances[d.Id] > 0.5m) lines.Add(new PaycheckDebtLine(d.Id, payment, charges, balances[d.Id]));
                }

                var cardCharges = debts.Where(d => Charging(d, month)).Sum(d => d.ExpectedCharges);
                var bills = extra ? 0 : Math.Round(Math.Max(0, monthlyBills - cardCharges) / 2, 2);
                var toDebt = lines.Sum(l => l.Payment);
                var phase = lastMonth is DateOnly end && month > end ? "free"
                    : dated.Any(x => FirstOf(x.Date) == month && x.Amount > 0) ? "payoff" : "steady";
                var left = p.TakeHome - toDebt - bills;
                rows.Add(new PaycheckRow(p.Date, p.TakeHome, extra, phase, toDebt, bills, left, lines, []));
                last = p.Date;

                if ((phase == "free" && !extra) || rows.Count >= MaxRows) break;
            }

            // A debt the walk never cleared but the month engine paid off: the last payday it got money
            foreach (var d in debts.Where(d => clearedOn[d.Id] == null && run.PaidOff.GetValueOrDefault(d.Id) != null))
            {
                clearedOn[d.Id] = lastPaymentOn.TryGetValue(d.Id, out var on) ? on : null;
            }

            var steadyRows = rows.Where(r => r.Phase == "steady" && !r.Extra).ToList();
            var firstSteadyMonth = steadyRows.Count > 0 ? FirstOf(steadyRows[0].Date) : (DateOnly?)null;
            var steady = steadyRows.FirstOrDefault(r => FirstOf(r.Date) != firstSteadyMonth) ?? steadyRows.FirstOrDefault();
            var free = rows.FirstOrDefault(r => r.Phase == "free" && !r.Extra);
            var finalDebt = debts.Where(d => d.Balance > 0 && clearedOn[d.Id] != null).OrderBy(d => clearedOn[d.Id]).LastOrDefault();
            var allCleared = debts.Where(d => d.Balance > 0).All(d => clearedOn[d.Id] != null) && !run.Summary.NeverPaysOff;

            var lastDatedOn = dated.Where(x => x.Amount > 0).GroupBy(x => x.DebtId).ToDictionary(g => g.Key, g => g.Max(x => x.Date));

            // Notes on single paychecks
            foreach (var r in rows)
            {
                // The last payment on a set day leaves a debt owing, and nothing monthly is coming to clear it
                foreach (var l in r.Lines.Where(l => l.OwedAfter > 0.5m && l.Payment > 0 && lastDatedOn.GetValueOrDefault(l.DebtId) == r.Date))
                {
                    var d = debts.First(x => x.Id == l.DebtId);
                    if (d.PlannedPayment == null && monthlyAmount <= 0) r.Notes.Add($"{names[l.DebtId]} still owes {Money(l.OwedAfter)} after this. Add it to a payment to clear it.");
                }
                if (r.Extra) r.Notes.Add(r.ToDebt == 0 && r.Bills == 0 ? "Extra paycheck this month: nothing to bills or debt from it" : "Extra paycheck this month");
                foreach (var l in r.Lines.Where(l => l.OwedAfter < -0.5m && l.Payment > 0))
                {
                    r.Notes.Add($"{Money(-l.OwedAfter)} more than {names[l.DebtId]} needs: it stays as a credit on the card");
                }
                if (finalDebt != null && allCleared && lastPaymentOn.GetValueOrDefault(finalDebt.Id) == r.Date) r.Notes.Add("Last debt payment");
                if (r.Left < 0) r.Notes.Add($"Short {Money(-r.Left)}: move part of a payment to the next paycheck");
            }

            // Milestones between paychecks
            var milestones = new List<PaycheckMilestone>();
            foreach (var d in debts.Where(d => d.Balance > 0 && clearedOn[d.Id] is DateOnly))
            {
                var on = clearedOn[d.Id]!.Value;
                if (allCleared && d.Id == finalDebt?.Id)
                {
                    milestones.Add(new PaycheckMilestone(lastPaymentOn.GetValueOrDefault(d.Id, on), "debtfree", d.Id, "Debt-free",
                        free != null ? $"Nothing more to debt. Each paycheck leaves {Money(free.Left)} to spend." : "Nothing more to debt.", false));
                    continue;
                }
                var next = rows.FirstOrDefault(r => r.Date > on && !r.Extra && r.Phase != "payoff" && FirstOf(r.Date) > FirstOf(on));
                var title = d.ExpectedCharges > 0 ? $"{d.Name} is under control" : $"{d.Name} is paid off";
                var text = d.ExpectedCharges > 0 ? "The old balance is paid off; from here its charges are ordinary bills, paid in full."
                    : "Nothing more owed on it.";
                if (next != null) text += $" From {MonthName(next.Date)}, each paycheck leaves {Money(next.Left)} to spend.";
                milestones.Add(new PaycheckMilestone(on, "cleared", d.Id, title, text, false));
            }
            foreach (var (id, on) in halfway)
            {
                var d = debts.First(x => x.Id == id);
                if (clearedOn[id] is DateOnly c && c <= on) continue;
                if (dated.Any(x => x.DebtId == id) && !debts.Any(x => x.Id == id && x.PlannedPayment != null)) continue;
                var paid = rows.Where(r => r.Date <= on).SelectMany(r => r.Lines).Where(l => l.DebtId == id).Sum(l => l.Payment);
                milestones.Add(new PaycheckMilestone(on, "halfway", id, $"Halfway through {d.Name}",
                    $"{Money(paid)} of {Money(d.Balance)} paid. {Money(Math.Max(0, d.Balance - paid))} to go.", false));
            }
            foreach (var miss in run.Missed ?? [])
            {
                var before = rows.LastOrDefault(r => r.Date <= miss.PayoffBy);
                if (before == null) continue;
                milestones.Add(new PaycheckMilestone(before.Date, "promo", miss.DebtId, $"{names[miss.DebtId]}’s deadline passes",
                    $"{Money(miss.StillOwed)} would still be owed after {miss.PayoffBy.ToString("MMM d, yyyy", Us)}. Raise its payment in step 1.", true));
            }

            return new PaycheckResult(run, rows, milestones.OrderBy(m => m.After).ThenBy(m => m.Kind == "debtfree" ? 1 : 0).ToList(),
                clearedOn, steady, free);
        }

        private static string MonthName(DateOnly d) => d.ToString("MMMM", Us);

        public static string Money(decimal amount)
        {
            var abs = Math.Abs(Math.Round(amount, 2));
            var text = abs.ToString(abs == Math.Floor(abs) ? "$#,##0" : "$#,##0.00", Us);
            return amount < 0 ? "-" + text : text;
        }
    }
}
