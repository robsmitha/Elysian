using Elysian.Application.Exceptions;
using Elysian.Application.Features.Financial.Budgeting;
using Elysian.Application.Features.Financial.Categories;
using Elysian.Application.Features.Financial.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Assistant;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using static Elysian.Tests.Financial.PlaidTestKit;

namespace Elysian.Tests.Financial
{
    /// <summary>
    /// The plan paycheck by paycheck (robsmitha.com docs/paycheck-plan.md §2, §3), on the scenario the plan was drawn
    /// from: Bank of America cleared on paydays while it still takes $1,250 a month of insurance and Costco, then a
    /// $14,100 balance transfer at 0% paid $750 a month from February before the rate ends on Sep 30, 2028.
    /// </summary>
    public class PaycheckCalculatorTests
    {
        private static readonly DateOnly Today = new(2026, 12, 1);
        private static readonly DateOnly Sep30 = new(2028, 9, 30);
        private const decimal TakeHome = 4200;
        // Mortgage 1,850, utilities 240, phone 150, car 260, subscriptions 60, health insurance 900, Costco 350
        private const decimal Bills = 3810;

        private static List<Payday> Paydays(int count = 70) =>
            Enumerable.Range(0, count).Select(i => new Payday(new DateOnly(2026, 12, 3).AddDays(14 * i), TakeHome)).ToList();

        private static DebtInput Boa(decimal charges = 1250) => new(1, "Bank of America", 5000, 24.99m, 100, ExpectedCharges: charges);

        private static DebtInput Transfer(decimal payment = 750) =>
            new(2, "Balance transfer", 14100, 26, 141, 0, Sep30, StartMonth: new DateOnly(2027, 2, 1), PayoffBy: Sep30, PlannedPayment: payment);

        private static List<DatedPayment> BoaPayments(decimal jan14) =>
        [
            new(1, new DateOnly(2026, 12, 3), 2500),
            new(1, new DateOnly(2026, 12, 17), 1000),
            new(1, new DateOnly(2026, 12, 31), 2500),
            new(1, new DateOnly(2027, 1, 14), jan14),
        ];

        private static PaycheckResult Plan(decimal transfer = 750, decimal jan14 = 1700) =>
            PaycheckCalculator.Calculate(Paydays(), Today, [Boa(), Transfer(transfer)], BoaPayments(jan14), 0, DebtStrategy.Avalanche, null, Bills);

        private static PaycheckRow On(PaycheckResult r, int year, int month, int day) => r.Rows.Single(x => x.Date == new DateOnly(year, month, day));

        [Fact]
        public void Payoff_paychecks_carry_their_payments_and_half_the_bills_less_the_cards_charges()
        {
            var r = Plan();

            // December 3: $2,500 to Bank of America, half the transfer's $141 minimum, and half of $3,810 − $1,250
            var dec3 = On(r, 2026, 12, 3);
            Assert.Equal(("payoff", 2570.50m, 1280m, 349.50m), (dec3.Phase, dec3.ToDebt, dec3.Bills, dec3.Left));
            Assert.Equal(1250m, dec3.Lines.Single(l => l.DebtId == 1).Charges);
            // December 31 is December's third paycheck: its $2,500 and nothing else
            var dec31 = On(r, 2026, 12, 31);
            Assert.True(dec31.Extra);
            Assert.Equal((2500m, 0m, 1700m), (dec31.ToDebt, dec31.Bills, dec31.Left));
            Assert.Contains("Extra paycheck this month", dec31.Notes);
        }

        [Fact]
        public void Bank_of_America_is_under_control_on_January_14_with_a_credit_left()
        {
            var r = Plan();

            Assert.Equal(new DateOnly(2027, 1, 14), r.ClearedOn[1]);
            var milestone = r.Milestones.Single(m => m.Kind == "cleared" && m.DebtId == 1);
            Assert.Equal("Bank of America is under control", milestone.Title);
            Assert.Contains("From February, each paycheck leaves $1,920 to spend.", milestone.Text);
            // 1,700 was more than it needed: the rest stays as a credit
            Assert.Contains(On(r, 2027, 1, 14).Notes, n => n.Contains("more than Bank of America needs"));
            // The monthly engine pays it off the same month
            Assert.Equal(new DateOnly(2027, 1, 1), r.Payoff.PaidOff[1]);
        }

