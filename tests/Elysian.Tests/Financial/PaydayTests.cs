using Elysian.Application.Exceptions;
using Elysian.Application.Features.Financial.Budgeting;
using Elysian.Application.Features.Financial.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Assistant;
using Elysian.Infrastructure.Services;
using static Elysian.Tests.Financial.PlaidTestKit;

namespace Elysian.Tests.Financial
{
    /// <summary>Where a paycheck goes (robsmitha.com docs/payday-plan.md): the pure part</summary>
    public class PaydayCalculatorTests
    {
        private static readonly PaydayDebt Loan = new(1, "Loan", 4000, 80);
        private static readonly PaydayDebt Transfer = new(2, "Transfer card", 14000, 750);

        private static PaydayInput Input() => new(
            TakeHome: 3781, Nth: 1, PerMonth: 2, MonthlyBills: 3004,
            Cards: [new(10, "Amex", 620), new(11, "BofA", 480)], Debts: [Loan, Transfer], ExtraDebtId: 1);

        private static decimal Amount(PaydayResult r, PaydayStepKind kind, int refId = 0) => r.Steps.Where(s => s.Kind == kind && s.RefId == refId).Sum(s => s.Amount);

        [Fact]
        public void A_paycheck_is_split_and_every_dollar_has_a_place()
        {
            var r = PaydayCalculator.Calculate(Input());

            Assert.Equal((1502m, 40m, 375m, 620m, 480m), (Amount(r, PaydayStepKind.Bills), Amount(r, PaydayStepKind.Debt, 1), Amount(r, PaydayStepKind.Debt, 2), Amount(r, PaydayStepKind.Card, 10), Amount(r, PaydayStepKind.Card, 11)));
            Assert.Equal(764m, Amount(r, PaydayStepKind.ExtraDebt, 1));
            Assert.Equal(3781m, r.Steps.Sum(s => s.Amount));
        }

        [Theory]
        [InlineData(100.01, 2)]
        [InlineData(100, 3)]
        [InlineData(3004, 4)]
        public void Shares_add_up_to_the_whole_amount(decimal monthly, int perMonth)
        {
            Assert.Equal(monthly, Enumerable.Range(1, perMonth).Sum(n => PaydayCalculator.Share(monthly, n, perMonth)));
            Assert.Equal(0, PaydayCalculator.Share(monthly, perMonth + 1, perMonth));
        }

        [Fact]
        public void The_third_paycheck_of_a_month_skips_bills_and_payments()
        {
            var r = PaydayCalculator.Calculate(Input() with { Nth = 3 });

            Assert.True(r.IsExtra);
            Assert.DoesNotContain(r.Steps, s => s.Kind is PaydayStepKind.Bills or PaydayStepKind.Debt);
            Assert.Equal(3781m - 620 - 480, Amount(r, PaydayStepKind.ExtraDebt, 1));
        }

        [Fact]
        public void Extra_stops_at_what_the_debt_still_owes_and_the_rest_is_savings()
        {
            var r = PaydayCalculator.Calculate(Input() with { Debts = [Loan with { Balance = 200 }, Transfer] });

            Assert.Equal((40m, 160m, 604m), (Amount(r, PaydayStepKind.Debt, 1), Amount(r, PaydayStepKind.ExtraDebt, 1), Amount(r, PaydayStepKind.Savings)));
        }

        [Fact]
        public void When_money_is_short_the_smaller_card_is_cleared_and_the_shortfall_is_shown()
        {
            var r = PaydayCalculator.Calculate(Input() with { TakeHome = 2500 });

            // 2,500 − 1,502 bills − 415 debts = 583 for cards that owe 1,100
            Assert.Equal((480m, 0m), (Amount(r, PaydayStepKind.Card, 11), r.Steps.Single(s => s.RefId == 11).Short));
            Assert.Equal((103m, 517m), (Amount(r, PaydayStepKind.Card, 10), r.Steps.Single(s => s.RefId == 10).Short));
            Assert.DoesNotContain(r.Steps, s => s.Kind == PaydayStepKind.ExtraDebt);
        }

