using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Assistant;
using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Features.Financial.Models;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// The planner's prompt (Prompts/budget-planner-v1.md) and reply format. Separate from the drawer's
    /// (<see cref="AssistantPrompt"/>), which stays exactly as it is (docs/agent-first-plan.md C2).
    /// </summary>
    public static class PlannerPrompt
    {
        public const string Version = "budget-planner-v1";

        public static readonly string System = Load($"{Version}.md");

        public static readonly JsonElement AnswerSchema = JsonDocument.Parse("""
        {
          "type": "object",
          "additionalProperties": false,
          "required": ["status", "title", "answer", "highlights", "understood", "questions", "options", "chart_kind", "chart_tool_call_id", "links", "follow_ups"],
          "properties": {
            "status": { "type": "string", "enum": ["drafted", "answered", "needs_clarification", "no_data", "out_of_scope"] },
            "title": { "type": "string" },
            "answer": { "type": "string" },
            "highlights": { "type": "array", "items": { "type": "object", "additionalProperties": false, "required": ["label", "value"],
              "properties": { "label": { "type": "string" }, "value": { "type": "string" } } } },
            "understood": { "type": "array", "items": { "type": "object", "additionalProperties": false, "required": ["label", "value"],
              "properties": { "label": { "type": "string" }, "value": { "type": "string" } } } },
            "questions": { "type": "array", "items": { "type": "object", "additionalProperties": false, "required": ["question", "options"],
              "properties": { "question": { "type": "string" }, "options": { "type": "array", "items": { "type": "string" } } } } },
            "options": { "type": "array", "items": { "type": "object", "additionalProperties": false, "required": ["label", "simulate_call_id"],
              "properties": { "label": { "type": "string" }, "simulate_call_id": { "type": "string" } } } },
            "chart_kind": { "type": "string", "enum": ["none", "bar", "line"] },
            "chart_tool_call_id": { "type": "string" },
            "links": { "type": "array", "items": { "type": "object", "additionalProperties": false, "required": ["label", "to"],
              "properties": { "label": { "type": "string" }, "to": { "type": "string" } } } },
            "follow_ups": { "type": "array", "items": { "type": "string" } }
          }
        }
        """).RootElement.Clone();

        private static readonly Dictionary<string, string> Pages = new()
        {
            ["plan"] = "Plan",
            ["plan-debt"] = "the payoff planner",
            ["plan-budget"] = "the budget builder",
            ["cards"] = "Cards",
            ["budget"] = "Budget",
            ["debt"] = "Debt",
        };

        /// <summary>The block at the top of the request: today, the page, accounts, categories, and the open draft if there is one</summary>
        public static string Context(DateOnly today, string? page, string? pageMonth, IReadOnlyList<AssistantPrompt.ContextAccount> accounts,
            IReadOnlyList<AssistantPrompt.ContextCategory> categories, IReadOnlyList<string> openDraft, string request)
        {
            var sb = new StringBuilder();
            sb.Append("Today is ").Append(today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)).Append(" (").Append(today.DayOfWeek).Append(").");
            if (page != null && Pages.TryGetValue(page, out var pageName))
            {
                sb.Append(" Asked from: ").Append(pageName);
                if (pageMonth != null && DateOnly.TryParseExact(pageMonth + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var m))
                {
                    sb.Append(", ").Append(m.ToString("MMMM yyyy", CultureInfo.InvariantCulture));
                }
                sb.Append('.');
            }
            sb.AppendLine();
            sb.Append("Accounts: ").AppendLine(accounts.Count == 0 ? "none linked."
                : string.Join(", ", accounts.Select(a => $"{a.Name}{(a.Mask != null ? " ••" + a.Mask : "")} ({a.Type}, {a.Role})")) + ".");
            sb.Append("Categories: ").AppendLine(categories.Count == 0 ? "none."
                : string.Join(", ", categories.Select(c => $"{c.Name} ({c.Group}, id {c.Id})")) + ".");
            if (openDraft.Count > 0)
            {
                sb.AppendLine("Open draft (not applied yet; propose the same thing again to replace a change):");
                foreach (var line in openDraft) sb.Append("- ").AppendLine(line);
            }
            sb.AppendLine();
            sb.Append("Question: ").Append(request.Trim());
            return sb.ToString();
        }

        private static string Load(string file)
        {
            var name = $"Elysian.Assistant.Prompts.{file}";
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)
                ?? throw new InvalidOperationException($"The prompt {name} isn't embedded");
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
    }

    /// <summary>
    /// One request on a plan page (docs/agent-first-plan.md §4). The same limits, checks and usage record as a drawer
    /// question; what differs is the prompt, the planner's tools, a larger step budget, and that its proposals join a
    /// draft the person applies as a whole.
    /// </summary>
    public partial class AssistantService
    {
        public const string DraftedOnly = "Here’s a draft of what I’d change. Nothing changes until you apply it below.";

        private PlannerSettings Planner => planner?.CurrentValue ?? new PlannerSettings();

        public async Task<PlannerReply> AskPlannerAsync(string userId, AskPlannerRequest request, CancellationToken cancellationToken = default)
        {
            if (!Settings.Enabled) throw new NotFoundException("The assistant is switched off.");

            var today = Today(request.Today);
            var usageId = await limiter.TakeAsync(userId, today, cancellationToken);

            var run = new Run();
            var outcome = AssistantOutcome.Error;
            PlannerReply? reply = null;
            PlannerScope? scope = null;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TimeSpan.FromSeconds(Planner.TotalSeconds));
            try
            {
                scope = await OpenScopeAsync(userId, request.DraftId, cancellationToken);
                (outcome, reply) = await PlanAsync(userId, today, request, run, scope, budget.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                outcome = AssistantOutcome.Fallback;
                reply = ShortPlan("fallback", TooSlow, run);
            }
            catch (AssistantModelUnavailableException ex)
            {
                logger.LogWarning(ex, "Planner model unavailable");
                reply = ShortPlan("unavailable", Busy, run);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Planner failed");
                reply = ShortPlan("fallback", Fallback, run);
                context.ChangeTracker.Clear();
            }
            finally
            {
                await limiter.FinishAsync(usageId, outcome, run.Usage, run.Model, run.ToolCalls, PlannerPrompt.Version, CancellationToken.None);
                logger.LogInformation(
                    "Planner {Outcome} model={Model} prompt={Prompt} rounds={Rounds} toolCalls={ToolCalls} tools={Tools} retried={Retried} in={In} out={Out} cacheRead={CacheRead} cacheWrite={CacheWrite}",
                    outcome, run.Model, PlannerPrompt.Version, run.Rounds, run.ToolCalls, string.Join(",", run.ToolNames), run.Retried,
                    run.Usage.InputTokens, run.Usage.OutputTokens, run.Usage.CacheReadTokens, run.Usage.CacheWriteTokens);
            }

            // Whatever the reply says, anything proposed is in a draft the person can see: a proposal is never left hidden
            if (scope is { Touched: true } && drafts != null && reply!.Draft == null)
            {
                try
                {
                    var draft = await SaveDraftAsync(userId, scope, null, [], CancellationToken.None);
                    reply = reply with
                    {
                        Status = "drafted",
                        Answer = DraftedOnly,
                        Draft = await drafts.ModelAsync(userId, draft, scope.Actions, request.CanChange, today, CancellationToken.None),
                    };
                    outcome = AssistantOutcome.Answered;
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "Planner couldn't save its draft");
                }
            }

            var conversationId = history == null ? null : await history.SaveAsync(userId, "planner", request.ConversationId, request.Request, reply!.Answer, reply, CancellationToken.None);
            var usage = await limiter.UsageAsync(userId, today, CancellationToken.None);
            return reply! with { Usage = usage, ConversationId = conversationId };
        }

        /// <summary>The draft this request adds to: an open one being continued, or a new one that's only saved if something is proposed</summary>
        private async Task<PlannerScope> OpenScopeAsync(string userId, Guid? draftId, CancellationToken ct)
        {
            if (draftId is Guid id)
            {
                var now = clock.GetUtcNow();
                var draft = await context.AssistantDrafts.FirstOrDefaultAsync(d => d.AssistantDraftId == id && d.UserId == userId, ct);
                if (draft is { Status: AssistantDraftStatus.Proposed } && draft.ExpiresAt > now)
                {
                    var actions = await context.AssistantActions
                        .Where(a => a.DraftId == id && a.UserId == userId && a.Status == AssistantActionStatus.Proposed)
                        .OrderBy(a => a.Sequence).ToListAsync(ct);
                    return new PlannerScope(id, actions);
                }
            }
            return new PlannerScope(Guid.NewGuid(), []);
        }

        private async Task<AssistantDraft> SaveDraftAsync(string userId, PlannerScope scope, string? title, List<AssistantUnderstood> understood, CancellationToken ct)
        {
            var now = clock.GetUtcNow();
            var draft = await context.AssistantDrafts.FirstOrDefaultAsync(d => d.AssistantDraftId == scope.DraftId && d.UserId == userId, ct);
            if (draft == null)
            {
                draft = context.AssistantDrafts.Add(new AssistantDraft { AssistantDraftId = scope.DraftId, UserId = userId, Status = AssistantDraftStatus.Proposed, CreatedAt = now }).Entity;
            }
            var name = string.IsNullOrWhiteSpace(title) ? (draft.Summary.Length > 0 ? draft.Summary : scope.Actions.Count == 1 ? scope.Actions[0].Summary : "Draft plan") : title.Trim();
            draft.Summary = name.Length > 200 ? name[..200] : name;
            if (understood.Count > 0) draft.UnderstoodJson = JsonSerializer.Serialize(understood, ActionJson.Options);
            draft.ExpiresAt = now + AssistantTools.DraftLifetime;
            // Every change in the draft lasts as long as the draft does
            foreach (var a in scope.Actions) a.ExpiresAt = draft.ExpiresAt;
            await context.SaveChangesAsync(ct);
            return draft;
        }

        private async Task<(AssistantOutcome, PlannerReply)> PlanAsync(string userId, DateOnly today, AskPlannerRequest request, Run run, PlannerScope scope, CancellationToken ct)
        {
            await classifier.ClassifyAsync(userId, cancellationToken: ct);

            var accounts = await context.FinancialAccounts
                .Where(a => a.InstitutionAccessItem.AccessUsers.Any(u => u.User.ExternalUserId == userId) && a.BudgetRole != Domain.Constants.AccountBudgetRole.Ignore)
                .OrderBy(a => a.Name)
                .Select(a => new AssistantPrompt.ContextAccount(a.Name, a.Mask, a.Type, a.BudgetRole.ToString()))
                .ToListAsync(ct);
            var categories = await context.FinancialCategories.Where(c => c.UserId == userId && !c.IsArchived)
                .OrderBy(c => c.Group).ThenBy(c => c.SortOrder).Take(80)
                .Select(c => new AssistantPrompt.ContextCategory(c.FinancialCategoryId, c.Name, c.Group.ToString()))
                .ToListAsync(ct);
            var open = scope.Actions.Select(a => a.Summary).ToList();

            var messages = History(request.History);
            messages.Add(new UserText(PlannerPrompt.Context(today, request.Page, request.PageMonth, accounts, categories, open, request.Request)));
            var simulations = new Dictionary<string, SimulateDebtPlanResult>();
            var settings = Planner;

            for (var round = 0; round <= settings.MaxRounds; round++)
            {
                run.Rounds++;
                var response = await model.CreateAsync(new ModelRequest(PlannerPrompt.System, AssistantTools.PlannerDefinitions, messages, PlannerPrompt.AnswerSchema,
                    settings.Model, settings.Effort, settings.CallSeconds), ct);
                run.Usage = run.Usage.Add(response.Usage);
                run.Model = response.Model;

                if (response.Stop == ModelStop.Refusal) return (AssistantOutcome.Refused, ShortPlan("out_of_scope", Refused, run));

                if (response.ToolCalls.Count > 0)
                {
                    if (round == settings.MaxRounds) break;
                    messages.Add(new AssistantResponse(response));
                    var results = new List<ToolResult>();
                    foreach (var call in response.ToolCalls)
                    {
                        var result = await tools.RunAsync(userId, today, call, ct, scope);
                        run.ToolCalls++;
                        run.ToolNames.Add(call.Name);
                        if (!run.Steps.Contains(result.Step)) run.Steps.Add(result.Step);
                        if (!result.IsError)
                        {
                            Remember(run, call.Id, result);
                            if (call.Name == "simulate_debt_plan" && tools.LastSimulation != null) simulations[call.Id] = tools.LastSimulation;
                        }
                        results.Add(new ToolResult(call.Id, result.Json, result.IsError));
                    }
                    messages.Add(new ToolResults(results));
                    continue;
                }

                var answer = PlannerAnswer.Parse(response.Text);
                if (answer == null)
                {
                    if (run.Retried) break;
                    run.Retried = true;
                    messages.Add(new AssistantResponse(response));
                    messages.Add(new UserText("That reply wasn't the required JSON object. Reply again with only the JSON object."));
                    continue;
                }

                var check = PlannerAnswer.Check(answer, run.Numbers, request.Request, run.Links, run.Charts.Keys.ToHashSet(), scope.Touched);
                if (!check.Passed)
                {
                    if (run.Retried)
                    {
                        // The numbers were fine and a draft is waiting: show it with plain words rather than nothing
                        if (check.UnsupportedNumbers.Count == 0) return (AssistantOutcome.Answered, await BuildPlanAsync(userId, today, answer with { Draft = check.Draft with { Answer = DraftedOnly, Highlights = [] } }, run, scope, simulations, request.CanChange, ct));
                        break;
                    }
                    run.Retried = true;
                    messages.Add(new AssistantResponse(response));
                    var problems = new List<string>();
                    if (check.UnsupportedNumbers.Count > 0)
                    {
                        problems.Add($"these numbers don't appear in any tool result or in the request: {string.Join(", ", check.UnsupportedNumbers)}. Call a tool that returns them (simulate_debt_plan for payoff numbers), or leave them out");
                    }
                    if (check.ClaimsDone)
                    {
                        problems.Add("it says a change was made, but nothing changes until the person applies the draft. Say what the draft would do");
                    }
                    messages.Add(new UserText($"Your reply wasn't shown: {string.Join("; and ", problems)}. Then reply again with only the JSON object."));
                    continue;
                }

                return (AssistantOutcome.Answered, await BuildPlanAsync(userId, today, answer with { Draft = check.Draft }, run, scope, simulations, request.CanChange, ct));
            }
            return (AssistantOutcome.Fallback, ShortPlan("fallback", Fallback, run));
        }

        private async Task<PlannerReply> BuildPlanAsync(string userId, DateOnly today, PlannerAnswer answer, Run run, PlannerScope scope,
            Dictionary<string, SimulateDebtPlanResult> simulations, bool canChange, CancellationToken ct)
        {
            var d = answer.Draft;
            var chart = d.ChartKind != "none" && run.Charts.TryGetValue(d.ChartToolCallId, out var c) ? c with { Kind = d.ChartKind } : null;
            var options = answer.Options.Where(o => simulations.ContainsKey(o.SimulateCallId)).Select(o => Option(o.Label, simulations[o.SimulateCallId])).ToList();

            AssistantDraftModel? draftModel = null;
            var status = answer.Status;
            if (scope.Actions.Count > 0 && (scope.Touched || status == "drafted") && drafts != null)
            {
                var draft = await SaveDraftAsync(userId, scope, answer.Title, answer.Understood, ct);
                draftModel = await drafts.ModelAsync(userId, draft, scope.Actions, canChange, today, ct);
                if (status == "answered") status = "drafted";
            }
            else if (status == "drafted") status = "answered";

            return new PlannerReply(status, d.Answer, d.Highlights, answer.Understood, answer.Questions, options, chart, d.Links, d.FollowUps, [.. run.Steps], Empty, draftModel,
                View: tools.LastView);
        }

        private static PlannerOption Option(string label, SimulateDebtPlanResult r)
        {
            var names = r.Debts.ToDictionary(x => x.DebtId, x => x.Name);
            var paid = r.Payoff.Schedule.Select(m => m.Paid).Where(p => p > 0).ToList();
            return new PlannerOption(label, r.Payoff.Summary.DebtFreeMonth?.ToString("yyyy-MM", CultureInfo.InvariantCulture), r.Payoff.Summary.Months,
                r.Payoff.Summary.TotalInterest, paid.Count > 0 ? paid.Max() : 0, paid.Count > 0 ? paid.Min() : 0,
                (r.Payoff.Missed ?? []).Select(m => new PlannerOptionMiss(names.GetValueOrDefault(m.DebtId) ?? "", m.PayoffBy, m.StillOwed)).ToList(),
                r.Payoff.Warnings);
        }

        private static PlannerReply ShortPlan(string status, string text, Run run) => new(status, text, [], [], [], [], null, [], [], [.. run.Steps], Empty);
    }
}
