using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Assistant.Models;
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

namespace Elysian.Tests.Assistant
{
    /// <summary>
    /// The planner, drafts, per-person limits and kept history (docs/agent-first-plan.md §9), offline with the fake model
    /// on an in-memory database with two people.
    /// </summary>
    public sealed class AssistantPlannerTests : IDisposable
    {
        private const string Other = "other-swa-id";
        private readonly TestHost host = new();
        private readonly FakeClock clock = new(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));
        private static readonly DateOnly Today = new(2026, 12, 1);
        private readonly FinancialAccount checking, card;
        private readonly FinancialCategory groceries, dining;
        private readonly AssistantTools tools;
        private readonly DebtService debts;
        private readonly BudgetMonthService budgets;
        private readonly TransactionService transactions;
        private readonly CategoryService categories;
        private readonly AssistantSettings settings = new() { Enabled = true, PerDay = 30, PerMinute = 100 };
        private long nextId = 1;

        public AssistantPlannerTests()
        {
            var protector = Protector(Settings());
            var mine = SeedBank(host, protector).Item;
            SeedBank(host, protector, "access-sandbox-2", Other, 2, "item-2");
            checking = new FinancialAccount { PlaidAccountId = "chk", Name = "Checking", Mask = "4410", Type = "depository", InstitutionAccessItemId = mine.InstitutionAccessItemId, BudgetRole = AccountBudgetRole.Spending };
            card = new FinancialAccount { PlaidAccountId = "boa", Name = "Bank of America", Mask = "7781", Type = "credit", Subtype = "credit card", CurrentBalance = 5400, InstitutionAccessItemId = mine.InstitutionAccessItemId, BudgetRole = AccountBudgetRole.Spending };
            host.Context.FinancialAccounts.AddRange(checking, card);
            groceries = new FinancialCategory { Name = "Groceries", UserId = Me, Group = CategoryGroup.Flexible, SystemKey = "groceries" };
            dining = new FinancialCategory { Name = "Dining out", UserId = Me, Group = CategoryGroup.Flexible, SystemKey = "dining" };
            host.Context.FinancialCategories.AddRange(groceries, dining);
            host.Context.SaveChanges();
            Spend(card, Today, 343, groceries, "Costco");
            Spend(checking, Today, 58, dining, "Thai Place");
            host.Context.SaveChanges();

            categories = new CategoryService(host.Context, Financial.PlaidServiceTests.Mapper);
            var classifier = new TransactionClassifier(host.Context, categories, clock);
            transactions = new TransactionService(host.Context, classifier);
            budgets = new BudgetMonthService(host.Context, classifier, clock);
            debts = new DebtService(host.Context, clock);
            tools = new AssistantTools(host.Context, budgets, new GoalService(host.Context, clock), debts, transactions, clock);
        }

        public void Dispose() => host.Dispose();

        private void Spend(FinancialAccount account, DateOnly date, decimal amount, FinancialCategory category, string name)
        {
            host.Context.BankTransactions.Add(new BankTransaction
            {
                PlaidTransactionId = $"t{nextId++}",
                FinancialAccountId = account.FinancialAccountId,
                Amount = amount,
                Name = name,
                MerchantName = name,
                MerchantKey = CategoryCatalog.MerchantKey(name),
                Date = date,
                BudgetDate = date,
                CategoryId = category.FinancialCategoryId,
                CategorySource = ClassificationSource.User,
                Treatment = Treatment.Spending,
                TreatmentSource = ClassificationSource.User,
                ClassifiedAt = clock.GetUtcNow(),
            });
        }

        private AssistantActions Drafts() =>
            new(host.Context, tools, transactions, budgets, categories, clock, NullLogger<AssistantActions>.Instance, debts, null, new Monitor<AssistantSettings>(settings));

        private AssistantService Service() =>
            new(host.Context, new Monitor<AssistantSettings>(settings), new AssistantLimiter(host.Context, new Monitor<AssistantSettings>(settings), clock), tools,
                new FakeAssistantModel(), new TransactionClassifier(host.Context, categories, clock), clock, NullLogger<AssistantService>.Instance,
                new Monitor<PlannerSettings>(new PlannerSettings()), Drafts(), new AssistantHistory(host.Context, clock));