        [Fact]
        public void Extra_is_held_back_when_paying_it_would_take_checking_below_the_cushion()
        {
            // 5,000 − 40 − 375 − 620 − 480 − 2,122 of bills = 1,363 before the extra; only 363 is above the cushion
            var r = PaydayCalculator.Calculate(Input() with { Checking = 5000, BillsBeforeNext = 2122, Cushion = 1000 });

            Assert.Equal((363m, 401m, 1000m), (Amount(r, PaydayStepKind.ExtraDebt, 1), r.HeldBack, r.Low));
        }

        [Fact]
        public void A_done_step_keeps_its_amount_when_a_late_charge_changes_the_card()
        {
            var r = PaydayCalculator.Calculate(Input() with
            {
                Cards = [new(10, "Amex", 700), new(11, "BofA", 480)],
                Done = [new(PaydayStepKind.Card, 10, 620, DateTimeOffset.UnixEpoch)],
            });

            Assert.Equal(620m, Amount(r, PaydayStepKind.Card, 10));
            Assert.Equal(3781m, r.Steps.Sum(s => s.Amount));
        }
    }

    /// <summary>One person's plan for January 2027, with the debts entered by hand until their banks are linked</summary>
    public class PaydayServiceTests : IDisposable
    {
        protected static readonly DateOnly Payday = new(2027, 1, 14);

        private readonly TestHost host = new();
        protected readonly FakeClock Clock = new(new DateTimeOffset(2027, 1, 14, 15, 0, 0, TimeSpan.Zero));
        protected ElysianContext Context { get; }
        protected InstitutionAccessItem Bank { get; }
        protected FinancialAccount Checking { get; }
        protected FinancialAccount Amex { get; }
        protected FinancialAccount BofA { get; }
        protected Debt Loan { get; }
        protected Debt Citi { get; }
        private long nextId = 1;

        public PaydayServiceTests() : this(null) { }

        protected PaydayServiceTests(ElysianContext? context)
        {
            Context = context ?? host.Context;
            var user = TestHost.User(context == null ? 1 : 0, Me, "me@example.com");
            Bank = new InstitutionAccessItem
            {
                AccessTokenCiphertext = "x", ItemId = "item-1", InstitutionId = "ins_1", InstitutionName = "Bank of Testing",
                AccessUsers = [new InstitutionAccessItemUser { User = user }]
            };
            Context.InstitutionAccessItems.Add(Bank);
            Checking = Account("Checking", "depository", 6000, AccountBudgetRole.Spending);
            Amex = Account("Amex", "credit", 620, AccountBudgetRole.Spending, CardJob.PayInFull);
            BofA = Account("BofA", "credit", 480, AccountBudgetRole.Spending, CardJob.PayInFull);
            Loan = new Debt { UserId = Me, Name = "Loan", Source = DebtSource.Manual, Balance = 4000, Apr = 15, MinimumPayment = 80, IsActive = true, DetailsConfirmed = true };
            Citi = new Debt
            {
                UserId = Me, Name = "Citi", Source = DebtSource.Manual, Balance = 14000, Apr = 20, PromoApr = 0, PromoEndsOn = new DateOnly(2028, 9, 30), MinimumPayment = 140,
                PlannedPayment = 750, StartMonth = new DateOnly(2027, 2, 1), IsActive = true, DetailsConfirmed = true
            };
            Context.Debts.AddRange(Loan, Citi);
            Context.IncomeStreams.Add(new IncomeStream { UserId = Me, Name = "Paycheck", MerchantKey = "entered:paycheck", Frequency = PayFrequency.Biweekly, AnchorDate = new DateOnly(2026, 12, 17), ExpectedAmount = 3781, IsActive = true });
            Context.SaveChanges();

            var month = new BudgetMonth { UserId = Me, Year = 2027, Month = 1, Targets = [] };
            foreach (var (name, amount, from, due) in new (string, decimal, FinancialAccount, int?)[]
            {
                ("Mortgage", 1800, Checking, 1), ("Allowance", 500, Checking, 15), ("Utilities", 300, Checking, 15), ("Phone", 122, Checking, 15), ("Internet", 135, Checking, 15), ("Student loan", 147, Checking, 15),
                ("Health insurance", 750, BofA, null), ("Costco", 350, BofA, null),
                ("Groceries", 800, Amex, null), ("Subscriptions", 150, Amex, null), ("Gas", 30, Amex, null), ("Dining", 175, Amex, null), ("Shopping", 200, Amex, null), ("Pets", 130, Amex, null),
            })
            {
                var category = new FinancialCategory { UserId = Me, Name = name, PaidFromAccountId = from.FinancialAccountId, DueDay = due, MonthlyLimit = name == "Dining" ? 200 : null };
                month.Targets.Add(new BudgetTarget { Category = category, Amount = amount });
            }
            Context.BudgetMonths.Add(month);
            Context.PaydaySettings.Add(new PaydaySettings { UserId = Me, StartDate = new DateOnly(2027, 1, 1), Cushion = 1000 });
            // The month's mortgage is paid, the paycheck is in, and this is what's on the cards
            Add(Checking, new(2027, 1, 2), 1800, "Mortgage Co", "Mortgage");
            Add(Checking, Payday, -3781, "Employer");
            Add(Amex, new(2027, 1, 5), 500, "Publix", "Groceries");
            Add(Amex, new(2027, 1, 9), 120, "Cafe", "Dining");
            Add(BofA, new(2027, 1, 8), 480, "Costco", "Costco");
            Context.SaveChanges();
        }

