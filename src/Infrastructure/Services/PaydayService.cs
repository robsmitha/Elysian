using System.Globalization;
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
    /// <summary>Loads one person's accounts, budget and debts and hands them to <see cref="PaydayCalculator"/>. Setup and months are in PaydayService.Setup.cs.</summary>
    public partial class PaydayService(ElysianContext context, ITransactionClassifier classifier, TimeProvider clock) : IPaydayService
    {
        /// <summary>A finished payday stays up this many days, so it can be checked or undone</summary>
        private const int ShowDoneDays = 3;
        /// <summary>A balance older than this is too old to pay from</summary>
        private const int StaleDays = 3;
        /// <summary>A bill this many days past its day with nothing charged is still expected; later than that, it isn't coming</summary>
        private const int LateBillDays = 7;
        /// <summary>A payment marked done and not seen on the card after this many days is worth a look</summary>
        private const int NotSeenDays = 5;
        public const decimal DefaultCushion = 1000;
        private const decimal Cent = 0.005m;

        private static readonly CultureInfo Us = CultureInfo.GetCultureInfo("en-US");
        private readonly PaydayReader reader = new(context);

        private DateOnly Today(DateOnly? fromClient)
        {
            var utc = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            return fromClient is DateOnly d && Math.Abs(d.DayNumber - utc.DayNumber) <= 1 ? d : utc;
        }

        private static DateOnly FirstOf(DateOnly d) => new(d.Year, d.Month, 1);

        public async Task<PaydayModel> GetAsync(string userId, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            var now = Today(today);
            await classifier.ClassifyAsync(userId, cancellationToken: cancellationToken);
            var settings = await EnsureSettingsAsync(userId, now, cancellationToken);
            var debts = await new DebtService(context, clock).PaydayDebtsAsync(userId, now, cancellationToken);
            var setup = await SetupAsync(userId, settings, now, cancellationToken);

            var stream = await reader.MainStreamAsync(userId, cancellationToken);
            if (stream == null) return new PaydayModel(now, null, null, [], null, null, setup);

            var checking = await reader.CheckingAsync(userId, settings, stream, cancellationToken);
            var cards = await reader.MyAccounts(userId).AsNoTracking()
                .Where(a => a.Type == "credit" && a.CardJob == CardJob.PayInFull)
                .OrderBy(a => a.Name).ToListAsync(cancellationToken);

            // The paydays around today
            var around = PaySchedule.Paydays(stream.Frequency, stream.Anchor, now.AddDays(-70), now.AddDays(100)).ToList();
            var last = around.Last(d => d <= now);
            var previous = around.Last(d => d < last);
            var next = around.First(d => d > now);
            var after = around.First(d => d > next);

            var cardIds = cards.Select(c => c.FinancialAccountId).ToList();
            var rows = await context.BankTransactions
                .Where(t => cardIds.Contains(t.FinancialAccountId) && t.RemovedAt == null && t.Date >= previous.AddDays(-1))
                .Select(t => new CardRow(t.FinancialAccountId, t.Date, t.Amount, t.Pending,
                    t.Treatment == Treatment.CardPayment || t.Treatment == Treatment.Transfer))
                .ToListAsync(cancellationToken);
            var steps = await reader.StepsAsync(userId, previous, cancellationToken);
            var doneNow = steps.Where(s => s.Payday == last).ToList();
            var names = debts.Names;
            var inChecking = checking == null ? null : await InCheckingAsync(checking, steps, now, cancellationToken);
            var goals = new GoalService(context, clock);

            // ---- the payday to act on ----
            PaydayPlanModel? current = null;
            List<PaydayStepResult> unpaid = [];
            if (last >= settings.StartDate)
            {
                var pay = await PaycheckAsync(userId, stream, last, now, cancellationToken);
                var bills = await BillsBetweenAsync(userId, checking, now, next, now, cancellationToken);
                var result = Calculate(last, pay, cards.Select(c => OwedAt(c, rows, previous, last)).ToList(), debts.ForMonth(FirstOf(last)),
                    await reader.TargetsAsync(userId, FirstOf(last), cancellationToken), checking,
                    await goals.CommittedForMonthAsync(userId, FirstOf(last), now, cancellationToken),
                    inChecking + (pay.Received ? 0 : pay.Amount), bills, settings, doneNow);
                var allDone = result.Steps.Count > 0 && result.Steps.All(s => s.DoneAt != null);
                if (!allDone || now <= last.AddDays(ShowDoneDays))
                {
                    current = ToModel(result, debts, last, previous, next, pay, bills, allDone, s => Seen(s, last, now, cards, rows, debts));
                    unpaid = result.Steps.Where(s => s.DoneAt == null).ToList();
                }
            }

            // ---- the next one, as it looks so far: as if everything above gets paid ----
            decimal Unpaid(int refId, params PaydayStepKind[] kinds) => unpaid.Where(s => kinds.Contains(s.Kind) && s.RefId == refId).Sum(s => s.Amount);
            var cardModels = new List<PaydayCardModel>();
            var nextCards = new List<PaydayCard>();
            foreach (var c in cards)
            {
                var id = c.FinancialAccountId;
                var balance = Math.Max(0, (c.CurrentBalance ?? 0) - OnTheWay(id, steps, rows, now));
                var since = rows.Where(r => r.AccountId == id && !r.Pending && !r.Movement && r.Date > last).Sum(r => r.Amount);
                var owed = Math.Max(0, balance - Unpaid(id, PaydayStepKind.Card));
                var carried = Carried(owed, since);
                cardModels.Add(new PaydayCardModel(id, Label(c), balance, since, carried,
                    rows.Where(r => r.AccountId == id && r.Pending && !r.Movement).Sum(r => r.Amount), c.BalanceAsOf, IsStale(c, now)));
                nextCards.Add(new PaydayCard(id, Label(c), owed, carried));
            }
            var nextDebts = debts.ForMonth(FirstOf(next));
            nextDebts = nextDebts with
            {
                Debts = nextDebts.Debts.Select(d => d with { Balance = Math.Max(0, d.Balance - Unpaid(d.DebtId, PaydayStepKind.Debt, PaydayStepKind.ExtraDebt)) }).ToList()
            };
            var nextPay = await PaycheckAsync(userId, stream, next, now, cancellationToken);
            // The least checking holds before the next paycheck: what's there, less what's still to pay and the bills due
            var toCome = current is { Received: false } ? current.TakeHome : 0;
            var toPay = unpaid.Where(s => s.Kind != PaydayStepKind.Bills).Sum(s => s.Amount);
            var billsDue = await BillsBetweenAsync(userId, checking, now, next, now, cancellationToken);
            var low = inChecking + toCome - toPay - billsDue;
            var billsAfter = await BillsBetweenAsync(userId, checking, next, after, now, cancellationToken);
            var nextResult = Calculate(next, nextPay, nextCards, nextDebts, await reader.TargetsAsync(userId, FirstOf(next), cancellationToken), checking,
                await goals.CommittedForMonthAsync(userId, FirstOf(next), now, cancellationToken), low + nextPay.Amount, billsAfter, settings, []);

            return new PaydayModel(now, current,
                ToModel(nextResult, debts, next, last, after, nextPay, billsAfter, false, _ => (false, false)),
                cardModels,
                checking == null ? null : new PaydayCheckingModel(checking.FinancialAccountId, Label(checking), checking.CurrentBalance, checking.BalanceAsOf, IsStale(checking, now), settings.Cushion, low,
                    (checking.CurrentBalance - inChecking) ?? 0, toPay, billsDue, toCome),
                debts.ExtraDebtId is int extra ? names.GetValueOrDefault(extra) : null,
                setup);
        }

        private record CardRow(int AccountId, DateOnly Date, decimal Amount, bool Pending, bool Movement);
        private record Paycheck(decimal Amount, bool Received);

        /// <summary>Payments that reached a card from the day before a payday on (some people pay the evening before)</summary>
        private static decimal Paid(List<CardRow> rows, int accountId, DateOnly payday) =>
            -rows.Where(r => r.AccountId == accountId && !r.Pending && r.Movement && r.Amount < 0 && r.Date >= payday.AddDays(-1)).Sum(r => r.Amount);

        /// <summary>Payments marked done that a card doesn't show yet</summary>
        private static decimal OnTheWay(int accountId, List<PaydayStep> steps, List<CardRow> rows, DateOnly now)
        {
            var mine = steps.Where(s => s.Kind == PaydayStepKind.Card && s.RefId == accountId && s.Payday >= now.AddDays(-PaydayReader.InFlightDays)).ToList();
            return mine.Count == 0 ? 0 : Math.Max(0, mine.Sum(s => s.Amount) - Paid(rows, accountId, mine.Min(s => s.Payday)));
        }

        /// <summary>What's owed beyond the charges since the last payday. Under a dollar is rounding, not a balance carried over.</summary>
        private static decimal Carried(decimal owed, decimal charged)
        {
            var carried = owed - Math.Max(0, charged);
            return carried < 1 ? 0 : carried;
        }

        /// <summary>
        /// What a card owed at the end of a payday: today's balance with everything since taken back out. Looking a day or two
        /// later gives the same answer, and charges that post after the payday wait for the next one.
        /// </summary>
        private static PaydayCard OwedAt(FinancialAccount card, List<CardRow> rows, DateOnly previous, DateOnly payday)
        {
            var mine = rows.Where(r => r.AccountId == card.FinancialAccountId && !r.Pending).ToList();
            var chargedAfter = mine.Where(r => r.Date > payday && !(r.Movement && r.Amount < 0)).Sum(r => r.Amount);
            // A payment on the payday itself is the one this step is about
            var paidSince = -mine.Where(r => r.Date >= payday && r.Movement && r.Amount < 0).Sum(r => r.Amount);
            var owed = Math.Max(0, (card.CurrentBalance ?? 0) - chargedAfter + paidSince);
            var charged = mine.Where(r => r.Date > previous && r.Date <= payday && !r.Movement).Sum(r => r.Amount);
            return new PaydayCard(card.FinancialAccountId, Label(card), owed, Carried(owed, charged));
        }

        private static PaydayResult Calculate(DateOnly payday, Paycheck pay, List<PaydayCard> cards, PaydayDebts debts, List<PlannedCategory> targets,
            FinancialAccount? checking, decimal goals, decimal? inChecking, decimal bills, PaydaySettings settings, List<PaydayStep> done) =>
            PaydayCalculator.Calculate(new PaydayInput(
                TakeHome: pay.Amount,
                Nth: debts.Nth(payday),
                PerMonth: debts.PerMonth,
                MonthlyBills: targets.Where(t => checking != null && t.PaidFromAccountId == checking.FinancialAccountId).Sum(t => t.Target),
                Cards: cards,
                Debts: debts.Debts,
                MonthlyGoals: goals,
                ExtraDebtId: debts.ExtraDebtId,
                Checking: inChecking,
                BillsBeforeNext: bills,
                Cushion: settings.Cushion,
                Done: done.Select(s => new PaydayDone(s.Kind, s.RefId, s.Amount, s.DoneAt)).ToList()));

        private static PaydayPlanModel ToModel(PaydayResult result, PaydayDebts debts, DateOnly payday, DateOnly previous, DateOnly next, Paycheck pay, decimal bills, bool allDone,
            Func<PaydayStepResult, (bool LooksPaid, bool NotSeen)> seen)
        {
            string Name(PaydayStepResult s) => s.Name != "" ? s.Name
                : s.Kind is PaydayStepKind.Debt or PaydayStepKind.ExtraDebt ? debts.Names.GetValueOrDefault(s.RefId, "Debt")
                : s.Kind == PaydayStepKind.Card ? "Card" : s.Kind.ToString();

            return new PaydayPlanModel(payday, previous, next, debts.Nth(payday), result.IsExtra, pay.Amount, pay.Received,
                result.Steps.Select(s =>
                {
                    var (looksPaid, notSeen) = seen(s);
                    return new PaydayStepModel(s.Kind, s.RefId, Name(s), s.Amount, s.Short, s.Carried, s.DoneAt != null, s.DoneAt, looksPaid, notSeen);
                }).ToList(),
                allDone, result.HeldBack, result.Low, bills);
        }

        /// <summary>Whether the bank agrees with a step: a payment is there that isn't marked, or is marked and hasn't shown up</summary>
        private static (bool LooksPaid, bool NotSeen) Seen(PaydayStepResult s, DateOnly payday, DateOnly now, List<FinancialAccount> cards, List<CardRow> rows, PaydayDebts debts)
        {
            decimal paid;
            DateTimeOffset? asOf;
            if (s.Kind == PaydayStepKind.Card && cards.FirstOrDefault(c => c.FinancialAccountId == s.RefId) is FinancialAccount card)
            {
                paid = Paid(rows, s.RefId, payday);
                asOf = card.BalanceAsOf;
            }
            else if (s.Kind == PaydayStepKind.Debt && debts.Payments.TryGetValue(s.RefId, out var payments))
            {
                paid = payments.Where(p => p.Date >= payday.AddDays(-1)).Sum(p => p.Amount);
                asOf = debts.AsOf.GetValueOrDefault(s.RefId);
            }
            else
            {
                return (false, false);
            }
            var covers = paid >= s.Amount - Cent;
            if (s.DoneAt == null) return (covers && s.Amount > 0, false);
            // Only a bank that has synced since then can say a payment is missing
            var due = payday.AddDays(NotSeenDays);
            return (false, !covers && now >= due && asOf is DateTimeOffset at && DateOnly.FromDateTime(at.UtcDateTime) >= due);
        }

        private async Task<Paycheck> PaycheckAsync(string userId, StreamInfo stream, DateOnly payday, DateOnly now, CancellationToken cancellationToken)
        {
            if (payday > now) return new Paycheck(stream.ExpectedAmount, false);
            var deposits = await DepositsAsync(userId, payday.AddDays(-20), payday.AddDays(20), cancellationToken);
            var month = IncomeCalculator.ForMonth(payday.Year, payday.Month, now, [stream], deposits, null);
            var match = month.Paychecks.FirstOrDefault(p => p.IncomeStreamId == stream.Id && p.Payday == payday && p.Status == PaycheckStatus.Received);
            return match == null ? new Paycheck(stream.ExpectedAmount, false) : new Paycheck(match.Amount, true);
        }

        private Task<List<Deposit>> DepositsAsync(string userId, DateOnly from, DateOnly to, CancellationToken cancellationToken) =>
            context.BankTransactions
                .Where(t => t.RemovedAt == null && t.BudgetDate >= from && t.BudgetDate <= to && t.Amount < 0 && t.Treatment == Treatment.Income
                    && t.FinancialAccount.InstitutionAccessItem.AccessUsers.Any(u => u.User.ExternalUserId == userId)
                    && (t.FinancialAccount.BudgetRole == AccountBudgetRole.Spending || t.FinancialAccount.BudgetRole == AccountBudgetRole.IncomeOnly))
                .Select(t => new Deposit(t.BankTransactionId, t.BudgetDate, -t.Amount, t.MerchantKey, t.MerchantName ?? t.Name, t.FinancialAccount.Name))
                .ToListAsync(cancellationToken);

        /// <summary>
        /// Checking's balance less payments marked done that haven't left it. The available balance is used when it's lower,
        /// since it already allows for pending charges.
        /// </summary>
        private async Task<decimal?> InCheckingAsync(FinancialAccount checking, List<PaydayStep> steps, DateOnly now, CancellationToken cancellationToken)
        {
            if (checking.CurrentBalance is not decimal posted) return null;
            var balance = checking.AvailableBalance is decimal available ? Math.Min(posted, available) : posted;
            var recent = steps.Where(s => s.Kind != PaydayStepKind.Bills && s.Amount > 0 && s.Payday >= now.AddDays(-PaydayReader.InFlightDays)).ToList();
            if (recent.Count == 0) return balance;

            var from = recent.Min(s => s.Payday).AddDays(-1);
            var countsPending = balance < posted;
            var left = await context.BankTransactions
                .Where(t => t.FinancialAccountId == checking.FinancialAccountId && t.RemovedAt == null && t.Amount > 0 && t.Date >= from && (countsPending || !t.Pending))
                .Select(t => t.Amount).ToListAsync(cancellationToken);
            foreach (var payday in recent.GroupBy(s => s.Payday))
            {
                var open = payday.ToList();
                // A debt's regular and extra payments may have been sent as one
                foreach (var pair in open.Where(s => s.Kind is PaydayStepKind.Debt or PaydayStepKind.ExtraDebt).GroupBy(s => s.RefId).Where(g => g.Count() == 2).ToList())
                {
                    if (left.Remove(pair.Sum(s => s.Amount))) open.RemoveAll(pair.Contains);
                }
                open.RemoveAll(s => left.Remove(s.Amount));
                balance -= open.Sum(s => s.Amount);
            }
            return balance;
        }

        /// <summary>
        /// Bills that should leave checking in [from, to): each category paid from it, at its target less what's been charged
        /// that month. One that's a few days late still counts; one with no due day counts on the last day of its month.
        /// </summary>
        private async Task<decimal> BillsBetweenAsync(string userId, FinancialAccount? checking, DateOnly from, DateOnly to, DateOnly now, CancellationToken cancellationToken)
        {
            if (checking == null) return 0;
            var earliest = from == now ? from.AddDays(-LateBillDays) : from;
            var total = 0m;
            for (var month = FirstOf(earliest); month < to; month = month.AddMonths(1))
            {
                var bills = (await reader.TargetsAsync(userId, month, cancellationToken)).Where(t => t.PaidFromAccountId == checking.FinancialAccountId).ToList();
                if (bills.Count == 0) continue;
                var spent = month <= now ? await reader.SpentAsync(userId, month, cancellationToken) : [];
                var lastDay = DateTime.DaysInMonth(month.Year, month.Month);
                foreach (var b in bills)
                {
                    var due = new DateOnly(month.Year, month.Month, Math.Min(b.DueDay ?? lastDay, lastDay));
                    if (due >= earliest && due < to) total += Math.Max(0, b.Target - spent.GetValueOrDefault(b.CategoryId));
                }
            }
            return total;
        }

        private static bool IsStale(FinancialAccount a, DateOnly now) =>
            a.BalanceAsOf is not DateTimeOffset at || DateOnly.FromDateTime(at.UtcDateTime) < now.AddDays(-StaleDays);

        private static string Label(FinancialAccount a) => a.Mask != null ? $"{a.Name} ••{a.Mask}" : a.Name;

        // ---- marking steps ----

        public async Task<PaydayModel> SetStepAsync(string userId, PaydayStepSave save, DateOnly? today = null, CancellationToken cancellationToken = default)
        {
            var now = Today(today);
            var model = await GetAsync(userId, today, cancellationToken);
            var existing = await context.PaydaySteps.FirstOrDefaultAsync(s => s.UserId == userId && s.Payday == save.Payday && s.Kind == save.Kind && s.RefId == save.RefId, cancellationToken);
            // A second tap, or another tab, already did it
            if (save.Done == (existing != null)) return model;
            if (model.Current?.Payday != save.Payday) throw Invalid("Payday", "That payday is over. Reload the page to see the current one.");

            var debt = save.Kind is PaydayStepKind.Debt or PaydayStepKind.ExtraDebt
                ? await context.Debts.FirstOrDefaultAsync(d => d.UserId == userId && d.DebtId == save.RefId, cancellationToken) : null;
            if (existing != null)
            {
                if (existing.TookOffBalance && debt is { Source: DebtSource.Manual }) debt.Balance += existing.Amount;
                context.PaydaySteps.Remove(existing);
            }
            else
            {
                var step = model.Current.Steps.FirstOrDefault(s => s.Kind == save.Kind && s.RefId == save.RefId)
                    ?? throw Invalid("Kind", "That step isn't part of this payday anymore. Reload the page.");
                // The person pays what they read, so only that amount can be recorded
                if (Math.Abs(step.Amount - save.Amount) > Cent) throw Invalid("Amount", $"That amount changed to {step.Amount.ToString("C2", Us)} since the page loaded. Check it, then mark it again.");
                // No bank reports a hand-entered debt's balance, so the payment comes off it here
                var takesOff = debt is { Source: DebtSource.Manual };
                if (takesOff)
                {
                    debt!.Balance = Math.Max(0, debt.Balance - step.Amount);
                    debt.BalanceAsOf = now;
                }
                context.PaydaySteps.Add(new PaydayStep
                {
                    UserId = userId,
                    Payday = save.Payday,
                    Kind = save.Kind,
                    RefId = save.RefId,
                    Amount = step.Amount,
                    DoneAt = clock.GetUtcNow(),
                    TookOffBalance = takesOff,
                });
            }
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another tab marked it first. The save is one transaction, so the balance wasn't changed twice.
                context.ChangeTracker.Clear();
            }
            return await GetAsync(userId, today, cancellationToken);
        }

        private static CustomValidationException Invalid(string field, string message) =>
            new([new FluentValidation.Results.ValidationFailure(field, message)]);
    }
}
