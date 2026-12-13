using Elysian.Application.Exceptions;
using Elysian.Application.Features.Financial.Budgeting;
using Elysian.Application.Features.Financial.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Services
{
    public class CardService(ElysianContext context, TimeProvider clock) : ICardService
    {
        public const int MaxHistoryMonths = 24;

        private DateOnly Today(DateOnly? fromClient)
        {
            var utc = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            return fromClient is DateOnly d && Math.Abs(d.DayNumber - utc.DayNumber) <= 1 ? d : utc;
        }

        private static DateOnly FirstOf(DateOnly d) => new(d.Year, d.Month, 1);

        private IQueryable<Domain.Data.FinancialAccount> MyCards(string userId) =>
            context.FinancialAccounts.Where(a => a.Type == "credit" && a.InstitutionAccessItem.RemovedAt == null
                && a.InstitutionAccessItem.AccessUsers.Any(u => u.User.ExternalUserId == userId));

        public async Task<CardFlowModel> GetFlowAsync(string userId, DateOnly? month = null, int historyMonths = 5, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            var now = Today(today);
            var thisMonth = FirstOf(now);
            var selected = FirstOf(month ?? now);
            if (selected > thisMonth || selected < thisMonth.AddYears(-5)) throw Invalid("Month", "Pick this month or an earlier one.");
            historyMonths = Math.Clamp(historyMonths, 0, MaxHistoryMonths);
            var from = selected.AddMonths(-historyMonths);

            var cards = await MyCards(userId)
                .Select(a => new { a.FinancialAccountId, a.Name, a.Mask, a.CardJob, a.CurrentBalance, a.BalanceAsOf, a.InstitutionAccessItem.InstitutionName })
                .OrderBy(a => a.Name)
                .ToListAsync(cancellationToken);
            var ids = cards.Select(c => c.FinancialAccountId).ToList();

            // Posted transactions only, by posted date: these are what moved the balance the bank reports
            var rows = await context.BankTransactions
                .Where(t => ids.Contains(t.FinancialAccountId) && t.RemovedAt == null && !t.Pending && t.Date >= from)
                .Select(t => new
                {
                    t.FinancialAccountId, t.Date, t.Amount, t.Treatment, t.PfcPrimary, t.PfcDetailed, t.Name,
                    Merchant = t.MerchantName ?? t.Name,
                    Category = t.Category != null ? t.Category.Name : null,
                })
                .ToListAsync(cancellationToken);
            var all = rows.Select(r => new { r.FinancialAccountId, r.Merchant, r.Category, T = new CardTransaction(r.Date, r.Amount, r.Treatment, r.PfcPrimary, r.PfcDetailed, r.Name) }).ToList();

            var next = selected.AddMonths(1);
            var lines = new List<CardFlowLineModel>();
            foreach (var c in cards)
            {
                var mine = all.Where(r => r.FinancialAccountId == c.FinancialAccountId).ToList();
                var inMonth = mine.Where(r => r.T.Date >= selected && r.T.Date < next).ToList();
                var flow = CardMath.Flow(inMonth.Select(r => r.T));
                var balance = Math.Max(0, c.CurrentBalance ?? 0);
                // Today's balance less everything posted since the month began
                var start = balance - mine.Where(r => r.T.Date >= selected).Sum(r => r.T.Amount);

                var flags = new List<string>();
                if (c.CardJob == CardJob.PayingDown && flow.Charges > 0) flags.Add("charges_on_paying_down");
                if (c.CardJob == CardJob.PayInFull && flow.Interest > 0) flags.Add("carried_a_balance");

                var purchases = inMonth.Where(r => r.T.Amount > 0 && r.T.Treatment is not (Treatment.CardPayment or Treatment.Transfer) && !CardMath.IsInterest(r.T)).ToList();
                lines.Add(new CardFlowLineModel(c.FinancialAccountId, c.Name, c.Mask != null ? $"{c.InstitutionName} ••{c.Mask}" : c.InstitutionName, c.CardJob,
                    balance, start, flow.Charges, flow.ChargeCount, flow.Interest, flow.Payments, flow.TransferredIn, flow.Change, flags,
                    Top(purchases.Select(p => (p.Category ?? "Uncategorized", p.T.Amount))),
                    Top(purchases.Select(p => (p.Merchant, p.T.Amount)))));
            }

            CardFlowTotalsModel Totals(DateOnly m)
            {
                var end = m.AddMonths(1);
                var flow = CardMath.Flow(all.Where(r => r.T.Date >= m && r.T.Date < end).Select(r => r.T));
                var split = CardMath.Split(flow);
                return new CardFlowTotalsModel(m, flow.Charges, flow.Interest, flow.Payments, flow.TransferredIn, split.Paid, split.Paydown, flow.Change);
            }

            var history = Enumerable.Range(0, historyMonths).Select(i => Totals(from.AddMonths(i))).ToList();
            var asOf = cards.Max(c => c.BalanceAsOf);
            return new CardFlowModel(selected, selected == thisMonth, lines, Totals(selected), history, asOf);
        }

        private static List<CardUseModel> Top(IEnumerable<(string Name, decimal Amount)> items) => items
            .GroupBy(i => i.Name)
            .Select(g => new CardUseModel(g.Key, g.Sum(i => i.Amount), g.Count()))
            .OrderByDescending(u => u.Amount).Take(3).ToList();

        public async Task SetJobAsync(string userId, int financialAccountId, CardJob? job, CancellationToken cancellationToken = default)
        {
            var card = await MyCards(userId).FirstOrDefaultAsync(a => a.FinancialAccountId == financialAccountId, cancellationToken)
                ?? throw Invalid("FinancialAccountId", "That card wasn't found.");
            if (card.CardJob == job) return;
            card.CardJob = job;
            await context.SaveChangesAsync(cancellationToken);
            // Interest on a card being paid down is part of the debt; on any other card it's a fee that was spent
            await new PaydayReader(context).PlaceAgainAsync(userId, cancellationToken);
        }

        private static CustomValidationException Invalid(string field, string message) =>
            new([new FluentValidation.Results.ValidationFailure(field, message)]);
    }
}
