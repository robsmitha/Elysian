using Elysian.Application.Exceptions;
using Elysian.Application.Features.Financial.Budgeting;
using Elysian.Application.Features.Financial.Categories;
using Elysian.Application.Features.Financial.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Services;
using static Elysian.Tests.Financial.PlaidTestKit;

namespace Elysian.Tests.Financial
{
    /// <summary>
    /// The payoff schedule's planner options (docs/agent-first-plan.md §3): dated payments, a start month, a planned
    /// payment, expected charges, a deadline, and solving for the payment that meets one.
    /// </summary>
    public class DebtPlannerCalculatorTests
    {
        private static readonly DateOnly Dec = new(2026, 12, 1);
        private static readonly DateOnly Sep2028 = new(2028, 9, 30);

        [Fact]
        public void A_schedule_that_uses_none_of_the_options_is_unchanged()
        {
            DebtInput[] debts = [new(1, "AMEX", 4812.33m, 24.49m, 97), new(2, "BofA", 3260.55m, 21.24m, 65), new(3, "Best Buy", 1150.00m, 29.99m, 35, 0, new DateOnly(2027, 6, 1))];

            var before = DebtPayoffCalculator.Simulate(debts, 1200, DebtStrategy.Avalanche, Dec);
            var after = DebtPayoffCalculator.Simulate(debts, 1200, DebtStrategy.Avalanche, Dec, null, []);

            Assert.Equal(before.Summary, after.Summary);
            Assert.Equal(before.Schedule.SelectMany(m => m.Debts), after.Schedule.SelectMany(m => m.Debts));
            Assert.Empty(after.Missed!);
            // The mockup's first month, to the cent, as DebtPayoffCalculatorTests pins it
            Assert.Equal(1200m, after.Schedule[0].Paid);
        }

        [Fact]
        public void Dated_payments_are_on_top_of_the_monthly_amount()
        {
            DebtInput[] debts = [new(1, "Card", 5000, 24, 100)];

            var run = DebtPayoffCalculator.Simulate(debts, 300, DebtStrategy.Avalanche, Dec, null,
                [new DatedPayment(1, new DateOnly(2026, 12, 17), 1000), new DatedPayment(1, new DateOnly(2027, 1, 14), 500)]);

            // December: 5,000 + 100 interest − 1,000 dated − 300 monthly
            Assert.Equal((1300m, 3800m), (run.Schedule[0].Paid, run.Schedule[0].End));
            // January: 3,800 + 76 interest − 500 − 300
            Assert.Equal((800m, 3076m), (run.Schedule[1].Paid, run.Schedule[1].End));
            Assert.Equal(300m, run.Schedule[2].Paid);
        }

        [Fact]
        public void A_card_still_in_use_takes_new_charges_until_it_is_paid_off()
        {
            // December 2026: $5,400 at 24.99% with $1,250 of new charges, and $2,500 + $1,000 + $3,000 paid on paydays
            DebtInput[] debts = [new(1, "Bank of America", 5400, 24.99m, 100, ExpectedCharges: 1250)];
            DatedPayment[] low = [new(1, new DateOnly(2026, 12, 3), 2500), new(1, new DateOnly(2026, 12, 17), 1000), new(1, new DateOnly(2026, 12, 31), 3000)];
            DatedPayment[] high = [low[0] with { Amount = 3000 }, low[1], low[2]];

            var atLow = DebtPayoffCalculator.Simulate(debts, 0, DebtStrategy.Avalanche, Dec, null, low);
            var atHigh = DebtPayoffCalculator.Simulate(debts, 0, DebtStrategy.Avalanche, Dec, null, high);

            // 5,400 + 112.46 interest + 1,250 charges = 6,762.46; less 6,500 leaves 262.46
            var december = atLow.Schedule[0].Debts[0];
            Assert.Equal((112.46m, 6500m, 262.46m), (december.Interest, december.Payment, december.End));
            // At the high end the card is cleared, and only what's owed is paid
            Assert.Equal((6762.46m, 0m), (atHigh.Schedule[0].Paid, atHigh.Schedule[0].End));
            Assert.Equal(Dec, atHigh.PaidOff[1]);
        }