        private static AskPlannerRequest Ask(string request, Guid? draftId = null, Guid? conversationId = null, bool canChange = true) =>
            new(request, null, Today, "plan", null, draftId, conversationId, canChange);

        private Task<PlannerReply> TransferPlan(Guid? draftId = null) =>
            Service().AskPlannerAsync(Me, Ask("I moved $14,100 to a balance transfer card. How much should I pay a month to finish on time?", draftId));

        private static AssistantActionModel Card(AssistantDraftModel draft, string kind) => draft.Actions.Single(a => a.Kind == kind);

        // ---- a draft from one request ----

        [Fact]
        public async Task A_plan_request_comes_back_as_a_draft_and_changes_nothing()
        {
            var reply = await TransferPlan();

            Assert.Equal("drafted", reply.Status);
            var draft = reply.Draft!;
            Assert.Equal(("proposed", "Balance transfer payoff plan", true), (draft.Status, draft.Title, draft.CanApply));
            Assert.Equal(["Debt", "DebtPayment", "DebtPlan", "Watch"], draft.Actions.Select(a => a.Kind));
            Assert.Equal("Add debt: Balance transfer card", Card(draft, "Debt").Title);
            Assert.Equal("Pay $2,500–3,000 to Bank of America on Thu Dec 3", Card(draft, "DebtPayment").Title);
            // 14,100 over the 20 payments from January 2027 to August 2028
            Assert.Contains(Card(draft, "Debt").Changes, c => c is { Label: "Monthly payment", After: "$705" });
            Assert.Equal("$705", reply.Highlights.Single(h => h.Label == "Monthly payment").Value);
            Assert.Contains(reply.Understood, u => u.Value == "kept as a range");
            Assert.Equal(TimeSpan.FromHours(24), draft.ExpiresAt - draft.CreatedAt);

            // The draft as a what-if the page can draw: the new card, the saved one, and the dated payment
            Assert.NotNull(draft.Simulation);
            Assert.Equal(705m, draft.Simulation!.Debts.Single(d => d.DebtId < 0).PlannedPayment);
            Assert.Equal(2500m, Assert.Single(draft.Simulation.Payments!).Amount);

            // Nothing is saved but the proposal itself
            Assert.Single(host.Context.Debts);
            Assert.Empty(host.Context.DebtPlanPayments);
            Assert.Empty(host.Context.DebtPlans);
            Assert.Empty(host.Context.AssistantWatches);
        }

        [Fact]
        public async Task Applying_a_draft_makes_every_change_and_the_old_pages_see_them()
        {
            var draft = (await TransferPlan()).Draft!;

            var result = await Drafts().ConfirmDraftAsync(Me, draft.Id, null, Today);

            Assert.Equal(("done", "4 changes applied.", "confirmed", true), (result.Outcome, result.Message, result.Draft.Status, result.Draft.CanUndo));
            Assert.All(result.Draft.Actions, a => Assert.Equal("confirmed", a.Status));

            var plan = await debts.GetPlanAsync(Me, 0, Today);
            var transfer = plan.Debts.Single(d => d.Name == "Balance transfer card");
            Assert.Equal((14100m, 0m, new DateOnly(2028, 9, 30), 705m, new DateOnly(2027, 1, 1)),
                (transfer.Balance, transfer.PromoApr!.Value, transfer.PayoffBy!.Value, transfer.PlannedPayment!.Value, transfer.StartMonth!.Value));
            var payment = Assert.Single(plan.Payments!);
            Assert.Equal((new DateOnly(2026, 12, 3), 2500m, 3000m), (payment.Date, payment.Amount, payment.AmountHigh!.Value));
            Assert.True(plan.HasPlannerSettings);
            Assert.Equal(new DateOnly(2028, 8, 1), plan.Selected.PaidOff[transfer.DebtId]);
            Assert.Empty(plan.Selected.Missed!);
            Assert.Equal("new_card", host.Context.AssistantWatches.Single().Kind);

            // The Budget page's set-aside: December has the dated payment, January the planned one
            var shared = plan.Plan!.MonthlyAmount;
            Assert.Equal(shared + 2500m, (await budgets.GetMonthAsync(Me, 2026, 12, Today)).CommittedDebt);
            Assert.Equal(shared + 705m, (await budgets.GetMonthAsync(Me, 2027, 1, Today)).CommittedDebt);
        }

