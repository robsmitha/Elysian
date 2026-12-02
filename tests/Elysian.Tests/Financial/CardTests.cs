using Elysian.Application.Exceptions;
using Elysian.Application.Features.Financial.Budgeting;
using Elysian.Application.Features.Financial.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Services;
using static Elysian.Tests.Financial.PlaidTestKit;

namespace Elysian.Tests.Financial
{
    /// <summary>"Did my debt actually go down?" (docs/agent-first-plan.md §3, Cards)</summary>
    public class CardMathTests
    {
        private static readonly DateOnly Day = new(2026, 11, 10);

        private static CardTransaction T(decimal amount, Treatment treatment, string? pfc = null, string name = "x") => new(Day, amount, treatment, pfc, null, name);

        [Fact]
        public void A_month_splits_into_charges_interest_and_payments()
        {
            var flow = CardMath.Flow(
            [
                T(900, Treatment.Spending), T(350, Treatment.Spending), T(-50, Treatment.Refund),
                T(210, Treatment.Spending, "BANK_FEES"), T(-1500, Treatment.CardPayment),
            ]);

            Assert.Equal((1200m, 2, 210m, 1500m, 0m), (flow.Charges, flow.ChargeCount, flow.Interest, flow.Payments, flow.TransferredIn));
            // 1,200 + 210 − 1,500: the balance fell $90
            Assert.Equal(-90m, flow.Change);
        }

        [Fact]
        public void Interest_is_found_by_name_when_the_bank_gives_no_category()
        {
            Assert.True(CardMath.IsInterest(T(42.10m, Treatment.Spending, null, "INTEREST CHARGE ON PURCHASES")));
            Assert.False(CardMath.IsInterest(T(42.10m, Treatment.Spending, null, "COSTCO WHSE")));
            // A payment is never interest, whatever it's called
            Assert.False(CardMath.IsInterest(T(42.10m, Treatment.CardPayment, "BANK_FEES")));
        }

        [Fact]
        public void A_big_payment_that_mostly_covered_new_charges_is_a_small_paydown()
        {
            // The page's "typical month before": $4,500 paid, $3,950 charged, $375 interest
            var split = CardMath.Split(new CardFlow(3950, 375, 4500, 0, 40));

            Assert.Equal((4500m, 3950m, 375m, 175m), (split.Paid, split.CoveredCharges, split.Interest, split.Paydown));
        }

        [Fact]
        public void A_balance_moved_between_cards_is_not_a_payment()
        {
            // $8,600 leaves one card and lands on another: nothing was paid from outside
            var amex = CardMath.Flow([T(-8600, Treatment.Transfer)]);
            var transfer = CardMath.Flow([T(8600, Treatment.Transfer)]);

            var split = CardMath.Split(amex + transfer);

            Assert.Equal((0m, 0m), (split.Paid, split.Paydown));
            Assert.Equal((-8600m, 8600m), (amex.Change, transfer.Change));
        }

        [Fact]
        public void Spending_more_than_was_paid_is_a_negative_paydown()
        {
            Assert.Equal(-300m, CardMath.Split(new CardFlow(1200, 100, 1000, 0, 5)).Paydown);
        }
    }

    public sealed class CardServiceTests : IDisposable
    {
        private readonly TestHost host = new();
        private readonly FakeClock clock = new(new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero));
        private readonly CardService service;
        private readonly FinancialAccount amex;
        private readonly FinancialAccount boa;
        private readonly FinancialAccount checking;
        private long nextId = 1;

        public CardServiceTests()
        {
            var item = SeedBank(host, Protector(Settings())).Item;
            amex = new FinancialAccount { PlaidAccountId = "amex", Name = "Blue Cash", Mask = "2210", Type = "credit", Subtype = "credit card", CurrentBalance = 400, InstitutionAccessItemId = item.InstitutionAccessItemId };
            boa = new FinancialAccount { PlaidAccountId = "boa", Name = "Cash Rewards", Mask = "4410", Type = "credit", Subtype = "credit card", CurrentBalance = 5150, InstitutionAccessItemId = item.InstitutionAccessItemId };
            checking = new FinancialAccount { PlaidAccountId = "chk", Name = "Checking", Type = "depository", Subtype = "checking", CurrentBalance = 900, InstitutionAccessItemId = item.InstitutionAccessItemId };
            host.Context.FinancialAccounts.AddRange(amex, boa, checking);
            host.Context.SaveChanges();
            service = new CardService(host.Context, clock);
        }

        public void Dispose() => host.Dispose();

        private void Add(FinancialAccount account, DateOnly date, decimal amount, Treatment treatment, string name = "x", string? pfc = null, bool pending = false)
        {
            host.Context.BankTransactions.Add(new BankTransaction
            {
                PlaidTransactionId = $"t{nextId++}",
                FinancialAccountId = account.FinancialAccountId,
                Amount = amount,
                Name = name,
                MerchantName = name,
                MerchantKey = name.ToLowerInvariant(),
                PfcPrimary = pfc,
                Date = date,
                BudgetDate = date,
                Pending = pending,
                Treatment = treatment,
                TreatmentSource = ClassificationSource.User,
            });
        }

        private void November()
        {
            // Bank of America in November: insurance and Costco, interest, and a $1,500 payment
            Add(boa, new DateOnly(2026, 11, 2), 900, Treatment.Spending, "Health Insurance");
            Add(boa, new DateOnly(2026, 11, 14), 350, Treatment.Spending, "Costco");
            Add(boa, new DateOnly(2026, 11, 20), 210, Treatment.Spending, "INTEREST CHARGE", "BANK_FEES");
            Add(boa, new DateOnly(2026, 11, 25), -1500, Treatment.CardPayment);
            // The other side of that payment in checking is not a card transaction
            Add(checking, new DateOnly(2026, 11, 25), 1500, Treatment.CardPayment);
            // December so far: one more charge, and one still pending
            Add(boa, new DateOnly(2026, 12, 2), 900, Treatment.Spending, "Health Insurance");
            Add(boa, new DateOnly(2026, 12, 9), 80, Treatment.Spending, "Costco", pending: true);
            host.Context.SaveChanges();
        }

