using Elysian.Application.Features.Financial.Models;

namespace Elysian.Application.Interfaces
{
    /// <summary>The payday plan for one person (robsmitha.com docs/payday-plan.md): what to pay each payday, and how it's set up.</summary>
    public interface IPaydayService
    {
        /// <summary>The payday to act on, the next one so far, the spending cards and checking. The first call puts the person on the payday plan.</summary>
        Task<PaydayModel> GetAsync(string userId, DateOnly? today = null, CancellationToken cancellationToken = default);
        /// <summary>
        /// Marks a step done, keeping its amount, or takes the mark off. Refuses when the amount isn't the one the step has
        /// now, so nobody records a number they didn't see.
        /// </summary>
        Task<PaydayModel> SetStepAsync(string userId, PaydayStepSave save, DateOnly? today = null, CancellationToken cancellationToken = default);
        Task<PaydaySettingsModel> GetSettingsAsync(string userId, int year, int month, DateOnly? today = null, CancellationToken cancellationToken = default);
        Task SaveSettingsAsync(string userId, SavePaydaySettingsModel model, DateOnly? today = null, CancellationToken cancellationToken = default);
        /// <summary>Which account pays for a category, the day it's due, and its hard limit</summary>
        Task SaveCategoryPlanAsync(string userId, CategoryPlanModel model, CancellationToken cancellationToken = default);
        /// <summary>A debt entered by hand now follows a linked account. Its rate, payment and dates stay.</summary>
        Task LinkDebtAsync(string userId, int debtId, int financialAccountId, CancellationToken cancellationToken = default);
        /// <summary>Income, spending, debt payments and what was left, month by month, oldest first</summary>
        Task<List<MoneyMonthModel>> GetMonthsAsync(string userId, int months, DateOnly? today = null, CancellationToken cancellationToken = default);
    }
}