        [Fact]
        public async Task Undoing_a_draft_puts_everything_back()
        {
            var draft = (await TransferPlan()).Draft!;
            await Drafts().ConfirmDraftAsync(Me, draft.Id, null, Today);

            var undone = await Drafts().UndoDraftAsync(Me, draft.Id);

            Assert.Equal(("undone", "Undone: everything is back as it was.", "undone"), (undone.Outcome, undone.Message, undone.Draft.Status));
            Assert.Equal("Bank of America", host.Context.Debts.Single().Name);
            Assert.Empty(host.Context.DebtPlanPayments);
            Assert.Empty(host.Context.DebtPlans);
            Assert.Empty(host.Context.AssistantWatches);
            await Assert.ThrowsAsync<ConflictException>(() => Drafts().ConfirmDraftAsync(Me, draft.Id, null, Today));
        }

        [Fact]
        public async Task A_change_can_be_left_out_when_applying()
        {
            var draft = (await TransferPlan()).Draft!;
            var watch = Card(draft, "Watch").Id;

            var result = await Drafts().ConfirmDraftAsync(Me, draft.Id, [watch], Today);

            Assert.Equal("3 changes applied.", result.Message);
            Assert.Empty(host.Context.AssistantWatches);
            Assert.DoesNotContain(result.Draft.Actions, a => a.Kind == "Watch");
            Assert.Equal(2, host.Context.Debts.Count());
        }

        [Fact]
        public async Task A_draft_that_moved_since_it_was_made_asks_to_be_checked_again()
        {
            var draft = (await TransferPlan()).Draft!;
            // Meanwhile, another payment to the same card on the same day is added on the page
            var debt = host.Context.Debts.Single();
            await debts.SavePaymentAsync(Me, new DebtPaymentModel { DebtId = debt.DebtId, Date = new DateOnly(2026, 12, 3), Amount = 100 }, Today);

            var stale = await Drafts().ConfirmDraftAsync(Me, draft.Id, null, Today);

            Assert.Equal(("stale", "proposed"), (stale.Outcome, stale.Draft.Status));
            Assert.Contains(Card(stale.Draft, "DebtPayment").Warnings, w => w.Contains("already have 1 payment"));
            Assert.Single(host.Context.Debts);

            var done = await Drafts().ConfirmDraftAsync(Me, draft.Id, null, Today);
            Assert.Equal("done", done.Outcome);
            Assert.Equal(2, host.Context.DebtPlanPayments.Count());
        }

        [Fact]
        public async Task A_change_can_be_edited_on_the_page_before_applying()
        {
            var draft = (await TransferPlan()).Draft!;
            var debt = Card(draft, "Debt").Id;

            var revised = await Drafts().ReviseDraftAsync(Me, draft.Id, debt, JsonDocument.Parse("""{ "planned_payment": 800 }""").RootElement, Today);

            Assert.Contains(Card(revised, "Debt").Changes, c => c is { Label: "Monthly payment", After: "$800" });
            Assert.Equal(800m, revised.Simulation!.Debts.Single(d => d.DebtId < 0).PlannedPayment);
            // Only what a page may edit, and only values that pass the same checks
            await Assert.ThrowsAsync<CustomValidationException>(() => Drafts().ReviseDraftAsync(Me, draft.Id, debt, JsonDocument.Parse("""{ "name": "Other" }""").RootElement, Today));
            await Assert.ThrowsAsync<CustomValidationException>(() => Drafts().ReviseDraftAsync(Me, draft.Id, debt, JsonDocument.Parse("""{ "planned_payment": -5 }""").RootElement, Today));

            await Drafts().ConfirmDraftAsync(Me, draft.Id, null, Today);
            Assert.Equal(800m, host.Context.Debts.Single(d => d.Name == "Balance transfer card").PlannedPayment);
        }