        [Fact]
        public void Before_its_start_month_a_debt_gets_only_its_minimum()
        {
            DebtInput[] debts = [new(1, "First", 1000, 20, 50), new(2, "Later", 5000, 25, 100, StartMonth: new DateOnly(2027, 2, 1))];

            var run = DebtPayoffCalculator.Simulate(debts, 600, DebtStrategy.Avalanche, Dec);

            // Avalanche would put the extra on "Later" (25%), but it hasn't started: the extra goes to "First"
            var december = run.Schedule[0].Debts.ToDictionary(l => l.DebtId);
            Assert.Equal((500m, 100m), (december[1].Payment, december[2].Payment));
            // Once it has started and "First" is gone (March), the whole amount goes to it
            var march = run.Schedule[3].Debts.ToDictionary(l => l.DebtId);
            Assert.Equal(600m, march[2].Payment);
        }

        [Fact]
        public void A_planned_payment_is_outside_the_shared_amount()
        {
            DebtInput[] debts =
            [
                new(1, "Card", 2000, 24, 50),
                new(2, "Transfer", 14100, 26, 141, 0, Sep2028, StartMonth: new DateOnly(2027, 1, 1), PlannedPayment: 705),
            ];

            var run = DebtPayoffCalculator.Simulate(debts, 500, DebtStrategy.Avalanche, Dec);

            // December: the card gets the whole shared $500; the transfer gets its minimum
            var december = run.Schedule[0].Debts.ToDictionary(l => l.DebtId);
            Assert.Equal((500m, 141m), (december[1].Payment, december[2].Payment));
            // January: $705 to the transfer, on top of the shared $500
            var january = run.Schedule[1].Debts.ToDictionary(l => l.DebtId);
            Assert.Equal((500m, 705m), (january[1].Payment, january[2].Payment));
            // The minimums warning only looks at debts that share the monthly amount
            Assert.DoesNotContain(run.Warnings, w => w.Contains("less than the minimums"));
        }

        [Fact]
        public void A_missed_deadline_says_how_much_is_still_owed()
        {
            DebtInput[] debts = [new(1, "Transfer", 14100, 26, 0, 0, Sep2028, PayoffBy: Sep2028, PlannedPayment: 600)];

            var run = DebtPayoffCalculator.Simulate(debts, 0, DebtStrategy.Avalanche, new DateOnly(2027, 1, 1));

            // 21 payments of $600 by September 2028 leaves $1,500
            var miss = Assert.Single(run.Missed!);
            Assert.Equal((1, Sep2028, 1500m), (miss.DebtId, miss.PayoffBy, miss.StillOwed));
            Assert.Contains(run.Warnings, w => w == "Transfer would still owe $1,500.00 after Sep 2028, its pay-off-by date.");
        }

        [Fact]
        public void Solving_gives_the_payment_that_meets_the_deadline()
        {
            // $14,100 at 0% until Sep 30, 2028, payments from January 2027: 21 payments
            DebtInput[] debts = [new(1, "Transfer", 14100, 26, 0, 0, Sep2028, StartMonth: new DateOnly(2027, 1, 1), PayoffBy: Sep2028)];

            var onTime = DebtPayoffCalculator.Solve(debts, 1, 0, DebtStrategy.Avalanche, Dec)!;
            var early = DebtPayoffCalculator.Solve(debts, 1, 0, DebtStrategy.Avalanche, Dec, bufferMonths: 1)!;

            // 14,100 / 21 = 671.43, so $672; one month early is 14,100 / 20 = $705
            Assert.Equal((672m, 21, new DateOnly(2027, 1, 1), new DateOnly(2028, 9, 1)), (onTime.Payment, onTime.Payments, onTime.First, onTime.Last));
            Assert.Equal((705m, 20, new DateOnly(2028, 8, 1)), (early.Payment, early.Payments, early.Last));

            // And the solved payment does pay it off on time
            var run = DebtPayoffCalculator.Simulate([debts[0] with { PlannedPayment = onTime.Payment }], 0, DebtStrategy.Avalanche, Dec);
            Assert.Equal(new DateOnly(2028, 9, 1), run.PaidOff[1]);
            Assert.Empty(run.Missed!);
        }