        protected FinancialAccount Account(string name, string type, decimal balance, AccountBudgetRole role, CardJob? job = null)
        {
            var a = new FinancialAccount
            {
                PlaidAccountId = $"acct-{name}", Name = name, Type = type, Subtype = type, CurrentBalance = balance, BudgetRole = role, CardJob = job, BalanceAsOf = Clock.Now,
                InstitutionAccessItem = Bank
            };
            Context.FinancialAccounts.Add(a);
            return a;
        }

        protected BankTransaction Add(FinancialAccount account, DateOnly date, decimal amount, string name, string? category = null, string? pfc = null, Treatment? treatment = null)
        {
            var t = new BankTransaction
            {
                PlaidTransactionId = $"t{nextId++}", FinancialAccountId = account.FinancialAccountId, Amount = amount, Name = name, MerchantName = name, MerchantKey = name.ToLowerInvariant(),
                Date = date, BudgetDate = date, PfcPrimary = pfc?.Split('_')[0], PfcDetailed = pfc,
                Category = category == null ? null : Context.ChangeTracker.Entries<FinancialCategory>().Select(e => e.Entity).First(c => c.Name == category && c.UserId == Me),
                CategorySource = category == null ? ClassificationSource.Auto : ClassificationSource.User,
            };
            if (treatment is Treatment set) (t.Treatment, t.TreatmentSource) = (set, ClassificationSource.User);
            Context.BankTransactions.Add(t);
            return t;
        }

        public virtual void Dispose()
        {
            host.Dispose();
            GC.SuppressFinalize(this);
        }

        private TransactionClassifier Classifier => new(Context, new CategoryService(Context, PlaidServiceTests.Mapper), Clock);
        protected PaydayService Service => new(Context, Classifier, Clock);
        protected DebtService Debts => new(Context, Clock);
        protected GoalService Goals => new(Context, Clock);
        protected CardService Cards => new(Context, Clock);
        protected BudgetMonthService Budgets => new(Context, Classifier, Clock);
        protected TransactionService Transactions => new(Context, Classifier);

        protected static PaydayStepModel Step(PaydayModel m, PaydayStepKind kind, int refId = 0) => m.Current!.Steps.Single(s => s.Kind == kind && s.RefId == refId);

        protected Task<PaydayModel> Mark(PaydayStepModel s, bool done = true, DateOnly? payday = null) =>
            Service.SetStepAsync(Me, new PaydayStepSave(payday ?? Payday, s.Kind, s.RefId, s.Amount, done));

        private AssistantTools Assistant => new(Context, Budgets, Goals, Debts, Transactions, Clock, Cards, Service);

        private async Task<System.Text.Json.JsonElement> Ask(string tool, string input = "{}", bool error = false)
        {
            var r = await Assistant.RunAsync(Me, Payday, new ModelToolCall("c1", tool, System.Text.Json.JsonDocument.Parse(input).RootElement), default);
            Assert.True(r.IsError == error, r.Json);
            return System.Text.Json.JsonDocument.Parse(r.Json).RootElement;
        }

