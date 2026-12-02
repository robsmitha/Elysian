using System.Globalization;
using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Features.Financial.Budgeting;
using Elysian.Application.Features.Financial.Models;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>A debt as a proposal leaves it (or found it): every field, so undo can put each one back</summary>
    public record DebtChange(int? DebtId, string? NewKey, string Name, decimal? Balance, decimal Apr, decimal MinimumPayment, int? DueDay,
        decimal? PromoApr, DateOnly? PromoEndsOn, bool IsDeferredInterest, bool IsActive,
        DateOnly? StartMonth, DateOnly? PayoffBy, decimal? PlannedPayment, decimal? ExpectedMonthlyCharges);

    /// <summary>Op is add, change or remove. The debt is a saved one (DebtId) or one this draft adds (NewDebtKey).</summary>
    public record DebtPaymentChange(string Op, int? PaymentId, int? DebtId, string? NewDebtKey, string DebtName, DateOnly Date, decimal Amount, decimal? AmountHigh, string? Note);

    public record DebtPlanChange(decimal MonthlyAmount, DebtStrategy Strategy, List<int> Order);

    public record CardJobChange(int FinancialAccountId, string Name, CardJob? Job);

    public record TargetChange(int CategoryId, string Name, decimal Amount, bool Rollover, string? Reason);

    public record TargetBefore(int CategoryId, decimal? Amount, bool Rollover);

    /// <summary>
    /// Something to watch for (docs/agent-first-plan.md §7): "tell me when the transfer posts". For balance_change,
    /// StartBalance is the account's balance now; for new_card it holds the newest card's account id.
    /// </summary>
    public record WatchChange(string Kind, int? FinancialAccountId, string Label, decimal? StartBalance, decimal? ExpectedChange);

    /// <summary>
    /// What a proposal can lean on from the rest of its draft: debts the draft adds (by key), and whether the draft
    /// gives any debt a payment of its own, which is what lets the plan's shared amount be zero.
    /// </summary>
    public record DraftContext(IReadOnlySet<string> NewDebtKeys, bool HasOwnPayments)
    {
        public static readonly DraftContext None = new(new HashSet<string>(), false);
    }

    /// <summary>The draft one planner request is building: proposals join it, and the same target proposed twice replaces the first</summary>
    public sealed class PlannerScope(Guid draftId, List<AssistantAction> actions)
    {
        public Guid DraftId { get; } = draftId;
        public List<AssistantAction> Actions { get; } = actions;
        /// <summary>True once this request proposed something</summary>
        public bool Touched { get; set; }

        public DraftContext Context() => ContextOf(Actions);

        public static DraftContext ContextOf(IEnumerable<AssistantAction> actions)
        {
            var keys = new HashSet<string>();
            var own = false;
            foreach (var a in actions)
            {
                if (a.Kind == AssistantActionKind.Debt)
                {
                    var debt = ActionJson.Read<ActionChange>(a.ChangeJson).Debt;
                    if (debt?.NewKey != null) keys.Add(debt.NewKey);
                    if (debt?.PlannedPayment > 0) own = true;
                }
                else if (a.Kind == AssistantActionKind.DebtPayment && ActionJson.Read<ActionChange>(a.ChangeJson).Payment?.Op != "remove") own = true;
            }
            return new DraftContext(keys, own);
        }
    }

    /// <summary>
    /// The planner's tools (docs/agent-first-plan.md §4). The read ones simulate a payoff plan, resolve paydays and show
    /// how each card moved; the propose_* ones add a change to the draft the person reviews. Like every tool here they
    /// write nothing the person can see: a draft only takes effect when the person taps Apply.
    /// </summary>
    public partial class AssistantTools
    {
        public static readonly TimeSpan DraftLifetime = TimeSpan.FromHours(24);
        public const int MaxDraftActions = 30;
        public const int MaxTargets = 40;
        public const int SimulatedMonthsShown = 24;

        /// <summary>The last what-if this request ran, whole, so a comparison can show its numbers</summary>
        public SimulateDebtPlanResult? LastSimulation { get; private set; }

        private const string DebtFields = """
            "balance": { "type": "number", "description": "What's owed. Needed for a new debt; a linked card's balance comes from the bank and can't be set." },
            "apr": { "type": "number", "description": "The regular rate, percent, e.g. 24.99." },
            "minimum_payment": { "type": "number" },
            "promo_apr": { "type": "number", "description": "A promotional rate, percent (0 for a 0% balance transfer). Needs promo_ends_on." },
            "promo_ends_on": { "type": "string", "description": "YYYY-MM-DD, the day the promotional rate ends." },
            "start_month": { "type": "string", "description": "YYYY-MM. Payments beyond the minimum start this month." },
            "payoff_by": { "type": "string", "description": "YYYY-MM-DD. The deadline to be paid off by, e.g. the day a 0% rate ends." },
            "planned_payment": { "type": "number", "description": "A fixed monthly payment to this debt from start_month, separate from the plan's shared monthly amount. 0 means none." },
            "expected_monthly_charges": { "type": "number", "description": "New spending expected on this card each month until it's first paid off." }
            """;

        private static IReadOnlyList<ToolDefinition> PlanningDefinitions() =>
        [
            Def("get_payoff_plan",
                "Debts with their ids and payoff settings (start month, pay-off-by date, planned payment, expected charges), the plan's monthly amount and strategy, dated one-off payments with their ids, and the person's credit cards with account ids and jobs. Call this before proposing or simulating anything about debts.",
                ""),
            Def("simulate_debt_plan",
                "A what-if on the payoff plan. Saves nothing. Starts from the saved debts, plan and dated payments, then applies what you pass: other amounts or dates for saved debts (by debt_id), debts that don't exist yet (give name and balance, no debt_id), dated payments (these replace the saved ones), and a monthly amount, strategy or order. Put a debt in solve to get the monthly payment that meets its payoff_by date; the schedule then uses it. Returns each debt's payoff month and interest, missed deadlines with what would still be owed, the solved payments, warnings and the first months of the schedule. Use it for every payoff number: never work one out yourself.",
                """
                "monthly_amount": { "type": "number", "description": "The plan's shared monthly amount. Default: the saved plan's." },
                "strategy": { "type": "string", "enum": ["Avalanche", "Snowball", "Custom"] },
                "order": { "type": "array", "items": { "type": "integer" }, "description": "Debt ids in payoff order, for Custom." },
                "debts": { "type": "array", "description": "Saved debts to change (debt_id) and new ones to add (name and balance).", "items": { "type": "object", "properties": {
                    "debt_id": { "type": "integer" },
                    "name": { "type": "string", "description": "For a debt that doesn't exist yet." },
                """ + DebtFields + """
                    , "exclude": { "type": "boolean", "description": "Leave this saved debt out." }
                } } },
                "payments": { "type": "array", "description": "Dated one-off payments. When given, these replace the saved ones.", "items": { "type": "object", "properties": {
                    "debt_id": { "type": "integer" },
                    "new_debt": { "type": "string", "description": "The name of a new debt in debts, instead of debt_id." },
                    "date": { "type": "string", "description": "YYYY-MM-DD" },
                    "amount": { "type": "number", "description": "The amount, or the low end of a range." },
                    "amount_high": { "type": "number", "description": "The high end, when the person gave a range." }
                }, "required": ["date", "amount"] } },
                "use_high_end": { "type": "boolean", "description": "Use the high end of payment ranges. Default false (the low end)." },
                "solve": { "type": "array", "description": "Debts to work out the payment for.", "items": { "type": "object", "properties": {
                    "debt_id": { "type": "integer" },
                    "new_debt": { "type": "string" },
                    "buffer_months": { "type": "integer", "description": "Finish this many months before the deadline. Default 0." }
                } } }
                """),
            Def("get_pay_schedule",
                "The person's paydays for the next 90 days, from their income streams, and the next dates of each weekday. Use it to turn \"Thursday\", \"next payday\" or \"the next biweekly Thursday\" into a date.",
                ""),
            Def("get_card_flow",
                "Each credit card's month: new charges (net of refunds), interest and fees, payments, balances moved in from another card, how far the balance moved, what the card is used for, and its job. Totals say what was paid from outside the cards and how much of it actually came off the debt (paydown). Includes earlier months' totals. Posted transactions only. Default: this month.",
                """
                "month": { "type": "string", "description": "YYYY-MM. Default: this month, which is partial." },
                "history_months": { "type": "integer", "description": "Earlier months of totals, 0 to 12. Default 3." }
                """),
            Def("propose_debt",
                "Adds to the draft: a new debt (give name and balance), or changes to a saved one (give debt_id). Covers its details and its payoff settings. Only the fields you pass change; list a field in clear to remove it. Nothing changes until the person applies the draft.",
                """
                "debt_id": { "type": "integer", "description": "A saved debt, from get_payoff_plan." },
                "name": { "type": "string", "description": "A new debt's name, e.g. \"Balance transfer card\"." },
                """ + DebtFields + """
                , "clear": { "type": "array", "items": { "type": "string", "enum": ["promo", "start_month", "payoff_by", "planned_payment", "expected_monthly_charges"] } }
                """),
            Def("propose_debt_payment",
                "Adds to the draft: a dated one-off payment to a debt, on top of the monthly amount (op add, the default), or a change to or removal of a saved one (op change or remove, with payment_id). For a range like $2,500–3,000 give amount (low) and amount_high. Nothing changes until the person applies the draft.",
                """
                "op": { "type": "string", "enum": ["add", "change", "remove"] },
                "payment_id": { "type": "integer", "description": "change or remove: a payment id from get_payoff_plan." },
                "debt_id": { "type": "integer" },
                "new_debt": { "type": "string", "description": "The name of a debt this draft adds with propose_debt, instead of debt_id." },
                "date": { "type": "string", "description": "YYYY-MM-DD, today or later." },
                "amount": { "type": "number" },
                "amount_high": { "type": "number" },
                "note": { "type": "string", "description": "A few words, e.g. \"payday\"." }
                """),
            Def("propose_debt_plan",
                "Adds to the draft: the plan's shared monthly amount, strategy and order. The shared amount covers debts that don't have a planned_payment of their own; it can be 0 when every payment in the plan is a planned or dated one. Nothing changes until the person applies the draft.",
                """
                "monthly_amount": { "type": "number" },
                "strategy": { "type": "string", "enum": ["Avalanche", "Snowball", "Custom"], "description": "Default: the saved plan's, or Avalanche." },
                "order": { "type": "array", "items": { "type": "integer" }, "description": "Debt ids in payoff order, for Custom." }
                """, "\"monthly_amount\""),
            Def("propose_card_job",
                "Adds to the draft: a credit card's job. pay_in_full is a card for everyday charges that's cleared every statement; paying_down is a card that takes no new charges while its balance is paid off; none removes the job. Nothing changes until the person applies the draft.",
                """
                "account_id": { "type": "integer", "description": "A credit card's account id, from get_payoff_plan." },
                "job": { "type": "string", "enum": ["pay_in_full", "paying_down", "none"] }
                """, "\"account_id\", \"job\""),
            Def("propose_targets",
                "Adds to the draft: budget targets for several categories in one month. Give each a short reason the person will read under it (\"3-month average $612\", \"you asked\"). Targets you leave out stay as they are. Nothing changes until the person applies the draft. Default month: this one.",
                """
                "year": { "type": "integer" },
                "month": { "type": "integer", "description": "1 to 12" },
                "targets": { "type": "array", "items": { "type": "object", "properties": {
                    "category_id": { "type": "integer", "description": "An id from the context." },
                    "amount": { "type": "number" },
                    "reason": { "type": "string", "description": "Up to 120 characters. Any number in it must come from a tool result." }
                }, "required": ["category_id", "amount"] } }
                """, "\"targets\""),
            Def("propose_watch",
                "Adds to the draft: something to tell the person about when it happens. balance_change watches one account for its balance moving by about expected_change (negative for a balance that should drop, like a card a transfer pays down). new_card watches for a newly linked credit card. Nothing is watched until the person applies the draft.",
                """
                "kind": { "type": "string", "enum": ["balance_change", "new_card"] },
                "account_id": { "type": "integer", "description": "balance_change: the account to watch." },
                "expected_change": { "type": "number", "description": "balance_change: about how much the balance should move; negative means it should drop." },
                "label": { "type": "string", "description": "What the person is waiting for, e.g. \"Balance transfer posts\"." }
                """, "\"kind\", \"label\""),
        ];

        public static readonly HashSet<string> PlannerProposeTools =
            ["propose_debt", "propose_debt_payment", "propose_debt_plan", "propose_card_job", "propose_targets", "propose_watch"];

        public static readonly HashSet<string> PlannerReadTools = ["get_payoff_plan", "simulate_debt_plan", "get_pay_schedule", "get_card_flow", "compose_view"];

        /// <summary>Everything the drawer has, plus the planner's own tools</summary>
        public static readonly IReadOnlyList<ToolDefinition> PlannerDefinitions = [.. Definitions, .. PlanningDefinitions(), ViewDefinition()];

        // ---- reading ----

        private async Task<(object, string, AssistantChart?)> PayoffPlanAsync(string userId, DateOnly today, CancellationToken ct)
        {
            var p = await debts.GetPlanAsync(userId, 0, today, ct);
            var cards = await MyAccounts(userId).Where(a => a.Type == "credit").OrderBy(a => a.Name)
                .Select(a => new { account_id = a.FinancialAccountId, name = a.Name, mask = a.Mask, balance = a.CurrentBalance, job = a.CardJob })
                .ToListAsync(ct);
            return (new
            {
                plan = p.Plan == null ? null : new { monthly_amount = p.Plan.MonthlyAmount, strategy = p.Plan.Strategy.ToString(), order = p.Plan.CustomOrder, started = p.Plan.StartDate },
                total_balance = p.TotalBalance,
                total_minimums = p.TotalMinimums,
                debt_free_month = p.Selected.Summary.DebtFreeMonth,
                total_interest = p.Selected.Summary.TotalInterest,
                debts = p.Debts.Select(d => new
                {
                    debt_id = d.DebtId,
                    name = d.Name,
                    detail = d.Detail,
                    account_id = d.FinancialAccountId,
                    linked = d.Source == DebtSource.Linked,
                    in_plan = d.IsActive,
                    balance = d.Balance,
                    apr = d.Apr,
                    minimum_payment = d.MinimumPayment,
                    details_confirmed = d.DetailsConfirmed,
                    promo_apr = d.PromoApr,
                    promo_ends_on = d.PromoEndsOn,
                    deferred_interest = d.IsDeferredInterest ? true : (bool?)null,
                    start_month = d.StartMonth,
                    payoff_by = d.PayoffBy,
                    planned_payment = d.PlannedPayment,
                    expected_monthly_charges = d.ExpectedMonthlyCharges,
                    paid_off_month = d.PaidOffMonth,
                }).ToList(),
                dated_payments = (p.Payments ?? []).Select(x => new { payment_id = x.DebtPlanPaymentId, debt_id = x.DebtId, date = x.Date, amount = x.Amount, amount_high = x.AmountHigh, note = x.Note }).ToList(),
                cards = cards.Select(c => new { c.account_id, c.name, c.mask, c.balance, job = JobWords(c.job) }).ToList(),
                warnings = p.Selected.Warnings,
                link = "/debt",
            }, "Your debts, plan and cards", null);
        }

        private async Task<(object, string, AssistantChart?)> SimulateAsync(string userId, DateOnly today, ToolInput input, CancellationToken ct)
        {
            var model = new SimulateDebtPlanModel
            {
                MonthlyAmount = input.Decimal("monthly_amount"),
                Strategy = ParseStrategy(input.Str("strategy")),
                CustomOrder = input.IntList("order"),
                UseHighEnd = input.Bool("use_high_end") ?? false,
            };
            // New debts are named in the input and numbered here, so payments and solve can point at them by name
            var newIds = new Dictionary<string, int>();
            foreach (var d in input.Items("debts"))
            {
                var id = d.Int("debt_id");
                var name = Clean(d.Str("name"));
                if (id == null)
                {
                    if (name == null) throw new ToolInputException("Each entry in debts needs debt_id (a saved debt) or name (a new one).");
                    id = -(newIds.Count + 1);
                    newIds[DebtKey(name)] = id.Value;
                }
                model.Debts.Add(new SimulateDebtModel
                {
                    DebtId = id.Value,
                    Name = name,
                    Balance = d.Decimal("balance"),
                    Apr = d.Decimal("apr"),
                    MinimumPayment = d.Decimal("minimum_payment") ?? (id < 0 ? 0 : null),
                    PromoApr = d.Decimal("promo_apr"),
                    PromoEndsOn = d.Date("promo_ends_on"),
                    StartMonth = MonthOf(d, "start_month"),
                    PayoffBy = d.Date("payoff_by"),
                    PlannedPayment = d.Decimal("planned_payment"),
                    ExpectedMonthlyCharges = d.Decimal("expected_monthly_charges"),
                    Exclude = d.Bool("exclude") ?? false,
                });
            }
            int Ref(ToolInput item)
            {
                if (item.Int("debt_id") is int id) return id;
                var name = Clean(item.Str("new_debt")) ?? throw new ToolInputException("Give debt_id, or new_debt (the name of a new debt in debts).");
                return newIds.TryGetValue(DebtKey(name), out var mapped) ? mapped : throw new ToolInputException($"There's no new debt called {name} in debts.");
            }
            if (input.Has("payments"))
            {
                model.Payments = input.Items("payments").Select(p => new DebtPaymentModel
                {
                    DebtId = Ref(p),
                    Date = p.Date("date") ?? throw new ToolInputException("Each payment needs a date."),
                    Amount = p.Decimal("amount") ?? throw new ToolInputException("Each payment needs an amount."),
                    AmountHigh = p.Decimal("amount_high"),
                }).ToList();
            }
            model.Solve = input.Items("solve").Select(s => new SolveRequestModel(Ref(s), s.Int("buffer_months") ?? 0)).ToList();

            SimulateDebtPlanResult r;
            try
            {
                r = await debts.SimulateAsync(userId, model, today, ct);
            }
            catch (CustomValidationException ex)
            {
                throw new ToolInputException(string.Join(" ", ex.Errors.SelectMany(e => e.Value)));
            }
            LastSimulation = r;
            return (SimulationSummary(r), "Worked out a payoff schedule", null);
        }

        /// <summary>A schedule in the few numbers a plan is judged by, plus its first months</summary>
        private static object SimulationSummary(SimulateDebtPlanResult r)
        {
            var names = r.Debts.ToDictionary(d => d.DebtId, d => d.Name);
            var interest = r.Payoff.Schedule.SelectMany(m => m.Debts).GroupBy(l => l.DebtId).ToDictionary(g => g.Key, g => g.Sum(l => l.Interest));
            return new
            {
                monthly_amount = r.MonthlyAmount,
                strategy = r.Strategy.ToString(),
                debt_free_month = r.Payoff.Summary.DebtFreeMonth?.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                months = r.Payoff.Summary.Months,
                total_interest = r.Payoff.Summary.TotalInterest,
                never_pays_off = r.Payoff.Summary.NeverPaysOff ? true : (bool?)null,
                debts = r.Debts.Select(d => new
                {
                    debt_id = d.DebtId > 0 ? d.DebtId : (int?)null,
                    name = d.Name,
                    balance = d.Balance,
                    apr = d.Apr,
                    promo_apr = d.PromoApr,
                    promo_ends_on = d.PromoEndsOn,
                    start_month = d.StartMonth?.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                    payoff_by = d.PayoffBy,
                    planned_payment = d.PlannedPayment,
                    expected_monthly_charges = d.ExpectedMonthlyCharges,
                    paid_off_month = d.PaidOffMonth?.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                    interest = interest.GetValueOrDefault(d.DebtId),
                }).ToList(),
                solved = r.Solved.Select(s => new
                {
                    name = names.GetValueOrDefault(s.DebtId),
                    monthly_payment = s.Payment,
                    payments = s.Payments,
                    first = s.First.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                    last = s.Last.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                }).ToList(),
                could_not_solve = r.Unsolved.Count > 0 ? "A debt needs a payoff_by date with at least one month to pay in before it." : null,
                missed_deadlines = (r.Payoff.Missed ?? []).Select(m => new { name = names.GetValueOrDefault(m.DebtId), payoff_by = m.PayoffBy, still_owed = m.StillOwed }).ToList(),
                dated_payments = r.Payments.Select(p => new { name = names.GetValueOrDefault(p.DebtId), date = p.Date, amount = p.Amount, amount_high = p.AmountHigh }).ToList(),
                warnings = r.Payoff.Warnings,
                first_months = r.Payoff.Schedule.Take(SimulatedMonthsShown).Select(m => new
                {
                    month = m.Month.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                    paid = m.Paid,
                    interest = m.Interest,
                    owed_after = m.End,
                    by_debt = m.Debts.Where(l => l.Start > 0 || l.Payment > 0).Select(l => new { name = names.GetValueOrDefault(l.DebtId), paid = l.Payment, owed_after = l.End }).ToList(),
                }).ToList(),
            };
        }

        private async Task<(object, string, AssistantChart?)> PayScheduleAsync(string userId, DateOnly today, CancellationToken ct)
        {
            var streams = (await budgets.GetIncomeStreamsAsync(userId, ct)).Streams.Where(s => s.IsActive).ToList();
            var until = today.AddDays(90);
            var paydays = streams
                .SelectMany(s => PaySchedule.Paydays(s.Frequency, s.AnchorDate, today, until).Select(d => new { date = d, weekday = d.DayOfWeek.ToString(), stream = s.Name, frequency = s.Frequency.ToString(), expected_amount = s.ExpectedAmount }))
                .OrderBy(p => p.date).ToList();
            var weekdays = Enumerable.Range(0, 7).Select(i => today.AddDays(i)).ToDictionary(
                d => d.DayOfWeek.ToString(),
                d => Enumerable.Range(0, 6).Select(w => d.AddDays(7 * w)).ToList());
            return (new
            {
                today,
                weekday = today.DayOfWeek.ToString(),
                paydays,
                no_pay_schedule = paydays.Count == 0 ? "No paychecks are set up, so paydays aren't known. Use the weekday dates and say so." : null,
                next_dates_by_weekday = weekdays,
            }, "Your paydays", null);
        }

        private async Task<(object, string, AssistantChart?)> CardFlowAsync(string userId, DateOnly today, ToolInput input, CancellationToken ct)
        {
            var month = MonthOf(input, "month");
            var history = Math.Clamp(input.Int("history_months") ?? 3, 0, 12);
            CardFlowModel f;
            try
            {
                f = await cards.GetFlowAsync(userId, month, history, today, ct);
            }
            catch (CustomValidationException ex)
            {
                throw new ToolInputException(string.Join(" ", ex.Errors.SelectMany(e => e.Value)));
            }
            static object Totals(CardFlowTotalsModel t) => new
            {
                month = t.Month.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                new_charges = t.Charges,
                interest_and_fees = t.Interest,
                payments = t.Payments,
                moved_in_from_other_cards = t.TransferredIn,
                paid_from_outside_the_cards = t.Paid,
                paydown = t.Paydown,
                balance_change = t.Change,
            };
            return (new
            {
                month = f.Month.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                partial_month = f.IsPartial ? true : (bool?)null,
                as_of = f.AsOf,
                totals = Totals(f.Totals),
                cards = f.Cards.Select(c => new
                {
                    account_id = c.FinancialAccountId,
                    name = c.Name,
                    detail = c.Detail,
                    job = JobWords(c.Job),
                    balance = c.Balance,
                    balance_at_start_of_month = c.StartBalance,
                    new_charges = c.Charges,
                    charge_count = c.ChargeCount,
                    interest_and_fees = c.Interest,
                    payments = c.Payments,
                    moved_in_from_other_cards = c.TransferredIn,
                    balance_change = c.Change,
                    flags = c.Flags.Count > 0 ? c.Flags : null,
                    used_for_categories = c.TopCategories.Select(u => new { u.Name, u.Amount, u.Count }).ToList(),
                    used_for_merchants = c.TopMerchants.Select(u => new { u.Name, u.Amount, u.Count }).ToList(),
                }).ToList(),
                earlier_months = f.History.Select(Totals).ToList(),
                link = "/cards",
            }, $"How your cards moved in {f.Month.ToString("MMMM yyyy", Us)}", null);
        }

        // ---- proposing: debts ----

        private async Task<Proposal> DebtProposalAsync(string userId, DateOnly today, ToolInput input, CancellationToken ct)
        {
            var plan = await debts.GetPlanAsync(userId, 0, today, ct);
            var debtId = input.Int("debt_id");
            var clear = input.StrList("clear") ?? [];
            DebtChange? before = null;
            DebtChange after;

            if (debtId is int id)
            {
                var d = plan.Debts.FirstOrDefault(x => x.DebtId == id) ?? throw new ToolInputException($"There's no debt with id {id}. Use an id from get_payoff_plan.");
                before = Snapshot(d);
                if (input.Decimal("balance") != null && d.Source == DebtSource.Linked)
                {
                    throw new ToolInputException($"{d.Name} is a linked account: its balance comes from the bank and can't be set.");
                }
                after = before with
                {
                    Balance = d.Source == DebtSource.Linked ? null : input.Decimal("balance") ?? d.Balance,
                    Apr = input.Decimal("apr") ?? d.Apr,
                    MinimumPayment = input.Decimal("minimum_payment") ?? d.MinimumPayment,
                    IsActive = true,
                };
                before = before with { Balance = d.Source == DebtSource.Linked ? null : d.Balance };
            }
            else
            {
                var name = Clean(input.Str("name")) ?? throw new ToolInputException("Give debt_id for a saved debt, or name and balance for a new one.");
                if (name.Length > 100) throw new ToolInputException("Keep the name under 100 characters.");
                var same = plan.Debts.FirstOrDefault(x => string.Equals(x.Name.Trim(), name, StringComparison.OrdinalIgnoreCase));
                if (same != null) throw new ToolInputException($"There's already a debt called {same.Name} (debt_id {same.DebtId}). Use its debt_id to change it.");
                var balance = input.Decimal("balance") ?? throw new ToolInputException("A new debt needs its balance.");
                after = new DebtChange(null, DebtKey(name), name, Math.Round(balance, 2), input.Decimal("apr") ?? 0,
                    input.Decimal("minimum_payment") ?? Math.Max(25, Math.Round(balance * 0.01m)), null, null, null, false, true, null, null, null, null);
            }

            // Promo, then the payoff settings; clear wins over a value passed for the same field
            if (input.Decimal("promo_apr") is decimal promo) after = after with { PromoApr = promo, PromoEndsOn = input.Date("promo_ends_on") ?? after.PromoEndsOn };
            else if (input.Date("promo_ends_on") is DateOnly ends && after.PromoApr != null) after = after with { PromoEndsOn = ends };
            if (clear.Contains("promo")) after = after with { PromoApr = null, PromoEndsOn = null, IsDeferredInterest = false };
            after = after with
            {
                StartMonth = clear.Contains("start_month") ? null : MonthOf(input, "start_month") ?? after.StartMonth,
                PayoffBy = clear.Contains("payoff_by") ? null : input.Date("payoff_by") ?? after.PayoffBy,
                PlannedPayment = clear.Contains("planned_payment") || input.Decimal("planned_payment") == 0 ? null : input.Decimal("planned_payment") ?? after.PlannedPayment,
                ExpectedMonthlyCharges = clear.Contains("expected_monthly_charges") || input.Decimal("expected_monthly_charges") == 0 ? null : input.Decimal("expected_monthly_charges") ?? after.ExpectedMonthlyCharges,
            };

            // The same checks saving makes, so a mistake comes back now and not when the person taps Apply
            if (after.Balance is < 0 or > 10_000_000) throw new ToolInputException("The balance must be between $0 and $10,000,000.");
            if (after.Apr is < 0 or > 100) throw new ToolInputException("apr is a percent between 0 and 100.");
            if (after.PromoApr is < 0 or > 100) throw new ToolInputException("promo_apr is a percent between 0 and 100.");
            if (after.PromoApr != null && after.PromoEndsOn == null) throw new ToolInputException("A promo rate needs promo_ends_on.");
            if (after.MinimumPayment is < 0 or > 1_000_000) throw new ToolInputException("minimum_payment must be $0 or more.");
            if (after.PlannedPayment is < 0 or > 1_000_000) throw new ToolInputException("planned_payment must be $0 or more.");
            if (after.ExpectedMonthlyCharges is < 0 or > 1_000_000) throw new ToolInputException("expected_monthly_charges must be $0 or more.");
            if (after.PayoffBy is DateOnly by && by < today) throw new ToolInputException("payoff_by is in the past.");
            if (after.PayoffBy is DateOnly deadline && after.StartMonth is DateOnly start && start > new DateOnly(deadline.Year, deadline.Month, 1))
            {
                throw new ToolInputException("start_month is after payoff_by.");
            }
            if (before != null && before == after) throw new ToolInputException($"Nothing to change: {after.Name} already has those settings.");

            var changes = new List<AssistantActionChange>();
            void Row(string label, string? was, string? now) { if (was != now) changes.Add(new AssistantActionChange(label, was ?? "none", now ?? "none")); }
            Row("Balance", before?.Balance is decimal b0 ? Money(b0) : null, after.Balance is decimal b1 ? Money(b1) : null);
            Row("APR", before == null ? null : Percent(before.Apr), Percent(after.Apr));
            Row("Minimum payment", before == null ? null : Money(before.MinimumPayment), Money(after.MinimumPayment));
            Row("Promo rate", PromoWords(before), PromoWords(after));
            Row("Payments start", before?.StartMonth?.ToString("MMMM yyyy", Us), after.StartMonth?.ToString("MMMM yyyy", Us));
            Row("Pay off by", before?.PayoffBy is DateOnly p0 ? Day(p0, true) : null, after.PayoffBy is DateOnly p1 ? Day(p1, true) : null);
            Row("Monthly payment", before?.PlannedPayment is decimal m0 ? Money(m0) : null, after.PlannedPayment is decimal m1 ? Money(m1) : null);
            Row("New charges a month", before?.ExpectedMonthlyCharges is decimal c0 ? Money(c0) : null, after.ExpectedMonthlyCharges is decimal c1 ? Money(c1) : null);

            var isNew = before == null;
            var summary = isNew ? $"Add debt: {after.Name}" : $"Update {after.Name}";
            var warnings = new List<string>();
            if (isNew && after.Apr == 0) warnings.Add("No regular APR was given, so interest after any promo isn’t counted.");
            var card = Card(AssistantActionKind.Debt, summary, isNew ? "Entered by hand. If you link this card later, remove this one so it isn’t counted twice." : null,
                [], 0, warnings, null, new AssistantLink("Open the payoff planner", "/plan/debt"), ["debt", "budget"]) with { Changes = changes };
            return new Proposal(AssistantActionKind.Debt, new ActionChange { Debt = after }, new ActionBefore { Debt = before },
                Hash(before == null ? $"new|{after.NewKey}" : ActionJson.Write(before)), summary, 1, true, card,
                new { summary, new_debt = isNew ? after.Name : null, debt_id = after.DebtId, changes = changes.Select(c => new { c.Label, was = c.Before, now = c.After }).ToList() },
                isNew ? $"debt:new:{after.NewKey}" : $"debt:{after.DebtId}");
        }

        public static DebtChange Snapshot(DebtModel d) => new(d.DebtId, null, d.Name, d.Balance, d.Apr, d.MinimumPayment, d.DueDay, d.PromoApr, d.PromoEndsOn,
            d.IsDeferredInterest, d.IsActive, d.StartMonth, d.PayoffBy, d.PlannedPayment, d.ExpectedMonthlyCharges);

        private static string? PromoWords(DebtChange? d) =>
            d?.PromoApr is decimal promo ? $"{Percent(promo)} until {(d.PromoEndsOn is DateOnly e ? Day(e, true) : "?")}" : null;

        private static string Percent(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture) + "%";

        /// <summary>How a draft refers to a debt it adds: the name, trimmed and lowercased</summary>
        public static string DebtKey(string name) => name.Trim().ToLowerInvariant();

        private async Task<Proposal> DebtPaymentProposalAsync(string userId, DateOnly today, ToolInput input, DraftContext draft, CancellationToken ct)
        {
            var plan = await debts.GetPlanAsync(userId, 0, today, ct);
            var op = input.Str("op") ?? "add";
            if (op is "change" or "remove")
            {
                var paymentId = input.Int("payment_id") ?? throw new ToolInputException($"{op} needs payment_id, from get_payoff_plan.");
                var saved = (plan.Payments ?? []).FirstOrDefault(p => p.DebtPlanPaymentId == paymentId)
                    ?? throw new ToolInputException($"There's no upcoming payment with id {paymentId}.");
                var name = plan.Debts.First(d => d.DebtId == saved.DebtId).Name;
                var was = new DebtPaymentChange(op, paymentId, saved.DebtId, null, name, saved.Date, saved.Amount, saved.AmountHigh, saved.Note);
                if (op == "remove")
                {
                    var title = $"Remove the {AmountWords(saved.Amount, saved.AmountHigh)} payment to {name} on {Day(saved.Date, saved.Date.Year != today.Year)}";
                    return new Proposal(AssistantActionKind.DebtPayment, new ActionChange { Payment = was }, new ActionBefore { Payment = was },
                        Hash(ActionJson.Write(was)), title, 1, true,
                        Card(AssistantActionKind.DebtPayment, title, null, [], 0, [], null, null, ["debt", "budget"]),
                        new { summary = title }, $"payment:id:{paymentId}");
                }
                var now = was with
                {
                    Date = input.Date("date") ?? saved.Date,
                    Amount = Math.Round(input.Decimal("amount") ?? saved.Amount, 2),
                    AmountHigh = input.Has("amount") ? input.Decimal("amount_high") : input.Decimal("amount_high") ?? saved.AmountHigh,
                    Note = Clean(input.Str("note")) ?? saved.Note,
                };
                CheckPayment(now, today);
                if (now == was) throw new ToolInputException("Nothing to change: that payment already has that date and amount.");
                var summary = $"Change the payment to {name}";
                var card = Card(AssistantActionKind.DebtPayment, summary, null, [], 0, [], null, null, ["debt", "budget"]) with
                {
                    Changes = new[]
                    {
                        was.Date != now.Date ? new AssistantActionChange("Date", Day(was.Date, true), Day(now.Date, true)) : null,
                        was.Amount != now.Amount || was.AmountHigh != now.AmountHigh ? new AssistantActionChange("Amount", AmountWords(was.Amount, was.AmountHigh), AmountWords(now.Amount, now.AmountHigh)) : null,
                    }.Where(c => c != null).Select(c => c!).ToList(),
                };
                return new Proposal(AssistantActionKind.DebtPayment, new ActionChange { Payment = now }, new ActionBefore { Payment = was },
                    Hash(ActionJson.Write(was)), summary, 1, true, card, new { summary, date = now.Date, amount = now.Amount, amount_high = now.AmountHigh }, $"payment:id:{paymentId}");
            }
            if (op != "add") throw new ToolInputException("op must be add, change or remove.");

            int? debtId = input.Int("debt_id");
            string? newKey = null;
            string debtName;
            if (debtId is int id)
            {
                var d = plan.Debts.FirstOrDefault(x => x.DebtId == id) ?? throw new ToolInputException($"There's no debt with id {id}. Use an id from get_payoff_plan.");
                debtName = d.Name;
            }
            else
            {
                debtName = Clean(input.Str("new_debt")) ?? throw new ToolInputException("Give debt_id, or new_debt (the name of a debt this draft adds).");
                newKey = DebtKey(debtName);
                if (!draft.NewDebtKeys.Contains(newKey)) throw new ToolInputException($"This draft doesn't add a debt called {debtName}. Call propose_debt for it first.");
            }
            var payment = new DebtPaymentChange("add", null, debtId, newKey, debtName,
                input.Date("date") ?? throw new ToolInputException("date is required."),
                Math.Round(input.Decimal("amount") ?? throw new ToolInputException("amount is required."), 2),
                input.Decimal("amount_high") is decimal high ? Math.Round(high, 2) : null, Clean(input.Str("note")));
            CheckPayment(payment, today);
            if (payment.AmountHigh == payment.Amount) payment = payment with { AmountHigh = null };

            var sameDay = (plan.Payments ?? []).Count(p => p.DebtId == debtId && p.Date == payment.Date);
            var text = $"Pay {AmountWords(payment.Amount, payment.AmountHigh)} to {debtName} on {payment.Date.ToString("ddd MMM d", Us)}{(payment.Date.Year != today.Year ? ", " + payment.Date.Year : "")}";
            var notes = new List<string>();
            if (payment.AmountHigh != null) notes.Add($"A range: the plan and the budget count {Money(payment.Amount)}, the low end.");
            if (sameDay > 0) notes.Add($"You already have {Plural(sameDay, "payment")} to {debtName} planned that day. This adds another.");
            return new Proposal(AssistantActionKind.DebtPayment, new ActionChange { Payment = payment }, new ActionBefore(),
                Hash($"add|{debtId}|{newKey}|{payment.Date:yyyy-MM-dd}|{sameDay}"), text, 1, true,
                Card(AssistantActionKind.DebtPayment, text, payment.Note, [], 0, notes, null, null, ["debt", "budget"]),
                new { summary = text, date = payment.Date, weekday = payment.Date.DayOfWeek.ToString(), amount = payment.Amount, amount_high = payment.AmountHigh },
                $"payment:{(debtId?.ToString(CultureInfo.InvariantCulture) ?? "new:" + newKey)}:{payment.Date:yyyy-MM-dd}");
        }

        private static void CheckPayment(DebtPaymentChange p, DateOnly today)
        {
            if (p.Amount <= 0 || p.Amount > 10_000_000) throw new ToolInputException("amount must be more than $0.");
            if (p.AmountHigh is decimal high && high < p.Amount) throw new ToolInputException("amount_high must be at least amount.");
            if (p.Date < today) throw new ToolInputException($"date must be today ({today:yyyy-MM-dd}) or later.");
            if (p.Date > today.AddYears(10)) throw new ToolInputException("date is too far ahead.");
            if (p.Note?.Length > 200) throw new ToolInputException("Keep the note under 200 characters.");
        }

        private static string AmountWords(decimal amount, decimal? high) => high is decimal h && h > amount ? $"{Money(amount)}–{Money(h).TrimStart('$')}" : Money(amount);

        private async Task<Proposal> DebtPlanProposalAsync(string userId, DateOnly today, ToolInput input, DraftContext draft, CancellationToken ct)
        {
            var plan = await debts.GetPlanAsync(userId, 0, today, ct);
            var before = plan.Plan == null ? null : new DebtPlanChange(plan.Plan.MonthlyAmount, plan.Plan.Strategy, plan.Plan.CustomOrder);
            var monthly = Math.Round(input.Decimal("monthly_amount") ?? throw new ToolInputException("monthly_amount is required."), 2);
            var strategy = ParseStrategy(input.Str("strategy")) ?? before?.Strategy ?? DebtStrategy.Avalanche;
            var order = strategy == DebtStrategy.Custom ? input.IntList("order") ?? before?.Order ?? [] : [];
            if (order.Except(plan.Debts.Select(d => d.DebtId)).Any()) throw new ToolInputException("order includes a debt id that isn't one of the person's debts.");
            if (monthly < 0 || monthly > 1_000_000) throw new ToolInputException("monthly_amount must be $0 or more.");
            var ownPayments = draft.HasOwnPayments || (plan.Payments?.Count ?? 0) > 0 || plan.Debts.Any(d => d.IsActive && d.PlannedPayment > 0);
            if (monthly == 0 && !ownPayments)
            {
                throw new ToolInputException("monthly_amount can only be 0 when a debt has a planned_payment or the plan has dated payments. Propose those first.");
            }
            var after = new DebtPlanChange(monthly, strategy, order);
            if (before != null && before.MonthlyAmount == after.MonthlyAmount && before.Strategy == after.Strategy && before.Order.SequenceEqual(after.Order))
            {
                throw new ToolInputException($"Nothing to change: the plan is already {Money(monthly)} a month, {strategy}.");
            }

            var summary = before == null ? "Start a payoff plan" : "Change the payoff plan";
            var changes = new List<AssistantActionChange>();
            if (before?.MonthlyAmount != after.MonthlyAmount) changes.Add(new AssistantActionChange("Shared monthly amount", before == null ? "none" : Money(before.MonthlyAmount), Money(after.MonthlyAmount)));
            if (before?.Strategy != after.Strategy) changes.Add(new AssistantActionChange("Order", before == null ? "none" : StrategyWords(before.Strategy), StrategyWords(after.Strategy)));
            else if (before != null && !before.Order.SequenceEqual(after.Order)) changes.Add(new AssistantActionChange("Order", "your order", "a new order"));
            var card = Card(AssistantActionKind.DebtPlan, summary,
                monthly == 0 ? "Nothing shared: every payment in this plan is a planned or dated one." : "Shared by the debts that don’t have a monthly payment of their own.",
                [], 0, [], null, new AssistantLink("Open the payoff planner", "/plan/debt"), ["debt", "budget"]) with { Changes = changes };
            return new Proposal(AssistantActionKind.DebtPlan, new ActionChange { Plan = after }, new ActionBefore { Plan = before },
                Hash(before == null ? "none" : ActionJson.Write(before)), summary, 1, true, card,
                new { summary, monthly_amount = monthly, strategy = strategy.ToString(), monthly_amount_now = before?.MonthlyAmount }, "plan");
        }

        private static DebtStrategy? ParseStrategy(string? value) => value == null ? null
            : Enum.TryParse<DebtStrategy>(value, true, out var s) ? s
            : throw new ToolInputException("strategy must be Avalanche, Snowball or Custom.");

        private static string StrategyWords(DebtStrategy s) => s switch
        {
            DebtStrategy.Snowball => "smallest balance first",
            DebtStrategy.Custom => "your order",
            _ => "highest rate first",
        };

        // ---- proposing: cards, targets, watches ----

        private async Task<Proposal> CardJobProposalAsync(string userId, ToolInput input, CancellationToken ct)
        {
            var accountId = input.Int("account_id") ?? throw new ToolInputException("account_id is required.");
            var card = await MyAccounts(userId).Where(a => a.Type == "credit" && a.FinancialAccountId == accountId)
                .Select(a => new { a.Name, a.Mask, a.CardJob }).FirstOrDefaultAsync(ct)
                ?? throw new ToolInputException($"There's no credit card with account id {accountId}. Use an account_id from get_payoff_plan.");
            CardJob? job = input.Str("job") switch
            {
                "pay_in_full" => CardJob.PayInFull,
                "paying_down" => CardJob.PayingDown,
                "none" => null,
                _ => throw new ToolInputException("job must be pay_in_full, paying_down or none.")
            };
            if (job == card.CardJob) throw new ToolInputException($"Nothing to change: {card.Name} is already {JobWords(job)}.");
            var name = card.Mask != null ? $"{card.Name} ••{card.Mask}" : card.Name;
            var summary = job == null ? $"Remove {name}’s job" : $"Make {name} a {JobWords(job)} card";
            var view = Card(AssistantActionKind.CardJob, summary,
                job == CardJob.PayInFull ? "For everyday charges, cleared every statement. You’ll be told if it carries a balance."
                : job == CardJob.PayingDown ? "No new charges while it’s paid off. You’ll be told if charges land on it." : null,
                [], 0, [], null, new AssistantLink("Open Cards", "/cards"), ["cards"]) with
            {
                Changes = [new AssistantActionChange("Job", JobWords(card.CardJob), JobWords(job))],
            };
            return new Proposal(AssistantActionKind.CardJob, new ActionChange { Card = new CardJobChange(accountId, name, job) },
                new ActionBefore { CardJob = card.CardJob }, Hash($"job|{card.CardJob}"), summary, 1, true, view,
                new { summary, card = name, job_now = JobWords(card.CardJob), new_job = JobWords(job) }, $"card:{accountId}");
        }

        public static string JobWords(CardJob? job) => job switch
        {
            CardJob.PayInFull => "pay in full",
            CardJob.PayingDown => "paying down",
            _ => "no job",
        };

        private async Task<Proposal> TargetsProposalAsync(string userId, DateOnly today, ToolInput input, CancellationToken ct)
        {
            var cats = await CategoriesAsync(userId, ct);
            var year = input.Int("year") ?? today.Year;
            var month = input.Int("month") ?? today.Month;
            if (month is < 1 or > 12) throw new ToolInputException("month must be 1 to 12.");
            var key = year * 12 + month;
            var nowKey = today.Year * 12 + today.Month;
            if (key < nowKey - 12 || key > nowKey + 12) throw new ToolInputException("Targets can be set from a year back to a year ahead.");
            var items = input.Items("targets");
            if (items.Count == 0) throw new ToolInputException("targets needs at least one category.");
            if (items.Count > MaxTargets) throw new ToolInputException($"One change can set at most {MaxTargets} targets.");

            var m = await budgets.GetMonthAsync(userId, year, month, today, ct);
            var targets = new List<TargetChange>();
            var before = new List<TargetBefore>();
            var changes = new List<AssistantActionChange>();
            decimal delta = 0;
            foreach (var item in items)
            {
                var categoryId = item.Int("category_id") ?? throw new ToolInputException("Each target needs category_id.");
                if (!cats.TryGetValue(categoryId, out var category) || category.IsArchived) throw new ToolInputException($"Unknown category id {categoryId}. Use an id from the context.");
                if (targets.Any(t => t.CategoryId == categoryId)) throw new ToolInputException($"{category.Name} is in targets twice.");
                var amount = Math.Round(item.Decimal("amount") ?? throw new ToolInputException($"{category.Name} needs an amount."), 2);
                if (amount is < 0 or > 10_000_000) throw new ToolInputException($"{category.Name}: targets must be between $0 and $10,000,000.");
                var reason = Clean(item.Str("reason"));
                if (reason?.Length > 120) reason = reason[..120];
                var line = m.Lines.FirstOrDefault(l => l.CategoryId == categoryId);
                var old = line?.Target ?? 0;
                if (amount == old) continue;
                targets.Add(new TargetChange(categoryId, category.Name, amount, line?.Rollover ?? false, reason));
                before.Add(new TargetBefore(categoryId, line == null ? null : old, line?.Rollover ?? false));
                changes.Add(new AssistantActionChange(category.Name, Money(old), Money(amount), reason));
                delta += amount - old;
            }
            if (targets.Count == 0) throw new ToolInputException($"Nothing to change: those targets are already set for {MonthName(year, month)}.");

            var after = m.Unassigned - delta;
            var summary = $"Set {Plural(targets.Count, "target")} for {MonthName(year, month)}";
            var card = Card(AssistantActionKind.Targets, summary, $"Not yet assigned: {Money(m.Unassigned)} → {Money(after)}", [], 0,
                after < 0 ? [$"That’s {Money(-after)} more than you have left to assign."] : [], null,
                new AssistantLink("Open the budget", "/budget"), ["budget"]) with { Changes = changes };
            return new Proposal(AssistantActionKind.Targets, new ActionChange { Year = year, Month = month, Targets = targets },
                new ActionBefore { Targets = before }, Hash(string.Join(";", before.OrderBy(b => b.CategoryId).Select(b => $"{b.CategoryId}:{b.Amount}:{b.Rollover}"))),
                summary, targets.Count, true, card,
                new
                {
                    summary,
                    month = $"{year:0000}-{month:00}",
                    targets = targets.Select(t => new { category = t.Name, target_now = before.First(b => b.CategoryId == t.CategoryId).Amount ?? 0, new_target = t.Amount }).ToList(),
                    not_yet_assigned_now = m.Unassigned,
                    not_yet_assigned_after = after,
                }, $"targets:{year:0000}-{month:00}");
        }

        private async Task<Proposal> WatchProposalAsync(string userId, ToolInput input, CancellationToken ct)
        {
            var label = Clean(input.Str("label")) ?? throw new ToolInputException("label is required.");
            if (label.Length > 200) throw new ToolInputException("Keep the label under 200 characters.");
            var kind = input.Str("kind");
            WatchChange watch;
            string subtitle;
            if (kind == "balance_change")
            {
                var accountId = input.Int("account_id") ?? throw new ToolInputException("balance_change needs account_id.");
                var account = await MyAccounts(userId).Where(a => a.FinancialAccountId == accountId).Select(a => new { a.Name, a.CurrentBalance }).FirstOrDefaultAsync(ct)
                    ?? throw new ToolInputException($"There's no account with id {accountId}.");
                var expected = input.Decimal("expected_change") ?? throw new ToolInputException("balance_change needs expected_change.");
                if (expected == 0) throw new ToolInputException("expected_change can't be 0.");
                watch = new WatchChange(kind, accountId, label, account.CurrentBalance ?? 0, Math.Round(expected, 2));
                subtitle = $"You’ll see a note on Plan when {account.Name}’s balance {(expected < 0 ? "drops" : "rises")} by about {Money(Math.Abs(expected))}.";
            }
            else if (kind == "new_card")
            {
                // Remembers the newest card there is now, so "new" means one linked after this
                var newest = await MyAccounts(userId).Where(a => a.Type == "credit").Select(a => (int?)a.FinancialAccountId).MaxAsync(ct) ?? 0;
                watch = new WatchChange(kind, null, label, newest, null);
                subtitle = "You’ll see a note on Plan when a new credit card is linked.";
            }
            else throw new ToolInputException("kind must be balance_change or new_card.");

            var summary = $"Watch for: {label}";
            return new Proposal(AssistantActionKind.Watch, new ActionChange { Watch = watch }, new ActionBefore(), Hash($"watch|{kind}|{watch.FinancialAccountId}"), summary, 1, true,
                Card(AssistantActionKind.Watch, summary, subtitle, [], 0, [], null, null, ["plan"]),
                new { summary }, $"watch:{kind}:{watch.FinancialAccountId}");
        }

        // ---- the draft as a what-if ----

        /// <summary>
        /// The saved plan with a draft's debt changes laid over it, in the shape the simulator takes. The plan pages send
        /// this back (with any slider changes) to draw the timeline. Null when the draft doesn't touch debts.
        /// </summary>
        public async Task<SimulateDebtPlanModel?> DraftSimulationAsync(string userId, IEnumerable<AssistantAction> actions, DateOnly today, CancellationToken ct)
        {
            var list = actions.Where(a => a.Kind is AssistantActionKind.Debt or AssistantActionKind.DebtPayment or AssistantActionKind.DebtPlan)
                .OrderBy(a => a.Sequence).Select(a => ActionJson.Read<ActionChange>(a.ChangeJson)).ToList();
            if (list.Count == 0) return null;

            var model = new SimulateDebtPlanModel();
            var newIds = new Dictionary<string, int>();
            foreach (var d in list.Where(c => c.Debt != null).Select(c => c.Debt!))
            {
                var id = d.DebtId ?? -(newIds.Count + 1);
                if (d.NewKey != null) newIds[d.NewKey] = id;
                model.Debts.Add(new SimulateDebtModel
                {
                    DebtId = id,
                    Name = d.Name,
                    Balance = d.Balance,
                    Apr = d.Apr,
                    MinimumPayment = d.MinimumPayment,
                    PromoApr = d.PromoApr,
                    PromoEndsOn = d.PromoEndsOn,
                    IsDeferredInterest = d.IsDeferredInterest,
                    StartMonth = d.StartMonth,
                    PayoffBy = d.PayoffBy,
                    // Zero tells the what-if "none", so a cleared planned payment doesn't fall back to the saved one
                    PlannedPayment = d.PlannedPayment ?? 0,
                    ExpectedMonthlyCharges = d.ExpectedMonthlyCharges ?? 0,
                });
            }
            var payments = list.Where(c => c.Payment != null).Select(c => c.Payment!).ToList();
            if (payments.Count > 0)
            {
                var saved = (await debts.GetPlanAsync(userId, 0, today, ct)).Payments ?? [];
                var changed = payments.Where(p => p.PaymentId != null).Select(p => p.PaymentId!.Value).ToHashSet();
                model.Payments = saved.Where(p => !changed.Contains(p.DebtPlanPaymentId)).ToList();
                foreach (var p in payments.Where(p => p.Op != "remove"))
                {
                    var debtId = p.DebtId ?? (p.NewDebtKey != null && newIds.TryGetValue(p.NewDebtKey, out var mapped) ? mapped : 0);
                    if (debtId == 0) continue;
                    model.Payments.Add(new DebtPaymentModel { DebtPlanPaymentId = p.PaymentId ?? 0, DebtId = debtId, Date = p.Date, Amount = p.Amount, AmountHigh = p.AmountHigh, Note = p.Note });
                }
            }
            if (list.LastOrDefault(c => c.Plan != null)?.Plan is { } plan)
            {
                model.MonthlyAmount = plan.MonthlyAmount;
                model.Strategy = plan.Strategy;
                model.CustomOrder = plan.Order;
            }
            return model;
        }

        /// <summary>What the draft does to the plan so far, for the model after each proposal. Null when it can't be worked out yet.</summary>
        private async Task<object?> DraftPreviewAsync(string userId, PlannerScope scope, DateOnly today, CancellationToken ct)
        {
            try
            {
                var model = await DraftSimulationAsync(userId, scope.Actions, today, ct);
                if (model == null) return null;
                var r = await debts.SimulateAsync(userId, model, today, ct);
                var names = r.Debts.ToDictionary(d => d.DebtId, d => d.Name);
                return new
                {
                    note = "The plan if the whole draft is applied, with ranges at their low end.",
                    debt_free_month = r.Payoff.Summary.DebtFreeMonth?.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                    total_interest = r.Payoff.Summary.TotalInterest,
                    paid_off = r.Debts.Select(d => new { name = d.Name, month = d.PaidOffMonth?.ToString("yyyy-MM", CultureInfo.InvariantCulture) }).ToList(),
                    missed_deadlines = (r.Payoff.Missed ?? []).Select(m => new { name = names.GetValueOrDefault(m.DebtId), payoff_by = m.PayoffBy, still_owed = m.StillOwed }).ToList(),
                    warnings = r.Payoff.Warnings,
                };
            }
            catch (CustomValidationException)
            {
                return null;
            }
        }

        /// <summary>A month from "2027-01" or a full date</summary>
        private static DateOnly? MonthOf(ToolInput input, string name)
        {
            var s = input.Str(name)?.Trim();
            if (string.IsNullOrEmpty(s)) return null;
            if (DateOnly.TryParseExact(s, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var m)) return m;
            if (DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) return new DateOnly(d.Year, d.Month, 1);
            throw new ToolInputException($"{name} must be a month like 2027-01.");
        }
    }
}