        [Fact]
        public void From_February_each_paycheck_is_375_to_debt_1905_to_bills_and_1920_to_spend()
        {
            var r = Plan();

            Assert.NotNull(r.Steady);
            Assert.Equal(("steady", 375m, 1905m, 1920m), (r.Steady!.Phase, r.Steady.ToDebt, r.Steady.Bills, r.Steady.Left));
            var feb11 = On(r, 2027, 2, 11);
            Assert.Equal((375m, 1905m, 1920m), (feb11.ToDebt, feb11.Bills, feb11.Left));
            // July 2027 has three paydays (1, 15, 29): the third carries nothing
            var jul29 = On(r, 2027, 7, 29);
            Assert.True(jul29.Extra);
            Assert.Equal((0m, 0m, TakeHome), (jul29.ToDebt, jul29.Bills, jul29.Left));
            Assert.DoesNotContain(r.Rows, x => x.Left < 0);
        }

        [Fact]
        public void The_transfer_is_paid_off_in_August_2028_before_the_0_percent_ends()
        {
            var r = Plan();

            // 14,100 less two $141 minimums, then $750 a month: 18 payments of $750 and $318 in August 2028
            Assert.Equal(new DateOnly(2028, 8, 1), r.Payoff.PaidOff[2]);
            var debtFree = r.Milestones.Single(m => m.Kind == "debtfree");
            Assert.Equal((2028, 8), (debtFree.After.Year, debtFree.After.Month));
            Assert.Contains(r.Rows.Single(x => x.Date == debtFree.After).Notes, n => n == "Last debt payment");
            Assert.Contains(r.Milestones, m => m.Kind == "halfway" && m.DebtId == 2);
            Assert.DoesNotContain(r.Milestones, m => m.Warning);
            // Debt-free: half the bills and nothing to debt
            Assert.NotNull(r.Free);
            Assert.Equal(("free", 0m, 1905m, 2295m), (r.Free!.Phase, r.Free.ToDebt, r.Free.Bills, r.Free.Left));
            Assert.Equal(r.Free, r.Rows[^1]);
        }

        [Fact]
        public void Too_little_to_the_transfer_warns_before_the_0_percent_ends()
        {
            var r = Plan(transfer: 600);

            var warning = Assert.Single(r.Milestones, m => m.Warning);
            Assert.Equal("promo", warning.Kind);
            Assert.Equal("Balance transfer’s deadline passes", warning.Title);
            Assert.True(warning.After <= Sep30);
            Assert.Null(r.Milestones.FirstOrDefault(m => m.Kind == "debtfree" && m.After <= Sep30));
        }

        [Fact]
        public void A_last_payment_that_leaves_the_card_owing_says_so()
        {
            var r = Plan(jan14: 1000);

            // 1,611.50 owed in January before the $1,000; nothing monthly is set to clear the rest
            Assert.Contains(On(r, 2027, 1, 14).Notes, n => n.StartsWith("Bank of America still owes $") && n.EndsWith("Add it to a payment to clear it."));
            Assert.Null(r.ClearedOn[1]);
            Assert.True(r.Payoff.Summary.NeverPaysOff);
            Assert.DoesNotContain(r.Milestones, m => m.Kind == "debtfree");
        }

        [Fact]
        public void A_month_payment_lands_on_the_months_two_regular_paydays()
        {
            // No dated payments: a $1,000 monthly amount, December's paydays are the 3rd, 17th and 31st
            var r = PaycheckCalculator.Calculate(Paydays(10), Today, [new DebtInput(1, "Card", 3000, 20, 50)], [], 1000, DebtStrategy.Avalanche, null, 2000);

            Assert.Equal((500m, 500m, 0m), (On(r, 2026, 12, 3).ToDebt, On(r, 2026, 12, 17).ToDebt, On(r, 2026, 12, 31).ToDebt));
            Assert.All(r.Rows.Where(x => x.Phase != "free"), x => Assert.Equal("steady", x.Phase));
            Assert.Equal(new DateOnly(2027, 3, 1), r.Payoff.PaidOff[1]);
        }