        [Fact]
        public async Task The_assistant_reads_the_same_payday_the_page_shows()
        {
            var page = await Service.GetAsync(Me);
            var r = await Ask("get_payday");

            Assert.Equal(page.Current!.Steps.Select(s => s.Amount), r.GetProperty("now").GetProperty("steps").EnumerateArray().Select(s => s.GetProperty("amount").GetDecimal()));
            Assert.Equal(page.Checking!.Low, r.GetProperty("checking").GetProperty("lowest_before_next_payday").GetDecimal());
            Assert.Equal("/payday", r.GetProperty("link").GetString());

            var month = (await Ask("get_money_months", """{"months": 2}""")).GetProperty("months")[0];
            Assert.Equal((await Service.GetMonthsAsync(Me, 2)).Single(m => m is { Year: 2027, Month: 1 }).LeftOver, month.GetProperty("left_over").GetDecimal());
        }

        [Fact]
        public async Task Asking_about_payday_before_its_set_up_creates_nothing()
        {
            Context.PaydaySettings.RemoveRange(Context.PaydaySettings);
            await Context.SaveChangesAsync();

            Assert.False((await Ask("get_payday")).GetProperty("set_up").GetBoolean());
            Assert.Empty(Context.PaydaySettings.ToList());
        }

        [Fact]
        public async Task The_assistant_can_try_a_debt_payment_without_saving_it()
        {
            await Service.GetAsync(Me);
            var saved = (await Ask("get_debt_plan")).GetProperty("deadlines")[0];
            Assert.False(saved.GetProperty("missed").GetBoolean());

            var tried = await Ask("get_debt_plan", $$"""{"try_debt_id": {{Citi.DebtId}}, "try_monthly_payment": 500}""");
            Assert.True(tried.GetProperty("deadlines")[0].GetProperty("missed").GetBoolean());
            Assert.Equal(750m, (await Context.Debts.FindAsync(Citi.DebtId))!.PlannedPayment);

            await Ask("get_debt_plan", """{"try_debt_id": 99999, "try_monthly_payment": 500}""", error: true);
            await Ask("get_debt_plan", """{"try_monthly_payment": 500}""", error: true);
        }

        [Fact]
        public async Task Payday_pays_the_cards_bills_and_debts_and_sends_the_rest_to_the_expensive_one()
        {
            var m = await Service.GetAsync(Me);

            Assert.Empty(m.Setup);
            Assert.Equal((Payday, 1, false, 3781m, true), (m.Current!.Payday, m.Current.Nth, m.Current.IsExtra, m.Current.TakeHome, m.Current.Received));
            Assert.Equal(1502m, Step(m, PaydayStepKind.Bills).Amount);
            Assert.Equal((620m, 480m), (Step(m, PaydayStepKind.Card, Amex.FinancialAccountId).Amount, Step(m, PaydayStepKind.Card, BofA.FinancialAccountId).Amount));
            // January is the minimum on Citi; its $750 starts in February
            Assert.Equal((40m, 70m), (Step(m, PaydayStepKind.Debt, Loan.DebtId).Amount, Step(m, PaydayStepKind.Debt, Citi.DebtId).Amount));
            Assert.Equal(1069m, Step(m, PaydayStepKind.ExtraDebt, Loan.DebtId).Amount);
            Assert.Equal("Loan", m.ExtraTo);
            // 6,000 − 2,279 paid − 1,204 of bills due on the 15th
            Assert.Equal((1204m, 2517m, 0m), (m.Current.BillsBeforeNext, m.Current.CheckingLow, m.Current.HeldBack));
            Assert.Equal((new DateOnly(2027, 1, 28), 2), (m.Next!.Payday, m.Next.Nth));
            Assert.DoesNotContain(m.Next.Steps, s => s.Kind == PaydayStepKind.Card);
        }

        [Fact]
        public async Task Marking_steps_done_moves_a_hand_entered_balance_once_and_undo_puts_it_back()
        {
            var m = await Service.GetAsync(Me);
            foreach (var s in m.Current!.Steps) m = await Mark(s);

            Assert.True(m.Current!.AllDone);
            Assert.Equal(4000 - 40 - 1069m, (await Context.Debts.FindAsync(Loan.DebtId))!.Balance);
            Assert.Equal(3781m, m.Current.Steps.Sum(s => s.Amount));
            // Checking still shows 6,000; what was just paid has been taken off
            Assert.Equal(2517m, m.Checking!.Low);
            Assert.Equal((2279m, 0m, 1204m, 0m), (m.Checking.OnTheWay, m.Checking.ToPay, m.Checking.BillsDue, m.Checking.ToCome));

            // A second tap on the same step changes nothing
            await Mark(Step(m, PaydayStepKind.Debt, Loan.DebtId));
            Assert.Equal(2891m, (await Context.Debts.FindAsync(Loan.DebtId))!.Balance);
            m = await Mark(Step(m, PaydayStepKind.ExtraDebt, Loan.DebtId), done: false);
            Assert.Equal(3960m, (await Context.Debts.FindAsync(Loan.DebtId))!.Balance);
            Assert.Equal(1069m, Step(m, PaydayStepKind.ExtraDebt, Loan.DebtId).Amount);
        }

