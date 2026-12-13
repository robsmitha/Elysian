using Elysian.Application.Features.Financial.Models;

namespace Elysian.Application.Interfaces
{
    /// <summary>Debts and the payoff plan for one person (Phase 4).</summary>
    public interface IDebtService
    {
        /// <summary>Debts (linked cards and loans are added automatically), both strategies, the chosen schedule, an optional what-if, and plan vs. actual</summary>
        Task<DebtPlanModel> GetPlanAsync(string userId, decimal extra = 0, DateOnly? today = null, CancellationToken cancellationToken = default,
            // On the payday plan: what if this debt's monthly payment were this instead. Saves nothing.
            int? tryDebtId = null, decimal? tryPayment = null);
        /// <summary>Edits APR, minimum, due day and promo terms (and balance for manual debts), or adds a manual debt</summary>
        Task<DebtModel> SaveDebtAsync(string userId, DebtModel model, CancellationToken cancellationToken = default);
        /// <summary>Deletes a manual debt, or leaves a linked one out of the plan</summary>
        Task RemoveDebtAsync(string userId, int debtId, CancellationToken cancellationToken = default);
        /// <summary>Saves the monthly amount and order, and freezes a new baseline schedule from today's balances</summary>
        Task SavePlanAsync(string userId, SaveDebtPlanModel model, DateOnly? today = null, CancellationToken cancellationToken = default);
        /// <summary>Sets a debt's start month, deadline, planned payment and expected charges, and freezes a new baseline when a plan exists</summary>
        Task<DebtModel> SavePayoffSettingsAsync(string userId, DebtPayoffSettingsModel model, DateOnly? today = null, CancellationToken cancellationToken = default);
        /// <summary>Adds or changes a dated one-off payment, and freezes a new baseline when a plan exists</summary>
        Task<DebtPaymentModel> SavePaymentAsync(string userId, DebtPaymentModel model, DateOnly? today = null, CancellationToken cancellationToken = default);
        Task RemovePaymentAsync(string userId, int debtPlanPaymentId, DateOnly? today = null, CancellationToken cancellationToken = default);
        /// <summary>Freezes a new baseline from today's balances and settings, when a plan exists</summary>
        Task RefreshBaselineAsync(string userId, DateOnly? today = null, CancellationToken cancellationToken = default);
        /// <summary>A what-if on the saved plan. Writes nothing.</summary>
        Task<SimulateDebtPlanResult> SimulateAsync(string userId, SimulateDebtPlanModel model, DateOnly? today = null, CancellationToken cancellationToken = default);
        /// <summary>What the plan takes out of a month before budgeting: the monthly amount, planned payments and that month's dated payments</summary>
        Task<decimal> CommittedForMonthAsync(string userId, DateOnly month, DateOnly today, CancellationToken cancellationToken = default);
    }
}