        [Fact]
        public void No_paydays_means_no_rows()
        {
            var r = PaycheckCalculator.Calculate([], Today, [Boa(), Transfer()], BoaPayments(1700), 0, DebtStrategy.Avalanche, null, Bills);

            Assert.Empty(r.Rows);
            Assert.Null(r.Steady);
            Assert.Equal(new DateOnly(2028, 8, 1), r.Payoff.Summary.DebtFreeMonth);
        }
    }

    /// <summary>Build a plan's service: reading the saved plan, previewing an edited one, saving it as a draft and undoing it</summary>
    public sealed class PaycheckPlannerTests : IDisposable
    {
        private const string Other = "other-swa-id";
        private readonly TestHost host = new();
        private readonly FakeClock clock = new(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));
        private static readonly DateOnly Today = new(2026, 12, 1);
        private readonly FinancialAccount card;
        private readonly FinancialCategory mortgage, insurance, groceries;
        private readonly DebtService debts;
        private readonly BudgetMonthService budgets;
        private readonly PaycheckPlanner planner;
        private readonly AssistantActions drafts;

        public PaycheckPlannerTests()
        {
            var protector = Protector(Settings());
            var mine = SeedBank(host, protector).Item;
            SeedBank(host, protector, "access-sandbox-2", Other, 2, "item-2");
            card = new FinancialAccount { PlaidAccountId = "boa", Name = "Bank of America", Mask = "7781", Type = "credit", Subtype = "credit card", CurrentBalance = 5000, InstitutionAccessItemId = mine.InstitutionAccessItemId, BudgetRole = AccountBudgetRole.Spending };
            host.Context.FinancialAccounts.Add(card);
            mortgage = new FinancialCategory { Name = "Mortgage", UserId = Me, Group = CategoryGroup.Fixed, SystemKey = "mortgage" };
            insurance = new FinancialCategory { Name = "Health insurance", UserId = Me, Group = CategoryGroup.Fixed, SystemKey = "insurance" };
            groceries = new FinancialCategory { Name = "Groceries", UserId = Me, Group = CategoryGroup.Flexible, SystemKey = "groceries" };
            host.Context.FinancialCategories.AddRange(mortgage, insurance, groceries);
            host.Context.SaveChanges();

            var categories = new CategoryService(host.Context, PlaidServiceTests.Mapper);
            var classifier = new TransactionClassifier(host.Context, categories, clock);
            var transactions = new TransactionService(host.Context, classifier);
            budgets = new BudgetMonthService(host.Context, classifier, clock);
            debts = new DebtService(host.Context, clock);
            var tools = new AssistantTools(host.Context, budgets, new GoalService(host.Context, clock), debts, transactions, clock);
            drafts = new AssistantActions(host.Context, tools, transactions, budgets, categories, clock, NullLogger<AssistantActions>.Instance, debts, null,
                new Monitor<AssistantSettings>(new AssistantSettings { Enabled = true, PerDay = 30, PerMinute = 100 }));
            planner = new PaycheckPlanner(host.Context, budgets, tools, drafts, clock);
        }

        public void Dispose() => host.Dispose();

        private async Task<(int Boa, int Transfer)> DebtsAsync()
        {
            var boa = (await debts.GetPlanAsync(Me)).Debts.Single(d => d.FinancialAccountId == card.FinancialAccountId);
            boa.Apr = 24.99m;
            boa.MinimumPayment = 100;
            await debts.SaveDebtAsync(Me, boa);
            var transfer = await debts.SaveDebtAsync(Me, new DebtModel { Name = "Balance transfer", Balance = 14100, Apr = 26, MinimumPayment = 141, PromoApr = 0, PromoEndsOn = new DateOnly(2028, 9, 30) });
            return (boa.DebtId, transfer.DebtId);
        }