        [Fact]
        public async Task Asking_again_about_an_open_draft_changes_that_draft()
        {
            var first = (await TransferPlan()).Draft!;

            var second = (await TransferPlan(first.Id)).Draft!;

            Assert.Equal(first.Id, second.Id);
            Assert.Equal(4, second.Actions.Count);
            Assert.Single(host.Context.AssistantDrafts);
        }

        [Fact]
        public async Task A_draft_belongs_to_the_person_who_asked_and_expires()
        {
            var draft = (await TransferPlan()).Draft!;

            await Assert.ThrowsAsync<NotFoundException>(() => Drafts().GetDraftAsync(Other, draft.Id, true));
            await Assert.ThrowsAsync<NotFoundException>(() => Drafts().ConfirmDraftAsync(Other, draft.Id, null));
            Assert.Empty(await Drafts().ListDraftsAsync(Other));
            Assert.Equal(("proposed", 4), ((await Drafts().ListDraftsAsync(Me)).Single().Status, (await Drafts().ListDraftsAsync(Me)).Single().Changes));
            // Someone who can read budgets but not change them sees it, view only
            Assert.False((await Drafts().GetDraftAsync(Me, draft.Id, canChange: false)).CanApply);
            // One change of a draft can't be confirmed by itself, as a drawer card can
            await Assert.ThrowsAsync<ConflictException>(() => Drafts().ConfirmAsync(Me, draft.Actions[0].Id, null));

            clock.Now = clock.Now.AddHours(25);
            Assert.Equal("expired", (await Drafts().GetDraftAsync(Me, draft.Id, true)).Status);
            await Assert.ThrowsAsync<ConflictException>(() => Drafts().ConfirmDraftAsync(Me, draft.Id, null));
            Assert.Single(host.Context.Debts);
        }

        [Fact]
        public async Task A_discarded_draft_cannot_be_applied()
        {
            var draft = (await TransferPlan()).Draft!;

            var cancelled = await Drafts().CancelDraftAsync(Me, draft.Id);

            Assert.Equal(("cancelled", "cancelled"), (cancelled.Outcome, cancelled.Draft.Status));
            await Assert.ThrowsAsync<ConflictException>(() => Drafts().ConfirmDraftAsync(Me, draft.Id, null));
        }

        // ---- other requests ----

        [Fact]
        public async Task A_budget_request_drafts_targets_with_reasons_and_undo_restores_them()
        {
            await budgets.SaveTargetsAsync(Me, 2026, 12, [new BudgetTargetSave(groceries.FinancialCategoryId, 600, false)]);

            var reply = await Service().AskPlannerAsync(Me, Ask("Build my budget for this month"));

            var targets = Card(reply.Draft!, "Targets");
            Assert.Equal("Set 2 targets for December 2026", targets.Title);
            // Costco $343 → $350, replacing $600; Thai Place $58 → $60, where there was none
            Assert.Contains(targets.Changes, c => c is { Label: "Groceries", Before: "$600", After: "$350", Note: "spent so far this month, rounded up" });
            Assert.Contains(targets.Changes, c => c is { Label: "Dining out", Before: "$0", After: "$60" });

            await Drafts().ConfirmDraftAsync(Me, reply.Draft!.Id, null, Today);
            var lines = (await budgets.GetMonthAsync(Me, 2026, 12, Today)).Lines.ToDictionary(l => l.Name, l => l.Target);
            Assert.Equal((350m, 60m), (lines["Groceries"], lines["Dining out"]));

            await Drafts().UndoDraftAsync(Me, reply.Draft.Id);
            lines = (await budgets.GetMonthAsync(Me, 2026, 12, Today)).Lines.ToDictionary(l => l.Name, l => l.Target);
            Assert.Equal((600m, 0m), (lines["Groceries"], lines.GetValueOrDefault("Dining out")));
        }