        [Fact]
        public void Solving_counts_interest_and_minimums_paid_before_the_start()
        {
            // 18% the whole way: the amortization payment for $5,000 over 24 months is $249.62, so $250
            DebtInput[] debts = [new(1, "Card", 5000, 18, 25, PayoffBy: new DateOnly(2028, 11, 15))];

            var solved = DebtPayoffCalculator.Solve(debts, 1, 0, DebtStrategy.Avalanche, Dec)!;

            Assert.Equal((250m, 24), (solved.Payment, solved.Payments));
        }

        [Fact]
        public void Nothing_to_solve_without_a_deadline_or_a_month_to_pay_in()
        {
            Assert.Null(DebtPayoffCalculator.Solve([new DebtInput(1, "Card", 5000, 18, 25)], 1, 0, DebtStrategy.Avalanche, Dec));
            Assert.Null(DebtPayoffCalculator.Solve(
                [new DebtInput(1, "Card", 5000, 18, 25, StartMonth: new DateOnly(2027, 6, 1), PayoffBy: new DateOnly(2027, 3, 1))], 1, 0, DebtStrategy.Avalanche, Dec));
        }
    }

    public sealed class DebtPlannerServiceTests : IDisposable
    {
        private readonly TestHost host = new();
        private readonly FakeClock clock = new(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));
        private readonly DebtService service;
        private readonly FinancialAccount card;

        public DebtPlannerServiceTests()
        {
            var item = SeedBank(host, Protector(Settings())).Item;
            card = new FinancialAccount { PlaidAccountId = "boa", Name = "Bank of America", Mask = "4410", Type = "credit", Subtype = "credit card", CurrentBalance = 5400, InstitutionAccessItemId = item.InstitutionAccessItemId };
            host.Context.FinancialAccounts.Add(card);
            host.Context.SaveChanges();
            service = new DebtService(host.Context, clock);
        }

        public void Dispose() => host.Dispose();

        private async Task<DebtModel> CardDebtAsync()
        {
            var debt = (await service.GetPlanAsync(Me)).Debts.Single(d => d.FinancialAccountId == card.FinancialAccountId);
            debt.Apr = 24.99m;
            debt.MinimumPayment = 100;
            return await service.SaveDebtAsync(Me, debt);
        }

        private BudgetMonthService Budgets()
        {
            var categories = new CategoryService(host.Context, PlaidServiceTests.Mapper);
            return new BudgetMonthService(host.Context, new TransactionClassifier(host.Context, categories, clock), clock);
        }

        [Fact]
        public async Task A_save_from_the_old_debt_form_leaves_the_planner_settings_alone()
        {
            var debt = await CardDebtAsync();
            await service.SavePayoffSettingsAsync(Me, new DebtPayoffSettingsModel(debt.DebtId, new DateOnly(2027, 1, 1), new DateOnly(2028, 9, 30), 705, 1250));

            // The old form sends a debt without the four planner fields
            await service.SaveDebtAsync(Me, new DebtModel { DebtId = debt.DebtId, Name = debt.Name, Apr = 22, MinimumPayment = 90, IsActive = true });

            var after = (await service.GetPlanAsync(Me)).Debts.Single(d => d.DebtId == debt.DebtId);
            Assert.Equal((22m, 90m), (after.Apr, after.MinimumPayment));
            Assert.Equal((new DateOnly(2027, 1, 1), new DateOnly(2028, 9, 30), 705m, 1250m),
                (after.StartMonth!.Value, after.PayoffBy!.Value, after.PlannedPayment!.Value, after.ExpectedMonthlyCharges!.Value));
        }

        [Fact]
        public async Task A_save_from_the_old_plan_form_leaves_dated_payments_alone()
        {
            var debt = await CardDebtAsync();
            await service.SavePaymentAsync(Me, new DebtPaymentModel { DebtId = debt.DebtId, Date = new DateOnly(2026, 12, 17), Amount = 1000 });

            await service.SavePlanAsync(Me, new SaveDebtPlanModel(400, DebtStrategy.Snowball, null));

            var plan = await service.GetPlanAsync(Me);
            Assert.Equal(1000m, Assert.Single(plan.Payments!).Amount);
            Assert.True(plan.HasPlannerSettings);
            // December pays the dated $1,000 and the monthly $400
            Assert.Equal(1400m, plan.Selected.Schedule[0].Paid);
        }