        private PaycheckPlanInput Input(int boa, int transfer, decimal transferPayment = 750) => new()
        {
            Pay = new PaycheckPayModel(null, "Paycheck", PayFrequency.Biweekly, new DateOnly(2026, 12, 3), 4200),
            MonthlyAmount = 0,
            Debts =
            [
                new DebtPayoffSettingsModel(boa, null, null, null, 1250),
                new DebtPayoffSettingsModel(transfer, new DateOnly(2027, 2, 1), new DateOnly(2028, 9, 30), transferPayment, null),
            ],
            Payments =
            [
                new DebtPaymentModel { DebtId = boa, Date = new DateOnly(2026, 12, 3), Amount = 2500 },
                new DebtPaymentModel { DebtId = boa, Date = new DateOnly(2026, 12, 17), Amount = 1000 },
                new DebtPaymentModel { DebtId = boa, Date = new DateOnly(2026, 12, 31), Amount = 2500 },
                new DebtPaymentModel { DebtId = boa, Date = new DateOnly(2027, 1, 14), Amount = 1700 },
            ],
            Bills = [new PlanBillModel(mortgage.FinancialCategoryId, "Mortgage", 2560), new PlanBillModel(insurance.FinancialCategoryId, "Health insurance", 1250)],
        };

        [Fact]
        public async Task A_preview_writes_nothing_and_matches_the_calculator()
        {
            var (boa, transfer) = await DebtsAsync();

            var preview = await planner.PreviewAsync(Me, Input(boa, transfer), Today);

            Assert.Equal((375m, 1905m, 1920m), (preview.Steady!.ToDebt, preview.Steady.Bills, preview.Steady.Left));
            Assert.Equal(new DateOnly(2027, 1, 14), preview.Debts.Single(d => d.DebtId == boa).ClearedOn);
            var bt = preview.Debts.Single(d => d.DebtId == transfer);
            Assert.Equal(new DateOnly(2028, 8, 1), bt.PaidOffMonth);
            // The least that meets Sep 30, 2028 from the solver, and nothing still owed at the deadline
            Assert.NotNull(bt.LeastOnTime);
            Assert.True(bt.LeastOnTime < 750);
            Assert.Null(bt.StillOwedAtDeadline);
            Assert.Equal((2028, 8), (preview.LastPayment!.Value.Year, preview.LastPayment.Value.Month));

            // Bank of America is paid on paydays, so the monthly amount of $0 isn't "less than the minimums"
            Assert.DoesNotContain(preview.Warnings, w => w.Contains("less than the minimums"));

            // Nothing saved
            Assert.Empty(host.Context.DebtPlanPayments);
            Assert.Empty(host.Context.IncomeStreams);
            Assert.Null((await debts.GetPlanAsync(Me)).Debts.Single(d => d.DebtId == transfer).PlannedPayment);
        }

        [Fact]
        public async Task Saving_applies_everything_as_one_draft_and_undo_puts_it_back()
        {
            var (boa, transfer) = await DebtsAsync();

            var result = await planner.SaveAsync(Me, Input(boa, transfer), Today);

            Assert.Equal("done", result.Outcome);
            var plan = await debts.GetPlanAsync(Me, 0, Today);
            Assert.Equal(4, plan.Payments!.Count);
            var bt = plan.Debts.Single(d => d.DebtId == transfer);
            Assert.Equal((750m, new DateOnly(2027, 2, 1), new DateOnly(2028, 9, 30)), (bt.PlannedPayment!.Value, bt.StartMonth!.Value, bt.PayoffBy!.Value));
            Assert.Equal(1250m, plan.Debts.Single(d => d.DebtId == boa).ExpectedMonthlyCharges);
            var december = await budgets.GetMonthAsync(Me, 2026, 12, Today);
            Assert.Equal((2560m, 1250m), (december.Lines.Single(l => l.CategoryId == mortgage.FinancialCategoryId).Target,
                december.Lines.Single(l => l.CategoryId == insurance.FinancialCategoryId).Target));
            // The paycheck is the budget's income now
            var stream = Assert.Single(host.Context.IncomeStreams);
            Assert.Equal((4200m, PayFrequency.Biweekly), (stream.ExpectedAmount, stream.Frequency));

            // Reading it back gives the same plan
            var saved = await planner.GetAsync(Me, Today);
            Assert.True(saved.HasPlan);
            Assert.False(saved.PayIsGuess);
            Assert.Equal(1920m, saved.Preview.Steady!.Left);

            // Saving it again changes nothing
            Assert.Equal("unchanged", (await planner.SaveAsync(Me, saved.Saved, Today)).Outcome);

            var undone = await drafts.UndoDraftAsync(Me, result.Draft.Id);
            Assert.Equal("undone", undone.Outcome);
            var after = await debts.GetPlanAsync(Me, 0, Today);
            Assert.Empty(after.Payments!);
            Assert.Null(after.Debts.Single(d => d.DebtId == transfer).PlannedPayment);
        }