        [Fact]
        public async Task A_question_with_nothing_to_apply_is_answered_without_a_draft()
        {
            var reply = await Service().AskPlannerAsync(Me, Ask("Did my debt go down this month?"));

            Assert.Equal("answered", reply.Status);
            Assert.Null(reply.Draft);
            // $343 charged on the card and nothing paid: the debt grew by that much
            Assert.Equal("-$343.00", reply.Highlights.Single(h => h.Label == "Came off the debt").Value.Replace("(", "-").Replace(")", ""));
            Assert.Equal("/cards", Assert.Single(reply.Links).To);
            Assert.Empty(host.Context.AssistantDrafts);
        }

        [Fact]
        public async Task The_planner_can_ask_a_question_or_offer_options_before_drafting()
        {
            var asked = await Service().AskPlannerAsync(Me, Ask("Set up my balance transfer #ask"));
            Assert.Equal(("needs_clarification", null), (asked.Status, asked.Draft));
            Assert.Equal(["3%", "5%", "No fee", "Not sure"], Assert.Single(asked.Questions).Options);

            foreach (var d in (await debts.GetPlanAsync(Me, 0, Today)).Debts)
            {
                d.Apr = 24.99m;
                d.MinimumPayment = 100;
                await debts.SaveDebtAsync(Me, d);
            }
            var compared = await Service().AskPlannerAsync(Me, Ask("Compare paying a little extra with a lot extra"));
            Assert.Equal(2, compared.Options.Count);
            // $200 a month against $400 on $5,400: the bigger payment finishes sooner and costs less interest
            Assert.Equal((200m, 400m), (compared.Options[0].HighestMonth, compared.Options[1].HighestMonth));
            Assert.True(compared.Options[1].Months < compared.Options[0].Months);
            Assert.True(compared.Options[1].TotalInterest < compared.Options[0].TotalInterest);
            Assert.Null(compared.Draft);
        }

        [Fact]
        public async Task The_drawer_has_no_planner_tools()
        {
            var call = new ModelToolCall("toolu_1", "propose_debt", JsonDocument.Parse("""{ "name": "Card", "balance": 100 }""").RootElement);

            var outcome = await tools.RunAsync(Me, Today, call, CancellationToken.None);

            Assert.True(outcome.IsError);
            Assert.Empty(host.Context.AssistantActions);
            Assert.DoesNotContain(AssistantTools.Definitions, d => d.Name is "propose_debt" or "simulate_debt_plan");
            Assert.Contains(AssistantTools.PlannerDefinitions, d => d.Name == "simulate_debt_plan");
        }

        // ---- limits (§11) ----

        [Fact]
        public async Task A_persons_own_limits_replace_the_defaults_for_them_only()
        {
            host.Context.AssistantUserSettings.Add(new AssistantUserSetting { UserId = Me, PerDay = 500 });
            host.Context.SaveChanges();
            settings.PerDay = 1;

            // Me: two questions, though the default allows one
            await Service().AskPlannerAsync(Me, Ask("Did my debt go down this month?"));
            var second = await Service().AskPlannerAsync(Me, Ask("Did my debt go down this month?"));
            Assert.Equal((500, 2, 498), (second.Usage.DailyLimit, second.Usage.UsedToday, second.Usage.RemainingToday));

            // Someone else is held to the default
            await Service().AskPlannerAsync(Other, Ask("Did my debt go down this month?"));
            var over = await Assert.ThrowsAsync<TooManyRequestsException>(() => Service().AskPlannerAsync(Other, Ask("Did my debt go down this month?")));
            Assert.Contains("today's 1 questions", over.Message);
        }

