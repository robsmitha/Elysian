using System.Globalization;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Features.Financial.Budgeting;
using Elysian.Application.Features.Financial.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// Build a plan (robsmitha.com docs/paycheck-plan.md): the saved plan as something to edit, a preview of an edited
    /// plan paycheck by paycheck, and saving it. Saving turns the differences into the planner's own proposals in one
    /// draft and applies it, so it's checked, applied in one transaction and undone the same way a planner draft is.
    /// </summary>
    public class PaycheckPlanner(ElysianContext context, IBudgetMonthService budgets, AssistantTools tools, IAssistantDraftService drafts, TimeProvider clock)
        : IPaycheckPlanService
    {
        /// <summary>How far ahead paydays are laid out (a plan longer than this shows its first six years)</summary>
        private const int YearsAhead = 6;
        public const int MaxBills = 40;
        public const int MaxPayments = 60;

        private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

        private DebtService Debts => new(context, clock);

        private DateOnly Today(DateOnly? fromClient)
        {
            var utc = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            return fromClient is DateOnly d && Math.Abs(d.DayNumber - utc.DayNumber) <= 1 ? d : utc;
        }

        private static DateOnly FirstOf(DateOnly d) => new(d.Year, d.Month, 1);

        private static CustomValidationException Invalid(string field, string message) =>
            new([new FluentValidation.Results.ValidationFailure(field, message)]);

        public async Task<PaycheckPlanModel> GetAsync(string userId, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            var now = Today(today);
            // Linked cards become debts the first time the plan is read, as on the Debt page
            await Debts.GetPlanAsync(userId, 0, now, cancellationToken);
            var saved = await Debts.WhatIfAsync(userId, new SimulateDebtPlanModel(), now, cancellationToken);
            var (pay, guess) = await PayAsync(userId, cancellationToken);
            var month = await budgets.GetMonthAsync(userId, now.Year, now.Month, now, cancellationToken);
            var bills = month.Lines.Where(l => l.Group == CategoryGroup.Fixed && l.Target > 0)
                .Select(l => new PlanBillModel(l.CategoryId, l.Name, l.Target)).OrderByDescending(b => b.Amount).ToList();

            var input = new PaycheckPlanInput
            {
                Pay = pay,
                MonthlyAmount = saved.Monthly,
                Debts = saved.Inputs.Select(d => new DebtPayoffSettingsModel(d.Id, d.StartMonth, d.PayoffBy, d.PlannedPayment,
                    d.ExpectedCharges > 0 ? d.ExpectedCharges : null)).ToList(),
                Payments = saved.Payments,
                Bills = bills,
            };
            var preview = Preview(saved, input, now);

            var categories = await context.FinancialCategories.Where(c => c.UserId == userId && !c.IsArchived)
                .OrderBy(c => c.Group).ThenBy(c => c.SortOrder).ThenBy(c => c.Name)
                .Select(c => new PlanCategoryModel(c.FinancialCategoryId, c.Name, c.Group)).ToListAsync(cancellationToken);
            var suggestions = await SuggestionsAsync(userId, now, bills, cancellationToken);
            var hasPlan = saved.Payments.Count > 0 || saved.Inputs.Any(d => d.PlannedPayment != null || d.PayoffBy != null || d.StartMonth != null);
            return new PaycheckPlanModel(input, preview, suggestions, categories, guess, hasPlan);
        }

        public async Task<PaycheckPreviewModel> PreviewAsync(string userId, PaycheckPlanInput input, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            var now = Today(today);
            Check(input);
            var w = await WhatIfAsync(userId, input, now, cancellationToken);
            if (input.Pay == null) input.Pay = (await PayAsync(userId, cancellationToken)).Pay;
            if (input.Bills == null)
            {
                var month = await budgets.GetMonthAsync(userId, now.Year, now.Month, now, cancellationToken);
                input.Bills = month.Lines.Where(l => l.Group == CategoryGroup.Fixed && l.Target > 0).Select(l => new PlanBillModel(l.CategoryId, l.Name, l.Target)).ToList();
            }
            return Preview(w, input, now);
        }

        /// <summary>The saved plan with the input's settings and payments laid over it</summary>
        private async Task<DebtService.WhatIf> WhatIfAsync(string userId, PaycheckPlanInput input, DateOnly now, CancellationToken ct)
        {
            var w = await Debts.WhatIfAsync(userId, new SimulateDebtPlanModel { MonthlyAmount = input.MonthlyAmount, Payments = input.Payments }, now, ct);
            if (input.Debts == null) return w;
            var settings = input.Debts.GroupBy(s => s.DebtId).ToDictionary(g => g.Key, g => g.Last());
            if (settings.Keys.Except(w.Inputs.Select(d => d.Id)).Any()) throw Invalid("Debts", "That plan includes a debt that wasn't found or has no balance.");
            // Settings are replaced together, as SaveDebtPayoffSettings does: null clears one
            var inputs = w.Inputs.Select(d => settings.TryGetValue(d.Id, out var s)
                ? d with
                {
                    StartMonth = s.StartMonth is DateOnly start ? FirstOf(start) : null,
                    PayoffBy = s.PayoffBy,
                    PlannedPayment = s.PlannedPayment is > 0 ? s.PlannedPayment : null,
                    ExpectedCharges = s.ExpectedMonthlyCharges is > 0 ? s.ExpectedMonthlyCharges.Value : 0,
                }
                : d).ToList();
            return w with { Inputs = inputs };
        }

        private static void Check(PaycheckPlanInput input)
        {
            if (input.Pay is { } pay)
            {
                if (pay.TakeHome is <= 0 or > 1_000_000) throw Invalid("Pay", "Enter your take-home pay for one paycheck.");
                if (string.IsNullOrWhiteSpace(pay.Name) || pay.Name.Length > 100) throw Invalid("Pay", "Give the paycheck a name (up to 100 characters).");
            }
            if (input.MonthlyAmount is < 0 or > 1_000_000) throw Invalid("MonthlyAmount", "Enter a monthly amount of $0 or more.");
            if (input.Payments?.Count > MaxPayments) throw Invalid("Payments", $"A plan can have up to {MaxPayments} dated payments.");
            if (input.Bills is { } bills)
            {
                if (bills.Count > MaxBills) throw Invalid("Bills", $"A plan can have up to {MaxBills} bills.");
                if (bills.Any(b => b.Amount is < 0 or > 1_000_000)) throw Invalid("Bills", "A bill needs an amount of $0 or more.");
                if (bills.GroupBy(b => b.CategoryId).Any(g => g.Count() > 1)) throw Invalid("Bills", "Each category can be on the bill list once.");
            }
            foreach (var d in input.Debts ?? [])
            {
                if (d.PlannedPayment is < 0 or > 1_000_000 || d.ExpectedMonthlyCharges is < 0 or > 1_000_000)
                {
                    throw Invalid("Debts", "A payment or expected charges amount is out of range.");
                }
            }
        }

        private static PaycheckPreviewModel Preview(DebtService.WhatIf w, PaycheckPlanInput input, DateOnly now)
        {
            var bills = input.Bills ?? [];
            var monthlyBills = bills.Sum(b => b.Amount);
            var paydays = input.Pay is { } pay
                ? PaySchedule.Paydays(pay.Frequency, pay.NextPayday, FirstOf(now), now.AddYears(YearsAhead)).Select(d => new Payday(d, pay.TakeHome)).ToList()
                : [];
            var result = PaycheckCalculator.Calculate(paydays, now, w.Inputs, w.Dated, w.Monthly, w.Strategy, w.Order, monthlyBills);

            var debts = w.Inputs.Select(d =>
            {
                decimal? least = null;
                if (d.PayoffBy != null && d.PlannedPayment != null)
                {
                    least = DebtPayoffCalculator.Solve(w.Inputs, d.Id, w.Monthly, w.Strategy, w.Month, w.Order, w.Dated)?.Payment;
                }
                var miss = result.Payoff.Missed?.FirstOrDefault(m => m.DebtId == d.Id);
                return new PaycheckDebtModel(d.Id, d.Name, d.Balance, d.Apr, d.Minimum, d.PromoApr, d.PromoEndsOn, d.StartMonth, d.PayoffBy, d.PlannedPayment,
                    d.ExpectedCharges > 0 ? d.ExpectedCharges : null, result.ClearedOn.GetValueOrDefault(d.Id), result.Payoff.PaidOff.GetValueOrDefault(d.Id),
                    least, miss?.StillOwed);
            }).ToList();

            var lastPayment = result.Milestones.FirstOrDefault(m => m.Kind == "debtfree")?.After;
            // A card paid on paydays has no monthly amount, so "less than the minimums" says nothing useful about it
            var paidOnPaydays = w.Inputs.Where(d => d.PlannedPayment == null).All(d => w.Dated.Any(p => p.DebtId == d.Id));
            var warnings = result.Payoff.Warnings.Where(x => !(paidOnPaydays && x.Contains("less than the minimums", StringComparison.Ordinal))).ToList();
            if (input.Pay == null) warnings.Add("Add your paycheck to see the plan paycheck by paycheck.");
            return new PaycheckPreviewModel(input.Pay, w.Monthly, w.Strategy, debts, w.Payments, bills, monthlyBills, result.Rows, result.Milestones,
                result.Steady, result.Free, lastPayment, result.Payoff.Summary.TotalInterest, result.Payoff.Summary.NeverPaysOff, warnings);
        }

        /// <summary>The main paycheck: the active stream that brings in the most, else the detected one that would</summary>
        private async Task<(PaycheckPayModel? Pay, bool Guess)> PayAsync(string userId, CancellationToken ct)
        {
            var streams = await budgets.GetIncomeStreamsAsync(userId, ct);
            static decimal PerYear(IncomeStreamModel s) => s.ExpectedAmount * s.Frequency switch
            {
                PayFrequency.Weekly => 52,
                PayFrequency.Biweekly => 26,
                PayFrequency.Semimonthly => 24,
                _ => 12,
            };
            var main = streams.Streams.Where(s => s.IsActive).OrderByDescending(PerYear).FirstOrDefault();
            if (main != null) return (new PaycheckPayModel(main.IncomeStreamId, main.Name, main.Frequency, main.NextPayday ?? main.AnchorDate, main.ExpectedAmount), false);
            var found = streams.Proposals.OrderByDescending(PerYear).FirstOrDefault();
            return found == null ? (null, false) : (new PaycheckPayModel(null, found.Name, found.Frequency, found.NextPayday ?? found.AnchorDate, found.ExpectedAmount), true);
        }

        /// <summary>Recurring spending in a category that isn't on the bill list, a month's worth</summary>
        private async Task<List<BillSuggestionModel>> SuggestionsAsync(string userId, DateOnly now, List<PlanBillModel> bills, CancellationToken ct)
        {
            var recurring = await budgets.GetRecurringAsync(userId, now, ct);
            var listed = bills.Select(b => b.CategoryId).ToHashSet();
            return recurring
                .Where(r => r.Counted && r.Treatment == Treatment.Spending && r.CategoryId is int id && !listed.Contains(id))
                .GroupBy(r => (r.CategoryId!.Value, r.CategoryName ?? r.Name))
                .Select(g =>
                {
                    var amount = Math.Round(g.Sum(r => r.Amount * r.Cadence switch
                    {
                        RecurringCadence.Weekly => 52m / 12,
                        RecurringCadence.Biweekly => 26m / 12,
                        RecurringCadence.Quarterly => 1m / 3,
                        RecurringCadence.Yearly => 1m / 12,
                        _ => 1m,
                    }), 0);
                    var names = string.Join(", ", g.Select(r => r.Name).Distinct().Take(3));
                    return new BillSuggestionModel(g.Key.Item1, g.Key.Item2, amount, $"Found {names}");
                })
                .Where(s => s.Amount > 0)
                .OrderByDescending(s => s.Amount)
                .Take(MaxBills)
                .ToList();
        }

        public async Task<AssistantDraftResult> SaveAsync(string userId, PaycheckPlanInput input, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            var now = Today(today);
            Check(input);
            // Checked against the debts as saved before anything is written
            await WhatIfAsync(userId, input, now, cancellationToken);
            var saved = await Debts.WhatIfAsync(userId, new SimulateDebtPlanModel(), now, cancellationToken);

            // The paycheck isn't part of the draft: it's the budget's income, saved as it's set here
            if (input.Pay is { } pay) await SavePayAsync(userId, pay, cancellationToken);

            var scope = new PlannerScope(Guid.NewGuid(), []);
            var draft = context.AssistantDrafts.Add(new AssistantDraft
            {
                AssistantDraftId = scope.DraftId,
                UserId = userId,
                Status = AssistantDraftStatus.Proposed,
                Summary = "Your paycheck plan",
                CreatedAt = clock.GetUtcNow(),
                ExpiresAt = clock.GetUtcNow() + AssistantTools.DraftLifetime,
            }).Entity;
            await context.SaveChangesAsync(cancellationToken);

            try
            {
                await ProposeDebtsAsync(userId, now, input, saved, scope, cancellationToken);
                await ProposePaymentsAsync(userId, now, input, saved, scope, cancellationToken);
                if (input.MonthlyAmount is decimal monthly && monthly != saved.Monthly)
                {
                    await tools.ProposeForPersonAsync(userId, now, "propose_debt_plan", new() { ["monthly_amount"] = monthly, ["strategy"] = saved.Strategy.ToString() }, scope, cancellationToken);
                }
                await ProposeBillsAsync(userId, now, input, scope, cancellationToken);
            }
            catch (ToolInputException e)
            {
                context.AssistantActions.RemoveRange(scope.Actions);
                context.AssistantDrafts.Remove(draft);
                await context.SaveChangesAsync(cancellationToken);
                throw Invalid("Plan", e.Message);
            }

            if (scope.Actions.Count == 0)
            {
                context.AssistantDrafts.Remove(draft);
                await context.SaveChangesAsync(cancellationToken);
                return new AssistantDraftResult("unchanged", "Your plan is saved. Nothing in it had changed.", EmptyDraft(scope.DraftId));
            }
            foreach (var a in scope.Actions) a.ExpiresAt = draft.ExpiresAt;
            await context.SaveChangesAsync(cancellationToken);
            return await drafts.ConfirmDraftAsync(userId, scope.DraftId, null, now, cancellationToken);
        }

        private AssistantDraftModel EmptyDraft(Guid id) =>
            new(id, "confirmed", "Your paycheck plan", [], [], null, clock.GetUtcNow(), clock.GetUtcNow(), true, false, null, null, []);

        private async Task SavePayAsync(string userId, PaycheckPayModel pay, CancellationToken ct)
        {
            var streams = await budgets.GetIncomeStreamsAsync(userId, ct);
            var stream = pay.IncomeStreamId is int id ? streams.Streams.FirstOrDefault(s => s.IncomeStreamId == id) : null;
            if (stream != null && stream.ExpectedAmount == pay.TakeHome && stream.Frequency == pay.Frequency && stream.Name == pay.Name.Trim()
                && PaySchedule.Paydays(stream.Frequency, stream.AnchorDate, pay.NextPayday, pay.NextPayday).Any())
            {
                return;
            }
            // A detected paycheck keeps who pays it, so its deposits still match; one entered by hand gets its own key
            var found = stream == null ? streams.Proposals.FirstOrDefault(p => p.Name == pay.Name) : null;
            await budgets.SaveIncomeStreamAsync(userId, new IncomeStreamModel
            {
                IncomeStreamId = stream?.IncomeStreamId ?? 0,
                Name = pay.Name.Trim(),
                MerchantKey = stream?.MerchantKey ?? found?.MerchantKey ?? "entered:paycheck",
                Frequency = pay.Frequency,
                AnchorDate = pay.NextPayday,
                ExpectedAmount = pay.TakeHome,
                IsActive = true,
            }, ct);
        }

        private async Task ProposeDebtsAsync(string userId, DateOnly now, PaycheckPlanInput input, DebtService.WhatIf saved, PlannerScope scope, CancellationToken ct)
        {
            foreach (var s in input.Debts ?? [])
            {
                var d = saved.Inputs.First(x => x.Id == s.DebtId);
                var start = s.StartMonth is DateOnly m ? FirstOf(m) : (DateOnly?)null;
                var planned = s.PlannedPayment is > 0 ? s.PlannedPayment : null;
                var charges = s.ExpectedMonthlyCharges is > 0 ? s.ExpectedMonthlyCharges : null;
                var savedCharges = d.ExpectedCharges > 0 ? d.ExpectedCharges : (decimal?)null;
                if (start == (d.StartMonth is DateOnly ds ? FirstOf(ds) : null) && s.PayoffBy == d.PayoffBy && planned == d.PlannedPayment && charges == savedCharges) continue;

                var change = new Dictionary<string, object?> { ["debt_id"] = d.Id };
                var clear = new List<string>();
                if (start != null) change["start_month"] = start.Value.ToString("yyyy-MM", Us); else if (d.StartMonth != null) clear.Add("start_month");
                if (s.PayoffBy is DateOnly by) change["payoff_by"] = by.ToString("yyyy-MM-dd", Us); else if (d.PayoffBy != null) clear.Add("payoff_by");
                if (planned != null) change["planned_payment"] = planned; else if (d.PlannedPayment != null) clear.Add("planned_payment");
                if (charges != null) change["expected_monthly_charges"] = charges; else if (savedCharges != null) clear.Add("expected_monthly_charges");
                if (clear.Count > 0) change["clear"] = clear;
                await tools.ProposeForPersonAsync(userId, now, "propose_debt", change, scope, ct);
            }
        }

        private async Task ProposePaymentsAsync(string userId, DateOnly now, PaycheckPlanInput input, DebtService.WhatIf saved, PlannerScope scope, CancellationToken ct)
        {
            if (input.Payments == null) return;
            var before = saved.Payments.ToDictionary(p => p.DebtPlanPaymentId);
            var kept = new HashSet<int>();
            foreach (var p in input.Payments.Where(p => p.Date >= now))
            {
                var change = new Dictionary<string, object?>
                {
                    ["debt_id"] = p.DebtId,
                    ["date"] = p.Date.ToString("yyyy-MM-dd", Us),
                    ["amount"] = p.Amount,
                    ["amount_high"] = p.AmountHigh is decimal high && high > p.Amount ? high : null,
                    ["note"] = string.IsNullOrWhiteSpace(p.Note) ? "payday" : p.Note.Trim(),
                };
                if (p.DebtPlanPaymentId > 0 && before.TryGetValue(p.DebtPlanPaymentId, out var was))
                {
                    kept.Add(was.DebtPlanPaymentId);
                    if (was.DebtId == p.DebtId && was.Date == p.Date && was.Amount == p.Amount && was.AmountHigh == (p.AmountHigh > p.Amount ? p.AmountHigh : null)) continue;
                    change["op"] = "change";
                    change["payment_id"] = was.DebtPlanPaymentId;
                }
                else
                {
                    change["op"] = "add";
                }
                await tools.ProposeForPersonAsync(userId, now, "propose_debt_payment", change, scope, ct);
            }
            foreach (var gone in saved.Payments.Where(p => !kept.Contains(p.DebtPlanPaymentId)))
            {
                await tools.ProposeForPersonAsync(userId, now, "propose_debt_payment", new()
                {
                    ["op"] = "remove",
                    ["payment_id"] = gone.DebtPlanPaymentId,
                    ["debt_id"] = gone.DebtId,
                    ["date"] = gone.Date.ToString("yyyy-MM-dd", Us),
                    ["amount"] = gone.Amount,
                }, scope, ct);
            }
        }

        /// <summary>
        /// The bills become Fixed targets from this month, and in every later month that's already set up (a new month
        /// copies the one before, so months not set up yet follow). A bill taken off the list goes to $0.
        /// </summary>
        private async Task ProposeBillsAsync(string userId, DateOnly now, PaycheckPlanInput input, PlannerScope scope, CancellationToken ct)
        {
            if (input.Bills == null) return;
            var first = FirstOf(now);
            var months = await context.BudgetMonths.Where(b => b.UserId == userId && (b.Year * 12 + b.Month) >= first.Year * 12 + first.Month)
                .OrderBy(b => b.Year).ThenBy(b => b.Month).Select(b => new { b.Year, b.Month }).Take(13).ToListAsync(ct);
            if (!months.Any(m => m.Year == first.Year && m.Month == first.Month)) months.Insert(0, new { first.Year, first.Month });
            var wanted = input.Bills.ToDictionary(b => b.CategoryId, b => b.Amount);
            foreach (var m in months)
            {
                var month = await budgets.GetMonthAsync(userId, m.Year, m.Month, now, ct);
                var targets = new List<Dictionary<string, object?>>();
                foreach (var (id, amount) in wanted)
                {
                    var line = month.Lines.FirstOrDefault(l => l.CategoryId == id);
                    if (line?.Target == amount) continue;
                    targets.Add(new() { ["category_id"] = id, ["amount"] = amount, ["reason"] = "A bill in your plan" });
                }
                foreach (var line in month.Lines.Where(l => l.Group == CategoryGroup.Fixed && l.Target > 0 && !wanted.ContainsKey(l.CategoryId)))
                {
                    targets.Add(new() { ["category_id"] = line.CategoryId, ["amount"] = 0m, ["reason"] = "Taken off your bill list" });
                }
                if (targets.Count == 0) continue;
                await tools.ProposeForPersonAsync(userId, now, "propose_targets", new() { ["year"] = m.Year, ["month"] = m.Month, ["targets"] = targets }, scope, ct);
            }
        }
    }
}