        [Fact]
        public async Task Changing_a_payment_and_taking_off_a_bill_is_one_more_draft()
        {
            var (boa, transfer) = await DebtsAsync();
            await planner.SaveAsync(Me, Input(boa, transfer), Today);

            var edit = (await planner.GetAsync(Me, Today)).Saved;
            var jan = edit.Payments!.Single(p => p.Date == new DateOnly(2027, 1, 14));
            jan.Amount = 1650;
            edit.Payments!.RemoveAll(p => p.Date == new DateOnly(2026, 12, 31));
            edit.Payments!.Add(new DebtPaymentModel { DebtId = boa, Date = new DateOnly(2026, 12, 31), Amount = 2400 });
            edit.Bills = edit.Bills!.Where(b => b.CategoryId != insurance.FinancialCategoryId).ToList();

            var result = await planner.SaveAsync(Me, edit, Today);

            Assert.Equal("done", result.Outcome);
            var payments = (await debts.GetPlanAsync(Me, 0, Today)).Payments!;
            Assert.Equal([2500m, 1000m, 2400m, 1650m], payments.OrderBy(p => p.Date).Select(p => p.Amount));
            Assert.Equal(0m, (await budgets.GetMonthAsync(Me, 2026, 12, Today)).Lines.FirstOrDefault(l => l.CategoryId == insurance.FinancialCategoryId)?.Target ?? 0);
        }

        [Fact]
        public async Task A_plan_is_checked_before_anything_is_saved()
        {
            var (boa, transfer) = await DebtsAsync();
            var bad = Input(boa, transfer);
            bad.Pay = bad.Pay! with { TakeHome = 0 };
            await Assert.ThrowsAsync<CustomValidationException>(() => planner.SaveAsync(Me, bad, Today));

            var other = Input(boa, transfer);
            other.Debts!.Add(new DebtPayoffSettingsModel(99999, null, null, 100, null));
            await Assert.ThrowsAsync<CustomValidationException>(() => planner.PreviewAsync(Me, other, Today));

            Assert.Empty(host.Context.IncomeStreams);
            Assert.Empty(host.Context.AssistantDrafts);
        }

        [Fact]
        public async Task Another_persons_debts_are_not_in_the_plan()
        {
            var (boa, transfer) = await DebtsAsync();

            var input = Input(boa, transfer);
            await Assert.ThrowsAsync<CustomValidationException>(() => planner.PreviewAsync(Other, input, Today));
            Assert.Empty((await planner.GetAsync(Other, Today)).Saved.Debts!);
        }

        [Fact]
        public async Task The_budget_sets_aside_only_what_reduces_the_card_while_it_takes_charges()
        {
            var (boa, transfer) = await DebtsAsync();
            var input = Input(boa, transfer);
            input.Payments![3].Amount = 1700;
            await planner.SaveAsync(Me, input, Today);

            // December: $6,000 to Bank of America and the transfer's $141 minimum, less the $1,250 of charges the
            // budget already counts as insurance and Costco
            Assert.Equal(4891m, (await budgets.GetMonthAsync(Me, 2026, 12, Today)).CommittedDebt);
            // January: the $1,700 payment, less the charges, and the minimum
            Assert.Equal(1700m - 1250 + 141, (await budgets.GetMonthAsync(Me, 2027, 1, Today)).CommittedDebt);
            // February: the card is paid in full as bills now; only the transfer's $750
            Assert.Equal(750m, (await budgets.GetMonthAsync(Me, 2027, 2, Today)).CommittedDebt);
        }

        private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
        {
            public T CurrentValue => value;
            public T Get(string? name) => value;
            public IDisposable? OnChange(Action<T, string?> listener) => null;
        }
    }
}