        [Fact]
        public async Task A_draft_counts_as_one_confirmed_change()
        {
            settings.ConfirmsPerDay = 1;
            var first = (await TransferPlan()).Draft!;
            await Drafts().ConfirmDraftAsync(Me, first.Id, null, Today);

            var second = (await Service().AskPlannerAsync(Me, Ask("Build my budget for this month"))).Draft!;
            await Assert.ThrowsAsync<TooManyRequestsException>(() => Drafts().ConfirmDraftAsync(Me, second.Id, null, Today));

            // Their own higher limit lets it through
            host.Context.AssistantUserSettings.Add(new AssistantUserSetting { UserId = Me, ConfirmsPerDay = 100 });
            host.Context.SaveChanges();
            Assert.Equal("done", (await Drafts().ConfirmDraftAsync(Me, second.Id, null, Today)).Outcome);
        }

        // ---- history (§12) ----

        [Fact]
        public async Task Nothing_is_kept_unless_the_person_switches_history_on()
        {
            var reply = await Service().AskPlannerAsync(Me, Ask("Did my debt go down this month?"));

            Assert.Null(reply.ConversationId);
            Assert.False(reply.Usage.KeepsHistory);
            Assert.Empty(host.Context.AssistantConversations);
            Assert.Empty(host.Context.AssistantMessages);
        }

        [Fact]
        public async Task Kept_conversations_can_be_read_back_continued_and_deleted_by_their_owner_only()
        {
            var history = new AssistantHistory(host.Context, clock);
            await history.SetKeepAsync(Me, true);

            var first = await Service().AskPlannerAsync(Me, Ask("Did my debt go down this month?"));
            var second = await Service().AskPlannerAsync(Me, Ask("Did my debt go down this month?", conversationId: first.ConversationId));
            clock.Now = clock.Now.AddMinutes(5);
            var drawer = await Service().AskAsync(Me, new AskAssistantRequest("How much did I spend at Costco?", null, Today, "budget", null));

            Assert.True(second.Usage.KeepsHistory);
            Assert.Equal(first.ConversationId, second.ConversationId);
            var list = await history.ListAsync(Me);
            Assert.Equal(["drawer", "planner"], list.Select(c => c.Surface));
            Assert.Equal(("Did my debt go down this month?", 2), (list[1].Title, list[1].Exchanges));

            var conversation = await history.GetAsync(Me, first.ConversationId!.Value);
            Assert.Equal(["user", "assistant", "user", "assistant"], conversation.Messages.Select(m => m.Role));
            // An answer comes back as the page showed it
            Assert.Equal("answered", conversation.Messages[1].Reply!.Value.GetProperty("status").GetString());
            Assert.NotNull(drawer.ConversationId);

            await Assert.ThrowsAsync<NotFoundException>(() => history.GetAsync(Other, first.ConversationId.Value));
            await Assert.ThrowsAsync<NotFoundException>(() => history.DeleteAsync(Other, first.ConversationId.Value));
            Assert.Empty(await history.ListAsync(Other));

            await history.DeleteAsync(Me, first.ConversationId.Value);
            Assert.Single(await history.ListAsync(Me));
            Assert.Equal(1, await history.DeleteAllAsync(Me));
            Assert.Empty(host.Context.AssistantMessages);
        }

        [Fact]
        public async Task Old_conversations_are_removed_after_a_year_and_switching_off_stops_saving()
        {
            var history = new AssistantHistory(host.Context, clock);
            await history.SetKeepAsync(Me, true);
            await Service().AskPlannerAsync(Me, Ask("Did my debt go down this month?"));

            clock.Now = clock.Now.AddMonths(11);
            Assert.Equal(0, await history.CleanupAsync(12));
            clock.Now = clock.Now.AddMonths(2);
            Assert.Equal(1, await history.CleanupAsync(12));
            Assert.Empty(host.Context.AssistantConversations);

            await history.SetKeepAsync(Me, false);
            var reply = await Service().AskPlannerAsync(Me, new AskPlannerRequest("Did my debt go down this month?", null, DateOnly.FromDateTime(clock.Now.UtcDateTime), "plan", null, null, null));
            Assert.Null(reply.ConversationId);
        }

        private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
        {
            public T CurrentValue => value;
            public T Get(string? name) => value;
            public IDisposable? OnChange(Action<T, string?> listener) => null;
        }
    }
}