        [Fact]
        public async Task A_month_shows_each_cards_charges_interest_payments_and_change()
        {
            November();

            var flow = await service.GetFlowAsync(Me, new DateOnly(2026, 11, 1));

            Assert.False(flow.IsPartial);
            Assert.Equal(2, flow.Cards.Count);
            var card = flow.Cards.Single(c => c.FinancialAccountId == boa.FinancialAccountId);
            Assert.Equal((1250m, 2, 210m, 1500m, -40m), (card.Charges, card.ChargeCount, card.Interest, card.Payments, card.Change));
            // Today's 5,150 less December's posted 900 and November's −40: the month started at 4,290
            Assert.Equal((5150m, 4290m), (card.Balance, card.StartBalance));
            Assert.Equal("Bank of Testing ••4410", card.Detail);
            Assert.Equal(["Health Insurance", "Costco"], card.TopMerchants.Select(m => m.Name));
            // $1,500 paid; $1,250 covered charges, $210 was interest, $40 came off the debt
            Assert.Equal((1500m, 1250m, 210m, 40m), (flow.Totals.Paid, flow.Totals.Charges, flow.Totals.Interest, flow.Totals.Paydown));
        }

        [Fact]
        public async Task The_current_month_is_partial_and_leaves_pending_charges_out()
        {
            November();

            var flow = await service.GetFlowAsync(Me);

            Assert.True(flow.IsPartial);
            Assert.Equal(new DateOnly(2026, 12, 1), flow.Month);
            Assert.Equal(900m, flow.Totals.Charges);
            // History is the five months before, oldest first, ending with November
            Assert.Equal(5, flow.History.Count);
            Assert.Equal((new DateOnly(2026, 11, 1), 40m), (flow.History[^1].Month, flow.History[^1].Paydown));
            Assert.Equal(0m, flow.History[0].Paid);
        }

        [Fact]
        public async Task A_cards_job_decides_what_gets_flagged()
        {
            November();
            // No job: nothing is flagged
            Assert.All((await service.GetFlowAsync(Me, new DateOnly(2026, 11, 1))).Cards, c => Assert.Empty(c.Flags));

            await service.SetJobAsync(Me, boa.FinancialAccountId, CardJob.PayingDown);
            var payingDown = (await service.GetFlowAsync(Me, new DateOnly(2026, 11, 1))).Cards.Single(c => c.FinancialAccountId == boa.FinancialAccountId);
            await service.SetJobAsync(Me, boa.FinancialAccountId, CardJob.PayInFull);
            var payInFull = (await service.GetFlowAsync(Me, new DateOnly(2026, 11, 1))).Cards.Single(c => c.FinancialAccountId == boa.FinancialAccountId);

            Assert.Equal((CardJob.PayingDown, "charges_on_paying_down"), (payingDown.Job, Assert.Single(payingDown.Flags)));
            // A pay-in-full card that was charged interest carried a balance
            Assert.Equal((CardJob.PayInFull, "carried_a_balance"), (payInFull.Job, Assert.Single(payInFull.Flags)));

            await service.SetJobAsync(Me, boa.FinancialAccountId, null);
            Assert.Null(host.Context.FinancialAccounts.Single(a => a.FinancialAccountId == boa.FinancialAccountId).CardJob);
        }

        [Fact]
        public async Task Only_this_persons_credit_cards_can_be_given_a_job()
        {
            await Assert.ThrowsAsync<CustomValidationException>(() => service.SetJobAsync(Me, checking.FinancialAccountId, CardJob.PayInFull));
            await Assert.ThrowsAsync<CustomValidationException>(() => service.SetJobAsync("someone-else", boa.FinancialAccountId, CardJob.PayInFull));
            Assert.Empty((await service.GetFlowAsync("someone-else")).Cards);
        }

        [Fact]
        public async Task Plan_history_reports_net_paydown_next_to_the_payments_found()
        {
            var debts = new DebtService(host.Context, clock);
            clock.Now = new DateTimeOffset(2026, 11, 1, 15, 0, 0, TimeSpan.Zero);
            boa.CurrentBalance = 4290;
            host.Context.SaveChanges();
            foreach (var d in (await debts.GetPlanAsync(Me)).Debts)
            {
                d.Apr = 24;
                d.MinimumPayment = 50;
                d.IsActive = d.FinancialAccountId == boa.FinancialAccountId;
                await debts.SaveDebtAsync(Me, d);
            }
            await debts.SavePlanAsync(Me, new SaveDebtPlanModel(1000, DebtStrategy.Avalanche, null));
            November();
            boa.CurrentBalance = 5150;
            host.Context.SaveChanges();
            clock.Now = new DateTimeOffset(2026, 12, 10, 15, 0, 0, TimeSpan.Zero);

            var november = (await debts.GetPlanAsync(Me)).History[0];

            // $1,500 reached the card, more than the plan's $1,000, so the old check sees no shortfall
            Assert.Equal((1500m, (decimal?)null), (november.PaymentsFound, november.PaymentShortfall));
            // But $1,250 was new charges and $210 interest: only $40 came off. The plan meant 1,000 − 85.80 interest.
            Assert.Equal((1250m, 210m, 40m, 914.20m, 874.20m), (november.NewCharges, november.Interest, november.NetPaydown, november.PlannedPaydown, november.NetShortfall!.Value));
        }
    }
}