        [Fact]
        public async Task An_amount_the_page_did_not_show_is_refused()
        {
            var step = Step(await Service.GetAsync(Me), PaydayStepKind.Card, Amex.FinancialAccountId);
            await Assert.ThrowsAsync<CustomValidationException>(() => Mark(step with { Amount = 600 }));
            await Assert.ThrowsAsync<CustomValidationException>(() => Mark(step, payday: new DateOnly(2026, 12, 31)));
            Assert.Empty(Context.PaydaySteps);
        }

        [Fact]
        public async Task Two_days_later_the_amounts_are_the_same_and_new_charges_wait_for_the_next_payday()
        {
            Clock.Now = Clock.Now.AddDays(2);
            Add(Amex, new(2027, 1, 16), 75, "Shell", "Gas");
            Amex.CurrentBalance = 695;
            Context.SaveChanges();

            var m = await Service.GetAsync(Me);

            Assert.Equal(620m, Step(m, PaydayStepKind.Card, Amex.FinancialAccountId).Amount);
            Assert.Equal(75m, m.Next!.Steps.Single(s => s.Kind == PaydayStepKind.Card).Amount);
            Assert.Equal((695m, 75m, 0m), (m.Cards.Single(c => c.Name == "Amex").Balance, m.Cards.Single(c => c.Name == "Amex").ChargedSince, m.Cards.Single(c => c.Name == "Amex").Carried));
        }

        [Fact]
        public async Task A_payment_the_bank_shows_is_not_paid_twice()
        {
            Clock.Now = Clock.Now.AddDays(2);
            Add(Amex, new(2027, 1, 15), -620, "Payment", treatment: Treatment.CardPayment);
            Add(Checking, new(2027, 1, 15), 620, "Amex payment", treatment: Treatment.CardPayment);
            Amex.CurrentBalance = 0;
            Checking.CurrentBalance = 5380;
            Context.SaveChanges();

            var m = await Service.GetAsync(Me);
            var step = Step(m, PaydayStepKind.Card, Amex.FinancialAccountId);
            Assert.Equal((620m, true, false), (step.Amount, step.LooksPaid, step.Done));

            m = await Mark(step);
            Assert.Equal(0m, m.Cards.Single(c => c.Name == "Amex").Balance);
            Assert.DoesNotContain(m.Next!.Steps, s => s.Kind == PaydayStepKind.Card);
            // Already out of checking's balance, so marking it doesn't take it off again: 5,380 − 1,659 − 1,204
            Assert.Equal(2517m, m.Checking!.Low);
        }

        [Fact]
        public async Task A_balance_from_before_the_last_payday_is_called_out()
        {
            Amex.CurrentBalance = 920;
            Context.SaveChanges();

            var step = Step(await Service.GetAsync(Me), PaydayStepKind.Card, Amex.FinancialAccountId);

            Assert.Equal((920m, 300m), (step.Amount, step.Carried));
        }

        [Fact]
        public async Task After_the_steps_are_done_the_next_payday_takes_over()
        {
            var m = await Service.GetAsync(Me);
            foreach (var s in m.Current!.Steps) await Mark(s);
            Clock.Now = Clock.Now.AddDays(4);

            m = await Service.GetAsync(Me);

            Assert.Null(m.Current);
            Assert.Equal(new DateOnly(2027, 1, 28), m.Next!.Payday);
        }

