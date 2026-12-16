using System.Globalization;
using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Features.Financial.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// The payday plan for the assistant: what to do with a paycheck, the debts on it, and how each month came out. The
    /// same numbers the Payday, Debt and Months pages show. All of it only reads; checking off a step stays on the page.
    /// </summary>
    public partial class AssistantTools
    {
        private static IReadOnlyList<ToolDefinition> PaydayDefinitions() =>
        [
            Def("get_payday",
                "The payday plan: the payday to act on now (if its steps aren't done) and the next one so far, each with its steps in order (set aside for bills, pay each spending card, pay each debt, extra to a debt or savings), what's done, and any shortfall. Also each spending card's balance and what carried over, and checking: the balance, the lowest it should reach before the next payday and how that's worked out, and the cushion. Use for 'what do I do this payday', 'how much extra goes to debt', 'am I going to run short'. try_amount answers 'can I use $X of this payday for something else (like investing)': how much would come out of the extra, how much out of checking, and checking's lowest point against the cushion. Nothing is saved.",
                """
                "try_amount": { "type": "number", "description": "An amount to try taking out of this payday for something else." }
                """),
            Def("get_money_months",
                "Each month's bottom line: income received, spending, debt payments, what was left over, and spending as a percent of income, newest first. Returns a series of left over by month that can be charted. The current month is partial. Use for 'did I come out ahead', 'how much was left last month', 'is it getting better'.",
                """
                "months": { "type": "integer", "description": "Months to show including this one, 1 to 24. Default 6." }
                """),
        ];

        private async Task<(object, string, AssistantChart?)> PaydayAsync(string userId, DateOnly today, ToolInput input, CancellationToken ct)
        {
            var tryAmount = input.Decimal("try_amount");
            if (tryAmount is <= 0) throw new ToolInputException("try_amount must be more than 0.");
            // Asking for the plan creates its settings, and a question must not change anything
            if (payday == null || !await context.PaydaySettings.AnyAsync(s => s.UserId == userId, ct))
            {
                return (new { set_up = false, note = "The payday plan isn't set up yet. The Payday page starts it.", link = "/payday" }, "Your payday plan", null);
            }
            var m = await payday.GetAsync(userId, today, ct);
            return (new
            {
                set_up = m.Next != null,
                still_to_set_up = m.Setup.Count == 0 ? null : m.Setup.Select(s => s.Message).ToList(),
                now = m.Current == null ? null : Plan(m.Current),
                next = m.Next == null ? null : Plan(m.Next),
                next_note = m.Next == null ? null : "If nothing more is spent before then. Card amounts grow as the person spends, and the extra shrinks.",
                extra_goes_to = m.ExtraTo ?? "savings",
                spending_cards = m.Cards.Select(c => new
                {
                    name = c.Name,
                    balance = c.Balance,
                    charged_since_last_payday = c.ChargedSince,
                    carried_over = c.Carried == 0 ? (decimal?)null : c.Carried,
                    pending = c.Pending,
                    balance_may_be_old = c.IsStale ? true : (bool?)null,
                }).ToList(),
                checking = m.Checking == null ? null : new
                {
                    name = m.Checking.Name,
                    balance = m.Checking.Balance,
                    paid_but_not_out_yet = m.Checking.OnTheWay,
                    still_to_pay_this_payday = m.Checking.ToPay,
                    bills_due_before_next_payday = m.Checking.BillsDue,
                    paycheck_still_to_come = m.Checking.ToCome,
                    lowest_before_next_payday = m.Checking.Low,
                    cushion = m.Checking.Cushion,
                    below_cushion_by = m.Checking.Low is decimal low && low < m.Checking.Cushion ? m.Checking.Cushion - low : (decimal?)null,
                    balance_may_be_old = m.Checking.IsStale ? true : (bool?)null,
                },
                what_if = tryAmount is decimal amount ? WhatIf(m, amount) : null,
                link = "/payday",
            }, "Your payday plan", null);

            // Money for something else comes out of the extra first (it was leaving checking anyway), then out of checking
            static object WhatIf(PaydayModel m, decimal amount)
            {
                var plan = m.Current ?? m.Next;
                if (plan == null) return new { note = "There's no payday in the plan to try it on." };
                var extraStep = plan.Steps.FirstOrDefault(s => s.Kind is PaydayStepKind.ExtraDebt or PaydayStepKind.Savings);
                var extra = extraStep == null || extraStep.Done ? 0m : extraStep.Amount;
                var fromExtra = Math.Min(amount, extra);
                var fromChecking = amount - fromExtra;
                var low = m.Checking?.Low;
                var lowAfter = low is decimal l ? l - fromChecking : (decimal?)null;
                var cushion = m.Checking?.Cushion;
                return new
                {
                    payday = plan.Payday,
                    try_amount = amount,
                    extra_after_the_plan = extra,
                    extra_already_done = extraStep?.Done == true ? true : (bool?)null,
                    extra_would_otherwise_go_to = extraStep == null ? null : m.ExtraTo ?? "savings",
                    from_the_extra = fromExtra,
                    from_checking = fromChecking,
                    checking_lowest_after = lowAfter,
                    cushion,
                    stays_above_cushion = lowAfter is decimal a && cushion is decimal c ? a >= c : (bool?)null,
                    below_cushion_by = lowAfter is decimal a2 && cushion is decimal c2 && a2 < c2 ? c2 - a2 : (decimal?)null,
                    goals_already_set_aside = plan.Steps.Any(s => s.Kind == PaydayStepKind.Goals) ? true : (bool?)null,
                    note = "Only a what-if: nothing is saved. Bills, cards, debt payments and goals come first in the plan, so they don't change.",
                };
            }

            static object Plan(PaydayPlanModel p) => new
            {
                payday = p.Payday,
                take_home = p.TakeHome,
                deposit_received = p.Received,
                extra_paycheck = p.IsExtra ? true : (bool?)null,
                steps = p.Steps.Select(s => new
                {
                    step = s.Kind.ToString(),
                    name = s.Name,
                    amount = s.Amount,
                    short_by = s.Short == 0 ? (decimal?)null : s.Short,
                    done = s.Done,
                    marked_paid_but_not_seen = s.NotSeen ? true : (bool?)null,
                }).ToList(),
                kept_in_checking_for_the_cushion = p.HeldBack == 0 ? (decimal?)null : p.HeldBack,
            };
        }

        private async Task<(object, string, AssistantChart?)> MoneyMonthsAsync(string userId, DateOnly today, ToolInput input, CancellationToken ct)
        {
            var count = input.Int("months") ?? 6;
            if (count is < 1 or > 24) throw new ToolInputException("months must be 1 to 24.");
            if (payday == null) throw new ToolInputException("That isn't available.");
            var months = (await payday.GetMonthsAsync(userId, count, today, ct)).OrderBy(m => m.Year).ThenBy(m => m.Month).ToList();
            string Label(MoneyMonthModel m) => new DateOnly(m.Year, m.Month, 1).ToString("MMM yyyy", CultureInfo.InvariantCulture);
            var chart = months.Count < 2 ? null
                : new AssistantChart("bar", "Left over each month", months.Select(Label).ToList(), months.Select(m => m.LeftOver).ToList(), months[^1].IsPartial, null);
            return (new
            {
                months = months.AsEnumerable().Reverse().Select(m => new
                {
                    month = Label(m),
                    income = m.Income,
                    spending = m.Spending,
                    debt_paid = m.DebtPaid,
                    left_over = m.LeftOver,
                    moved_to_savings = m.Saved,
                    spending_percent_of_income = m.SpendingPercent,
                    partial = m.IsPartial ? true : (bool?)null,
                }).ToList(),
                link = "/months",
            }, $"Income, spending and what was left for {months.Count} {(months.Count == 1 ? "month" : "months")}", chart);
        }

        /// <summary>get_debt_plan on the payday plan: each debt has its own payment, and what's left each payday goes to one of them</summary>
        private static (object, string, AssistantChart?) PaydayDebts(DebtPlanModel p, int? tryDebt, decimal? tryPayment)
        {
            var plan = p.Payday!;
            var mine = p.Debts.Where(d => plan.DebtIds.Contains(d.DebtId)).ToList();
            var tried = tryPayment is null ? null : mine.FirstOrDefault(d => d.DebtId == tryDebt)?.Name;
            return (new
            {
                trying = tried == null ? null : new { debt = tried, monthly_payment = tryPayment, note = "What-if only: nothing is saved." },
                total_balance = p.TotalBalance,
                debt_free_month = p.Selected.Summary.DebtFreeMonth,
                never_pays_off = p.Selected.Summary.NeverPaysOff ? true : (bool?)null,
                total_interest = p.Selected.Summary.NeverPaysOff ? (decimal?)null : p.Selected.Summary.TotalInterest,
                regular_payments_this_month = plan.RegularThisMonth,
                extra_still_to_come_this_month = plan.ExtraThisMonth,
                extra_goes_to = mine.FirstOrDefault(d => d.DebtId == plan.ExtraDebtId)?.Name ?? "savings",
                debts = mine.Select(d => new
                {
                    id = d.DebtId,
                    name = d.Name,
                    balance = d.Balance,
                    apr = d.Apr,
                    promo_apr = d.PromoApr,
                    promo_ends = d.PromoEndsOn,
                    minimum = d.MinimumPayment,
                    monthly_payment = d.PlannedPayment,
                    monthly_payment_starts = d.StartMonth,
                    paid_off_month = d.PaidOffMonth,
                    balance_may_be_old = d.IsStale ? true : (bool?)null,
                }).ToList(),
                deadlines = plan.Deadlines.Select(x => new
                {
                    debt = mine.FirstOrDefault(d => d.DebtId == x.DebtId)?.Name,
                    pay_off_by = x.PayoffBy,
                    missed = x.Missed,
                    still_owed_then = x.StillOwed,
                    smallest_monthly_payment_that_works = x.Needed,
                }).ToList(),
                warnings = p.Selected.Warnings,
                link = "/debt",
            }, tried == null ? "Your debts and when they're paid off" : $"What if {tried} got {tryPayment!.Value.ToString("C0", CultureInfo.GetCultureInfo("en-US"))} a month", null);
        }
    }
}
