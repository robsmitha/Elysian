using Elysian.Application.Features.Financial.Budgeting;
using Elysian.Application.Features.Financial.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Services
{
    /// <summary>
    /// The debts a payday plan pays. Balances already allow for payments marked done that the bank doesn't show yet, so a
    /// payment never counts as still owed and still to come at once.
    /// </summary>
    public record PaydayDebts(StreamInfo? Stream, IReadOnlyList<DebtInput> Inputs, List<PaydayDebt> Debts, int? ExtraDebtId, Dictionary<int, string> Names,
        Dictionary<int, List<PaydayReader.Payment>> Payments, Dictionary<int, DateTimeOffset?> AsOf)
    {
        public int PerMonth => Stream == null ? 2 : PaydayCalculator.PerMonth(Stream.Frequency);

        /// <summary>1 for the first payday of its month</summary>
        public int Nth(DateOnly payday) => Stream == null ? 1 : PaySchedule.InMonth(Stream.Frequency, Stream.Anchor, payday.Year, payday.Month).IndexOf(payday) + 1;

        /// <summary>A debt's regular payment in a month: the minimum until its start month, then its own payment</summary>
        public decimal MonthlyFor(int debtId, DateOnly month) => Inputs.FirstOrDefault(d => d.Id == debtId) is DebtInput d ? Regular(d, month) : 0;

        public static decimal Regular(DebtInput d, DateOnly month) =>
            d.StartMonth is DateOnly start && month < new DateOnly(start.Year, start.Month, 1) ? d.Minimum : d.PlannedPayment ?? d.Minimum;

        public PaydayDebts ForMonth(DateOnly month) => this with { Debts = Debts.Select(d => d with { Monthly = MonthlyFor(d.DebtId, month) }).ToList() };
    }

    /// <summary>
    /// Debts on the payday plan (robsmitha.com docs/payday-plan.md). Each debt has its own monthly payment, spending cards
    /// aren't debts, and what's left on payday goes to the debt charging the most interest. The older shared amount, dated
    /// payments and frozen baseline aren't used.
    /// </summary>
    public partial class DebtService
    {
        /// <summary>How far ahead what's left on payday is worked out</summary>
        private const int ExtraMonths = 180;
        private const int BalanceHistoryMonths = 12;

        private PaydayReader? paydayReader;
        private PaydayReader Payday => paydayReader ??= new PaydayReader(context);

        /// <summary>
        /// In the plan: switched on, with its rate and payment entered (a linked one starts with guesses, and a guess never
        /// moves money), and not a card that's paid in full every payday.
        /// </summary>
        private static bool OnPaydayPlan(Loaded d) =>
            d.Debt.IsActive && (d.Debt.Source == DebtSource.Manual || d.Debt.DetailsConfirmed) && d.CardJob != CardJob.PayInFull;

        private async Task<List<Loaded>> LoadPaydayAsync(string userId, DateOnly today, CancellationToken cancellationToken)
        {
            var onTheWay = await Payday.OnTheWayToDebtsAsync(userId, today, cancellationToken);
            return (await LoadAsync(userId, cancellationToken)).Where(OnPaydayPlan)
                .Select(d => d with { Balance = Math.Max(0, d.Balance - onTheWay.GetValueOrDefault(d.Debt.DebtId)) }).ToList();
        }

        private static List<DebtInput> PaydayInputs(List<Loaded> debts) => Inputs(debts)
            .Select(d => d with
            {
                PlannedPayment = d.PlannedPayment ?? d.Minimum,
                ExpectedCharges = 0,
                // A 0% rate's end is a deadline unless the person set one. The month it ends in counts only if it isn't over on the 1st.
                PayoffBy = d.PayoffBy ?? (d.PromoApr != null ? d.PromoEndsOn?.AddDays(-1) : null),
            }).ToList();

        /// <summary>The debt charging the highest rate, which is where extra money saves the most; null when none charges interest</summary>
        private static DebtInput? MostExpensive(IEnumerable<DebtInput> debts, DateOnly month) => debts
            .Where(d => d.Balance > 0 && DebtPayoffCalculator.RateFor(d, month) > 0)
            .OrderByDescending(d => DebtPayoffCalculator.RateFor(d, month)).ThenBy(d => d.Balance).ThenBy(d => d.Id)
            .FirstOrDefault();

        public async Task<PaydayDebts> PaydayDebtsAsync(string userId, DateOnly today, CancellationToken cancellationToken)
        {
            await AddLinkedDebtsAsync(userId, cancellationToken);
            var loaded = await LoadPaydayAsync(userId, today, cancellationToken);
            var inputs = PaydayInputs(loaded);
            var month = FirstOf(today);
            var linked = loaded.Where(d => d.Debt.FinancialAccountId != null).ToList();
            var payments = await Payday.PaymentsInAsync(linked.Select(d => d.Debt.FinancialAccountId!.Value).ToList(), today.AddDays(-45), cancellationToken);
            var ids = linked.Select(d => d.Debt.FinancialAccountId!.Value).ToList();
            var asOf = await context.FinancialAccounts.Where(a => ids.Contains(a.FinancialAccountId))
                .ToDictionaryAsync(a => a.FinancialAccountId, a => a.BalanceAsOf, cancellationToken);

            return new PaydayDebts(
                await Payday.MainStreamAsync(userId, cancellationToken),
                inputs,
                inputs.Select(d => new PaydayDebt(d.Id, d.Name, d.Balance, PaydayDebts.Regular(d, month))).ToList(),
                MostExpensive(inputs, month)?.Id,
                loaded.ToDictionary(d => d.Debt.DebtId, d => d.Debt.Name),
                linked.ToDictionary(d => d.Debt.DebtId, d => payments.Where(p => p.AccountId == d.Debt.FinancialAccountId).ToList()),
                linked.ToDictionary(d => d.Debt.DebtId, d => asOf.GetValueOrDefault(d.Debt.FinancialAccountId!.Value)));
        }

        /// <summary>The linked accounts of debts being paid down, for adding up what was paid to them</summary>
        public async Task<List<int>> PaydayDebtAccountsAsync(string userId, CancellationToken cancellationToken) =>
            (await LoadAsync(userId, cancellationToken)).Where(d => OnPaydayPlan(d) && d.Debt.FinancialAccountId != null)
                .Select(d => d.Debt.FinancialAccountId!.Value).ToList();

        /// <summary>The schedule and what went into it. Inputs start the month; Target is who gets what's left now.</summary>
        private record PaydayRun(List<Loaded> Debts, List<DebtInput> Inputs, List<DatedPayment> Extras, PayoffModel Run, DebtInput? Target,
            decimal ExtraThisMonth, DateOnly? ExtraUntil);

        /// <summary>
        /// The plan month by month. This month is run as a whole month, from the balance it started with, so money already paid
        /// this month is counted once: in the start balance and in the month's payment, not in today's balance and again.
        /// </summary>
        private async Task<PaydayRun> RunPaydayAsync(string userId, PaydaySettings settings, DateOnly today, decimal moreEachMonth, (int DebtId, decimal Payment)? attempt, CancellationToken cancellationToken)
        {
            var month = FirstOf(today);
            var loaded = await LoadPaydayAsync(userId, today, cancellationToken);
            var (paid, interest) = await ThisMonthAsync(userId, loaded, month, today, cancellationToken);
            // A debt finished this month is still in this month
            var inputs = PaydayInputs(loaded.Select(d => d with { Balance = Math.Max(0, d.Balance + paid.GetValueOrDefault(d.Debt.DebtId) - interest.GetValueOrDefault(d.Debt.DebtId)) }).ToList());
            if (attempt is (int tryId, decimal tryPayment)) inputs = inputs.Select(d => d.Id == tryId ? d with { PlannedPayment = tryPayment } : d).ToList();
            var owing = loaded.Where(d => d.Balance > 0).Select(d => d.Debt.DebtId).ToHashSet();
            var target = MostExpensive(inputs.Where(d => owing.Contains(d.Id)), month);

            var extras = await ExtrasAsync(userId, settings, inputs, today, cancellationToken);
            // On top of this month's regular payment: the extra marked so far, or whatever was paid past it without a mark.
            // Extra marked before the regular payment is finished is still extra, so the rest of the regular one stays to come.
            var sent = (await Payday.StepsAsync(userId, month, cancellationToken)).Where(s => s.Kind == PaydayStepKind.ExtraDebt)
                .GroupBy(s => s.RefId).ToDictionary(g => g.Key, g => g.Sum(s => s.Amount));
            var dated = inputs.Select(d => new DatedPayment(d.Id, month, Math.Max(sent.GetValueOrDefault(d.Id), paid.GetValueOrDefault(d.Id) - PaydayDebts.Regular(d, month)))).Where(p => p.Amount > 0).ToList();
            var run = DebtPayoffCalculator.Simulate(inputs, 0, DebtStrategy.Avalanche, month, null, dated);

            // What's left goes to one debt at a time: the most expensive, then the next once that's gone
            var from = month;
            DateOnly? until = null;
            var had = new HashSet<int>();
            while (true)
            {
                var open = inputs.Where(d => owing.Contains(d.Id) && !had.Contains(d.Id) && !(run.PaidOff.GetValueOrDefault(d.Id) < from)).ToList();
                var next = MostExpensive(open, from);
                var charges = next != null;
                // "What if I paid more" still goes somewhere when nothing charges interest
                if (next == null && moreEachMonth > 0) next = open.OrderBy(d => d.Balance).FirstOrDefault();
                if (next == null) break;
                had.Add(next.Id);
                dated.AddRange(extras.Where(e => e.Key >= from).Select(e => new DatedPayment(next.Id, e.Key, (charges ? e.Value : 0) + moreEachMonth)).Where(p => p.Amount > 0));
                run = DebtPayoffCalculator.Simulate(inputs, 0, DebtStrategy.Avalanche, month, null, dated);
                var gone = run.PaidOff.GetValueOrDefault(next.Id);
                if (charges) until = gone ?? DateOnly.MaxValue;
                if (gone is not DateOnly last) break;
                from = last.AddMonths(1);
                dated.RemoveAll(p => p.DebtId == next.Id && p.Date >= from);
            }
            return new PaydayRun(loaded, inputs, dated, run, target, target == null ? 0 : extras.GetValueOrDefault(month), until);
        }

        /// <summary>What was paid to each debt this month, and the interest charged: posted on a linked one, or marked done</summary>
        private async Task<(Dictionary<int, decimal> Paid, Dictionary<int, decimal> Interest)> ThisMonthAsync(string userId, List<Loaded> debts, DateOnly month, DateOnly today, CancellationToken cancellationToken)
        {
            var linked = debts.Where(d => d.Debt.FinancialAccountId != null).ToDictionary(d => d.Debt.FinancialAccountId!.Value, d => d.Debt.DebtId);
            var ids = linked.Keys.ToList();
            var rows = await context.BankTransactions
                .Where(t => ids.Contains(t.FinancialAccountId) && t.RemovedAt == null && !t.Pending && t.Date >= month)
                .Select(t => new { t.FinancialAccountId, Card = new CardTransaction(t.Date, t.Amount, t.Treatment, t.PfcPrimary, t.PfcDetailed, t.Name) })
                .ToListAsync(cancellationToken);
            var paid = new Dictionary<int, decimal>();
            var interest = new Dictionary<int, decimal>();
            foreach (var g in rows.GroupBy(r => linked[r.FinancialAccountId]))
            {
                var flow = CardMath.Flow(g.Select(r => r.Card));
                paid[g.Key] = flow.Payments;
                interest[g.Key] = flow.Interest;
            }
            foreach (var (id, amount) in await Payday.OnTheWayToDebtsAsync(userId, today, cancellationToken)) paid[id] = paid.GetValueOrDefault(id) + amount;
            foreach (var s in (await Payday.StepsAsync(userId, month, cancellationToken)).Where(s => s.TookOffBalance)) paid[s.RefId] = paid.GetValueOrDefault(s.RefId) + s.Amount;
            return (paid, interest);
        }

        /// <summary>
        /// What's expected to be left over each month, for the most expensive debt: the month's paychecks, less the budget, the
        /// regular debt payments and the goals that aren't paused. This month leaves out what was already sent, and an old
        /// balance on a spending card comes off first, because that's what payday pays first.
        /// </summary>
        private async Task<SortedDictionary<DateOnly, decimal>> ExtrasAsync(string userId, PaydaySettings settings, List<DebtInput> inputs, DateOnly today, CancellationToken cancellationToken)
        {
            var month = FirstOf(today);
            var extras = new SortedDictionary<DateOnly, decimal>();
            for (var i = 0; i < ExtraMonths; i++) extras[month.AddMonths(i)] = 0;
            var stream = await Payday.MainStreamAsync(userId, cancellationToken);
            if (stream == null) return extras;

            var budgets = await Payday.AllTargetsAsync(userId, cancellationToken);
            // Past a year or so the latest goals stand for the rest
            var near = extras.Keys.Take(14).ToList();
            var saving = await new GoalService(context, clock).MonthlyAsync(userId, near, settings.PauseGoals, today, cancellationToken);
            var perMonth = PaydayCalculator.PerMonth(stream.Frequency);
            var index = 0;
            foreach (var m in extras.Keys.ToList())
            {
                var paydays = PaySchedule.InMonth(stream.Frequency, stream.Anchor, m.Year, m.Month);
                var outgoing = PaydayReader.TargetsFor(budgets, m).Sum(t => t.Target) + saving[Math.Min(index, saving.Count - 1)]
                    + inputs.Sum(d => Math.Min(d.Balance, PaydayDebts.Regular(d, m)));
                extras[m] = index++ == 0
                    ? await LeftThisMonthAsync(userId, settings, stream, paydays, perMonth, outgoing, today, cancellationToken)
                    : paydays.Count * stream.ExpectedAmount - outgoing;
            }
            // A month that comes up short takes from the next one
            var shortBy = 0m;
            foreach (var m in extras.Keys.ToList())
            {
                var left = extras[m] - shortBy;
                shortBy = Math.Max(0, -left);
                extras[m] = Math.Max(0, left);
            }
            return extras;
        }

        private async Task<decimal> LeftThisMonthAsync(string userId, PaydaySettings settings, StreamInfo stream, List<DateOnly> paydays, int perMonth, decimal outgoing, DateOnly today, CancellationToken cancellationToken)
        {
            var month = FirstOf(today);
            var sent = (await Payday.StepsAsync(userId, month, cancellationToken)).Where(s => s.Kind is PaydayStepKind.ExtraDebt or PaydayStepKind.Savings).ToList();
            // Paydays still to act on: the ones to come, and the latest until its extra is marked
            var past = PaySchedule.Paydays(stream.Frequency, stream.Anchor, today.AddDays(-70), today).ToList();
            var ahead = paydays.Where(d => d > today || (d == past[^1] && d >= settings.StartDate && sent.All(s => s.Payday != d))).ToList();
            if (ahead.Count == 0) return 0;

            // Once the last payday's payments have had time to land, anything from before it is old
            var since = today > past[^1].AddDays(PaydayReader.SettledDays) ? past[^1] : past[^2];
            var old = await OldCardBalancesAsync(userId, since, cancellationToken);
            if (settings.StartDate <= month) return paydays.Count * stream.ExpectedAmount - outgoing - sent.Sum(s => s.Amount) - old;
            // The plan began partway through the month, so only the paydays that are left share in it
            var regular = ahead.Count(d => paydays.IndexOf(d) < perMonth);
            return ahead.Count * stream.ExpectedAmount - outgoing * regular / perMonth - old;
        }

        /// <summary>What spending cards still owe from before a date</summary>
        private async Task<decimal> OldCardBalancesAsync(string userId, DateOnly since, CancellationToken cancellationToken)
        {
            var cards = await Payday.MyAccounts(userId).Where(a => a.Type == "credit" && a.CardJob == CardJob.PayInFull)
                .Select(a => new { a.FinancialAccountId, Balance = a.CurrentBalance ?? 0 }).ToListAsync(cancellationToken);
            if (cards.Count == 0) return 0;
            var ids = cards.Select(c => c.FinancialAccountId).ToList();
            var charged = await context.BankTransactions
                .Where(t => ids.Contains(t.FinancialAccountId) && t.RemovedAt == null && !t.Pending && t.Date > since
                    && t.Treatment != Treatment.CardPayment && t.Treatment != Treatment.Transfer)
                .GroupBy(t => t.FinancialAccountId).Select(g => new { g.Key, Amount = g.Sum(t => t.Amount) })
                .ToListAsync(cancellationToken);
            return cards.Sum(c => Math.Max(0, c.Balance - Math.Max(0, charged.FirstOrDefault(s => s.Key == c.FinancialAccountId)?.Amount ?? 0)));
        }

        private async Task<DebtPlanModel> GetPaydayPlanAsync(string userId, PaydaySettings settings, decimal extra, (int DebtId, decimal Payment)? attempt, DateOnly now, CancellationToken cancellationToken)
        {
            var month = FirstOf(now);
            var plan = await RunPaydayAsync(userId, settings, now, 0, attempt, cancellationToken);
            var regular = plan.Inputs.Sum(d => Math.Min(d.Balance, PaydayDebts.Regular(d, month)));

            // The calculator's wording is about a shared monthly amount, which this plan doesn't have
            PayoffModel Reword(PayoffModel run) => run with
            {
                Summary = run.Summary with { MonthlyAmount = regular },
                Schedule = run.Schedule.Take(ScheduleRowsReturned).ToList(),
                Warnings = run.Warnings.Where(w => !w.StartsWith("At ", StringComparison.Ordinal))
                    .Concat(run.Summary.NeverPaysOff ? ["At these payments, at least one debt never gets paid off. Interest grows faster than its payment."] : []).ToList(),
            };
            var selected = Reword(plan.Run);
            var whatIf = extra > 0 ? Reword((await RunPaydayAsync(userId, settings, now, extra, attempt, cancellationToken)).Run).Summary : null;

            var deadlines = plan.Inputs.Where(d => d.PayoffBy != null).Select(d =>
            {
                var miss = plan.Run.Missed?.FirstOrDefault(m => m.DebtId == d.Id);
                // The other debts' extra doesn't matter to this one, unless this is the one that gets it
                var solved = DebtPayoffCalculator.Solve(plan.Inputs, d.Id, 0, DebtStrategy.Avalanche, month, null, plan.Extras);
                return new DebtDeadlineModel(d.Id, d.PayoffBy!.Value, miss != null, miss?.StillOwed ?? 0, solved?.Payment);
            }).ToList();

            var all = await LoadAsync(userId, cancellationToken);
            return new DebtPlanModel(
                Debts: all.Select(d => ToModel(d, selected.PaidOff.GetValueOrDefault(d.Debt.DebtId))).ToList(),
                Plan: new DebtPlanSettingsModel(regular, DebtStrategy.Avalanche, [], settings.StartDate),
                MonthlyAmount: regular,
                TotalBalance: plan.Debts.Sum(d => d.Balance),
                TotalMinimums: plan.Inputs.Sum(d => d.Minimum),
                Strategies: [selected.Summary],
                Selected: selected,
                WhatIf: whatIf,
                History: [],
                Payments: [],
                Payday: new PaydayDebtModel(
                    plan.Debts.Select(d => d.Debt.DebtId).ToList(),
                    plan.Target?.Id,
                    plan.ExtraThisMonth,
                    regular,
                    await InterestThisYearAsync(plan.Debts, now, cancellationToken),
                    deadlines,
                    await BalancesAsync(userId, plan.Debts, now, cancellationToken)));
        }

        private async Task<decimal> InterestThisYearAsync(List<Loaded> debts, DateOnly now, CancellationToken cancellationToken)
        {
            var ids = debts.Where(d => d.Debt.FinancialAccountId != null).Select(d => d.Debt.FinancialAccountId!.Value).ToList();
            var first = new DateOnly(now.Year, 1, 1);
            var rows = await context.BankTransactions
                .Where(t => ids.Contains(t.FinancialAccountId) && t.RemovedAt == null && !t.Pending && t.Date >= first && t.Amount > 0)
                .Select(t => new CardTransaction(t.Date, t.Amount, t.Treatment, t.PfcPrimary, t.PfcDetailed, t.Name))
                .ToListAsync(cancellationToken);
            return rows.Where(CardMath.IsInterest).Sum(r => r.Amount);
        }

        /// <summary>
        /// Each debt's balance at the start of past months and today. A linked one is today's balance with posted transactions
        /// since then taken back out, as far back as its transactions go. A hand-entered one only knows the payments marked here.
        /// </summary>
        private async Task<List<DebtBalancePointModel>> BalancesAsync(string userId, List<Loaded> debts, DateOnly now, CancellationToken cancellationToken)
        {
            var from = FirstOf(now).AddMonths(-BalanceHistoryMonths);
            var ids = debts.Where(d => d.Debt.FinancialAccountId != null).Select(d => d.Debt.FinancialAccountId!.Value).ToList();
            var rows = await context.BankTransactions
                .Where(t => ids.Contains(t.FinancialAccountId) && t.RemovedAt == null && !t.Pending && t.Date >= from)
                .Select(t => new { t.FinancialAccountId, t.Date, t.Amount }).ToListAsync(cancellationToken);
            var marked = (await Payday.StepsAsync(userId, from, cancellationToken)).Where(s => s.TookOffBalance).ToList();

            var points = new List<DebtBalancePointModel>();
            foreach (var d in debts)
            {
                var changes = d.Debt.FinancialAccountId is int account
                    ? rows.Where(r => r.FinancialAccountId == account).Select(r => (r.Date, r.Amount)).ToList()
                    : marked.Where(s => s.RefId == d.Debt.DebtId).Select(s => (Date: s.Payday, Amount: -s.Amount)).ToList();
                if (changes.Count > 0)
                {
                    var first = changes.Min(c => c.Date);
                    // The account's own balance, before allowing for payments on the way
                    var balance = d.Debt.FinancialAccountId != null ? d.BankBalance : d.Balance;
                    for (var m = from; m <= FirstOf(now); m = m.AddMonths(1))
                    {
                        if (m < FirstOf(first)) continue;
                        points.Add(new(m < first ? first : m, d.Debt.DebtId, Math.Max(0, balance - changes.Where(c => c.Date >= (m < first ? first : m)).Sum(c => c.Amount))));
                    }
                }
                points.Add(new(now, d.Debt.DebtId, d.Balance));
            }
            return points.GroupBy(p => (p.DebtId, p.Date)).Select(g => g.Last()).ToList();
        }

        /// <summary>
        /// What a month sets aside for debts: the regular payments, until each debt is gone. What's left on payday isn't
        /// counted here; the budget shows it as money not yet assigned. A finished month is what was marked paid.
        /// </summary>
        private async Task<decimal> PaydayCommittedAsync(string userId, PaydaySettings settings, DateOnly month, DateOnly today, CancellationToken cancellationToken)
        {
            if (month < FirstOf(today))
            {
                var next = month.AddMonths(1);
                return (await Payday.StepsAsync(userId, month, cancellationToken)).Where(s => s.Payday < next && s.Kind == PaydayStepKind.Debt).Sum(s => s.Amount);
            }
            return (await CommitmentsAsync(userId, settings, month, today, cancellationToken)).Sum(c => c.Amount);
        }

        /// <summary>The regular payment to each debt in this month or a later one</summary>
        private async Task<List<CommitmentModel>> CommitmentsAsync(string userId, PaydaySettings settings, DateOnly month, DateOnly today, CancellationToken cancellationToken)
        {
            var plan = await RunPaydayAsync(userId, settings, today, 0, null, cancellationToken);
            var row = plan.Run.Schedule.FirstOrDefault(r => r.Month == FirstOf(month));
            if (row == null) return [];
            return plan.Inputs
                .Select(d => new CommitmentModel("Debt", d.Name, row.Debts.FirstOrDefault(l => l.DebtId == d.Id) is DebtLineModel l ? Math.Min(PaydayDebts.Regular(d, FirstOf(month)), l.Start + l.Interest) : 0))
                .Where(c => c.Amount > 0)
                .ToList();
        }

        /// <summary>The budget page's "set aside first" list, and the debt that gets what's left. Null for months the payday plan doesn't cover.</summary>
        public async Task<(List<CommitmentModel>? Commitments, string? ExtraTo)> PaydayCommitmentsAsync(string userId, DateOnly month, DateOnly today, CancellationToken cancellationToken)
        {
            if (await Payday.SettingsAsync(userId, cancellationToken) is not PaydaySettings settings || month < FirstOf(settings.StartDate)) return (null, null);
            var debts = await PaydayDebtsAsync(userId, today, cancellationToken);
            var extraTo = debts.ExtraDebtId is int id ? debts.Names.GetValueOrDefault(id) : null;
            if (month >= FirstOf(today)) return (await CommitmentsAsync(userId, settings, month, today, cancellationToken), extraTo);
            var next = month.AddMonths(1);
            var paid = (await Payday.StepsAsync(userId, month, cancellationToken)).Where(s => s.Payday < next && s.Kind == PaydayStepKind.Debt).ToList();
            var names = await context.Debts.Where(d => d.UserId == userId).ToDictionaryAsync(d => d.DebtId, d => d.Name, cancellationToken);
            return (paid.GroupBy(s => s.RefId).Select(g => new CommitmentModel("Debt", names.GetValueOrDefault(g.Key, "Debt"), g.Sum(s => s.Amount))).ToList(), null);
        }

        /// <summary>The last month what's left on payday goes to a debt; MaxValue when that has no end, null when none charges interest</summary>
        public async Task<DateOnly?> ExtraUntilAsync(string userId, PaydaySettings settings, DateOnly today, CancellationToken cancellationToken) =>
            (await RunPaydayAsync(userId, settings, today, 0, null, cancellationToken)).ExtraUntil;
    }
}