        [Fact]
        public async Task The_schedule_matches_the_plan_and_names_the_payment_the_deadline_needs()
        {
            var plan = await Debts.GetPlanAsync(Me);

            // January has 1,753 left for the loan and February 1,143, so it's gone in March; Citi's $750 ends in August 2028
            Assert.Equal((new DateOnly(2027, 3, 1), new DateOnly(2028, 8, 1)), (plan.Selected.PaidOff[Loan.DebtId], plan.Selected.PaidOff[Citi.DebtId]));
            Assert.Equal((Loan.DebtId, 1753m, 220m), (plan.Payday!.ExtraDebtId!.Value, plan.Payday.ExtraThisMonth, plan.Payday.RegularThisMonth));
            var deadline = Assert.Single(plan.Payday.Deadlines);
            // 13,860 over the 20 months from February 2027 to September 2028
            Assert.Equal((false, 693m), (deadline.Missed, deadline.Needed));

            var tried = await Debts.GetPlanAsync(Me, tryDebtId: Citi.DebtId, tryPayment: 600);
            Assert.True(tried.Payday!.Deadlines[0].Missed);
            Assert.Equal(750m, (await Context.Debts.FindAsync(Citi.DebtId))!.PlannedPayment);
        }

        [Fact]
        public async Task The_payoff_month_does_not_move_when_payments_are_marked()
        {
            var before = await Debts.GetPlanAsync(Me);
            var m = await Service.GetAsync(Me);
            foreach (var s in m.Current!.Steps) await Mark(s);

            var after = await Debts.GetPlanAsync(Me);

            Assert.Equal(before.Selected.PaidOff[Loan.DebtId], after.Selected.PaidOff[Loan.DebtId]);
            Assert.Equal(before.Selected.Summary.TotalInterest, after.Selected.Summary.TotalInterest);
            // 1,069 of January's 1,753 is sent
            Assert.Equal(684m, after.Payday!.ExtraThisMonth);
        }

        [Fact]
        public async Task The_budget_sets_aside_the_regular_payments_and_leaves_the_extra_unassigned()
        {
            var jan = await Budgets.GetMonthAsync(Me, 2027, 1);
            Assert.Equal((220m, 5589m, 1753m, "Loan"), (jan.CommittedDebt, jan.Assigned, jan.Unassigned, jan.ExtraTo));
            Assert.Equal([("Citi", 140m), ("Loan", 80m)], jan.Commitments!.Select(c => (c.Name, c.Amount)).Order());
            Assert.Equal([("Checking", 1800m, 3004m), ("Amex", 620m, 1485m), ("BofA", 480m, 1100m)], jan.Accounts!.Select(a => (a.Name!, a.Spent, a.Available)));

            var feb = await Budgets.GetMonthAsync(Me, 2027, 2);
            Assert.Equal((830m, 1143m), (feb.CommittedDebt, feb.Unassigned));
            // The loan is gone by April
            Assert.Equal(750m, (await Budgets.GetMonthAsync(Me, 2027, 4)).CommittedDebt);
        }

        [Fact]
        public async Task Dining_past_its_hard_limit_gets_one_alert()
        {
            Add(Amex, new(2027, 1, 12), 95, "Pizza", "Dining");
            Context.SaveChanges();

            var month = await Budgets.GetMonthAsync(Me, 2027, 1);
            var dining = month.Lines.Single(l => l.Name == "Dining");

            Assert.Equal((215m, 15m, "Amex"), (dining.Spent, dining.OverLimit, dining.PaidFrom));
            Assert.Equal("OverLimit", Assert.Single(month.Alerts, a => a.CategoryId == dining.CategoryId).Kind);
        }

        [Fact]
        public async Task A_target_changed_for_later_months_leaves_other_targets_alone()
        {
            await Budgets.GetMonthAsync(Me, 2027, 2);
            var ids = Context.FinancialCategories.Where(c => c.UserId == Me).ToDictionary(c => c.FinancialCategoryId, c => c.Name);
            var dining = ids.First(c => c.Value == "Dining").Key;
            var pets = ids.First(c => c.Value == "Pets").Key;
            List<BudgetTargetSave> Targets(int month) => Context.BudgetMonths.Where(b => b.UserId == Me && b.Month == month).SelectMany(b => b.Targets).Select(t => new BudgetTargetSave(t.CategoryId, t.Amount, t.Rollover)).ToList();
            await Budgets.SaveTargetsAsync(Me, 2027, 2, Targets(2).Select(t => t.CategoryId == pets ? t with { Amount = 60 } : t).ToList());

            await Budgets.SaveTargetsAsync(Me, 2027, 1, Targets(1).Select(t => t.CategoryId == dining ? t with { Amount = 150 } : t).ToList(), andLater: true);

            Assert.Equal((150m, 60m), (Targets(2).Single(t => t.CategoryId == dining).Amount, Targets(2).Single(t => t.CategoryId == pets).Amount));
            Assert.Equal(130m, Targets(1).Single(t => t.CategoryId == pets).Amount);
        }

