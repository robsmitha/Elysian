using Elysian.Application.Features.Financial.Budgeting;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Services
{
    /// <summary>A category with a target, and how it's paid</summary>
    public record PlannedCategory(int CategoryId, string Name, decimal Target, int? PaidFromAccountId, int? DueDay);

    /// <summary>
    /// What the payday page, the debt page and the budget all need to know about someone's payday plan, read in one place so
    /// the three can't disagree. Every read is for one person.
    /// </summary>
    public class PaydayReader(ElysianContext context)
    {
        /// <summary>After this many days with no match, a payment marked done is taken to have left the account anyway</summary>
        public const int InFlightDays = 10;
        /// <summary>A payment usually lands within this many days</summary>
        public const int SettledDays = 5;

        public IQueryable<FinancialAccount> MyAccounts(string userId) =>
            context.FinancialAccounts.Where(a => a.InstitutionAccessItem.RemovedAt == null
                && a.InstitutionAccessItem.AccessUsers.Any(u => u.User.ExternalUserId == userId));

        /// <summary>Null when the person isn't on the payday plan</summary>
        public Task<PaydaySettings?> SettingsAsync(string userId, CancellationToken cancellationToken) =>
            context.PaydaySettings.AsNoTracking().FirstOrDefaultAsync(s => s.UserId == userId, cancellationToken);

        /// <summary>The paycheck paydays follow: the one that brings in the most over a year</summary>
        public async Task<StreamInfo?> MainStreamAsync(string userId, CancellationToken cancellationToken)
        {
            var streams = await context.IncomeStreams.AsNoTracking().Where(s => s.UserId == userId && s.IsActive).ToListAsync(cancellationToken);
            return streams
                .OrderByDescending(s => s.ExpectedAmount * (s.Frequency switch
                {
                    PayFrequency.Weekly => 52,
                    PayFrequency.Biweekly => 26,
                    PayFrequency.Semimonthly => 24,
                    _ => 12
                }))
                .ThenBy(s => s.IncomeStreamId)
                .Select(s => new StreamInfo(s.IncomeStreamId, s.Name, s.MerchantKey, s.Frequency, s.AnchorDate, s.ExpectedAmount))
                .FirstOrDefault();
        }

        /// <summary>The account paychecks land in: the one chosen by hand, else where the paycheck was last seen, else the fullest spending account</summary>
        public async Task<FinancialAccount?> CheckingAsync(string userId, PaydaySettings settings, StreamInfo? stream, CancellationToken cancellationToken)
        {
            var accounts = await MyAccounts(userId).AsNoTracking()
                .Where(a => a.Type == "depository" && (a.BudgetRole == AccountBudgetRole.Spending || a.BudgetRole == AccountBudgetRole.IncomeOnly))
                .ToListAsync(cancellationToken);
            if (settings.CheckingAccountId is int chosen && accounts.FirstOrDefault(a => a.FinancialAccountId == chosen) is FinancialAccount picked) return picked;
            var ids = accounts.Select(a => a.FinancialAccountId).ToList();
            if (stream != null)
            {
                var seen = await context.BankTransactions
                    .Where(t => ids.Contains(t.FinancialAccountId) && t.RemovedAt == null && t.Amount < 0 && t.Treatment == Treatment.Income && t.MerchantKey == stream.MerchantKey)
                    .OrderByDescending(t => t.Date)
                    .Select(t => (int?)t.FinancialAccountId)
                    .FirstOrDefaultAsync(cancellationToken);
                if (seen is int id) return accounts.First(a => a.FinancialAccountId == id);
            }
            return accounts.Where(a => a.BudgetRole == AccountBudgetRole.Spending).OrderByDescending(a => a.CurrentBalance ?? 0).FirstOrDefault();
        }

        public record MonthTargets(DateOnly Month, List<PlannedCategory> Targets);

        /// <summary>Every month's targets, oldest first. Read together, since the debt schedule looks at a year of them.</summary>
        public async Task<List<MonthTargets>> AllTargetsAsync(string userId, CancellationToken cancellationToken)
        {
            // An account that isn't linked anymore counts as none chosen
            var accounts = (await MyAccounts(userId).Select(a => a.FinancialAccountId).ToListAsync(cancellationToken)).ToHashSet();
            var rows = await context.BudgetMonths.Where(b => b.UserId == userId)
                .Select(b => new
                {
                    b.Year,
                    b.Month,
                    Targets = b.Targets.Where(t => t.Amount > 0 && !t.Category.IsArchived)
                        .Select(t => new PlannedCategory(t.CategoryId, t.Category.Name, t.Amount, t.Category.PaidFromAccountId, t.Category.DueDay)).ToList()
                })
                .ToListAsync(cancellationToken);
            return rows
                .Select(r => new MonthTargets(new DateOnly(r.Year, r.Month, 1),
                    r.Targets.Select(t => t.PaidFromAccountId is int id && !accounts.Contains(id) ? t with { PaidFromAccountId = null } : t).ToList()))
                .OrderBy(r => r.Month).ToList();
        }

        /// <summary>A month's targets. A month nobody has opened yet uses the latest earlier one, which is what opening it would copy.</summary>
        public static List<PlannedCategory> TargetsFor(List<MonthTargets> all, DateOnly month) =>
            all.LastOrDefault(m => m.Month <= month)?.Targets ?? [];

        public async Task<List<PlannedCategory>> TargetsAsync(string userId, DateOnly month, CancellationToken cancellationToken) =>
            TargetsFor(await AllTargetsAsync(userId, cancellationToken), month);

        /// <summary>Counted spending in one month by category, split parts included</summary>
        public async Task<Dictionary<int, decimal>> SpentAsync(string userId, DateOnly month, CancellationToken cancellationToken)
        {
            var next = month.AddMonths(1);
            var rows = await context.BankTransactions
                .Where(t => t.RemovedAt == null && t.BudgetDate >= month && t.BudgetDate < next
                    && t.FinancialAccount.BudgetRole == AccountBudgetRole.Spending
                    && (t.Treatment == Treatment.Spending || t.Treatment == Treatment.Refund)
                    && t.FinancialAccount.InstitutionAccessItem.AccessUsers.Any(u => u.User.ExternalUserId == userId))
                .Select(t => new { t.CategoryId, t.Amount, Splits = t.Splits.Select(s => new { s.CategoryId, s.Amount }).ToList() })
                .ToListAsync(cancellationToken);
            return rows
                .SelectMany(r => r.Splits.Count > 0 ? r.Splits.Select(s => (s.CategoryId, s.Amount)) : [(r.CategoryId, r.Amount)])
                .Where(l => l.CategoryId != null)
                .GroupBy(l => l.CategoryId!.Value)
                .ToDictionary(g => g.Key, g => g.Sum(l => l.Amount));
        }

        public Task<List<PaydayStep>> StepsAsync(string userId, DateOnly from, CancellationToken cancellationToken) =>
            context.PaydaySteps.AsNoTracking().Where(s => s.UserId == userId && s.Payday >= from).OrderBy(s => s.Payday).ToListAsync(cancellationToken);

        /// <summary>
        /// What was marked paid to each linked debt recently that the debt's own account doesn't show yet. Until it does, the
        /// bank's balance is too high by this much.
        /// </summary>
        public async Task<Dictionary<int, decimal>> OnTheWayToDebtsAsync(string userId, DateOnly today, CancellationToken cancellationToken)
        {
            var from = today.AddDays(-InFlightDays);
            var steps = (await StepsAsync(userId, from, cancellationToken))
                .Where(s => (s.Kind is PaydayStepKind.Debt or PaydayStepKind.ExtraDebt) && !s.TookOffBalance).ToList();
            if (steps.Count == 0) return [];
            var ids = steps.Select(s => s.RefId).Distinct().ToList();
            var accounts = await context.Debts.Where(d => d.UserId == userId && ids.Contains(d.DebtId) && d.FinancialAccountId != null)
                .ToDictionaryAsync(d => d.DebtId, d => d.FinancialAccountId!.Value, cancellationToken);
            var accountIds = accounts.Values.ToList();
            var paid = await PaymentsInAsync(accountIds, from.AddDays(-1), cancellationToken);

            var result = new Dictionary<int, decimal>();
            foreach (var g in steps.Where(s => accounts.ContainsKey(s.RefId)).GroupBy(s => s.RefId))
            {
                var since = g.Min(s => s.Payday).AddDays(-1);
                var arrived = paid.Where(p => p.AccountId == accounts[g.Key] && p.Date >= since).Sum(p => p.Amount);
                var missing = g.Sum(s => s.Amount) - arrived;
                if (missing > 0.005m) result[g.Key] = missing;
            }
            return result;
        }

        /// <summary>
        /// Hands transactions since the plan began back to the automatic rules, after something that decides how they count
        /// changed: a card's job, or a loan joining or leaving the plan. Nothing placed by hand is touched.
        /// </summary>
        public async Task PlaceAgainAsync(string userId, CancellationToken cancellationToken)
        {
            if (await SettingsAsync(userId, cancellationToken) is not PaydaySettings settings) return;
            var from = new DateOnly(settings.StartDate.Year, settings.StartDate.Month, 1);
            var rows = await context.BankTransactions
                .Where(t => t.RemovedAt == null && t.BudgetDate >= from && t.ClassifiedAt != null && t.TreatmentSource != ClassificationSource.User
                    && t.FinancialAccount.InstitutionAccessItem.AccessUsers.Any(u => u.User.ExternalUserId == userId))
                .ToListAsync(cancellationToken);
            foreach (var t in rows) t.ClassifiedAt = null;
            await context.SaveChangesAsync(cancellationToken);
        }

        public record Payment(int AccountId, DateOnly Date, decimal Amount);

        /// <summary>Posted payments onto cards or loans, as positive amounts</summary>
        public async Task<List<Payment>> PaymentsInAsync(List<int> accountIds, DateOnly from, CancellationToken cancellationToken) =>
            await context.BankTransactions
                .Where(t => accountIds.Contains(t.FinancialAccountId) && t.RemovedAt == null && !t.Pending && t.Date >= from && t.Amount < 0
                    && (t.Treatment == Treatment.CardPayment || t.Treatment == Treatment.Transfer))
                .Select(t => new Payment(t.FinancialAccountId, t.Date, -t.Amount))
                .ToListAsync(cancellationToken);
    }
}
