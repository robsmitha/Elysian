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
    /// <summary>The Plan page's notices and views on demand (docs/agent-first-plan.md §7, §8)</summary>
    public sealed class PlannerExtrasTests : IDisposable
    {
        private const string Other = "other-swa-id";
        private readonly TestHost host = new();
        private readonly FakeClock clock = new(new DateTimeOffset(2026, 12, 1, 15, 0, 0, TimeSpan.Zero));
        private static readonly DateOnly Today = new(2026, 12, 1);
        private readonly FinancialAccount checking, card;
        private readonly FinancialCategory groceries;
        private readonly AssistantTools tools;
        private readonly DebtService debts;
        private readonly CardService cards;
        private readonly InstitutionAccessItem item;
        private long nextId = 1;

        public PlannerExtrasTests()
        {
            var protector = Protector(Settings());
            item = SeedBank(host, protector).Item;
            SeedBank(host, protector, "access-sandbox-2", Other, 2, "item-2");
            checking = new FinancialAccount { PlaidAccountId = "chk", Name = "Checking", Mask = "4410", Type = "depository", InstitutionAccessItemId = item.InstitutionAccessItemId, BudgetRole = AccountBudgetRole.Spending };
            card = new FinancialAccount { PlaidAccountId = "amex", Name = "Amex", Mask = "1007", Type = "credit", Subtype = "credit card", CurrentBalance = 8700, InstitutionAccessItemId = item.InstitutionAccessItemId, BudgetRole = AccountBudgetRole.Spending };
            host.Context.FinancialAccounts.AddRange(checking, card);
            groceries = new FinancialCategory { Name = "Groceries", UserId = Me, Group = CategoryGroup.Flexible, SystemKey = "groceries" };
            host.Context.FinancialCategories.Add(groceries);
            host.Context.SaveChanges();
            Add(checking, Today, 120, Treatment.Spending, "Costco", groceries);
            Add(checking, new DateOnly(2026, 11, 12), 310, Treatment.Spending, "Costco", groceries);
            host.Context.SaveChanges();

            var categories = new CategoryService(host.Context, Financial.PlaidServiceTests.Mapper);
            var classifier = new TransactionClassifier(host.Context, categories, clock);
            debts = new DebtService(host.Context, clock);
            cards = new CardService(host.Context, clock);
            tools = new AssistantTools(host.Context, new BudgetMonthService(host.Context, classifier, clock), new GoalService(host.Context, clock), debts,
                new TransactionService(host.Context, classifier), clock, cards);
        }

        public void Dispose() => host.Dispose();

        private void Add(FinancialAccount account, DateOnly date, decimal amount, Treatment treatment, string name, FinancialCategory? category = null, string? pfc = null)
        {
            host.Context.BankTransactions.Add(new BankTransaction
            {
                PlaidTransactionId = $"t{nextId++}",
                FinancialAccountId = account.FinancialAccountId,
                Amount = amount,
                Name = name,
                MerchantName = name,
                MerchantKey = CategoryCatalog.MerchantKey(name),
                PfcPrimary = pfc,
                Date = date,
                BudgetDate = date,
                CategoryId = category?.FinancialCategoryId,
                CategorySource = ClassificationSource.User,
                Treatment = treatment,
                TreatmentSource = ClassificationSource.User,
                ClassifiedAt = clock.GetUtcNow(),
            });
        }

        private PlannerNotices Notices() => new(host.Context, debts, cards, clock);

        private async Task<DebtModel> CardDebtAsync()
        {
            var debt = (await debts.GetPlanAsync(Me, 0, Today)).Debts.Single();
            debt.Apr = 25.99m;
            debt.MinimumPayment = 100;
            return await debts.SaveDebtAsync(Me, debt);
        }

        // ---- notices ----

        [Fact]
        public async Task A_watched_balance_that_moves_becomes_a_notice_with_a_request_to_hand_the_planner()
        {
            host.Context.AssistantWatches.Add(new AssistantWatch { UserId = Me, Kind = "balance_change", FinancialAccountId = card.FinancialAccountId, Label = "Balance transfer posts", StartBalance = 8700, ExpectedChange = -8600, CreatedAt = clock.Now });
            host.Context.SaveChanges();
            Assert.DoesNotContain(await Notices().GetAsync(Me, Today), n => n.Kind == "watch");

            // A small payment isn't the transfer; the transfer is
            card.CurrentBalance = 8200;
            host.Context.SaveChanges();
            Assert.DoesNotContain(await Notices().GetAsync(Me, Today), n => n.Kind == "watch");
            card.CurrentBalance = 100;
            host.Context.SaveChanges();

            var notice = (await Notices().GetAsync(Me, Today)).Single(n => n.Kind == "watch");
            Assert.Equal(("Balance transfer posts", "Amex went from $8,700 to $100.", "info"), (notice.Title, notice.Text, notice.Tone));
            Assert.Contains("Update my payoff plan", notice.Ask);
            Assert.Empty(await Notices().GetAsync(Other, Today));

            await Notices().DismissAsync(Other, notice.Key);
            Assert.Contains(await Notices().GetAsync(Me, Today), n => n.Key == notice.Key);
            await Notices().DismissAsync(Me, notice.Key);
            Assert.DoesNotContain(await Notices().GetAsync(Me, Today), n => n.Key == notice.Key);
        }

        [Fact]
        public async Task A_newly_linked_card_is_noticed_when_it_was_being_waited_for()
        {
            host.Context.AssistantWatches.Add(new AssistantWatch { UserId = Me, Kind = "new_card", Label = "The balance transfer card is linked", StartBalance = card.FinancialAccountId, CreatedAt = clock.Now });
            host.Context.SaveChanges();
            Assert.DoesNotContain(await Notices().GetAsync(Me, Today), n => n.Kind == "watch");

            clock.Now = clock.Now.AddHours(3);
            var linked = new FinancialAccount { PlaidAccountId = "bt", Name = "Citi Simplicity", Type = "credit", Subtype = "credit card", CurrentBalance = 14100, InstitutionAccessItemId = item.InstitutionAccessItemId };
            host.Context.FinancialAccounts.Add(linked);
            host.Context.SaveChanges();

            var notice = (await Notices().GetAsync(Me, Today)).Single(n => n.Kind == "watch");
            Assert.Equal("Citi Simplicity is linked, with a balance of $14,100.", notice.Text);
        }

        [Fact]
        public async Task A_promo_rate_ending_soon_with_money_still_owed_is_a_warning()
        {
            var debt = await CardDebtAsync();
            debt.PromoApr = 0;
            debt.PromoEndsOn = new DateOnly(2027, 2, 15);
            await debts.SaveDebtAsync(Me, debt);
            await debts.SavePlanAsync(Me, new SaveDebtPlanModel(1000, DebtStrategy.Avalanche, null), Today);

            var notice = (await Notices().GetAsync(Me, Today)).Single(n => n.Kind == "promo");

            // $8,700 less three payments of $1,000 by the end of February
            Assert.Equal(("warning", "Amex’s promo rate ends Feb 15"), (notice.Tone, notice.Title));
            Assert.Contains("$5,700", notice.Text);
            Assert.Contains("25.99%", notice.Text);

            // A plan that clears it in time has nothing to warn about
            await debts.SavePlanAsync(Me, new SaveDebtPlanModel(3000, DebtStrategy.Avalanche, null), Today);
            Assert.DoesNotContain(await Notices().GetAsync(Me, Today), n => n.Kind == "promo");
        }

        [Fact]
        public async Task A_planned_payment_is_announced_when_due_and_flagged_when_it_never_arrived()
        {
            var debt = await CardDebtAsync();
            await debts.SavePaymentAsync(Me, new DebtPaymentModel { DebtId = debt.DebtId, Date = new DateOnly(2026, 12, 3), Amount = 2500, AmountHigh = 3000 }, Today);

            var due = (await Notices().GetAsync(Me, Today)).Single(n => n.Kind == "payment_due");
            Assert.Equal("$2,500–3,000 to Amex is planned for Thursday", due.Title);

            // A week later nothing like it has posted
            clock.Now = clock.Now.AddDays(8);
            var later = new DateOnly(2026, 12, 9);
            var missed = (await Notices().GetAsync(Me, later)).Single(n => n.Kind == "payment_missed");
            Assert.Contains("planned for Dec 3", missed.Text);

            // It did arrive, a day late and a little over the low end
            Add(card, new DateOnly(2026, 12, 4), -2600, Treatment.CardPayment, "Payment thank you");
            host.Context.SaveChanges();
            Assert.DoesNotContain(await Notices().GetAsync(Me, later), n => n.Kind == "payment_missed");
        }

        [Fact]
        public async Task A_card_that_is_not_doing_its_job_is_a_warning()
        {
            Add(card, Today, 64, Treatment.Spending, "Thai Place");
            host.Context.SaveChanges();
            Assert.DoesNotContain(await Notices().GetAsync(Me, Today), n => n.Kind == "card");

            await cards.SetJobAsync(Me, card.FinancialAccountId, CardJob.PayingDown);

            var notice = (await Notices().GetAsync(Me, Today)).Single(n => n.Kind == "card");
            Assert.Equal(("New charges on Amex", "/cards"), (notice.Title, notice.Link!.To));
            Assert.StartsWith("$64 this month", notice.Text);
        }

        // ---- views ----

        private static ViewSpec Spec() => new()
        {
            Title = "Costco",
            Blocks =
            [
                new ViewBlockSpec { Type = "total", Merchant = "costco", Range = "last_3_months" },
                new ViewBlockSpec { Type = "trend", Merchant = "costco", Months = 3 },
                new ViewBlockSpec { Type = "breakdown", Range = "this_month", GroupBy = "category" },
                new ViewBlockSpec { Type = "transactions", Merchant = "costco", Limit = 5 },
                new ViewBlockSpec { Type = "cards" },
                new ViewBlockSpec { Type = "payoff" },
                new ViewBlockSpec { Type = "budget" },
            ],
        };

        [Fact]
        public async Task A_view_is_filled_with_the_same_numbers_the_pages_show()
        {
            var view = await new ViewService(host.Context, tools, clock).RenderAsync(Me, Spec(), Today);

            Assert.All(view.Blocks, b => Assert.Null(b.Error));
            var total = view.Blocks[0];
            Assert.Equal(("Costco", "2 transactions, the last 3 months", 430m), (total.Title.ToLowerInvariant() == "costco" ? "Costco" : total.Title, total.Subtitle, total.Numbers.Single().Value));
            Assert.StartsWith("/transactions?", total.Link!.To);
            // Bars for September to November, then December so far
            Assert.Equal([0m, 0m, 310m, 120m], view.Blocks[1].Chart!.Values);
            Assert.Equal(["Groceries", "$120", "100%"], view.Blocks[2].Rows!.Single());
            Assert.Equal(["Dec 1", "Costco", "Groceries", "$120"], view.Blocks[3].Rows![0]);
            Assert.Equal("Amex", view.Blocks[4].Rows!.Single()[0]);
            Assert.Equal(8700m, view.Blocks[5].Numbers.Single(n => n.Label == "Owed now").Value);
            Assert.Equal(120m, view.Blocks[6].Numbers.Single(n => n.Label == "Spent").Value);

            // Someone else's view of the same layout has none of it
            var theirs = await new ViewService(host.Context, tools, clock).RenderAsync(Other, Spec(), Today);
            Assert.Equal(0m, theirs.Blocks[0].Numbers.Single().Value);
        }

        [Fact]
        public async Task A_view_can_be_saved_pinned_reopened_and_deleted_by_its_owner_only()
        {
            var views = new ViewService(host.Context, tools, clock);

            var saved = await views.SaveAsync(Me, new SaveViewModel(null, Spec(), Pinned: true));

            Assert.Equal(("Costco", true, 7), (saved.Title, saved.Pinned, saved.Blocks));
            // Only the layout is stored: no amounts
            Assert.DoesNotContain("430", host.Context.SavedViews.Single().SpecJson);
            var opened = await views.GetAsync(Me, saved.Id, Today);
            Assert.Equal((saved.Id, 430m), (opened.Id!.Value, opened.Blocks[0].Numbers.Single().Value));

            await Assert.ThrowsAsync<NotFoundException>(() => views.GetAsync(Other, saved.Id, Today));
            await Assert.ThrowsAsync<NotFoundException>(() => views.DeleteAsync(Other, saved.Id));
            Assert.Empty(await views.ListAsync(Other));

            var renamed = Spec();
            renamed.Title = "Costco this year";
            await views.SaveAsync(Me, new SaveViewModel(saved.Id, renamed, Pinned: false));
            Assert.Equal(("Costco this year", false), ((await views.ListAsync(Me)).Single().Title, (await views.ListAsync(Me)).Single().Pinned));

            await views.DeleteAsync(Me, saved.Id);
            Assert.Empty(host.Context.SavedViews);
        }

        [Fact]
        public async Task A_view_with_a_block_that_does_not_exist_is_refused()
        {
            var views = new ViewService(host.Context, tools, clock);

            await Assert.ThrowsAsync<CustomValidationException>(() => views.RenderAsync(Me, new ViewSpec { Title = "x", Blocks = [new ViewBlockSpec { Type = "sql" }] }, Today));
            await Assert.ThrowsAsync<CustomValidationException>(() => views.SaveAsync(Me, new SaveViewModel(null, new ViewSpec { Title = "", Blocks = [new ViewBlockSpec { Type = "budget" }] }, false)));
            await Assert.ThrowsAsync<CustomValidationException>(() => views.RenderAsync(Me, new ViewSpec { Title = "x" }, Today));
        }

        [Fact]
        public async Task The_planner_can_build_a_view_and_hand_it_to_the_page()
        {
            var settings = new AssistantSettings { Enabled = true, PerDay = 30, PerMinute = 100 };
            var categories = new CategoryService(host.Context, Financial.PlaidServiceTests.Mapper);
            var service = new AssistantService(host.Context, new Monitor<AssistantSettings>(settings), new AssistantLimiter(host.Context, new Monitor<AssistantSettings>(settings), clock), tools,
                new FakeAssistantModel(), new TransactionClassifier(host.Context, categories, clock), clock, NullLogger<AssistantService>.Instance);

            var reply = await service.AskPlannerAsync(Me, new AskPlannerRequest("Show me my spending at a glance", null, Today, "plan", null, null, null));

            Assert.Equal("answered", reply.Status);
            Assert.Null(reply.Draft);
            Assert.Equal(("Spending at a glance", 4), (reply.View!.Title, reply.View.Blocks.Count));
            Assert.Equal(120m, reply.View.Blocks[0].Numbers.Single().Value);
            // Nothing is saved until the person saves it
            Assert.Empty(host.Context.SavedViews);
        }

        private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
        {
            public T CurrentValue => value;
            public T Get(string? name) => value;
            public IDisposable? OnChange(Action<T, string?> listener) => null;
        }
    }
}