        [Fact]
        public async Task A_charge_on_the_wrong_card_needs_a_look_until_it_is_marked_fine()
        {
            var wrong = Add(BofA, new(2027, 1, 10), 30, "Cafe", "Dining");
            Add(BofA, new(2026, 12, 20), 30, "Cafe", "Dining");
            Context.SaveChanges();

            var found = await Transactions.SearchAsync(Me, new TransactionSearch(View: TransactionView.NeedsLook));
            Assert.Equal((1, 1), (found.Total, found.Counts.WrongAccount));
            Assert.Equal((wrong.BankTransactionId, "Amex"), (found.Items[0].Id, found.Items[0].ExpectedAccount));

            Assert.Null((await Transactions.UpdateAsync(Me, new TransactionUpdate(wrong.BankTransactionId, AccountChecked: true))).ExpectedAccount);
            Assert.Equal(0, (await Transactions.SearchAsync(Me, new TransactionSearch())).Counts.NeedsLook);
        }

        [Fact]
        public async Task Goals_wait_for_the_loan_except_one_marked_to_keep()
        {
            SavingsGoal Goal(string name, bool keep) => new() { UserId = Me, Name = name, TargetAmount = 1200, DueDate = new DateOnly(2027, 12, 31), CycleStart = new DateOnly(2027, 1, 1), KeepDuringPayoff = keep };
            Context.SavingsGoals.AddRange(Goal("Trip", false), Goal("Property tax", true));
            Context.SaveChanges();

            var goals = await Goals.GetGoalsAsync(Me);
            Assert.Equal((true, false), (goals.Goals.Single(g => g.Name == "Trip").IsPaused, goals.Goals.Single(g => g.Name == "Property tax").IsPaused));
            var kept = goals.Goals.Single(g => g.Name == "Property tax").RequiredMonthly;
            Assert.Equal(kept, goals.NeededThisMonth);
            Assert.Equal(kept, (await Budgets.GetMonthAsync(Me, 2027, 1)).CommittedGoals);
            // Once the loan is gone both count
            Assert.True((await Budgets.GetMonthAsync(Me, 2027, 5)).CommittedGoals > kept);
        }

        [Fact]
        public async Task Linking_the_loan_keeps_its_terms_and_counts_its_payment_and_interest_once()
        {
            var account = Account("First Card", "credit", 3850, AccountBudgetRole.Spending);
            Context.SaveChanges();
            // Opening the plan adds a debt for the new card, with guesses
            await Service.GetAsync(Me);
            Assert.Single(Context.Debts, d => d.FinancialAccountId == account.FinancialAccountId);
            Add(account, new(2027, 1, 10), 50, "INTEREST CHARGE", pfc: "BANK_FEES_INTEREST_CHARGE");
            Add(account, new(2027, 1, 11), -80, "PAYMENT THANK YOU", pfc: "LOAN_PAYMENTS_CREDIT_CARD_PAYMENT");
            Add(Checking, new(2027, 1, 11), 80, "First Card payment", pfc: "LOAN_PAYMENTS_CREDIT_CARD_PAYMENT");
            Context.SaveChanges();
            var spentBefore = (await Budgets.GetMonthAsync(Me, 2027, 1)).Spent;

            await Service.LinkDebtAsync(Me, Loan.DebtId, account.FinancialAccountId);

            var debt = Context.Debts.Single(d => d.DebtId == Loan.DebtId);
            Assert.Equal((DebtSource.Linked, 15m, 80m), (debt.Source, debt.Apr, debt.MinimumPayment));
            Assert.Equal(Loan.DebtId, Assert.Single(Context.Debts, d => d.FinancialAccountId == account.FinancialAccountId).DebtId);
            Assert.Equal(CardJob.PayingDown, account.CardJob);
            // The interest was a fee until the card joined the plan; now it's part of the debt's own payment
            Assert.Equal(spentBefore - 50, (await Budgets.GetMonthAsync(Me, 2027, 1)).Spent);
            var months = await Service.GetMonthsAsync(Me, 1);
            Assert.Equal(80m, months[0].DebtPaid);
            Assert.Equal(50m, (await Debts.GetPlanAsync(Me)).Payday!.InterestThisYear);
        }

