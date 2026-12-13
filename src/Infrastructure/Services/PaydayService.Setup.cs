using Elysian.Application.Features.Financial.Budgeting;
using Elysian.Application.Features.Financial.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Services
{
    /// <summary>Plan settings, and the month-by-month bottom line</summary>
    public partial class PaydayService
    {
        private async Task<PaydaySettings> EnsureSettingsAsync(string userId, DateOnly now, CancellationToken cancellationToken)
        {
            var settings = await context.PaydaySettings.FirstOrDefaultAsync(s => s.UserId == userId, cancellationToken);
            if (settings != null) return settings;
            settings = new PaydaySettings { UserId = userId, StartDate = now, Cushion = DefaultCushion };
            context.PaydaySettings.Add(settings);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another page load made it first
                context.ChangeTracker.Clear();
                return await context.PaydaySettings.FirstAsync(s => s.UserId == userId, cancellationToken);
            }
            // The plan counts interest and loan payments as debt, not spending
            await reader.PlaceAgainAsync(userId, cancellationToken);
            await classifier.ClassifyAsync(userId, cancellationToken: cancellationToken);
            return settings;
        }

        private async Task<List<PaydaySetupModel>> SetupAsync(string userId, PaydaySettings settings, DateOnly now, CancellationToken cancellationToken)
        {
            var setup = new List<PaydaySetupModel>();
            var stream = await reader.MainStreamAsync(userId, cancellationToken);
            if (stream == null) setup.Add(new("NoPaycheck", "Add your paycheck: how much, and when it comes."));
            if (await reader.CheckingAsync(userId, settings, stream, cancellationToken) == null) setup.Add(new("NoChecking", "Link the checking account your paycheck goes to."));

            var cards = await reader.MyAccounts(userId).AsNoTracking().Where(a => a.Type == "credit" && a.CardJob == null).OrderBy(a => a.Name).ToListAsync(cancellationToken);
            foreach (var c in cards) setup.Add(new("CardJob", $"Say what {Label(c)} is for: everyday spending, or paying down.", c.FinancialAccountId));

            var debts = await context.Debts
                .Where(d => d.UserId == userId && d.IsActive && !d.DetailsConfirmed && d.Source == DebtSource.Linked
                    && d.FinancialAccount != null && d.FinancialAccount.InstitutionAccessItem.RemovedAt == null
                    && (d.FinancialAccount.Type == "loan" || d.FinancialAccount.CardJob == CardJob.PayingDown))
                .OrderBy(d => d.Name)
                .Select(d => new { d.DebtId, d.Name }).ToListAsync(cancellationToken);
            foreach (var d in debts) setup.Add(new("DebtDetails", $"Enter {d.Name}’s rate and payment, or leave it out if it’s just a monthly bill.", d.DebtId));

            var targets = await reader.TargetsAsync(userId, FirstOf(now), cancellationToken);
            if (targets.Count == 0) setup.Add(new("NoTargets", "Set what you spend each month. Until then, all of your paycheck looks extra."));
            var unmapped = targets.Where(t => t.PaidFromAccountId == null).ToList();
            if (unmapped.Count > 0)
            {
                setup.Add(new("CategoryAccount", unmapped.Count == 1
                    ? $"Say which account pays for {unmapped[0].Name}."
                    : $"Say which account pays for {unmapped.Count} of your categories."));
            }
            return setup;
        }

        public async Task<PaydaySettingsModel> GetSettingsAsync(string userId, int year, int month, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            if (year < 2000 || year > 2100 || month < 1 || month > 12) throw Invalid("Month", "That isn't a valid month.");
            var now = Today(today);
            var settings = await EnsureSettingsAsync(userId, now, cancellationToken);
            // Adds linked debts, so a card that was just linked shows up to be set up
            await new DebtService(context, clock).PaydayDebtsAsync(userId, now, cancellationToken);
            var stream = await reader.MainStreamAsync(userId, cancellationToken);
            var checking = await reader.CheckingAsync(userId, settings, stream, cancellationToken);
            var accounts = (await reader.MyAccounts(userId).AsNoTracking()
                    .Where(a => a.Type == "depository" || a.Type == "credit" || a.Type == "loan").ToListAsync(cancellationToken))
                .OrderBy(a => a.Type == "depository" ? 0 : a.Type == "credit" ? 1 : 2).ThenBy(a => a.Name)
                .Select(a => new PaydayAccountModel(a.FinancialAccountId, Label(a), a.Type, a.Subtype, a.CardJob, a.CurrentBalance))
                .ToList();
            var targets = await reader.TargetsAsync(userId, new DateOnly(year, month, 1), cancellationToken);
            var amounts = targets.ToDictionary(t => t.CategoryId, t => t.Target);
            var categories = (await context.FinancialCategories.AsNoTracking().Where(c => c.UserId == userId && !c.IsArchived).ToListAsync(cancellationToken))
                .OrderBy(c => c.Group).ThenBy(c => c.SortOrder).ThenBy(c => c.Name)
                .Select(c => new PaydayCategoryModel(c.FinancialCategoryId, c.Name, c.Icon, c.Group, amounts.GetValueOrDefault(c.FinancialCategoryId), c.PaidFromAccountId, c.DueDay, c.MonthlyLimit))
                .ToList();
            var bills = targets.Where(t => checking != null && t.PaidFromAccountId == checking.FinancialAccountId).Sum(t => t.Target);

            return new PaydaySettingsModel(settings.StartDate, settings.Cushion, settings.CheckingAccountId, checking?.FinancialAccountId, settings.PauseGoals,
                accounts, categories,
                stream == null ? 0 : PaydayCalculator.Share(bills, 1, PaydayCalculator.PerMonth(stream.Frequency)),
                await SetupAsync(userId, settings, now, cancellationToken));
        }

        public async Task SaveSettingsAsync(string userId, SavePaydaySettingsModel model, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            if (model.Cushion is < 0 or > 1_000_000) throw Invalid("Cushion", "Enter the least to keep in checking, $0 or more.");
            if (model.CheckingAccountId is int id && !await reader.MyAccounts(userId).AnyAsync(a => a.FinancialAccountId == id && a.Type == "depository", cancellationToken))
            {
                throw Invalid("CheckingAccountId", "That account wasn't found.");
            }
            var settings = await EnsureSettingsAsync(userId, Today(today), cancellationToken);
            settings.Cushion = Math.Round(model.Cushion, 2);
            settings.CheckingAccountId = model.CheckingAccountId;
            settings.PauseGoals = model.PauseGoals;
            await context.SaveChangesAsync(cancellationToken);
        }

        public async Task SaveCategoryPlanAsync(string userId, CategoryPlanModel model, CancellationToken cancellationToken = default)
        {
            if (model.DueDay is < 1 or > 31) throw Invalid("DueDay", "The due day is a day of the month (1–31).");
            if (model.MonthlyLimit is < 0 or > 10_000_000) throw Invalid("MonthlyLimit", "Enter a limit of $0 or more.");
            var category = await context.FinancialCategories.FirstOrDefaultAsync(c => c.UserId == userId && c.FinancialCategoryId == model.CategoryId, cancellationToken)
                ?? throw Invalid("CategoryId", "That category wasn't found.");
            if (model.PaidFromAccountId is int id && !await reader.MyAccounts(userId).AnyAsync(a => a.FinancialAccountId == id, cancellationToken))
            {
                throw Invalid("PaidFromAccountId", "That account wasn't found.");
            }
            category.PaidFromAccountId = model.PaidFromAccountId;
            category.DueDay = model.DueDay;
            category.MonthlyLimit = model.MonthlyLimit is > 0 ? Math.Round(model.MonthlyLimit.Value, 2) : null;
            await context.SaveChangesAsync(cancellationToken);
        }

        public async Task LinkDebtAsync(string userId, int debtId, int financialAccountId, CancellationToken cancellationToken = default)
        {
            var debt = await context.Debts.FirstOrDefaultAsync(d => d.UserId == userId && d.DebtId == debtId, cancellationToken)
                ?? throw Invalid("DebtId", "That debt wasn't found.");
            if (debt.Source != DebtSource.Manual) throw Invalid("DebtId", "That debt already follows a linked account.");
            var account = await reader.MyAccounts(userId).FirstOrDefaultAsync(a => a.FinancialAccountId == financialAccountId && (a.Type == "credit" || a.Type == "loan"), cancellationToken)
                ?? throw Invalid("FinancialAccountId", "That card or loan wasn't found.");

            // Linking the bank already made a debt for this account, with guesses. The one entered by hand replaces it.
            var made = await context.Debts.Where(d => d.UserId == userId && d.FinancialAccountId == financialAccountId && d.DebtId != debtId).ToListAsync(cancellationToken);
            if (made.Any(d => d.DetailsConfirmed && d.IsActive)) throw Invalid("FinancialAccountId", "That account already has its own debt set up. Remove one of them first.");
            context.Debts.RemoveRange(made);
            debt.Source = DebtSource.Linked;
            debt.FinancialAccountId = financialAccountId;
            debt.IsActive = true;
            debt.DetailsConfirmed = true;
            var needsJob = account.Type == "credit" && account.CardJob == null;
            await context.SaveChangesAsync(cancellationToken);
            if (needsJob) await new CardService(context, clock).SetJobAsync(userId, financialAccountId, CardJob.PayingDown, cancellationToken);
            else await reader.PlaceAgainAsync(userId, cancellationToken);
        }

        // ---- months ----

        public async Task<List<MoneyMonthModel>> GetMonthsAsync(string userId, int months, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            months = Math.Clamp(months, 1, 24);
            var now = Today(today);
            await classifier.ClassifyAsync(userId, cancellationToken: cancellationToken);
            var thisMonth = FirstOf(now);
            var from = thisMonth.AddMonths(-(months - 1));
            var end = thisMonth.AddMonths(1);

            var streams = await context.IncomeStreams.Where(s => s.UserId == userId && s.IsActive)
                .Select(s => new StreamInfo(s.IncomeStreamId, s.Name, s.MerchantKey, s.Frequency, s.AnchorDate, s.ExpectedAmount)).ToListAsync(cancellationToken);
            var deposits = await DepositsAsync(userId, from.AddDays(-20), end.AddDays(20), cancellationToken);
            var overrides = (await context.BudgetMonths.Where(b => b.UserId == userId && b.IncomeOverride != null)
                    .Select(b => new { b.Year, b.Month, b.IncomeOverride }).ToListAsync(cancellationToken))
                .ToDictionary(b => new DateOnly(b.Year, b.Month, 1), b => b.IncomeOverride);

            var mine = context.BankTransactions.Where(t => t.RemovedAt == null && t.BudgetDate >= from && t.BudgetDate < end
                && t.FinancialAccount.InstitutionAccessItem.AccessUsers.Any(u => u.User.ExternalUserId == userId));
            var spent = await mine
                .Where(t => t.FinancialAccount.BudgetRole == AccountBudgetRole.Spending && (t.Treatment == Treatment.Spending || t.Treatment == Treatment.Refund))
                .GroupBy(t => new { t.BudgetDate.Year, t.BudgetDate.Month })
                .Select(g => new { g.Key.Year, g.Key.Month, Amount = g.Sum(t => t.Amount) })
                .ToListAsync(cancellationToken);
            var moved = await mine
                .Where(t => t.FinancialAccount.BudgetRole == AccountBudgetRole.Savings && t.Treatment == Treatment.Transfer)
                .GroupBy(t => new { t.BudgetDate.Year, t.BudgetDate.Month })
                .Select(g => new { g.Key.Year, g.Key.Month, Amount = -g.Sum(t => t.Amount) })
                .ToListAsync(cancellationToken);

            // Payments that reached a debt being paid down. A balance moved between debts isn't one.
            var debtAccounts = await new DebtService(context, clock).PaydayDebtAccountsAsync(userId, cancellationToken);
            var payments = await context.BankTransactions
                .Where(t => debtAccounts.Contains(t.FinancialAccountId) && t.RemovedAt == null && !t.Pending && t.Date >= from && t.Date < end
                    && (t.Treatment == Treatment.CardPayment || t.Treatment == Treatment.Transfer))
                .Select(t => new { t.Date, t.Amount }).ToListAsync(cancellationToken);
            // Debts entered by hand have no account, so what was marked paid is the record
            var marked = (await reader.StepsAsync(userId, from, cancellationToken)).Where(s => s.TookOffBalance && s.Payday < end).ToList();

            var result = new List<MoneyMonthModel>();
            for (var m = from; m <= thisMonth; m = m.AddMonths(1))
            {
                var next = m.AddMonths(1);
                // Only what has arrived, so "left over" never includes a paycheck still to come
                var income = overrides.GetValueOrDefault(m) ?? IncomeCalculator.ForMonth(m.Year, m.Month, now, streams, deposits, null).Received;
                var spending = spent.FirstOrDefault(s => s.Year == m.Year && s.Month == m.Month)?.Amount ?? 0;
                var inMonth = payments.Where(p => p.Date >= m && p.Date < next).ToList();
                var debt = Math.Max(0, -inMonth.Sum(p => p.Amount)) + marked.Where(s => s.Payday >= m && s.Payday < next).Sum(s => s.Amount);
                result.Add(new MoneyMonthModel(m.Year, m.Month, income, spending, debt,
                    moved.FirstOrDefault(s => s.Year == m.Year && s.Month == m.Month)?.Amount ?? 0,
                    income - spending - debt,
                    income > 0 ? (int)Math.Round(spending / income * 100, MidpointRounding.AwayFromZero) : null,
                    IsPartial: m == thisMonth && now < next.AddDays(-1)));
            }
            // Months before the first linked transaction would only be rows of zeros
            return result.SkipWhile(r => r is { Income: 0, Spending: 0, DebtPaid: 0 } && (r.Year, r.Month) != (now.Year, now.Month)).ToList();
        }
    }
}
