using System.Globalization;
using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Features.Financial.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// The Plan page's notices (docs/agent-first-plan.md §7). They're rules over what the last bank sync brought in, with
    /// no model call, worked out when the page asks: a watched balance that moved, a 0% rate ending with money still
    /// owed, a planned payment due or missed, a card that isn't doing its job, a plan that's behind. A notice changes
    /// nothing; at most it offers a request to hand the planner.
    /// </summary>
    public class PlannerNotices(ElysianContext context, IDebtService debts, ICardService cards, TimeProvider clock) : IPlannerNoticeService
    {
        public const int PromoWarningDays = 90;
        public const int DueSoonDays = 3;
        public const int MissedAfterDays = 4;
        public const int MissedLookBackDays = 21;
        public const string Dismissed = "dismissed";

        private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");

        private DateOnly Today(DateOnly? fromClient)
        {
            var utc = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            return fromClient is DateOnly d && Math.Abs(d.DayNumber - utc.DayNumber) <= 1 ? d : utc;
        }

        public async Task<List<PlannerNoticeModel>> GetAsync(string userId, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            var now = Today(today);
            var notices = new List<PlannerNoticeModel>();
            var rows = await context.AssistantWatches.AsNoTracking().Where(w => w.UserId == userId).ToListAsync(cancellationToken);
            var dismissed = rows.Where(w => w.Kind == Dismissed).Select(w => w.Label).ToHashSet();
            var accounts = await context.FinancialAccounts.AsNoTracking()
                .Where(a => a.InstitutionAccessItem.RemovedAt == null && a.InstitutionAccessItem.AccessUsers.Any(u => u.User.ExternalUserId == userId))
                .Select(a => new { a.FinancialAccountId, a.Name, a.Type, a.CurrentBalance })
                .ToListAsync(cancellationToken);

            // 1. What the person asked to be told about
            foreach (var w in rows.Where(w => w.Kind != Dismissed && w.ResolvedAt == null))
            {
                if (w.Kind == "balance_change" && w.ExpectedChange is decimal expected && w.StartBalance is decimal start)
                {
                    var account = accounts.FirstOrDefault(a => a.FinancialAccountId == w.FinancialAccountId);
                    if (account?.CurrentBalance is not decimal balance) continue;
                    var moved = balance - start;
                    // Most of the way there, in the expected direction
                    if (Math.Sign(moved) != Math.Sign(expected) || Math.Abs(moved) < Math.Abs(expected) * 0.8m) continue;
                    notices.Add(new PlannerNoticeModel($"watch:{w.AssistantWatchId}", "watch", "info", w.Label,
                        $"{account.Name} went from {Money(start)} to {Money(balance)}.",
                        $"{w.Label}: {account.Name} is now {Money(balance)}. Update my payoff plan from the real balances.", null));
                }
                else if (w.Kind == "new_card")
                {
                    // A card linked since: its id is above the newest card's when the watch was made
                    var newest = (int)(w.StartBalance ?? 0);
                    var card = accounts.Where(a => a.Type == "credit" && a.FinancialAccountId > newest).OrderBy(a => a.FinancialAccountId).FirstOrDefault();
                    if (card == null) continue;
                    notices.Add(new PlannerNoticeModel($"watch:{w.AssistantWatchId}", "watch", "info", w.Label,
                        $"{card.Name} is linked, with a balance of {Money(card.CurrentBalance ?? 0)}.",
                        $"{card.Name} is linked now. Use it in my payoff plan in place of the debt I entered by hand.", null));
                }
            }

            DebtPlanModel? plan = null;
            if (await context.Debts.AnyAsync(d => d.UserId == userId, cancellationToken))
            {
                plan = await debts.GetPlanAsync(userId, 0, now, cancellationToken);

                // 2. A promo rate ending soon with money still owed under the plan
                foreach (var d in plan.Debts.Where(d => d.IsActive && d.Balance > 0 && d.PromoEndsOn is DateOnly end && end >= now && end <= now.AddDays(PromoWarningDays)))
                {
                    var end = d.PromoEndsOn!.Value;
                    var endMonth = new DateOnly(end.Year, end.Month, 1);
                    if (d.PaidOffMonth is DateOnly paid && paid <= endMonth) continue;
                    var owed = plan.Selected.Schedule.FirstOrDefault(m => m.Month == endMonth)?.Debts.FirstOrDefault(l => l.DebtId == d.DebtId)?.End ?? d.Balance;
                    notices.Add(new PlannerNoticeModel($"promo:{d.DebtId}:{end:yyyy-MM-dd}", "promo", "warning", $"{d.Name}’s promo rate ends {end.ToString("MMM d", Us)}",
                        $"At the current plan about {Money(owed)} would still be owed, and it starts charging {d.Apr.ToString("0.##", CultureInfo.InvariantCulture)}%.",
                        $"{d.Name}’s promo rate ends on {end:yyyy-MM-dd}. What would it take to pay it off before then?", new AssistantLink("Open the payoff planner", "/plan/debt")));
                }

                // 5. Behind for two finished months running, by what actually came off the debt
                var finished = plan.History.Where(h => h.Status != "Baseline" || h.NetShortfall != null).Where(h => h.Month < new DateOnly(now.Year, now.Month, 1)).TakeLast(2).ToList();
                if (finished.Count == 2 && finished.All(h => h.NetShortfall != null))
                {
                    var last = finished[^1];
                    notices.Add(new PlannerNoticeModel($"behind:{last.Month:yyyy-MM}", "behind", "warning", "The payoff plan has been behind for two months",
                        $"In {last.Month.ToString("MMMM", Us)}, {Money(last.NetPaydown)} came off the debt; the plan meant {Money(last.PlannedPaydown)}. New charges were {Money(last.NewCharges)}.",
                        "My payoff plan has been behind for two months. Show me why and what would get it back on track.", new AssistantLink("Open Cards", "/cards")));
                }
            }

            // 3. Dated payments: due soon, or past with nothing like them on the card
            var from = now.AddDays(-MissedLookBackDays);
            var soon = now.AddDays(DueSoonDays);
            var payments = await context.DebtPlanPayments.AsNoTracking().Where(p => p.UserId == userId && p.Date >= from && p.Date <= soon && p.Debt.IsActive)
                .Select(p => new { p.DebtPlanPaymentId, p.Date, p.Amount, p.AmountHigh, DebtName = p.Debt.Name, p.Debt.FinancialAccountId })
                .ToListAsync(cancellationToken);
            foreach (var p in payments.OrderBy(p => p.Date))
            {
                var amount = p.AmountHigh is decimal high && high > p.Amount ? $"{Money(p.Amount)}–{Money(high).TrimStart('$')}" : Money(p.Amount);
                if (p.Date >= now)
                {
                    var when = p.Date == now ? "today" : p.Date == now.AddDays(1) ? "tomorrow" : p.Date.ToString("dddd", Us);
                    notices.Add(new PlannerNoticeModel($"due:{p.DebtPlanPaymentId}", "payment_due", "info", $"{amount} to {p.DebtName} is planned for {when}",
                        $"It’s part of your payoff plan for {p.Date.ToString("MMM d", Us)}.", null, new AssistantLink("Open the payoff planner", "/plan/debt")));
                    continue;
                }
                // Only a linked card shows whether the payment arrived, and only once the bank has had time to post it
                if (p.FinancialAccountId is not int accountId || p.Date > now.AddDays(-MissedAfterDays)) continue;
                var low = p.Date.AddDays(-MissedAfterDays);
                var high2 = p.Date.AddDays(MissedAfterDays);
                var floor = -p.Amount * 0.9m;
                var arrived = await context.BankTransactions.AnyAsync(t => t.FinancialAccountId == accountId && t.RemovedAt == null && t.Date >= low && t.Date <= high2
                    && t.Amount <= floor && (t.Treatment == Treatment.CardPayment || t.Treatment == Treatment.Transfer), cancellationToken);
                if (arrived) continue;
                notices.Add(new PlannerNoticeModel($"missed:{p.DebtPlanPaymentId}", "payment_missed", "warning", $"No payment of about {amount} reached {p.DebtName}",
                    $"It was planned for {p.Date.ToString("MMM d", Us)}, and nothing like it has posted to the card.",
                    $"The {amount} payment to {p.DebtName} planned for {p.Date:yyyy-MM-dd} didn’t happen. Rework my payoff plan without it.", null));
            }

            // 4. Cards that aren't doing their job this month
            if (accounts.Any(a => a.Type == "credit"))
            {
                var flow = await cards.GetFlowAsync(userId, null, 0, now, cancellationToken);
                foreach (var c in flow.Cards)
                {
                    if (c.Flags.Contains("charges_on_paying_down"))
                    {
                        notices.Add(new PlannerNoticeModel($"card:{c.FinancialAccountId}:{flow.Month:yyyy-MM}:charges", "card", "warning", $"New charges on {c.Name}",
                            $"{Money(c.Charges)} this month on a card you’re paying down. Each one pushes its payoff date back.", null, new AssistantLink("Open Cards", "/cards")));
                    }
                    if (c.Flags.Contains("carried_a_balance"))
                    {
                        notices.Add(new PlannerNoticeModel($"card:{c.FinancialAccountId}:{flow.Month:yyyy-MM}:carried", "card", "warning", $"{c.Name} was charged interest",
                            $"{Money(c.Interest)} this month on a card you pay in full, so its last statement wasn’t fully paid.", null, new AssistantLink("Open Cards", "/cards")));
                    }
                }
            }

            return notices.Where(n => !dismissed.Contains(n.Key)).ToList();
        }

        public async Task DismissAsync(string userId, string key, CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(key) || key.Length > 200) return;
            var now = clock.GetUtcNow();
            if (key.StartsWith("watch:", StringComparison.Ordinal) && int.TryParse(key[6..], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
            {
                var watch = await context.AssistantWatches.FirstOrDefaultAsync(w => w.AssistantWatchId == id && w.UserId == userId, cancellationToken);
                if (watch != null) watch.ResolvedAt = now;
            }
            else if (!await context.AssistantWatches.AnyAsync(w => w.UserId == userId && w.Kind == Dismissed && w.Label == key, cancellationToken))
            {
                context.AssistantWatches.Add(new AssistantWatch { UserId = userId, Kind = Dismissed, Label = key, CreatedAt = now, ResolvedAt = now });
            }
            await context.SaveChangesAsync(cancellationToken);
        }

        private static string Money(decimal amount) => AssistantTools.Money(Math.Round(amount, 2));
    }
}