        [Fact]
        public async Task A_plan_without_planner_settings_says_so_and_commits_its_monthly_amount()
        {
            await CardDebtAsync();
            await service.SavePlanAsync(Me, new SaveDebtPlanModel(1200, DebtStrategy.Avalanche, null));

            var plan = await service.GetPlanAsync(Me);
            var december = await Budgets().GetMonthAsync(Me, 2026, 12);
            var november = await Budgets().GetMonthAsync(Me, 2026, 11);

            Assert.False(plan.HasPlannerSettings);
            Assert.Empty(plan.Payments!);
            Assert.Equal((1200m, 0m), (december.CommittedDebt, november.CommittedDebt));
        }

        [Fact]
        public async Task Dated_and_planned_payments_are_committed_in_their_months()
        {
            var debt = await CardDebtAsync();
            var transfer = await service.SaveDebtAsync(Me, new DebtModel { Name = "Balance transfer", Balance = 14100, Apr = 26, MinimumPayment = 141, PromoApr = 0, PromoEndsOn = new DateOnly(2028, 9, 30) });
            await service.SavePayoffSettingsAsync(Me, new DebtPayoffSettingsModel(transfer.DebtId, new DateOnly(2027, 1, 1), new DateOnly(2028, 9, 30), 705, null));
            // A range counts at its low end (C6)
            await service.SavePaymentAsync(Me, new DebtPaymentModel { DebtId = debt.DebtId, Date = new DateOnly(2026, 12, 3), Amount = 2500, AmountHigh = 3000 });
            await service.SavePaymentAsync(Me, new DebtPaymentModel { DebtId = debt.DebtId, Date = new DateOnly(2026, 12, 17), Amount = 1000 });
            // Nothing shared: both debts have their own payments
            await service.SavePlanAsync(Me, new SaveDebtPlanModel(0, DebtStrategy.Avalanche, null));

            var budgets = Budgets();
            // December: 2,500 + 1,000 dated, and the transfer's minimum before its start month
            Assert.Equal(3641m, (await budgets.GetMonthAsync(Me, 2026, 12)).CommittedDebt);
            // January: the planned $705
            Assert.Equal(705m, (await budgets.GetMonthAsync(Me, 2027, 1)).CommittedDebt);
            // The month before the plan: nothing
            Assert.Equal(0m, (await budgets.GetMonthAsync(Me, 2026, 11)).CommittedDebt);
        }

        [Fact]
        public async Task A_plan_needs_an_amount_unless_debts_have_their_own_payments()
        {
            await CardDebtAsync();

            await Assert.ThrowsAsync<CustomValidationException>(() => service.SavePlanAsync(Me, new SaveDebtPlanModel(0, DebtStrategy.Avalanche, null)));
        }

        [Fact]
        public async Task Changing_a_dated_payment_freezes_a_new_baseline()
        {
            var debt = await CardDebtAsync();
            await service.SavePlanAsync(Me, new SaveDebtPlanModel(500, DebtStrategy.Avalanche, null));
            var before = host.Context.DebtPlans.Single().BaselineJson;

            var payment = await service.SavePaymentAsync(Me, new DebtPaymentModel { DebtId = debt.DebtId, Date = new DateOnly(2026, 12, 17), Amount = 1000 });
            var withPayment = host.Context.DebtPlans.Single().BaselineJson;
            await service.RemovePaymentAsync(Me, payment.DebtPlanPaymentId);

            Assert.NotEqual(before, withPayment);
            Assert.Equal(before, host.Context.DebtPlans.Single().BaselineJson);
            Assert.Empty((await service.GetPlanAsync(Me)).Payments!);
        }

