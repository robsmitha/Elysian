using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Financial.Budgeting;
using Elysian.Application.Features.Financial.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Services
{
    public partial class DebtService(ElysianContext context, TimeProvider clock) : IDebtService
    {
        /// <summary>Months of schedule sent to the page (a plan that never ends would otherwise be 600 rows)</summary>
        private const int ScheduleRowsReturned = 360;

        /// <summary>A planned month's start balance in the frozen baseline</summary>
        public record BaselineMonth(DateOnly Month, decimal Total, Dictionary<int, decimal> Debts);

        private DateOnly Today(DateOnly? fromClient)
        {
            var utc = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            return fromClient is DateOnly d && Math.Abs(d.DayNumber - utc.DayNumber) <= 1 ? d : utc;
        }

        private static DateOnly FirstOf(DateOnly d) => new(d.Year, d.Month, 1);

        public async Task<DebtPlanModel> GetPlanAsync(string userId, decimal extra = 0, DateOnly? today = null, CancellationToken cancellationToken = default,
            int? tryDebtId = null, decimal? tryPayment = null)
        {
            var now = Today(today);
            var month = FirstOf(now);
            await AddLinkedDebtsAsync(userId, cancellationToken);
            if (await Payday.SettingsAsync(userId, cancellationToken) is PaydaySettings settings)
            {
                if (tryPayment is < 0 or > 1_000_000) throw Invalid("TryPayment", "Enter a monthly payment of $0 or more.");
                return await GetPaydayPlanAsync(userId, settings, extra, tryDebtId is int id && tryPayment is decimal payment ? (id, payment) : null, now, cancellationToken);
            }
            var debts = await LoadAsync(userId, cancellationToken);
            var plan = await context.DebtPlans.FirstOrDefaultAsync(p => p.UserId == userId, cancellationToken);
            var customOrder = plan?.CustomOrderJson is string json ? JsonSerializer.Deserialize<List<int>>(json) ?? [] : [];

            var inputs = Inputs(debts);
            var minimums = inputs.Sum(d => d.Minimum);
            var monthly = plan?.MonthlyAmount ?? minimums;
            var strategy = plan?.Strategy ?? DebtStrategy.Avalanche;
            var payments = await PaymentsAsync(userId, now, inputs, cancellationToken);
            var dated = Dated(payments, useHighEnd: false);

            var avalanche = DebtPayoffCalculator.Simulate(inputs, monthly, DebtStrategy.Avalanche, month, null, dated);
            var snowball = DebtPayoffCalculator.Simulate(inputs, monthly, DebtStrategy.Snowball, month, null, dated);
            var selected = strategy switch
            {
                DebtStrategy.Snowball => snowball,
                DebtStrategy.Custom => DebtPayoffCalculator.Simulate(inputs, monthly, DebtStrategy.Custom, month, customOrder, dated),
                _ => avalanche
            };
            var strategies = new List<PayoffSummaryModel> { avalanche.Summary, snowball.Summary };
            if (strategy == DebtStrategy.Custom) strategies.Add(selected.Summary);

            PayoffSummaryModel? whatIf = extra > 0
                ? DebtPayoffCalculator.Simulate(inputs, monthly + extra, strategy, month, customOrder, dated).Summary
                : null;

            var models = debts.Select(d => ToModel(d, selected.PaidOff.GetValueOrDefault(d.Debt.DebtId))).ToList();
            var trimmed = selected with { Schedule = selected.Schedule.Take(ScheduleRowsReturned).ToList() };

            return new DebtPlanModel(
                Debts: models,
                Plan: plan == null ? null : new DebtPlanSettingsModel(plan.MonthlyAmount, plan.Strategy, customOrder, plan.StartDate),
                MonthlyAmount: monthly,
                TotalBalance: inputs.Sum(d => d.Balance),
                TotalMinimums: minimums,
                Strategies: strategies,
                Selected: trimmed,
                WhatIf: whatIf,
                History: plan == null ? [] : await HistoryAsync(plan, debts, month, cancellationToken),
                Payments: payments,
                HasPlannerSettings: payments.Count > 0 || inputs.Any(UsesPlanner));
        }

        /// <summary>True when a debt uses a setting only the payoff planner edits</summary>
        private static bool UsesPlanner(DebtInput d) => d.StartMonth != null || d.PayoffBy != null || d.PlannedPayment != null || d.ExpectedCharges > 0;

        public async Task<DebtModel> SaveDebtAsync(string userId, DebtModel model, CancellationToken cancellationToken = default)
        {
            if (model.Apr is < 0 or > 100) throw Invalid("Apr", "Enter an APR between 0% and 100%.");
            if (model.PromoApr is < 0 or > 100) throw Invalid("PromoApr", "Enter a promo APR between 0% and 100%.");
            if (model.PromoApr != null && model.PromoEndsOn == null) throw Invalid("PromoEndsOn", "Enter when the promo rate ends.");
            if (model.MinimumPayment is < 0 or > 1_000_000) throw Invalid("MinimumPayment", "Enter a minimum payment of $0 or more.");
            if (model.DueDay is < 1 or > 31) throw Invalid("DueDay", "The due day is a day of the month (1–31).");

            Debt debt;
            if (model.DebtId > 0)
            {
                debt = await context.Debts.FirstOrDefaultAsync(d => d.DebtId == model.DebtId && d.UserId == userId, cancellationToken)
                    ?? throw Invalid("DebtId", "That debt wasn't found.");
            }
            else
            {
                debt = context.Debts.Add(new Debt { UserId = userId, Source = DebtSource.Manual }).Entity;
            }

            if (debt.Source == DebtSource.Manual)
            {
                if (string.IsNullOrWhiteSpace(model.Name) || model.Name.Length > 100) throw Invalid("Name", "Give the debt a name (up to 100 characters).");
                if (model.Balance is < 0 or > 10_000_000) throw Invalid("Balance", "Enter the balance owed.");
                debt.Name = model.Name.Trim();
                if (debt.Balance != model.Balance || debt.BalanceAsOf == null) debt.BalanceAsOf = Today(null);
                debt.Balance = Math.Round(model.Balance, 2);
            }
            else if (!string.IsNullOrWhiteSpace(model.Name))
            {
                debt.Name = model.Name.Trim()[..Math.Min(100, model.Name.Trim().Length)];
            }

            debt.Apr = Math.Round(model.Apr, 3);
            debt.MinimumPayment = Math.Round(model.MinimumPayment, 2);
            debt.DueDay = model.DueDay;
            debt.PromoApr = model.PromoApr;
            debt.PromoEndsOn = model.PromoApr == null ? null : model.PromoEndsOn;
            debt.IsDeferredInterest = model.PromoApr != null && model.IsDeferredInterest;
            var joined = debt.IsActive != model.IsActive || !debt.DetailsConfirmed;
            debt.IsActive = model.IsActive;
            debt.DetailsConfirmed = true;
            await context.SaveChangesAsync(cancellationToken);
            if (joined && debt.Source == DebtSource.Linked) await Payday.PlaceAgainAsync(userId, cancellationToken);

            var loaded = (await LoadAsync(userId, cancellationToken)).First(d => d.Debt.DebtId == debt.DebtId);
            return ToModel(loaded, null);
        }

        public async Task RemoveDebtAsync(string userId, int debtId, CancellationToken cancellationToken = default)
        {
            var debt = await context.Debts.FirstOrDefaultAsync(d => d.DebtId == debtId && d.UserId == userId, cancellationToken)
                ?? throw Invalid("DebtId", "That debt wasn't found.");
            if (debt.Source == DebtSource.Manual) context.Debts.Remove(debt);
            else debt.IsActive = false;
            await context.SaveChangesAsync(cancellationToken);
            if (debt.Source == DebtSource.Linked) await Payday.PlaceAgainAsync(userId, cancellationToken);
        }

        public async Task SavePlanAsync(string userId, SaveDebtPlanModel model, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            var now = Today(today);
            var month = FirstOf(now);
            await AddLinkedDebtsAsync(userId, cancellationToken);
            var debts = await LoadAsync(userId, cancellationToken);
            var inputs = Inputs(debts);
            var payments = await PaymentsAsync(userId, now, inputs, cancellationToken);
            // Nothing shared is fine once debts have payments of their own (a planned payment, or dated ones)
            var ownPayments = payments.Count > 0 || inputs.Any(d => d.PlannedPayment > 0);
            if (model.MonthlyAmount < 0 || (model.MonthlyAmount == 0 && !ownPayments) || model.MonthlyAmount > 1_000_000)
            {
                throw Invalid("MonthlyAmount", "Enter how much goes to debts each month.");
            }
            var order = model.Strategy == DebtStrategy.Custom ? model.CustomOrder ?? [] : [];
            if (order.Except(debts.Select(d => d.Debt.DebtId)).Any()) throw Invalid("CustomOrder", "That order includes a debt that wasn't found.");

            var plan = await context.DebtPlans.FirstOrDefaultAsync(p => p.UserId == userId, cancellationToken)
                ?? context.DebtPlans.Add(new DebtPlan { UserId = userId }).Entity;
            plan.MonthlyAmount = Math.Round(model.MonthlyAmount, 2);
            plan.Strategy = model.Strategy;
            plan.CustomOrderJson = model.Strategy == DebtStrategy.Custom ? JsonSerializer.Serialize(order) : null;
            Freeze(plan, inputs, payments, month);
            await context.SaveChangesAsync(cancellationToken);
        }

        /// <summary>The schedule from this month's balances becomes the baseline that progress is measured against</summary>
        private static void Freeze(DebtPlan plan, List<DebtInput> inputs, List<DebtPaymentModel> payments, DateOnly month)
        {
            var order = plan.CustomOrderJson is string json ? JsonSerializer.Deserialize<List<int>>(json) ?? [] : [];
            var run = DebtPayoffCalculator.Simulate(inputs, plan.MonthlyAmount, plan.Strategy, month, order, Dated(payments, useHighEnd: false));
            plan.StartDate = month;
            plan.BaselineJson = JsonSerializer.Serialize(run.Schedule.Select(r => new BaselineMonth(r.Month, r.Start, r.Debts.ToDictionary(l => l.DebtId, l => l.Start))).ToList());
        }

        /// <summary>After a planner setting changes: a saved plan gets a fresh baseline, as saving the plan does</summary>
        private async Task RefreezeAsync(string userId, DateOnly now, CancellationToken cancellationToken)
        {
            var plan = await context.DebtPlans.FirstOrDefaultAsync(p => p.UserId == userId, cancellationToken);
            if (plan == null) return;
            var inputs = Inputs(await LoadAsync(userId, cancellationToken));
            Freeze(plan, inputs, await PaymentsAsync(userId, now, inputs, cancellationToken), FirstOf(now));
            await context.SaveChangesAsync(cancellationToken);
        }

        public Task RefreshBaselineAsync(string userId, DateOnly? today = null, CancellationToken cancellationToken = default) =>
            RefreezeAsync(userId, Today(today), cancellationToken);

        // ---- planner settings (docs/agent-first-plan.md §3) ----

        public async Task<DebtModel> SavePayoffSettingsAsync(string userId, DebtPayoffSettingsModel model, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            if (model.PlannedPayment is < 0 or > 1_000_000) throw Invalid("PlannedPayment", "Enter a monthly payment of $0 or more.");
            if (model.ExpectedMonthlyCharges is < 0 or > 1_000_000) throw Invalid("ExpectedMonthlyCharges", "Enter the new charges expected each month, $0 or more.");
            var now = Today(today);
            if (model.PayoffBy is DateOnly by && by < now) throw Invalid("PayoffBy", "The pay-off-by date is in the past.");
            if (model.PayoffBy is DateOnly deadline && model.StartMonth is DateOnly start && FirstOf(start) > FirstOf(deadline))
            {
                throw Invalid("StartMonth", "Payments would start after the pay-off-by date.");
            }
            var debt = await context.Debts.FirstOrDefaultAsync(d => d.DebtId == model.DebtId && d.UserId == userId, cancellationToken)
                ?? throw Invalid("DebtId", "That debt wasn't found.");

            debt.StartMonth = model.StartMonth is DateOnly s ? FirstOf(s) : null;
            debt.PayoffBy = model.PayoffBy;
            debt.PlannedPayment = model.PlannedPayment is > 0 ? Math.Round(model.PlannedPayment.Value, 2) : null;
            debt.ExpectedMonthlyCharges = model.ExpectedMonthlyCharges is > 0 ? Math.Round(model.ExpectedMonthlyCharges.Value, 2) : null;
            await context.SaveChangesAsync(cancellationToken);
            await RefreezeAsync(userId, now, cancellationToken);

            var loaded = (await LoadAsync(userId, cancellationToken)).First(d => d.Debt.DebtId == debt.DebtId);
            return ToModel(loaded, null);
        }

        public async Task<DebtPaymentModel> SavePaymentAsync(string userId, DebtPaymentModel model, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            var now = Today(today);
            if (model.Amount <= 0 || model.Amount > 10_000_000) throw Invalid("Amount", "Enter the payment amount.");
            if (model.AmountHigh is decimal high && (high < model.Amount || high > 10_000_000)) throw Invalid("AmountHigh", "The high end of the range must be at least the low end.");
            if (model.Date < now.AddDays(-1) || model.Date > now.AddYears(10)) throw Invalid("Date", "Pick a date from today on.");
            if (model.Note?.Length > 200) throw Invalid("Note", "Keep the note to 200 characters.");
            if (!await context.Debts.AnyAsync(d => d.DebtId == model.DebtId && d.UserId == userId, cancellationToken)) throw Invalid("DebtId", "That debt wasn't found.");

            DebtPlanPayment payment;
            if (model.DebtPlanPaymentId > 0)
            {
                payment = await context.DebtPlanPayments.FirstOrDefaultAsync(p => p.DebtPlanPaymentId == model.DebtPlanPaymentId && p.UserId == userId, cancellationToken)
                    ?? throw Invalid("DebtPlanPaymentId", "That payment wasn't found.");
            }
            else
            {
                if (await context.DebtPlanPayments.CountAsync(p => p.UserId == userId && p.Date >= now, cancellationToken) >= MaxDatedPayments)
                {
                    throw Invalid("Date", $"A plan can have up to {MaxDatedPayments} dated payments.");
                }
                payment = context.DebtPlanPayments.Add(new DebtPlanPayment { UserId = userId }).Entity;
            }
            payment.DebtId = model.DebtId;
            payment.Date = model.Date;
            payment.Amount = Math.Round(model.Amount, 2);
            payment.AmountHigh = model.AmountHigh is decimal h && h > model.Amount ? Math.Round(h, 2) : null;
            payment.Note = string.IsNullOrWhiteSpace(model.Note) ? null : model.Note.Trim();
            await context.SaveChangesAsync(cancellationToken);
            await RefreezeAsync(userId, now, cancellationToken);
            return ToModel(payment);
        }

        public async Task RemovePaymentAsync(string userId, int debtPlanPaymentId, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            var payment = await context.DebtPlanPayments.FirstOrDefaultAsync(p => p.DebtPlanPaymentId == debtPlanPaymentId && p.UserId == userId, cancellationToken)
                ?? throw Invalid("DebtPlanPaymentId", "That payment wasn't found.");
            context.DebtPlanPayments.Remove(payment);
            await context.SaveChangesAsync(cancellationToken);
            await RefreezeAsync(userId, Today(today), cancellationToken);
        }

        public const int MaxDatedPayments = 60;
        private const int MaxSimulatedDebts = 30;

        /// <summary>A what-if, worked out: the debts with the overrides applied, the payments, and the plan's settings</summary>
        public record WhatIf(DateOnly Today, DateOnly Month, List<DebtInput> Inputs, List<DebtPaymentModel> Payments, List<DatedPayment> Dated,
            decimal Monthly, DebtStrategy Strategy, List<int> Order, List<SolvedPaymentModel> Solved, List<int> Unsolved);

        public async Task<SimulateDebtPlanResult> SimulateAsync(string userId, SimulateDebtPlanModel model, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            var w = await WhatIfAsync(userId, model, today, cancellationToken);
            var run = DebtPayoffCalculator.Simulate(w.Inputs, w.Monthly, w.Strategy, w.Month, w.Order, w.Dated);
            return new SimulateDebtPlanResult(w.Monthly, w.Strategy,
                w.Inputs.Select(d => new SimulatedDebtModel(d.Id, d.Name, d.Balance, d.Apr, d.Minimum, d.PromoApr, d.PromoEndsOn, d.StartMonth, d.PayoffBy,
                    d.PlannedPayment, d.ExpectedCharges > 0 ? d.ExpectedCharges : null, run.PaidOff.GetValueOrDefault(d.Id))).ToList(),
                w.Payments,
                run with { Schedule = run.Schedule.Take(ScheduleRowsReturned).ToList() },
                w.Solved, w.Unsolved);
        }

        /// <summary>The saved plan with a what-if laid over it: overrides, new debts, replaced payments and solves. Writes nothing.</summary>
        public async Task<WhatIf> WhatIfAsync(string userId, SimulateDebtPlanModel model, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            var now = Today(today);
            var month = FirstOf(now);
            if (model.Debts.Count > MaxSimulatedDebts) throw Invalid("Debts", $"A what-if can have up to {MaxSimulatedDebts} debts.");
            if (model.Payments?.Count > MaxDatedPayments) throw Invalid("Payments", $"A what-if can have up to {MaxDatedPayments} dated payments.");
            if (model.MonthlyAmount is < 0 or > 1_000_000) throw Invalid("MonthlyAmount", "Enter a monthly amount of $0 or more.");

            var saved = Inputs(await LoadAsync(userId, cancellationToken));
            var plan = await context.DebtPlans.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, cancellationToken);
            var inputs = new List<DebtInput>();
            var overrides = model.Debts.Where(d => d.DebtId > 0).GroupBy(d => d.DebtId).ToDictionary(g => g.Key, g => g.Last());
            if (overrides.Keys.Except(saved.Select(d => d.Id)).Any()) throw Invalid("Debts", "That what-if includes a debt that wasn't found or has no balance.");
            foreach (var d in saved)
            {
                if (!overrides.TryGetValue(d.Id, out var o)) { inputs.Add(d); continue; }
                if (!o.Exclude) inputs.Add(Apply(d, o));
            }
            // Debts that don't exist yet get ids below zero, in the order given
            var nextNew = -1;
            var newIds = new Dictionary<int, int>();
            foreach (var o in model.Debts.Where(d => d.DebtId <= 0 && !d.Exclude))
            {
                if (string.IsNullOrWhiteSpace(o.Name) || o.Balance is not > 0) throw Invalid("Debts", "A new debt in a what-if needs a name and a balance.");
                var id = nextNew--;
                if (o.DebtId < 0) newIds[o.DebtId] = id;
                inputs.Add(Apply(new DebtInput(id, o.Name.Trim(), 0, 0, 0), o));
            }
            foreach (var d in inputs)
            {
                if (d.Balance is < 0 or > 10_000_000 || d.Apr is < 0 or > 100 || d.PromoApr is < 0 or > 100 || d.Minimum is < 0 or > 1_000_000
                    || d.PlannedPayment is < 0 or > 1_000_000 || d.ExpectedCharges is < 0 or > 1_000_000)
                {
                    throw Invalid("Debts", $"{d.Name} has an amount or rate that's out of range.");
                }
            }

            var payments = model.Payments == null
                ? await PaymentsAsync(userId, now, inputs, cancellationToken)
                : model.Payments.Select(p => new DebtPaymentModel
                {
                    DebtPlanPaymentId = p.DebtPlanPaymentId,
                    DebtId = p.DebtId < 0 && newIds.TryGetValue(p.DebtId, out var mapped) ? mapped : p.DebtId,
                    Date = p.Date,
                    Amount = p.Amount,
                    AmountHigh = p.AmountHigh,
                    Note = p.Note,
                }).Where(p => p.Date >= now).OrderBy(p => p.Date).ToList();
            if (payments.Any(p => p.Amount <= 0 || p.Amount > 10_000_000 || inputs.All(d => d.Id != p.DebtId)))
            {
                throw Invalid("Payments", "A dated payment needs an amount and a debt that's in the what-if.");
            }
            var dated = Dated(payments, model.UseHighEnd);

            var monthly = model.MonthlyAmount ?? plan?.MonthlyAmount ?? inputs.Where(d => d.PlannedPayment == null).Sum(d => d.Minimum);
            var strategy = model.Strategy ?? plan?.Strategy ?? DebtStrategy.Avalanche;
            var order = model.CustomOrder ?? (plan?.CustomOrderJson is string json ? JsonSerializer.Deserialize<List<int>>(json) ?? [] : []);

            var solved = new List<SolvedPaymentModel>();
            var unsolved = new List<int>();
            foreach (var request in model.Solve.Take(MaxSimulatedDebts))
            {
                var id = request.DebtId < 0 && newIds.TryGetValue(request.DebtId, out var mapped) ? mapped : request.DebtId;
                var answer = DebtPayoffCalculator.Solve(inputs, id, monthly, strategy, month, order, dated, Math.Clamp(request.BufferMonths, 0, 12));
                if (answer == null) { unsolved.Add(request.DebtId); continue; }
                solved.Add(answer);
                inputs = inputs.Select(d => d.Id == id ? d with { PlannedPayment = answer.Payment } : d).ToList();
            }

            return new WhatIf(now, month, inputs, payments, dated, monthly, strategy, order.ToList(), solved, unsolved);

            static DebtInput Apply(DebtInput d, SimulateDebtModel o) => d with
            {
                Name = string.IsNullOrWhiteSpace(o.Name) ? d.Name : o.Name.Trim(),
                Balance = o.Balance ?? d.Balance,
                Apr = o.Apr ?? d.Apr,
                Minimum = o.MinimumPayment ?? d.Minimum,
                PromoApr = o.PromoApr ?? d.PromoApr,
                PromoEndsOn = o.PromoEndsOn ?? d.PromoEndsOn,
                DeferredInterest = o.IsDeferredInterest ?? d.DeferredInterest,
                StartMonth = o.StartMonth ?? d.StartMonth,
                PayoffBy = o.PayoffBy ?? d.PayoffBy,
                // Zero clears a saved planned payment in the what-if
                PlannedPayment = o.PlannedPayment is decimal planned ? (planned > 0 ? planned : null) : d.PlannedPayment,
                ExpectedCharges = o.ExpectedMonthlyCharges ?? d.ExpectedCharges,
            };
        }

        /// <summary>
        /// What the plan takes out of a month (see <see cref="IDebtService.CommittedForMonthAsync"/>), less the charges still
        /// landing on a card that's being paid off (docs/paycheck-plan.md §3). Those charges count as spending in their own
        /// categories, so the part of the payment that covers them is already in the budget. Only this month and later:
        /// a finished month stays as it was.
        /// </summary>
        public async Task<decimal> CommittedForMonthAsync(string userId, DateOnly month, DateOnly today, CancellationToken cancellationToken = default)
        {
            month = FirstOf(month);
            // Months before the payday plan keep what the older plan set aside
            if (await Payday.SettingsAsync(userId, cancellationToken) is PaydaySettings settings && month >= FirstOf(settings.StartDate))
            {
                return await PaydayCommittedAsync(userId, settings, month, today, cancellationToken);
            }
            var committed = await CommittedBeforeChargesAsync(userId, month, today, cancellationToken);
            var thisMonth = FirstOf(today);
            if (month < thisMonth || !await context.Debts.AnyAsync(d => d.UserId == userId && d.IsActive && d.ExpectedMonthlyCharges > 0, cancellationToken))
            {
                return committed;
            }
            return Math.Max(0, committed - await ChargesCoveredAsync(userId, month, today, cancellationToken));
        }

        /// <summary>The charges a payment covers in a month: each charging card's expected charges, up to what the plan pays it</summary>
        private async Task<decimal> ChargesCoveredAsync(string userId, DateOnly month, DateOnly today, CancellationToken cancellationToken)
        {
            var all = Inputs(await LoadAsync(userId, cancellationToken));
            var plan = await context.DebtPlans.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, cancellationToken);
            var order = plan?.CustomOrderJson is string json ? JsonSerializer.Deserialize<List<int>>(json) ?? [] : [];
            var payments = await PaymentsAsync(userId, today, all, cancellationToken);
            var run = DebtPayoffCalculator.Simulate(all, plan?.MonthlyAmount ?? 0, plan?.Strategy ?? DebtStrategy.Avalanche, FirstOf(today), order,
                Dated(payments, useHighEnd: false));
            var row = run.Schedule.FirstOrDefault(r => r.Month == month);
            if (row == null) return 0;
            var covered = 0m;
            foreach (var d in all.Where(d => d.ExpectedCharges > 0))
            {
                // Charges land until the card is first paid off, including the month it is
                if (run.PaidOff.GetValueOrDefault(d.Id) is DateOnly paid && paid < month) continue;
                var line = row.Debts.FirstOrDefault(l => l.DebtId == d.Id);
                covered += Math.Min(d.ExpectedCharges, line?.Payment ?? 0);
            }
            return covered;
        }

        private async Task<decimal> CommittedBeforeChargesAsync(string userId, DateOnly month, DateOnly today, CancellationToken cancellationToken)
        {
            var plan = await context.DebtPlans.AsNoTracking().FirstOrDefaultAsync(p => p.UserId == userId, cancellationToken);
            // The plan's monthly amount is committed from the month it started
            var committed = plan != null && plan.StartDate <= month ? plan.MonthlyAmount : 0;

            // A dated payment counts in its own month, at the low end of a range (C6)
            var next = month.AddMonths(1);
            committed += await context.DebtPlanPayments
                .Where(p => p.UserId == userId && p.Date >= month && p.Date < next && p.Debt.IsActive)
                .SumAsync(p => (decimal?)p.Amount, cancellationToken) ?? 0;

            if (!await context.Debts.AnyAsync(d => d.UserId == userId && d.IsActive && d.PlannedPayment != null, cancellationToken)) return committed;

            var planned = Inputs(await LoadAsync(userId, cancellationToken)).Where(d => d.PlannedPayment != null).ToList();
            var thisMonth = FirstOf(today);
            if (month < thisMonth)
            {
                // A finished month: the planned amount, once the plan and the debt's payments had both started
                return committed + planned
                    .Where(d => (plan != null && plan.StartDate <= month && d.StartMonth == null) || (d.StartMonth is DateOnly s && FirstOf(s) <= month))
                    .Sum(d => d.PlannedPayment!.Value);
            }
            // This month or later: what the schedule pays, which stops when the debt is gone
            var run = DebtPayoffCalculator.Simulate(planned, 0, DebtStrategy.Avalanche, thisMonth);
            var row = run.Schedule.FirstOrDefault(r => r.Month == month);
            return committed + (row?.Debts.Sum(l => l.Payment) ?? 0);
        }

        // ---- loading ----

        private record Loaded(Debt Debt, decimal Balance, DateOnly? BalanceAsOf, bool IsStale, string? Detail, CardJob? CardJob = null, string? AccountType = null)
        {
            /// <summary>What the bank (or the person) says is owed, before allowing for payments on the way</summary>
            public decimal BankBalance { get; } = Balance;
        }

        private IQueryable<FinancialAccount> MyAccounts(string userId) =>
            context.FinancialAccounts.Where(a => a.InstitutionAccessItem.RemovedAt == null
                && a.InstitutionAccessItem.AccessUsers.Any(u => u.User.ExternalUserId == userId));

        /// <summary>Every linked credit card and loan becomes a debt once. The APR and minimum start as guesses to confirm.</summary>
        private async Task AddLinkedDebtsAsync(string userId, CancellationToken cancellationToken)
        {
            var accounts = await MyAccounts(userId)
                .Where(a => a.Type == "credit" || a.Type == "loan")
                .Where(a => !context.Debts.Any(d => d.UserId == userId && d.FinancialAccountId == a.FinancialAccountId))
                .Select(a => new { a.FinancialAccountId, a.Name, a.CurrentBalance })
                .ToListAsync(cancellationToken);
            foreach (var a in accounts)
            {
                var balance = a.CurrentBalance ?? 0;
                context.Debts.Add(new Debt
                {
                    UserId = userId,
                    FinancialAccountId = a.FinancialAccountId,
                    Source = DebtSource.Linked,
                    Name = a.Name.Length > 100 ? a.Name[..100] : a.Name,
                    // A typical card minimum until the real one is entered
                    MinimumPayment = Math.Max(25, Math.Round(balance * 0.02m)),
                });
            }
            if (accounts.Count > 0) await context.SaveChangesAsync(cancellationToken);
        }

        private async Task<List<Loaded>> LoadAsync(string userId, CancellationToken cancellationToken)
        {
            var rows = await context.Debts.Where(d => d.UserId == userId)
                .Select(d => new
                {
                    Debt = d,
                    Account = d.FinancialAccount == null ? null : new
                    {
                        d.FinancialAccount.CurrentBalance,
                        d.FinancialAccount.BalanceAsOf,
                        d.FinancialAccount.Mask,
                        d.FinancialAccount.CardJob,
                        d.FinancialAccount.Type,
                        d.FinancialAccount.InstitutionAccessItem.InstitutionName,
                        d.FinancialAccount.InstitutionAccessItem.Status,
                        d.FinancialAccount.InstitutionAccessItem.RemovedAt,
                    }
                })
                .ToListAsync(cancellationToken);

            return rows
                // A card whose bank was removed drops out
                .Where(r => r.Debt.Source == DebtSource.Manual || (r.Account != null && r.Account.RemovedAt == null))
                .Select(r => r.Account == null
                    ? new Loaded(r.Debt, r.Debt.Balance, r.Debt.BalanceAsOf, false, "entered by you")
                    : new Loaded(r.Debt, Math.Max(0, r.Account.CurrentBalance ?? 0),
                        r.Account.BalanceAsOf is DateTimeOffset at ? DateOnly.FromDateTime(at.UtcDateTime) : null,
                        r.Account.Status != ItemStatus.Healthy,
                        r.Account.Mask != null ? $"{r.Account.InstitutionName} ••{r.Account.Mask}" : r.Account.InstitutionName,
                        r.Account.CardJob, r.Account.Type))
                .OrderByDescending(r => r.Debt.IsActive).ThenByDescending(r => r.Balance)
                .ToList();
        }

        private static List<DebtInput> Inputs(List<Loaded> debts) => debts
            .Where(d => d.Debt.IsActive && d.Balance > 0)
            .Select(d => new DebtInput(d.Debt.DebtId, d.Debt.Name, d.Balance, d.Debt.Apr, d.Debt.MinimumPayment, d.Debt.PromoApr, d.Debt.PromoEndsOn, d.Debt.IsDeferredInterest,
                d.Debt.StartMonth, d.Debt.PayoffBy, d.Debt.PlannedPayment, d.Debt.ExpectedMonthlyCharges ?? 0))
            .ToList();

        /// <summary>Dated payments from today on, for debts in the schedule. Earlier ones already show in the balances.</summary>
        private async Task<List<DebtPaymentModel>> PaymentsAsync(string userId, DateOnly today, List<DebtInput> inputs, CancellationToken cancellationToken)
        {
            var ids = inputs.Select(d => d.Id).ToList();
            var rows = await context.DebtPlanPayments.AsNoTracking()
                .Where(p => p.UserId == userId && p.Date >= today && ids.Contains(p.DebtId))
                .OrderBy(p => p.Date).ThenBy(p => p.DebtPlanPaymentId)
                .ToListAsync(cancellationToken);
            return rows.Select(ToModel).ToList();
        }

        private static List<DatedPayment> Dated(List<DebtPaymentModel> payments, bool useHighEnd) =>
            payments.Select(p => new DatedPayment(p.DebtId, p.Date, useHighEnd ? p.AmountHigh ?? p.Amount : p.Amount)).ToList();

        private static DebtPaymentModel ToModel(DebtPlanPayment p) => new()
        {
            DebtPlanPaymentId = p.DebtPlanPaymentId,
            DebtId = p.DebtId,
            Date = p.Date,
            Amount = p.Amount,
            AmountHigh = p.AmountHigh,
            Note = p.Note,
        };

        private static DebtModel ToModel(Loaded d, DateOnly? paidOff) => new()
        {
            DebtId = d.Debt.DebtId,
            Name = d.Debt.Name,
            Detail = d.Detail,
            FinancialAccountId = d.Debt.FinancialAccountId,
            Source = d.Debt.Source,
            Balance = d.Balance,
            BalanceAsOf = d.BalanceAsOf,
            IsStale = d.IsStale,
            Apr = d.Debt.Apr,
            MinimumPayment = d.Debt.MinimumPayment,
            DueDay = d.Debt.DueDay,
            PromoApr = d.Debt.PromoApr,
            PromoEndsOn = d.Debt.PromoEndsOn,
            IsDeferredInterest = d.Debt.IsDeferredInterest,
            DetailsConfirmed = d.Debt.DetailsConfirmed,
            IsActive = d.Debt.IsActive,
            PaidOffMonth = paidOff,
            StartMonth = d.Debt.StartMonth,
            PayoffBy = d.Debt.PayoffBy,
            PlannedPayment = d.Debt.PlannedPayment,
            ExpectedMonthlyCharges = d.Debt.ExpectedMonthlyCharges,
            CardJob = d.CardJob,
            AccountType = d.AccountType,
        };

        // ---- plan vs. actual ----

        /// <summary>
        /// Each month since the plan started: the baseline's planned balance against the actual one at the start of the month.
        /// A linked card's balance on a past date is today's balance minus its posted transactions since then (purchases and
        /// interest add, payments and refunds subtract). A manual debt has no history, so past months use its planned balance.
        /// </summary>
        private async Task<List<PlanVsActualModel>> HistoryAsync(DebtPlan plan, List<Loaded> debts, DateOnly thisMonth, CancellationToken cancellationToken)
        {
            var baseline = JsonSerializer.Deserialize<List<BaselineMonth>>(plan.BaselineJson) ?? [];
            if (baseline.Count == 0) return [];
            var inPlan = baseline[0].Debts.Keys.ToHashSet();
            var linked = debts.Where(d => inPlan.Contains(d.Debt.DebtId) && d.Debt.FinancialAccountId != null).ToList();
            var accountIds = linked.Select(d => d.Debt.FinancialAccountId!.Value).ToList();

            var transactions = await context.BankTransactions
                .Where(t => accountIds.Contains(t.FinancialAccountId) && t.RemovedAt == null && !t.Pending && t.Date >= plan.StartDate)
                .Select(t => new { t.FinancialAccountId, t.Date, t.Amount, t.Treatment, t.PfcPrimary, t.PfcDetailed, t.Name })
                .ToListAsync(cancellationToken);

            var rows = new List<PlanVsActualModel>();
            for (var month = plan.StartDate; month <= thisMonth; month = month.AddMonths(1))
            {
                var planned = baseline.FirstOrDefault(b => b.Month == month);
                var plannedTotal = planned?.Total ?? 0;
                var payments = -transactions
                    .Where(t => t.Date >= month && t.Date < month.AddMonths(1) && t.Amount < 0
                        && (t.Treatment == Treatment.CardPayment || t.Treatment == Treatment.Transfer))
                    .Sum(t => t.Amount);
                decimal? shortfall = month < thisMonth && payments < plan.MonthlyAmount - 0.5m ? plan.MonthlyAmount - payments : null;

                // What came off the debt: payments less the new charges and interest they first had to cover
                var flow = CardMath.Flow(transactions.Where(t => t.Date >= month && t.Date < month.AddMonths(1))
                    .Select(t => new CardTransaction(t.Date, t.Amount, t.Treatment, t.PfcPrimary, t.PfcDetailed, t.Name)));
                var net = CardMath.Split(flow).Paydown;
                var after = baseline.FirstOrDefault(b => b.Month == month.AddMonths(1));
                var plannedPaydown = planned == null ? 0 : planned.Total - (after?.Total ?? 0);
                decimal? netShortfall = month < thisMonth && net < plannedPaydown - 0.5m ? plannedPaydown - net : null;

                if (month == plan.StartDate)
                {
                    rows.Add(new PlanVsActualModel(month, plannedTotal, plannedTotal, payments, "Baseline", 0, shortfall,
                        flow.Charges, flow.Interest, net, plannedPaydown, netShortfall));
                    continue;
                }

                var actual = 0m;
                foreach (var id in inPlan)
                {
                    var debt = debts.FirstOrDefault(d => d.Debt.DebtId == id);
                    if (debt == null) continue;
                    if (debt.Debt.FinancialAccountId is int accountId)
                    {
                        var since = transactions.Where(t => t.FinancialAccountId == accountId && t.Date >= month).Sum(t => t.Amount);
                        actual += Math.Max(0, debt.Balance - since);
                    }
                    else
                    {
                        actual += month == thisMonth ? debt.Balance : planned?.Debts.GetValueOrDefault(id) ?? 0;
                    }
                }

                var difference = plannedTotal - actual;
                var status = Math.Abs(difference) < 1 ? "OnTrack" : difference > 0 ? "Ahead" : "Behind";
                rows.Add(new PlanVsActualModel(month, plannedTotal, actual, payments, status, difference, shortfall,
                    flow.Charges, flow.Interest, net, plannedPaydown, netShortfall));
            }
            return rows;
        }

        private static CustomValidationException Invalid(string field, string message) =>
            new([new FluentValidation.Results.ValidationFailure(field, message)]);
    }
}
