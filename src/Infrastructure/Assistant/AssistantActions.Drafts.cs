using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Features.Financial.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// Drafts (docs/agent-first-plan.md §4): a set of proposals the planner made together. Applying one checks that
    /// nothing moved under any of its changes, then makes every ticked change in one database transaction, in a fixed
    /// order so later changes can use what earlier ones made (a payment to a debt the draft adds). Undo puts the whole
    /// draft back. Only reachable from the plan pages' buttons, never from Claude.
    /// </summary>
    public partial class AssistantActions : IAssistantDraftService
    {
        public const string DraftExpired = "This draft has expired. Ask again to see it fresh.";
        public const string DraftCouldnt = "The draft couldn’t be applied, so nothing was changed. Try again, or make the changes on the pages.";

        /// <summary>Categories before the transactions that move into them; debts before their payments and the plan</summary>
        private static int ApplyOrder(AssistantActionKind kind) => kind switch
        {
            AssistantActionKind.Category => 0,
            AssistantActionKind.Rule => 1,
            AssistantActionKind.Recategorize => 2,
            AssistantActionKind.SetTreatment => 2,
            AssistantActionKind.Debt => 3,
            AssistantActionKind.DebtPayment => 4,
            AssistantActionKind.DebtPlan => 5,
            AssistantActionKind.CardJob => 6,
            AssistantActionKind.Target => 7,
            AssistantActionKind.Targets => 7,
            _ => 8,
        };

        public async Task<AssistantDraftModel> GetDraftAsync(string userId, Guid draftId, bool canChange, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            var (draft, actions) = await LoadDraftAsync(userId, draftId, cancellationToken);
            return await ModelAsync(userId, draft, actions, canChange, today, cancellationToken);
        }

        public async Task<List<AssistantDraftSummary>> ListDraftsAsync(string userId, CancellationToken cancellationToken = default)
        {
            var now = clock.GetUtcNow();
            var since = now.AddDays(-7);
            var drafts = await context.AssistantDrafts.Where(d => d.UserId == userId && d.CreatedAt >= since)
                .OrderByDescending(d => d.CreatedAt).Take(30).ToListAsync(cancellationToken);
            var ids = drafts.Select(d => (Guid?)d.AssistantDraftId).ToList();
            var counts = (await context.AssistantActions.Where(a => ids.Contains(a.DraftId) && a.Status != AssistantActionStatus.Cancelled)
                    .Select(a => a.DraftId).ToListAsync(cancellationToken))
                .GroupBy(id => id!.Value).ToDictionary(g => g.Key, g => g.Count());
            return drafts.Select(d => new AssistantDraftSummary(d.AssistantDraftId, StatusOf(d, now), d.Summary, counts.GetValueOrDefault(d.AssistantDraftId),
                d.CreatedAt, d.ExpiresAt, d.Status == AssistantDraftStatus.Confirmed && d.UndoUntil > now, d.ResultText)).ToList();
        }

        public async Task<AssistantDraftResult> ConfirmDraftAsync(string userId, Guid draftId, IReadOnlyCollection<Guid>? without, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            var (draft, all) = await LoadDraftAsync(userId, draftId, cancellationToken);
            var now = clock.GetUtcNow();
            switch (draft.Status)
            {
                // A double tap, or a second tab: the first apply's result
                case AssistantDraftStatus.Confirmed:
                    return new AssistantDraftResult("done", draft.ResultText ?? "Applied.", await ModelAsync(userId, draft, all, true, today, cancellationToken));
                case AssistantDraftStatus.Undone:
                    throw new ConflictException("This draft was undone. Ask again to make the changes.");
                case AssistantDraftStatus.Cancelled:
                    throw new ConflictException("This draft was discarded. Ask again to see it fresh.");
                case AssistantDraftStatus.Failed:
                    throw new ConflictException(DraftCouldnt);
                case AssistantDraftStatus.Expired:
                    throw new ConflictException(DraftExpired);
            }
            if (now > draft.ExpiresAt)
            {
                draft.Status = AssistantDraftStatus.Expired;
                await context.SaveChangesAsync(cancellationToken);
                throw new ConflictException(DraftExpired);
            }
            await CheckDailyLimitAsync(userId, now, cancellationToken);

            var skip = without?.ToHashSet() ?? [];
            var open = all.Where(a => a.Status == AssistantActionStatus.Proposed).ToList();
            var included = open.Where(a => !skip.Contains(a.AssistantActionId)).OrderBy(a => a.Sequence).ToList();
            if (included.Count == 0) throw new ConflictException("Pick at least one change to apply.");

            // Nothing moved underneath any of them? Work each out again from today's data and compare.
            var draftContext = PlannerScope.ContextOf(included);
            var stale = false;
            foreach (var action in included)
            {
                Proposal fresh;
                try
                {
                    fresh = await tools.RebuildAsync(userId, action, cancellationToken, draftContext);
                }
                catch (ToolInputException ex)
                {
                    throw new ConflictException($"“{action.Summary}” can’t be applied as it is: {ex.Message}");
                }
                if (fresh.Fingerprint != action.Fingerprint)
                {
                    AssistantTools.Fill(action, fresh, now);
                    stale = true;
                }
            }
            if (stale)
            {
                await context.SaveChangesAsync(cancellationToken);
                logger.LogInformation("Assistant draft was stale at apply; worked out again");
                return new AssistantDraftResult("stale", "Something changed since this was drafted. Check it and apply again.",
                    await ModelAsync(userId, draft, all, true, today, cancellationToken));
            }

            await using (var tx = context.Database.IsRelational() ? await context.Database.BeginTransactionAsync(cancellationToken) : null)
            {
                try
                {
                    var created = new Dictionary<string, int>();
                    foreach (var action in included.OrderBy(a => ApplyOrder(a.Kind)).ThenBy(a => a.Sequence))
                    {
                        var change = ActionJson.Read<ActionChange>(action.ChangeJson);
                        var (applied, text) = await ApplyAsync(userId, action.Kind, change, change.Rule != null && change.RuleTicked, cancellationToken, created);
                        action.Status = AssistantActionStatus.Confirmed;
                        action.ConfirmedAt = now;
                        action.UndoUntil = action.CanUndo ? now + UndoWindow : null;
                        action.AppliedJson = ActionJson.Write(applied);
                        action.ResultText = text.Length > 300 ? text[..300] : text;
                    }
                    foreach (var action in open.Where(a => skip.Contains(a.AssistantActionId))) action.Status = AssistantActionStatus.Cancelled;
                    draft.Status = AssistantDraftStatus.Confirmed;
                    draft.ConfirmedAt = now;
                    draft.UndoUntil = included.Any(a => a.CanUndo) ? now + UndoWindow : null;
                    draft.ResultText = included.Count == 1 ? "1 change applied." : $"{included.Count} changes applied.";
                    await context.SaveChangesAsync(cancellationToken);
                    if (tx != null) await tx.CommitAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (tx != null) await tx.RollbackAsync(CancellationToken.None);
                    logger.LogError(ex, "Assistant draft failed to apply");
                    context.ChangeTracker.Clear();
                    var failed = await context.AssistantDrafts.FirstOrDefaultAsync(d => d.AssistantDraftId == draftId, CancellationToken.None);
                    if (failed != null)
                    {
                        failed.Status = AssistantDraftStatus.Failed;
                        await context.SaveChangesAsync(CancellationToken.None);
                    }
                    // A rule the pages enforce (a deadline that has passed, say) is worth showing as it is
                    throw new ConflictException(ex is CustomValidationException v
                        ? $"The draft couldn’t be applied, so nothing was changed: {string.Join(" ", v.Errors.SelectMany(e => e.Value))}"
                        : DraftCouldnt);
                }
            }
            logger.LogInformation("Assistant draft applied, {Count} changes", included.Count);
            return new AssistantDraftResult("done", draft.ResultText!, await ModelAsync(userId, draft, all, true, today, cancellationToken));
        }

        public async Task<AssistantDraftResult> CancelDraftAsync(string userId, Guid draftId, CancellationToken cancellationToken = default)
        {
            var (draft, actions) = await LoadDraftAsync(userId, draftId, cancellationToken);
            if (draft.Status == AssistantDraftStatus.Proposed)
            {
                draft.Status = AssistantDraftStatus.Cancelled;
                foreach (var a in actions.Where(a => a.Status == AssistantActionStatus.Proposed)) a.Status = AssistantActionStatus.Cancelled;
                await context.SaveChangesAsync(cancellationToken);
            }
            else if (draft.Status != AssistantDraftStatus.Cancelled)
            {
                throw new ConflictException(draft.Status == AssistantDraftStatus.Confirmed
                    ? "This draft was already applied. Use Undo to put it back."
                    : "This draft can’t be discarded now.");
            }
            return new AssistantDraftResult("cancelled", "Discarded. Nothing was changed.", await ModelAsync(userId, draft, actions, true, null, cancellationToken));
        }

        public async Task<AssistantDraftResult> UndoDraftAsync(string userId, Guid draftId, CancellationToken cancellationToken = default)
        {
            var (draft, actions) = await LoadDraftAsync(userId, draftId, cancellationToken);
            if (draft.Status == AssistantDraftStatus.Undone)
            {
                return new AssistantDraftResult("undone", draft.ResultText ?? "Undone.", await ModelAsync(userId, draft, actions, true, null, cancellationToken));
            }
            if (draft.Status != AssistantDraftStatus.Confirmed) throw new ConflictException("Only a draft that was applied can be undone.");
            var now = clock.GetUtcNow();
            if (draft.UndoUntil is not DateTimeOffset until || now > until) throw new ConflictException("The time to undo this draft has passed. You can change things back on the pages.");

            // Backwards, so a payment comes off before the debt it was for
            var applied = actions.Where(a => a.Status == AssistantActionStatus.Confirmed)
                .OrderByDescending(a => ApplyOrder(a.Kind)).ThenByDescending(a => a.Sequence).ToList();
            var left = new List<string>();
            await using (var tx = context.Database.IsRelational() ? await context.Database.BeginTransactionAsync(cancellationToken) : null)
            {
                try
                {
                    foreach (var action in applied)
                    {
                        if (!action.CanUndo) { left.Add($"“{action.Summary}” can’t be undone."); continue; }
                        var change = ActionJson.Read<ActionChange>(action.ChangeJson);
                        var before = ActionJson.Read<ActionBefore>(action.BeforeJson ?? "{}");
                        var made = action.AppliedJson != null ? ActionJson.Read<ActionApplied>(action.AppliedJson) : new ActionApplied(null, null);
                        var text = await RevertAsync(userId, action.Kind, change, before, made, cancellationToken);
                        action.Status = AssistantActionStatus.Undone;
                        action.UndoneAt = now;
                        action.UndoUntil = null;
                        action.ResultText = text.Length > 300 ? text[..300] : text;
                        if (!text.StartsWith("Undone", StringComparison.Ordinal)) left.Add(text);
                    }
                    // The plan's progress is measured from what's there now, not from the plan that was just undone
                    if (applied.Any(a => a.Kind is AssistantActionKind.Debt or AssistantActionKind.DebtPayment or AssistantActionKind.DebtPlan))
                    {
                        await Debts.RefreshBaselineAsync(userId, null, cancellationToken);
                    }
                    draft.Status = AssistantDraftStatus.Undone;
                    draft.UndoneAt = now;
                    draft.UndoUntil = null;
                    var summary = left.Count == 0 ? "Undone: everything is back as it was." : "Undone, except: " + string.Join(" ", left);
                    draft.ResultText = summary.Length > 300 ? summary[..300] : summary;
                    await context.SaveChangesAsync(cancellationToken);
                    if (tx != null) await tx.CommitAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    if (tx != null) await tx.RollbackAsync(CancellationToken.None);
                    context.ChangeTracker.Clear();
                    logger.LogError(ex, "Assistant draft failed to undo");
                    throw new ConflictException("That couldn’t be undone, so nothing was changed. Try again, or change things back on the pages.");
                }
            }
            logger.LogInformation("Assistant draft undone, {Count} changes", applied.Count);
            return new AssistantDraftResult("undone", draft.ResultText!, await ModelAsync(userId, draft, actions, true, null, cancellationToken));
        }

        public async Task<AssistantDraftModel> ReviseDraftAsync(string userId, Guid draftId, Guid actionId, JsonElement patch, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            var (draft, actions) = await LoadDraftAsync(userId, draftId, cancellationToken);
            var now = clock.GetUtcNow();
            if (draft.Status != AssistantDraftStatus.Proposed || now > draft.ExpiresAt) throw new ConflictException("This draft can’t be changed any more.");
            var action = actions.FirstOrDefault(a => a.AssistantActionId == actionId && a.Status == AssistantActionStatus.Proposed)
                ?? throw new NotFoundException("Change", actionId);
            try
            {
                var proposal = await tools.ReviseAsync(userId, action, patch, cancellationToken, PlannerScope.ContextOf(actions.Where(a => a.Status == AssistantActionStatus.Proposed)));
                AssistantTools.Fill(action, proposal, now);
            }
            catch (ToolInputException ex)
            {
                context.Entry(action).State = EntityState.Unchanged;
                throw new CustomValidationException([new FluentValidation.Results.ValidationFailure("Change", ex.Message)]);
            }
            await context.SaveChangesAsync(cancellationToken);
            return await ModelAsync(userId, draft, actions, true, today, cancellationToken);
        }

        // ---- shared ----

        private async Task<(AssistantDraft, List<AssistantAction>)> LoadDraftAsync(string userId, Guid draftId, CancellationToken ct)
        {
            var draft = await context.AssistantDrafts.FirstOrDefaultAsync(d => d.AssistantDraftId == draftId && d.UserId == userId, ct)
                ?? throw new NotFoundException("Draft", draftId);
            var actions = await context.AssistantActions.Where(a => a.DraftId == draftId && a.UserId == userId).OrderBy(a => a.Sequence).ToListAsync(ct);
            return (draft, actions);
        }

        private static string StatusOf(AssistantDraft draft, DateTimeOffset now) =>
            (draft.Status == AssistantDraftStatus.Proposed && now > draft.ExpiresAt ? AssistantDraftStatus.Expired : draft.Status).ToString().ToLowerInvariant();

        /// <summary>The draft as a plan page shows it: every change as a card, and the debt changes as a what-if to draw</summary>
        public async Task<AssistantDraftModel> ModelAsync(string userId, AssistantDraft draft, List<AssistantAction> actions, bool canChange, DateOnly? today, CancellationToken ct)
        {
            var now = clock.GetUtcNow();
            var status = StatusOf(draft, now);
            var shown = actions.Where(a => a.Status != AssistantActionStatus.Cancelled || draft.Status == AssistantDraftStatus.Cancelled).ToList();
            var cards = shown.Select(a => Card(a, now, canChange)).ToList();
            var day = today ?? DateOnly.FromDateTime(now.UtcDateTime);
            SimulateDebtPlanModel? simulation = null;
            if (status == "proposed")
            {
                simulation = await tools.DraftSimulationAsync(userId, shown.Where(a => a.Status == AssistantActionStatus.Proposed), day, ct);
            }
            var undoable = draft.Status == AssistantDraftStatus.Confirmed && draft.UndoUntil > now;
            return new AssistantDraftModel(draft.AssistantDraftId, status, draft.Summary,
                JsonSerializer.Deserialize<List<AssistantUnderstood>>(draft.UnderstoodJson, ActionJson.Options) ?? [],
                cards, simulation, draft.CreatedAt, draft.ExpiresAt, canChange, undoable, undoable ? draft.UndoUntil : null,
                draft.Status is AssistantDraftStatus.Confirmed or AssistantDraftStatus.Undone ? draft.ResultText : null,
                cards.SelectMany(c => c.Refresh).Distinct().ToList(),
                TargetsOf(shown.Where(a => a.Status != AssistantActionStatus.Cancelled)));
        }

        /// <summary>The budget targets a draft sets, by month and category, for a page that lays them over its own copy (Build a plan)</summary>
        private static List<DraftTargetModel> TargetsOf(IEnumerable<AssistantAction> actions)
        {
            var list = new List<DraftTargetModel>();
            foreach (var a in actions.Where(a => a.Kind is AssistantActionKind.Targets or AssistantActionKind.Target))
            {
                var change = ActionJson.Read<ActionChange>(a.ChangeJson);
                if (change.Year is not int year || change.Month is not int month) continue;
                if (a.Kind == AssistantActionKind.Target && change.CategoryId is int id && change.Amount is decimal amount)
                {
                    list.Add(new DraftTargetModel(year, month, id, change.CategoryName ?? "", amount));
                }
                foreach (var t in change.Targets ?? []) list.Add(new DraftTargetModel(year, month, t.CategoryId, t.Name, t.Amount));
            }
            return list;
        }

        /// <summary>A draft is one confirmed change (C4), however many changes it holds</summary>
        private async Task CheckDailyLimitAsync(string userId, DateTimeOffset now, CancellationToken ct)
        {
            var limit = await context.AssistantUserSettings.Where(s => s.UserId == userId).Select(s => s.ConfirmsPerDay).FirstOrDefaultAsync(ct)
                ?? settings?.CurrentValue.ConfirmsPerDay ?? MaxConfirmsPerDay;
            var dayAgo = now.AddDays(-1);
            var single = await context.AssistantActions.Where(a => a.UserId == userId && a.DraftId == null && a.ConfirmedAt >= dayAgo)
                .Select(a => a.ConfirmedAt!.Value).ToListAsync(ct);
            var drafts = await context.AssistantDrafts.Where(d => d.UserId == userId && d.ConfirmedAt >= dayAgo)
                .Select(d => d.ConfirmedAt!.Value).ToListAsync(ct);
            var all = single.Concat(drafts).ToList();
            if (all.Count >= limit)
            {
                throw new TooManyRequestsException($"That’s {limit} changes from the assistant today. You can still make changes on the pages.", all.Min().AddDays(1));
            }
        }

        // ---- applying the planner's kinds ----

        private async Task<(ActionApplied, string)> ApplyPlannerAsync(string userId, AssistantActionKind kind, ActionChange c, Dictionary<string, int> created, CancellationToken ct)
        {
            switch (kind)
            {
                case AssistantActionKind.Debt:
                {
                    var d = c.Debt!;
                    var saved = await Debts.SaveDebtAsync(userId, DebtModelOf(d), ct);
                    await Debts.SavePayoffSettingsAsync(userId, new DebtPayoffSettingsModel(saved.DebtId, d.StartMonth, d.PayoffBy, d.PlannedPayment, d.ExpectedMonthlyCharges), null, ct);
                    if (d.NewKey != null) created[d.NewKey] = saved.DebtId;
                    return (new ActionApplied(null, null, DebtId: saved.DebtId), d.DebtId == null ? $"{d.Name} added." : $"{d.Name} updated.");
                }
                case AssistantActionKind.DebtPayment:
                {
                    var p = c.Payment!;
                    if (p.Op == "remove")
                    {
                        await Debts.RemovePaymentAsync(userId, p.PaymentId!.Value, null, ct);
                        return (new ActionApplied(null, null), "Payment removed.");
                    }
                    var debtId = p.DebtId ?? (p.NewDebtKey != null && created.TryGetValue(p.NewDebtKey, out var made) ? made
                        : throw new InvalidOperationException($"The debt {p.DebtName} wasn't added before its payment"));
                    var saved = await Debts.SavePaymentAsync(userId, new DebtPaymentModel
                    {
                        DebtPlanPaymentId = p.PaymentId ?? 0, DebtId = debtId, Date = p.Date, Amount = p.Amount, AmountHigh = p.AmountHigh, Note = p.Note,
                    }, null, ct);
                    return (new ActionApplied(null, null, DebtId: debtId, PaymentId: saved.DebtPlanPaymentId), p.Op == "change" ? "Payment changed." : $"Payment to {p.DebtName} added.");
                }
                case AssistantActionKind.DebtPlan:
                    await Debts.SavePlanAsync(userId, new SaveDebtPlanModel(c.Plan!.MonthlyAmount, c.Plan.Strategy, c.Plan.Order), null, ct);
                    return (new ActionApplied(null, null), "Payoff plan saved.");
                case AssistantActionKind.CardJob:
                    await Cards.SetJobAsync(userId, c.Card!.FinancialAccountId, c.Card.Job, ct);
                    return (new ActionApplied(null, null), $"{c.Card.Name} is now {AssistantTools.JobWords(c.Card.Job)}.");
                case AssistantActionKind.Targets:
                {
                    var list = await TargetsAsync(userId, c.Year!.Value, c.Month!.Value, ct);
                    var changed = c.Targets!.Select(t => t.CategoryId).ToHashSet();
                    list = list.Where(t => !changed.Contains(t.CategoryId)).ToList();
                    list.AddRange(c.Targets!.Select(t => new BudgetTargetSave(t.CategoryId, t.Amount, t.Rollover)));
                    await budgets.SaveTargetsAsync(userId, c.Year!.Value, c.Month!.Value, list, ct);
                    return (new ActionApplied(null, null), $"{c.Targets!.Count} target{(c.Targets.Count == 1 ? "" : "s")} set.");
                }
                case AssistantActionKind.Watch:
                {
                    var w = c.Watch!;
                    var row = context.AssistantWatches.Add(new AssistantWatch
                    {
                        UserId = userId, Kind = w.Kind, FinancialAccountId = w.FinancialAccountId, Label = w.Label,
                        StartBalance = w.StartBalance, ExpectedChange = w.ExpectedChange, CreatedAt = clock.GetUtcNow(),
                    }).Entity;
                    await context.SaveChangesAsync(ct);
                    return (new ActionApplied(null, null, WatchId: row.AssistantWatchId), "Watching for it.");
                }
                default:
                    throw new InvalidOperationException($"Unknown change {kind}");
            }
        }

        private async Task<string> RevertPlannerAsync(string userId, AssistantActionKind kind, ActionChange c, ActionBefore before, ActionApplied applied, CancellationToken ct)
        {
            switch (kind)
            {
                case AssistantActionKind.Debt:
                {
                    var d = c.Debt!;
                    var plan = await Debts.GetPlanAsync(userId, 0, null, ct);
                    var current = plan.Debts.FirstOrDefault(x => x.DebtId == (applied.DebtId ?? d.DebtId));
                    if (current == null) return $"{d.Name} was removed since, so there was nothing to undo.";
                    if (before.Debt == null)
                    {
                        await Debts.RemoveDebtAsync(userId, current.DebtId, ct);
                        return $"Undone: {d.Name} was removed.";
                    }
                    // Only when it's still as the change left it
                    var now = AssistantTools.Snapshot(current) with { NewKey = d.NewKey, Balance = d.Balance == null ? null : current.Balance };
                    if (now != d with { DebtId = current.DebtId }) return $"{d.Name} was changed since, so it was left as it is.";
                    await Debts.SaveDebtAsync(userId, DebtModelOf(before.Debt), ct);
                    await context.Debts.Where(x => x.DebtId == current.DebtId && x.UserId == userId).ForEachAsync(x =>
                    {
                        // Straight back, without the checks a new setting gets (a deadline that has since passed is still what it was)
                        x.StartMonth = before.Debt.StartMonth;
                        x.PayoffBy = before.Debt.PayoffBy;
                        x.PlannedPayment = before.Debt.PlannedPayment;
                        x.ExpectedMonthlyCharges = before.Debt.ExpectedMonthlyCharges;
                        x.IsActive = before.Debt.IsActive;
                    }, ct);
                    await context.SaveChangesAsync(ct);
                    return $"Undone: {d.Name} is back as it was.";
                }
                case AssistantActionKind.DebtPayment:
                {
                    var p = c.Payment!;
                    if (p.Op == "remove")
                    {
                        var was = before.Payment!;
                        if (!await context.Debts.AnyAsync(x => x.DebtId == was.DebtId && x.UserId == userId, ct)) return "That debt is gone, so its payment wasn’t put back.";
                        context.DebtPlanPayments.Add(new DebtPlanPayment { UserId = userId, DebtId = was.DebtId!.Value, Date = was.Date, Amount = was.Amount, AmountHigh = was.AmountHigh, Note = was.Note });
                        await context.SaveChangesAsync(ct);
                        return "Undone: the payment is back.";
                    }
                    var row = applied.PaymentId is int id ? await context.DebtPlanPayments.FirstOrDefaultAsync(x => x.DebtPlanPaymentId == id && x.UserId == userId, ct) : null;
                    if (row == null) return "That payment was removed since, so there was nothing to undo.";
                    if (row.Amount != p.Amount || row.Date != p.Date) return "That payment was changed since, so it was left as it is.";
                    if (p.Op == "add") context.DebtPlanPayments.Remove(row);
                    else
                    {
                        row.Date = before.Payment!.Date;
                        row.Amount = before.Payment.Amount;
                        row.AmountHigh = before.Payment.AmountHigh;
                        row.Note = before.Payment.Note;
                    }
                    await context.SaveChangesAsync(ct);
                    return p.Op == "add" ? "Undone: the payment was removed." : "Undone: the payment is back as it was.";
                }
                case AssistantActionKind.DebtPlan:
                {
                    var plan = await context.DebtPlans.FirstOrDefaultAsync(x => x.UserId == userId, ct);
                    if (plan == null) return "The plan was removed since, so there was nothing to undo.";
                    if (plan.MonthlyAmount != c.Plan!.MonthlyAmount || plan.Strategy != c.Plan.Strategy) return "The plan was changed since, so it was left as it is.";
                    if (before.Plan == null)
                    {
                        context.DebtPlans.Remove(plan);
                        await context.SaveChangesAsync(ct);
                        return "Undone: the payoff plan was removed.";
                    }
                    // Straight back: the old amount may not pass today's checks once the draft's payments are gone
                    plan.MonthlyAmount = before.Plan.MonthlyAmount;
                    plan.Strategy = before.Plan.Strategy;
                    plan.CustomOrderJson = before.Plan.Strategy == DebtStrategy.Custom ? JsonSerializer.Serialize(before.Plan.Order) : null;
                    await context.SaveChangesAsync(ct);
                    return "Undone: the payoff plan is back as it was.";
                }
                case AssistantActionKind.CardJob:
                {
                    var card = await context.FinancialAccounts.FirstOrDefaultAsync(a => a.FinancialAccountId == c.Card!.FinancialAccountId
                        && a.InstitutionAccessItem.AccessUsers.Any(u => u.User.ExternalUserId == userId), ct);
                    if (card == null) return "That card is gone, so there was nothing to undo.";
                    if (card.CardJob != c.Card!.Job) return $"{c.Card.Name}’s job was changed since, so it was left as it is.";
                    card.CardJob = before.CardJob;
                    await context.SaveChangesAsync(ct);
                    return $"Undone: {c.Card.Name} is back to {AssistantTools.JobWords(before.CardJob)}.";
                }
                case AssistantActionKind.Targets:
                {
                    var list = await TargetsAsync(userId, c.Year!.Value, c.Month!.Value, ct);
                    var skipped = 0;
                    foreach (var t in c.Targets!)
                    {
                        var current = list.FirstOrDefault(x => x.CategoryId == t.CategoryId);
                        if (current == null || current.Amount != t.Amount) { skipped++; continue; }
                        list.Remove(current);
                        var was = before.Targets?.FirstOrDefault(b => b.CategoryId == t.CategoryId);
                        if (was?.Amount is decimal amount) list.Add(new BudgetTargetSave(t.CategoryId, amount, was.Rollover));
                    }
                    await budgets.SaveTargetsAsync(userId, c.Year!.Value, c.Month!.Value, list, ct);
                    return skipped == 0 ? "Undone: the targets are back as they were."
                        : $"Undone for {c.Targets.Count - skipped}; {skipped} you changed since {(skipped == 1 ? "was" : "were")} left as {(skipped == 1 ? "it is" : "they are")}.";
                }
                case AssistantActionKind.Watch:
                {
                    var row = applied.WatchId is int id ? await context.AssistantWatches.FirstOrDefaultAsync(w => w.AssistantWatchId == id && w.UserId == userId, ct) : null;
                    if (row != null)
                    {
                        context.AssistantWatches.Remove(row);
                        await context.SaveChangesAsync(ct);
                    }
                    return "Undone: no longer watching.";
                }
                default:
                    throw new ConflictException("This change can’t be undone.");
            }
        }

        private static DebtModel DebtModelOf(DebtChange d) => new()
        {
            DebtId = d.DebtId ?? 0,
            Name = d.Name,
            Balance = d.Balance ?? 0,
            Apr = d.Apr,
            MinimumPayment = d.MinimumPayment,
            DueDay = d.DueDay,
            PromoApr = d.PromoApr,
            PromoEndsOn = d.PromoEndsOn,
            IsDeferredInterest = d.IsDeferredInterest,
            IsActive = d.IsActive,
        };

        private async Task<List<BudgetTargetSave>> TargetsAsync(string userId, int year, int month, CancellationToken ct) =>
            await context.BudgetMonths.Where(b => b.UserId == userId && b.Year == year && b.Month == month)
                .SelectMany(b => b.Targets).Select(t => new BudgetTargetSave(t.CategoryId, t.Amount, t.Rollover)).ToListAsync(ct);
    }
}