        [Fact]
        public async Task Planner_settings_are_checked()
        {
            var debt = await CardDebtAsync();

            await Assert.ThrowsAsync<CustomValidationException>(() => service.SavePayoffSettingsAsync(Me, new DebtPayoffSettingsModel(debt.DebtId, null, new DateOnly(2026, 6, 1), null, null)));
            await Assert.ThrowsAsync<CustomValidationException>(() => service.SavePayoffSettingsAsync(Me, new DebtPayoffSettingsModel(debt.DebtId, new DateOnly(2029, 1, 1), new DateOnly(2028, 9, 30), null, null)));
            await Assert.ThrowsAsync<CustomValidationException>(() => service.SavePayoffSettingsAsync(Me, new DebtPayoffSettingsModel(999, null, null, 100, null)));
            await Assert.ThrowsAsync<CustomValidationException>(() => service.SavePaymentAsync(Me, new DebtPaymentModel { DebtId = debt.DebtId, Date = new DateOnly(2026, 11, 1), Amount = 100 }));
            await Assert.ThrowsAsync<CustomValidationException>(() => service.SavePaymentAsync(Me, new DebtPaymentModel { DebtId = debt.DebtId, Date = new DateOnly(2026, 12, 17), Amount = 100, AmountHigh = 50 }));
            await Assert.ThrowsAsync<CustomValidationException>(() => service.SavePaymentAsync(Me, new DebtPaymentModel { DebtId = 999, Date = new DateOnly(2026, 12, 17), Amount = 100 }));
        }

        [Fact]
        public async Task A_what_if_can_add_a_debt_that_does_not_exist_yet_and_solve_its_payment()
        {
            var debt = await CardDebtAsync();

            var result = await service.SimulateAsync(Me, new SimulateDebtPlanModel
            {
                MonthlyAmount = 0,
                Debts =
                [
                    new SimulateDebtModel { DebtId = debt.DebtId, ExpectedMonthlyCharges = 1250 },
                    new SimulateDebtModel { DebtId = -1, Name = "Balance transfer", Balance = 14100, Apr = 26, MinimumPayment = 0, PromoApr = 0, PromoEndsOn = new DateOnly(2028, 9, 30), StartMonth = new DateOnly(2027, 1, 1), PayoffBy = new DateOnly(2028, 9, 30) },
                ],
                Payments =
                [
                    new DebtPaymentModel { DebtId = debt.DebtId, Date = new DateOnly(2026, 12, 3), Amount = 2500, AmountHigh = 3000 },
                    new DebtPaymentModel { DebtId = debt.DebtId, Date = new DateOnly(2026, 12, 17), Amount = 1000 },
                    new DebtPaymentModel { DebtId = debt.DebtId, Date = new DateOnly(2026, 12, 31), Amount = 3000 },
                ],
                UseHighEnd = true,
                Solve = [new SolveRequestModel(-1, BufferMonths: 1)],
            });

            var solved = Assert.Single(result.Solved);
            Assert.Equal((705m, 20), (solved.Payment, solved.Payments));
            // At the high end the card is cleared in December, and the transfer by August 2028
            var transfer = result.Debts.Single(d => d.Name == "Balance transfer");
            Assert.Equal(new DateOnly(2026, 12, 1), result.Debts.Single(d => d.DebtId == debt.DebtId).PaidOffMonth);
            Assert.Equal((705m, new DateOnly(2028, 8, 1)), (transfer.PlannedPayment!.Value, transfer.PaidOffMonth!.Value));
            Assert.Empty(result.Payoff.Missed!);

            // Nothing was saved
            Assert.Single(host.Context.Debts);
            Assert.Empty(host.Context.DebtPlanPayments);
            Assert.Empty(host.Context.DebtPlans);
        }

        [Fact]
        public async Task A_what_if_only_sees_this_persons_debts()
        {
            await CardDebtAsync();

            await Assert.ThrowsAsync<CustomValidationException>(() => service.SimulateAsync(Me, new SimulateDebtPlanModel { Debts = [new SimulateDebtModel { DebtId = 999, Balance = 1 }] }));
            await Assert.ThrowsAsync<CustomValidationException>(() => service.SimulateAsync(Me, new SimulateDebtPlanModel { Debts = [new SimulateDebtModel { DebtId = 0, Balance = 100 }] }));
        }
    }
}
