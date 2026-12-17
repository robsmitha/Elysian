using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// What a web query mustn't hold, for <see cref="WebQueryCheck"/>: names and notes from the person's own data (two or
    /// more words, so a single word like a bank or a shop someone also asks about as a company isn't refused), and current
    /// members of Congress. The drawer's search_web and a topic's searches use the same lists.
    /// </summary>
    public static class WebPrivateNames
    {
        public static async Task<(List<string> Terms, List<string> Members)> LoadAsync(ElysianContext context, string userId, CancellationToken ct)
        {
            var terms = new List<string>();
            var accounts = await context.FinancialAccounts
                .Where(a => a.InstitutionAccessItem.AccessUsers.Any(u => u.User.ExternalUserId == userId))
                .Select(a => new { a.Name, a.OfficialName }).ToListAsync(ct);
            terms.AddRange(accounts.SelectMany(a => new[] { a.Name, a.OfficialName ?? "" }));
            terms.AddRange(await context.SavingsGoals.Where(g => g.UserId == userId).Select(g => g.Name).ToListAsync(ct));
            terms.AddRange(await context.Debts.Where(d => d.UserId == userId).Select(d => d.Name).ToListAsync(ct));
            terms.AddRange(await context.FinancialCategories.Where(c => c.UserId == userId).Select(c => c.Name).ToListAsync(ct));
            // The 500 notes written most recently
            terms.AddRange(await context.BankTransactions
                .Where(t => t.RemovedAt == null && t.FinancialAccount.InstitutionAccessItem.AccessUsers.Any(u => u.User.ExternalUserId == userId))
                .Where(t => t.Notes != null && t.Notes != "").GroupBy(t => t.Notes!)
                .OrderByDescending(g => g.Max(t => t.BudgetDate)).Select(g => g.Key).Take(500).ToListAsync(ct));
            var members = await context.CongressMembers.Where(m => m.Current)
                .Select(m => new { m.FirstName, m.LastName, m.Nickname }).ToListAsync(ct);
            var names = members.SelectMany(m => new[] { $"{m.FirstName} {m.LastName}", m.Nickname is { Length: > 0 } n ? $"{n} {m.LastName}" : "" })
                .Where(n => n.Trim().Contains(' ')).Distinct().ToList();
            return ([.. terms.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct()], names);
        }
    }
}
