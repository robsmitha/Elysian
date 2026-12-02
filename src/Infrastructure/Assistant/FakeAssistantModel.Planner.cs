using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// The offline planner (docs/agent-first-plan.md §9): scripted requests that run the real tools, so the plan pages
    /// and the draft flow work with no key and no cost. Anything it doesn't recognize is answered the way the drawer's
    /// fake answers. Requests it knows:
    /// "…balance transfer…" builds a payoff draft (a new 0% card, a dated payment, the solved monthly payment, a watch);
    /// "build … budget" drafts targets from this month's spending; "did my debt go down" answers from the cards;
    /// "compare …" offers two plans side by side; "#ask" comes back with a question.
    /// </summary>
    public partial class FakeAssistantModel
    {
        private const string TransferCard = "Balance transfer card";

        private static bool IsPlanner(ModelRequest request) => request.Tools.Any(t => t.Name == "propose_debt");

        private static ModelResponse? Plan(ModelRequest request, string q, string context)
        {
            var lower = q.ToLowerInvariant();
            var script = lower.Contains("#ask") ? "ask"
                : lower.Contains("compare") ? "compare"
                : lower.Contains("balance transfer") ? "transfer"
                : lower.Contains("budget") && Has(lower, "build", "draft", "make", "set up") ? "budget"
                : Has(lower, "show me", "dashboard", "a view") ? "view"
                : lower.Contains("debt go down") || lower.Contains("cards") ? "cards"
                : null;
            if (script == null) return null;

            var round = request.Messages.OfType<ToolResults>().Count();
            var today = TodayIn(context);
            ModelResponse Call(params (string Tool, object Input)[] calls) => new(ModelStop.ToolUse, "",
                calls.Select(c => new ModelToolCall($"fake_{Guid.NewGuid():N}"[..20], c.Tool, JsonSerializer.SerializeToElement(c.Input))).ToList(),
                new ModelUsage(1500, 120, 0, 0), Name, null);
            ModelResponse Say(object reply) => new(ModelStop.EndTurn, JsonSerializer.Serialize(reply), [], new ModelUsage(2200, 240, 0, 0), Name, null);

            switch (script)
            {
                case "ask":
                    return Say(Reply("needs_clarification", "", "[sample] One thing before I draft this.", questions:
                    [
                        new { question = "Does the transfer card charge a fee?", options = new[] { "3%", "5%", "No fee", "Not sure" } },
                    ]));

                case "view":
                {
                    if (round == 0)
                    {
                        return Call(("compose_view", new
                        {
                            title = "Spending at a glance",
                            blocks = new object[]
                            {
                                new { type = "total", title = "Spent this month", range = "this_month" },
                                new { type = "breakdown", title = "Where it went", range = "this_month", group_by = "category" },
                                new { type = "transactions", title = "Latest", range = "this_month", limit = 5 },
                                new { type = "budget" },
                            },
                        }));
                    }
                    return Say(Reply(ResultOf(request, "compose_view") != null ? "answered" : "no_data", "", "[sample] Here’s that view. You can save it or pin it."));
                }

                case "cards":
                {
                    if (round == 0) return Call(("get_card_flow", new { }));
                    var flow = ResultOf(request, "get_card_flow");
                    if (flow is not { } f || !f.TryGetProperty("totals", out var totals)) return Say(Reply("no_data", "", "[sample] No credit cards are linked yet."));
                    return Say(Reply("answered", "", "[sample] Here’s where your card payments went this month.",
                        highlights:
                        [
                            new { label = "Paid", value = Money(totals.GetProperty("paid_from_outside_the_cards")) },
                            new { label = "New charges", value = Money(totals.GetProperty("new_charges")) },
                            new { label = "Came off the debt", value = Money(totals.GetProperty("paydown")) },
                        ],
                        links: [new { label = "Open Cards", to = "/cards" }]));
                }

                case "budget":
                {
                    if (round == 0) return Call(("get_budget_month", new { }));
                    var month = ResultOf(request, "get_budget_month");
                    if (round == 1 && month is { } m)
                    {
                        // The first few lines with spending, each rounded up to the next $10
                        var targets = m.GetProperty("lines").EnumerateArray()
                            .Where(l => l.GetProperty("spent").GetDecimal() > 0).Take(4)
                            .Select(l => new
                            {
                                category_id = l.GetProperty("category_id").GetInt32(),
                                amount = Math.Ceiling(l.GetProperty("spent").GetDecimal() / 10) * 10,
                                reason = "spent so far this month, rounded up",
                            }).ToList();
                        if (targets.Count > 0) return Call(("propose_targets", new { targets }));
                    }
                    var proposed = ResultOf(request, "propose_targets");
                    return proposed is { } p && p.TryGetProperty("action_id", out _)
                        ? Say(Reply("drafted", "Budget targets", "[sample] Here’s a draft of this month’s targets, from what you’ve spent so far. Nothing changes until you apply it.",
                            understood: [new { label = "this month", value = today.ToString("MMMM yyyy", CultureInfo.InvariantCulture) }]))
                        : Say(Reply("no_data", "", "[sample] There’s no spending this month to build targets from."));
                }

                case "compare":
                {
                    if (round == 0) return Call(("get_payoff_plan", new { }));
                    var plan = ResultOf(request, "get_payoff_plan");
                    if (plan is not { } p) return null;
                    var minimums = p.GetProperty("total_minimums").GetDecimal();
                    if (round == 1) return Call(("simulate_debt_plan", new { monthly_amount = minimums + 100 }), ("simulate_debt_plan", new { monthly_amount = minimums + 300 }));
                    var ids = request.Messages.OfType<AssistantResponse>().Last().Response.ToolCalls.Select(c => c.Id).ToList();
                    return Say(Reply("needs_clarification", "", "[sample] Two ways to do it. Pick one and I’ll draft it.", options:
                    [
                        new { label = "A little extra", simulate_call_id = ids[0] },
                        new { label = "A lot extra", simulate_call_id = ids[^1] },
                    ]));
                }

                default:
                {
                    // The balance transfer plan
                    if (round == 0) return Call(("get_payoff_plan", new { }), ("get_pay_schedule", new { }));
                    var plan = ResultOf(request, "get_payoff_plan");
                    if (plan is not { } p) return null;
                    var debt = p.GetProperty("debts").EnumerateArray().FirstOrDefault(d => d.GetProperty("in_plan").GetBoolean() && d.GetProperty("balance").GetDecimal() > 0);
                    int? debtId = debt.ValueKind == JsonValueKind.Object ? debt.GetProperty("debt_id").GetInt32() : null;
                    var payday = today.AddDays(2);
                    var start = new DateOnly(today.Year, today.Month, 1).AddMonths(1);
                    var ends = start.AddMonths(21).AddDays(-1);
                    object card(decimal? payment) => new
                    {
                        name = TransferCard, balance = 14100, apr = 26.99, minimum_payment = 0, promo_apr = 0,
                        promo_ends_on = ends.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        start_month = start.ToString("yyyy-MM", CultureInfo.InvariantCulture),
                        payoff_by = ends.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                        planned_payment = payment,
                    };
                    var dated = debtId == null ? null : new { debt_id = debtId, date = payday.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), amount = 2500, amount_high = 3000 };

                    if (round == 1)
                    {
                        return Call(("simulate_debt_plan", new
                        {
                            debts = new[] { card(null) },
                            payments = dated == null ? [] : new[] { dated },
                            solve = new[] { new { new_debt = TransferCard, buffer_months = 1 } },
                        }));
                    }
                    var simulated = ResultOf(request, "simulate_debt_plan");
                    var solved = simulated is { } s && s.TryGetProperty("solved", out var list) && list.GetArrayLength() > 0 ? list[0] : (JsonElement?)null;
                    if (solved is not { } answer) return Say(Reply("no_data", "", "[sample] That couldn’t be worked out from what’s linked."));
                    var payment = answer.GetProperty("monthly_payment").GetDecimal();
                    if (round == 2)
                    {
                        var calls = new List<(string, object)> { ("propose_debt", card(payment)) };
                        if (dated != null) calls.Add(("propose_debt_payment", new { dated.debt_id, dated.date, dated.amount, dated.amount_high, note = "payday" }));
                        if (!p.TryGetProperty("plan", out _)) calls.Add(("propose_debt_plan", new { monthly_amount = p.GetProperty("total_minimums").GetDecimal() }));
                        calls.Add(("propose_watch", new { kind = "new_card", label = "The balance transfer card is linked" }));
                        return Call([.. calls]);
                    }
                    return Say(Reply("drafted", "Balance transfer payoff plan",
                        $"[sample] Paying **{payment.ToString("C0", CultureInfo.GetCultureInfo("en-US"))}** a month from {start.ToString("MMMM", CultureInfo.InvariantCulture)} clears the transfer a month before the 0% ends. Nothing changes until you apply the draft.",
                        highlights:
                        [
                            new { label = "Monthly payment", value = payment.ToString("C0", CultureInfo.GetCultureInfo("en-US")) },
                            new { label = "Payments", value = answer.GetProperty("payments").GetInt32().ToString(CultureInfo.InvariantCulture) },
                        ],
                        understood:
                        [
                            new { label = "the next payday", value = payday.ToString("ddd MMM d", CultureInfo.InvariantCulture) },
                            new { label = "$2,500–3,000", value = "kept as a range" },
                        ]));
                }
            }
        }

        private static object Reply(string status, string title, string answer, object[]? highlights = null, object[]? understood = null, object[]? questions = null,
            object[]? options = null, object[]? links = null) => new
            {
                status,
                title,
                answer,
                highlights = highlights ?? [],
                understood = understood ?? [],
                questions = questions ?? [],
                options = options ?? [],
                chart_kind = "none",
                chart_tool_call_id = "",
                links = links ?? [],
                follow_ups = new[] { "What if I paid $100 more a month?" },
            };

        /// <summary>The latest result of a tool in this request, when it ran and didn't fail</summary>
        private static JsonElement? ResultOf(ModelRequest request, string tool)
        {
            var messages = request.Messages.ToList();
            for (var i = messages.Count - 1; i > 0; i--)
            {
                if (messages[i] is not ToolResults results || messages[i - 1] is not AssistantResponse response) continue;
                foreach (var call in response.Response.ToolCalls.Where(c => c.Name == tool).Reverse())
                {
                    var result = results.Results.FirstOrDefault(r => r.ToolCallId == call.Id);
                    if (result is { IsError: false }) return JsonDocument.Parse(result.Content).RootElement.Clone();
                }
            }
            return null;
        }

        private static string Money(JsonElement number) => number.GetDecimal().ToString("C2", CultureInfo.GetCultureInfo("en-US"));

        private static DateOnly TodayIn(string context)
        {
            var m = TodayLine().Match(context);
            return m.Success && DateOnly.TryParseExact(m.Groups["d"].Value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                ? d : DateOnly.FromDateTime(DateTime.UtcNow);
        }

        [GeneratedRegex(@"Today is (?<d>\d{4}-\d{2}-\d{2})")]
        private static partial Regex TodayLine();
    }
}