        [Fact]
        public async Task A_mortgage_account_is_still_a_bill_and_a_loan_in_the_plan_is_not()
        {
            var mortgage = Account("Home loan", "loan", 200000, AccountBudgetRole.Ignore);
            var car = Account("Car loan", "loan", 5000, AccountBudgetRole.Ignore);
            Context.SaveChanges();
            Context.Debts.Add(new Debt { UserId = Me, Name = "Car", Source = DebtSource.Linked, FinancialAccountId = car.FinancialAccountId, Apr = 5, MinimumPayment = 300, IsActive = true, DetailsConfirmed = true });
            var house = Add(Checking, new(2027, 1, 12), 1500, "House", pfc: "LOAN_PAYMENTS_MORTGAGE_PAYMENT");
            Add(mortgage, new(2027, 1, 12), -1500, "Payment", pfc: "LOAN_PAYMENTS_MORTGAGE_PAYMENT");
            var auto = Add(Checking, new(2027, 1, 12), 300, "Auto", pfc: "LOAN_PAYMENTS_CAR_PAYMENT");
            Add(car, new(2027, 1, 12), -300, "Payment");
            Context.SaveChanges();

            await Service.GetAsync(Me);

            Assert.Equal((Treatment.Spending, Treatment.CardPayment), (house.Treatment, auto.Treatment));
        }

        [Fact]
        public async Task Months_show_income_spending_and_debt_paid_without_counting_card_payments()
        {
            Add(Amex, new(2027, 1, 14), -620, "Payment", treatment: Treatment.CardPayment);
            Add(Checking, new(2027, 1, 14), 620, "Amex", treatment: Treatment.CardPayment);
            Context.SaveChanges();
            await Mark(Step(await Service.GetAsync(Me), PaydayStepKind.Debt, Loan.DebtId));

            var jan = Assert.Single(await Service.GetMonthsAsync(Me, 12));

            Assert.Equal((3781m, 2900m, 40m, 841m, 77, true), (jan.Income, jan.Spending, jan.DebtPaid, jan.LeftOver, jan.SpendingPercent, jan.IsPartial));
        }

        [Fact]
        public async Task Settings_list_accounts_and_categories_and_a_category_is_saved_as_a_whole()
        {
            var settings = await Service.GetSettingsAsync(Me, 2027, 1);
            Assert.Equal((1502m, Checking.FinancialAccountId, 3), (settings.BillsPerPayday, settings.CheckingInUseId, settings.Accounts.Count));
            var dining = settings.Categories.Single(c => c.Name == "Dining" && c.Target > 0);

            await Service.SaveCategoryPlanAsync(Me, new CategoryPlanModel(dining.CategoryId, BofA.FinancialAccountId, 5, null));
            var saved = (await Service.GetSettingsAsync(Me, 2027, 1)).Categories.Single(c => c.CategoryId == dining.CategoryId);
            Assert.Equal((BofA.FinancialAccountId, 5, null), (saved.PaidFromAccountId!.Value, saved.DueDay!.Value, saved.MonthlyLimit));

            await Assert.ThrowsAsync<CustomValidationException>(() => Service.SaveCategoryPlanAsync(Me, new CategoryPlanModel(dining.CategoryId, 999, null, null)));
            await Assert.ThrowsAsync<CustomValidationException>(() => Service.SaveCategoryPlanAsync("someone-else", new CategoryPlanModel(dining.CategoryId, null, null, null)));
            await Service.SaveSettingsAsync(Me, new SavePaydaySettingsModel(1500, null, false));
            Assert.Equal(1500m, (await Service.GetAsync(Me)).Checking!.Cushion);
        }

        [Fact]
        public async Task Someone_with_nothing_set_up_gets_a_list_of_what_to_do()
        {
            var m = await Service.GetAsync("new-person");

            Assert.Equal(["NoPaycheck", "NoChecking", "NoTargets"], m.Setup.Select(s => s.Code));
            Assert.Null(m.Current);
        }
    }
}
