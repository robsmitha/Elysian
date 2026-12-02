using System.Globalization;
using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Assistant.Models;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// Views on demand (docs/agent-first-plan.md §8). A view is a list of blocks from a fixed set, each with its filters.
    /// The planner (or a saved view) supplies only that layout; every number is filled in here from the same lookups the
    /// assistant's read tools use, so a view can't show a figure the app wouldn't.
    /// </summary>
    public partial class AssistantTools
    {
        public const int MaxViewBlocks = 8;

        public static readonly string[] ViewBlockTypes = ["total", "trend", "breakdown", "transactions", "payoff", "cards", "budget"];
        public static readonly string[] ViewRanges = ["this_month", "last_month", "last_3_months", "last_6_months", "last_12_months", "this_year", "last_year"];

        private static ToolDefinition ViewDefinition() => Def("compose_view",
            "Builds a view the person asked to see: up to 8 blocks from a fixed set, shown on the page with live numbers, which they can save and pin. You choose the blocks and their filters; the server fills in every number. Block types: total (one spending number), trend (monthly bars for one category or merchant), breakdown (top groups), transactions (a list), payoff (the debt plan's balance over time), cards (how card payments split this month), budget (this month's budget numbers). Returns the numbers each block shows.",
            """
            "title": { "type": "string", "description": "A short name, like \"Costco this year\"." },
            "blocks": { "type": "array", "items": { "type": "object", "properties": {
                "type": { "type": "string", "enum": ["total", "trend", "breakdown", "transactions", "payoff", "cards", "budget"] },
                "title": { "type": "string" },
                "range": { "type": "string", "enum": ["this_month", "last_month", "last_3_months", "last_6_months", "last_12_months", "this_year", "last_year"], "description": "total, breakdown, transactions, cards. Default last_12_months (cards: this_month)." },
                "category_ids": { "type": "array", "items": { "type": "integer" }, "description": "Ids from the context. trend uses the first." },
                "account_ids": { "type": "array", "items": { "type": "integer" }, "description": "total, breakdown, transactions." },
                "merchant": { "type": "string" },
                "group_by": { "type": "string", "enum": ["category", "merchant", "category_group", "account", "month"], "description": "breakdown. Default category." },
                "months": { "type": "integer", "description": "trend: months to look back, 2 to 24. Default 6." },
                "limit": { "type": "integer", "description": "breakdown: groups (default 8). transactions: rows (default 10, at most 25)." },
                "sort": { "type": "string", "enum": ["newest", "largest"], "description": "transactions. Default newest." }
            }, "required": ["type"] } }
            """, "\"title\", \"blocks\"");

        /// <summary>The view the planner composed in this request, for the page to show</summary>
        public ViewModel? LastView { get; private set; }

        private async Task<(object, string, AssistantChart?)> ComposeViewAsync(string userId, DateOnly today, ToolInput input, CancellationToken ct)
        {
            var spec = new ViewSpec
            {
                Title = Clean(input.Str("title")) ?? throw new ToolInputException("title is required."),
                Blocks = input.Items("blocks").Select(b => new ViewBlockSpec
                {
                    Type = b.Str("type") ?? "",
                    Title = Clean(b.Str("title")),
                    Range = b.Str("range"),
                    CategoryIds = b.IntList("category_ids"),
                    AccountIds = b.IntList("account_ids"),
                    Merchant = Clean(b.Str("merchant")),
                    GroupBy = b.Str("group_by"),
                    Months = b.Int("months"),
                    Limit = b.Int("limit"),
                    Sort = b.Str("sort"),
                }).ToList(),
            };
            CheckView(spec, message => new ToolInputException(message));
            var view = await RenderViewAsync(userId, spec, today, ct);
            var failed = view.Blocks.FirstOrDefault(b => b.Error != null);
            if (failed != null) throw new ToolInputException($"The block “{failed.Title}” couldn't be built: {failed.Error}");
            LastView = view;
            return (new
            {
                title = view.Title,
                blocks = view.Blocks.Select(b => new
                {
                    type = b.Type,
                    title = b.Title,
                    numbers = b.Numbers.Select(n => new { n.Label, n.Value }).ToList(),
                    rows = b.Rows?.Count,
                    chart_points = b.Chart?.Values,
                }).ToList(),
                note = "The page shows this view now. The person can save or pin it there.",
            }, $"Built a view: {view.Title}", null);
        }

        /// <summary>The same checks for a view the planner composed and one a page saves</summary>
        public static void CheckView(ViewSpec spec, Func<string, Exception> fail)
        {
            if (string.IsNullOrWhiteSpace(spec.Title) || spec.Title.Length > 120) throw fail("A view needs a title of up to 120 characters.");
            if (spec.Blocks.Count is 0 or > MaxViewBlocks) throw fail($"A view has 1 to {MaxViewBlocks} blocks.");
            foreach (var b in spec.Blocks)
            {
                if (!ViewBlockTypes.Contains(b.Type)) throw fail($"There's no block type called {b.Type}.");
                if (b.Range != null && !ViewRanges.Contains(b.Range)) throw fail($"There's no range called {b.Range}.");
                if (b.Title?.Length > 80) throw fail("Keep block titles under 80 characters.");
                if (b.Type == "trend" && b.Merchant == null && b.CategoryIds is not { Count: > 0 } && b.Months is < 2 or > 24) throw fail("months must be 2 to 24.");
            }
        }

        /// <summary>Fills a view's blocks. A block that can't be built says why and the rest still show.</summary>
        public async Task<ViewModel> RenderViewAsync(string userId, ViewSpec spec, DateOnly today, CancellationToken ct)
        {
            var blocks = new List<ViewBlockModel>();
            foreach (var b in spec.Blocks.Take(MaxViewBlocks))
            {
                try
                {
                    blocks.Add(await RenderBlockAsync(userId, b, today, ct));
                }
                catch (Exception ex) when (ex is ToolInputException or CustomValidationException)
                {
                    var why = ex is CustomValidationException v ? string.Join(" ", v.Errors.SelectMany(e => e.Value)) : ex.Message;
                    blocks.Add(new ViewBlockModel(b.Type, b.Title ?? DefaultTitle(b), null, [], null, null, null, null, why));
                }
            }
            return new ViewModel(null, spec.Title, false, spec, blocks, null);
        }

        private static (DateOnly From, DateOnly To, string Words) RangeOf(string? range, DateOnly today)
        {
            var month = new DateOnly(today.Year, today.Month, 1);
            return range switch
            {
                "this_month" => (month, today, "this month"),
                "last_month" => (month.AddMonths(-1), month.AddDays(-1), "last month"),
                "last_3_months" => (month.AddMonths(-2), today, "the last 3 months"),
                "last_6_months" => (month.AddMonths(-5), today, "the last 6 months"),
                "this_year" => (new DateOnly(today.Year, 1, 1), today, "this year"),
                "last_year" => (new DateOnly(today.Year - 1, 1, 1), new DateOnly(today.Year - 1, 12, 31), "last year"),
                _ => (month.AddMonths(-11), today, "the last 12 months"),
            };
        }

        private static string DefaultTitle(ViewBlockSpec b) => b.Type switch
        {
            "total" => b.Merchant ?? "Spending",
            "trend" => b.Merchant != null ? $"{b.Merchant} by month" : "By month",
            "breakdown" => $"By {(b.GroupBy ?? "category").Replace('_', ' ')}",
            "transactions" => "Transactions",
            "payoff" => "Debt payoff",
            "cards" => "Card payments",
            _ => "Budget",
        };

        private static ToolInput ViewFilters(ViewBlockSpec b, DateOnly from, DateOnly to, Dictionary<string, object>? more = null)
        {
            var input = new Dictionary<string, object> { ["from"] = from.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ["to"] = to.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) };
            if (b.Merchant != null) input["merchant"] = b.Merchant;
            if (b.CategoryIds is { Count: > 0 }) input["category_ids"] = b.CategoryIds;
            if (b.AccountIds is { Count: > 0 }) input["account_ids"] = b.AccountIds;
            foreach (var (k, v) in more ?? []) input[k] = v;
            return new ToolInput(JsonSerializer.SerializeToElement(input));
        }

        private async Task<ViewBlockModel> RenderBlockAsync(string userId, ViewBlockSpec b, DateOnly today, CancellationToken ct)
        {
            var title = b.Title ?? DefaultTitle(b);
            static JsonElement Json(object result) => JsonSerializer.SerializeToElement(result, AssistantTools.Json);
            static AssistantLink? Link(JsonElement e, string label) =>
                e.TryGetProperty("link", out var l) && l.ValueKind == JsonValueKind.String ? new AssistantLink(label, l.GetString()!) : null;

            switch (b.Type)
            {
                case "total":
                {
                    var (from, to, words) = RangeOf(b.Range, today);
                    var r = Json((await FindAsync(userId, today, ViewFilters(b, from, to, new() { ["limit"] = 1 }), ct)).Item1);
                    var count = r.GetProperty("match_count").GetInt32();
                    return new ViewBlockModel(b.Type, title, $"{count} transaction{(count == 1 ? "" : "s")}, {words}",
                        [new ViewNumber("Total", r.GetProperty("net").GetDecimal(), "money")], null, null, null, Link(r, "See the transactions"), null);
                }
                case "trend":
                {
                    var input = new Dictionary<string, object> { ["months"] = Math.Clamp(b.Months ?? 6, 2, 24) };
                    if (b.Merchant != null) input["merchant"] = b.Merchant;
                    else if (b.CategoryIds is { Count: > 0 }) input["category_id"] = b.CategoryIds[0];
                    var (result, _, chart) = await TrendAsync(userId, today, new ToolInput(JsonSerializer.SerializeToElement(input)), ct);
                    var numbers = new List<ViewNumber>();
                    if (chart?.Average is decimal average) numbers.Add(new ViewNumber("Monthly average", average, "money"));
                    if (chart is { Values.Count: > 0 }) numbers.Add(new ViewNumber("This month so far", chart.Values[^1], "money"));
                    return new ViewBlockModel(b.Type, title, "The current month is partial.", numbers, chart, null, null, null, null);
                }
                case "breakdown":
                {
                    var (from, to, words) = RangeOf(b.Range, today);
                    var groupBy = b.GroupBy ?? "category";
                    var (result, _, chart) = await SummarizeAsync(userId, today, ViewFilters(b, from, to, new() { ["group_by"] = groupBy, ["top_n"] = Math.Clamp(b.Limit ?? 8, 1, MaxGroups) }), ct);
                    var r = Json(result);
                    var total = new ViewNumber("Total", r.GetProperty("total").GetDecimal(), "money");
                    if (groupBy == "month") return new ViewBlockModel(b.Type, title, char.ToUpperInvariant(words[0]) + words[1..], [total], chart, null, null, null, null);
                    var rows = r.GetProperty("groups").EnumerateArray().Select(g => new List<string>
                    {
                        g.GetProperty("name").GetString() ?? "",
                        Money(g.GetProperty("total").GetDecimal()),
                        g.TryGetProperty("share_pct", out var share) && share.ValueKind == JsonValueKind.Number ? share.GetDecimal().ToString("0", CultureInfo.InvariantCulture) + "%" : "",
                    }).ToList();
                    var bars = r.GetProperty("groups").EnumerateArray().ToList();
                    var barChart = bars.Count > 1
                        ? new AssistantChart("bar", title, bars.Select(g => g.GetProperty("name").GetString() ?? "").ToList(), bars.Select(g => g.GetProperty("total").GetDecimal()).ToList(), false, null)
                        : null;
                    return new ViewBlockModel(b.Type, title, char.ToUpperInvariant(words[0]) + words[1..], [total], barChart, ["", "Total", "Share"], rows, null, null);
                }
                case "transactions":
                {
                    var (from, to, words) = RangeOf(b.Range, today);
                    var r = Json((await FindAsync(userId, today, ViewFilters(b, from, to, new() { ["limit"] = Math.Clamp(b.Limit ?? 10, 1, MaxRows), ["sort"] = b.Sort == "largest" ? "largest" : "newest" }), ct)).Item1);
                    var rows = r.GetProperty("rows").EnumerateArray().Select(t => new List<string>
                    {
                        t.GetProperty("date").GetDateTime().ToString("MMM d", Us),
                        t.GetProperty("merchant").GetString() ?? "",
                        t.TryGetProperty("category", out var c) ? c.GetString() ?? "" : "",
                        Money(t.GetProperty("amount").GetDecimal()),
                    }).ToList();
                    var count = r.GetProperty("match_count").GetInt32();
                    return new ViewBlockModel(b.Type, title, $"{Math.Min(rows.Count, count)} of {count}, {words}", [], null, ["Date", "Merchant", "Category", "Amount"], rows, Link(r, "See all of them"), null);
                }
                case "payoff":
                {
                    var p = await debts.GetPlanAsync(userId, 0, today, ct);
                    var months = p.Selected.Schedule.Take(48).ToList();
                    var chart = months.Count > 1
                        ? new AssistantChart("line", "Owed after each month", months.Select(m => m.Month.ToString("MMM yy", Us)).ToList(), months.Select(m => m.End).ToList(), false, null)
                        : null;
                    var numbers = new List<ViewNumber>
                    {
                        new("Owed now", p.TotalBalance, "money"),
                        new("Interest still to pay", p.Selected.Summary.TotalInterest, "money"),
                    };
                    return new ViewBlockModel(b.Type, title,
                        p.Selected.Summary.NeverPaysOff ? "At this pace the debt is never paid off."
                        : p.Selected.Summary.DebtFreeMonth is DateOnly free ? $"Debt-free in {free.ToString("MMMM yyyy", Us)}" : "Nothing owed.",
                        numbers, chart, null, null, new AssistantLink("Open the payoff planner", "/plan/debt"), null);
                }
                case "cards":
                {
                    var (from, _, _) = RangeOf(b.Range ?? "this_month", today);
                    var month = b.Range == "last_month" ? from : new DateOnly(today.Year, today.Month, 1);
                    var f = await cards.GetFlowAsync(userId, month, 0, today, ct);
                    var rows = f.Cards.Select(c => new List<string> { c.Name, Money(c.Charges), Money(c.Interest), Money(c.Payments), Money(c.Change) }).ToList();
                    return new ViewBlockModel(b.Type, title, f.Month.ToString("MMMM yyyy", Us) + (f.IsPartial ? ", so far" : ""),
                    [
                        new ViewNumber("Paid", f.Totals.Paid, "money"),
                        new ViewNumber("New charges", f.Totals.Charges, "money"),
                        new ViewNumber("Interest", f.Totals.Interest, "money"),
                        new ViewNumber("Came off the debt", f.Totals.Paydown, "money"),
                    ], null, ["Card", "Charges", "Interest", "Payments", "Change"], rows, new AssistantLink("Open Cards", "/cards"), null);
                }
                default:
                {
                    var m = await budgets.GetMonthAsync(userId, today.Year, today.Month, today, ct);
                    return new ViewBlockModel(b.Type, title, new DateOnly(m.Year, m.Month, 1).ToString("MMMM yyyy", Us),
                    [
                        new ViewNumber("Safe to spend", m.SafeToSpend, "money"),
                        new ViewNumber("Spent", m.Spent, "money"),
                        new ViewNumber("Left in budget", m.LeftInBudget, "money"),
                        new ViewNumber("Not yet assigned", m.Unassigned, "money"),
                    ], null, null, null, new AssistantLink("Open the budget", "/budget"), null);
                }
            }
        }
    }
}
