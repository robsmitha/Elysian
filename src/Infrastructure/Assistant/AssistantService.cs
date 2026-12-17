using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Assistant;
using Elysian.Application.Features.Assistant.Models;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// One question, start to finish (docs/assistant-plan.md §2): the limit, the context, the tool loop, the answer checks
    /// with one retry, and the usage record. Logs say what ran and how it went, never the question or the answer.
    /// </summary>
    public partial class AssistantService(
        ElysianContext context,
        IOptionsMonitor<AssistantSettings> options,
        AssistantLimiter limiter,
        AssistantTools tools,
        IAssistantModel model,
        ITransactionClassifier classifier,
        TimeProvider clock,
        ILogger<AssistantService> logger,
        IOptionsMonitor<PlannerSettings>? planner = null,
        AssistantActions? drafts = null,
        AssistantHistory? history = null) : IAssistantService
    {
        public const string Fallback = "I couldn’t answer that reliably. Try a narrower question, like one month, one category or one merchant.";
        public const string TooSlow = "That took too long to work out. Try a narrower question, like one month or one category.";
        public const string Busy = "The assistant is busy right now. Try again in a minute.";
        public const string Refused = "I can’t help with that one. I can answer questions about your spending, budget, bills, goals and debt.";
        public const string RefusedWithMarkets = "I can’t help with that one. I can answer questions about your spending, budget, bills, goals, debt and investments.";
        /// <summary>Said instead when the answer still gives advice after being asked once not to</summary>
        public const string FactsOnly = "I can give the facts about investments, with where they come from and when, but not advice on what to do. Ask about a stock’s figures, your holdings or what’s new.";
        public const string CongressFactsOnly = "I can give what members of Congress reported and when, but not why anyone traded, and I don’t rank members. Ask about a member’s trades or a stock’s.";

        /// <summary>Read on every request, so an instance never keeps settings it loaded before the app settings applied</summary>
        private AssistantSettings Settings => options.CurrentValue;

        public async Task<AssistantUsageModel> GetUsageAsync(string userId, DateOnly? today, CancellationToken cancellationToken = default) =>
            await limiter.UsageAsync(userId, Today(today), cancellationToken);

        public async Task<AssistantReply> AskAsync(string userId, AskAssistantRequest request, CancellationToken cancellationToken = default)
        {
            if (!Settings.Enabled)
            {
                logger.LogWarning("Assistant refused: switched off (Assistant__Enabled) on instance {Instance}",
                    Environment.GetEnvironmentVariable("WEBSITE_INSTANCE_ID") ?? Environment.MachineName);
                throw new NotFoundException("The assistant is switched off.");
            }

            var today = Today(request.Today);
            var usageId = await limiter.TakeAsync(userId, today, cancellationToken);

            var run = new Run();
            var outcome = AssistantOutcome.Error;
            AssistantReply? reply = null;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            budget.CancelAfter(TimeSpan.FromSeconds(Settings.TotalSeconds));
            try
            {
                (outcome, reply) = await AnswerAsync(userId, today, request, run, budget.Token);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                outcome = AssistantOutcome.Fallback;
                reply = Short("fallback", TooSlow, run);
            }
            catch (AssistantModelUnavailableException ex)
            {
                logger.LogWarning(ex, "Assistant model unavailable");
                outcome = AssistantOutcome.Error;
                reply = Short("unavailable", Busy, run);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Assistant failed");
                outcome = AssistantOutcome.Error;
                reply = Short("fallback", Fallback, run);
                context.ChangeTracker.Clear();
            }
            finally
            {
                await limiter.FinishAsync(usageId, outcome, run.Usage, run.Model, run.ToolCalls, AssistantPrompt.Version, CancellationToken.None);
                // The kind of each refused number (money, percent…), never the number, and whether a briefing was open, never which
                logger.LogInformation(
                    "Assistant {Outcome} model={Model} prompt={Prompt} rounds={Rounds} toolCalls={ToolCalls} tools={Tools} retried={Retried} retryFor={RetryFor} refused={Refused} briefing={Briefing} passages={Passages} in={In} out={Out} cacheRead={CacheRead} cacheWrite={CacheWrite}",
                    outcome, run.Model, AssistantPrompt.Version, run.Rounds, run.ToolCalls, string.Join(",", run.ToolNames), run.Retried, string.Join(",", run.RetryFor),
                    string.Join(",", run.Refused), run.BriefingId != null, run.Passages.Count, run.Usage.InputTokens, run.Usage.OutputTokens, run.Usage.CacheReadTokens,
                    run.Usage.CacheWriteTokens);
            }

            var conversationId = history == null ? null
                : await history.SaveAsync(userId, "drawer", request.ConversationId, request.Question, reply!.Answer, reply, CancellationToken.None, run.BriefingId);
            var usage = await limiter.UsageAsync(userId, today, CancellationToken.None);
            return reply! with { Usage = usage, ConversationId = conversationId };
        }

        /// <summary>What one question accumulates across rounds</summary>
        private sealed class Run
        {
            public ModelUsage Usage = ModelUsage.None;
            public string? Model;
            public int Rounds;
            public int ToolCalls;
            public bool Retried;
            /// <summary>Which checks sent the answer back, by name only: never the answer's words or numbers</summary>
            public readonly List<string> RetryFor = [];
            /// <summary>The kinds of number the numbers check refused (money, percent, …), each once: never the numbers</summary>
            public readonly List<string> Refused = [];
            /// <summary>The briefing the question was asked from, when it's the person's own</summary>
            public int? BriefingId;
            public readonly List<string> ToolNames = [];
            public readonly List<string> Steps = [];
            public readonly List<decimal> Numbers = [];
            public readonly HashSet<string> Links = [];
            public readonly Dictionary<string, AssistantChart> Charts = [];
            /// <summary>Market tools' figures, kept apart from the budget's numbers (docs/markets-assistant-review.md, Part 2 §1)</summary>
            public readonly List<MarketFact> Facts = [];
            public readonly HashSet<string> SourceUrls = [];
            public readonly HashSet<string> NewsUrls = [];
            public bool UsedMarkets;
            /// <summary>A result showed members' trades: the Congress wording check applies</summary>
            public bool UsedCongress;
            public readonly List<AssistantCredit> Credits = [];
            /// <summary>What a web search cited, for checking quotes and the "From the web" list</summary>
            public readonly List<WebPassage> Passages = [];
            /// <summary>Proposals this question made, by action id</summary>
            public readonly Dictionary<string, AssistantActionModel> Actions = [];
        }

        /// <summary>Said instead when the answer keeps claiming a proposed change was already made</summary>
        public const string ProposedOnly = "Here’s what I’d change. Nothing changes until you confirm it below.";

        private async Task<(AssistantOutcome, AssistantReply)> AnswerAsync(string userId, DateOnly today, AskAssistantRequest request, Run run, CancellationToken ct)
        {
            tools.NewQuestion(clock.GetUtcNow().AddSeconds(Settings.TotalSeconds));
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

            var markets = await tools.MarketsOnAsync(ct);
            var definitions = await tools.DefinitionsForAsync(ct);
            var web = await tools.WebOnAsync(ct);
            var system = AssistantPrompt.SystemFor(markets, await tools.CongressOnAsync(ct), web);
            var schema = AssistantPrompt.AnswerSchemaFor(markets);
            var refused = markets ? RefusedWithMarkets : Refused;

            // A briefing's id from the page is read here, as the person's own or not at all
            var briefing = markets ? await tools.AboutBriefingAsync(userId, request.Briefing, request.BriefingItem, ct) : null;
            run.BriefingId = briefing?.BriefingId;

            var messages = History(request.History);
            messages.Add(new UserText(AssistantPrompt.Context(today, request.Page, request.PageMonth, accounts, categories, request.Question,
                request.Symbol, request.Bioguide, briefing)));

            for (var round = 0; round <= Settings.MaxRounds; round++)
            {
                run.Rounds++;
                var response = await model.CreateAsync(new ModelRequest(system, definitions, messages, schema), ct);
                run.Usage = run.Usage.Add(response.Usage);
                run.Model = response.Model;

                if (response.Stop == ModelStop.Refusal) return (AssistantOutcome.Refused, Short("out_of_scope", refused, run));

                if (response.ToolCalls.Count > 0)
                {
                    if (round == Settings.MaxRounds) break;
                    messages.Add(new AssistantResponse(response));
                    var results = new List<ToolResult>();
                    // One at a time: the tools share this request's DbContext
                    foreach (var call in response.ToolCalls)
                    {
                        var result = await tools.RunAsync(userId, today, call, ct);
                        // A web search's own request is part of this question's tokens
                        if (result.Usage is ModelUsage searched) run.Usage = run.Usage.Add(searched);
                        run.ToolCalls++;
                        run.ToolNames.Add(call.Name);
                        if (!run.Steps.Contains(result.Step)) run.Steps.Add(result.Step);
                        if (!result.IsError) Remember(run, call, result);
                        results.Add(new ToolResult(call.Id, result.Json, result.IsError));
                    }
                    messages.Add(new ToolResults(results));
                    continue;
                }

                var draft = AnswerChecks.Parse(response.Text);
                if (draft == null)
                {
                    if (run.Retried) break;
                    run.Retried = true;
                    run.RetryFor.Add("json");
                    messages.Add(new AssistantResponse(response));
                    messages.Add(new UserText("That reply wasn't the required JSON object. Reply again with only the JSON object."));
                    continue;
                }

                var evidence = run.UsedMarkets ? new MarketEvidence(run.Facts, run.SourceUrls, run.NewsUrls, run.UsedCongress, run.Passages) : null;
                var check = AnswerChecks.Check(draft, run.Numbers, request.Question, run.Links, run.Charts.Keys.ToHashSet(), run.Actions.Keys.ToHashSet(), evidence);
                var wrongWay = check.WrongDirection ?? [];
                var halfRanges = check.HalfRanges ?? [];
                var stale = check.StaleFigures ?? [];
                foreach (var kind in check.UnsupportedNumbers.Select(AnswerChecks.KindOfNumber)) if (!run.Refused.Contains(kind)) run.Refused.Add(kind);
                if (!check.Passed)
                {
                    if (run.Retried)
                    {
                        var figuresFine = check.UnsupportedNumbers.Count == 0 && wrongWay.Count == 0 && halfRanges.Count == 0 && stale.Count == 0;
                        // The numbers were fine and a proposal is waiting: show the card with plain words rather than nothing
                        if (figuresFine && check.Advice == null && check.CongressWording == null)
                        {
                            return (AssistantOutcome.Answered, Build(check.Draft with { Answer = ProposedOnly, Highlights = [] }, run, request.CanChange));
                        }
                        if (figuresFine && check.CongressWording != null)
                        {
                            return (AssistantOutcome.Fallback, Short("fallback", CongressFactsOnly, run));
                        }
                        if (figuresFine && check.Advice != null)
                        {
                            return (AssistantOutcome.Fallback, Short("fallback", FactsOnly, run));
                        }
                        break;
                    }
                    run.Retried = true;
                    run.RetryFor.AddRange(new (bool Failed, string Name)[]
                    {
                        (check.UnsupportedNumbers.Count > 0, "numbers"), (wrongWay.Count > 0, "direction"), (check.Advice != null, "advice"),
                        (halfRanges.Count > 0, "halfRange"), (check.CongressWording != null, "congressWording"), (check.ClaimsDone, "claimsDone"),
                        (stale.Count > 0, "thenAndNow"),
                    }.Where(c => c.Failed).Select(c => c.Name));
                    messages.Add(new AssistantResponse(response));
                    var problems = new List<string>();
                    if (check.UnsupportedNumbers.Count > 0)
                    {
                        problems.Add($"these numbers don't appear in any tool result: {string.Join(", ", check.UnsupportedNumbers)}. Call a tool that returns them, or leave them out"
                            + (run.Passages.Count > 0 ? ". A figure from a passage (a web page or a filing) counts only inside a quote, copied word for word from that passage" : ""));
                    }
                    if (wrongWay.Count > 0)
                    {
                        problems.Add($"it says these went the wrong way: {string.Join(", ", wrongWay)}. In the facts, a negative value is a fall and a positive one a rise");
                    }
                    if (check.Advice != null)
                    {
                        problems.Add($"\"{check.Advice}\" is advice or a forecast. Give the facts, with their source and date, and leave the choice to the person");
                    }
                    if (halfRanges.Count > 0)
                    {
                        problems.Add($"these are one end of a reported range: {string.Join(", ", halfRanges)}. Give each range with both ends, as reported (\"$1,001–$15,000\"), never one end, a midpoint or \"about\"");
                    }
                    if (check.CongressWording != null)
                    {
                        problems.Add($"\"{check.CongressWording}\" says or hints why a member traded, or ranks or labels members. Say only what was reported and when (\"3 days before the vote\"), the same way for every member and party");
                    }
                    if (stale.Count > 0)
                    {
                        problems.Add($"these figures are the briefing's, but they're said as if they were current: {string.Join(", ", stale)}. Say each as the briefing's, with its date (\"in your Jan 12 briefing\", \"at the Jan 11 close\"), or give the figure now from get_briefing's now facts or another tool, with its time");
                    }
                    if (check.ClaimsDone)
                    {
                        problems.Add("it says the change was made, but nothing changes until the person taps Confirm on the card. Describe it as a proposal, e.g. \"Here's what I'd change. Confirm below to apply it.\"");
                    }
                    messages.Add(new UserText($"Your answer wasn't shown: {string.Join("; and ", problems)}. Then reply again with only the JSON object."));
                    continue;
                }

                return (AssistantOutcome.Answered, Build(check.Draft, run, request.CanChange));
            }
            return (AssistantOutcome.Fallback, Short("fallback", Fallback, run));
        }

        /// <summary>
        /// What a tool result lets the answer use: its numbers (a market tool's only from its facts), its links and
        /// outside pages, its series for a chart, and any notice its provider asks for
        /// </summary>
        private static void Remember(Run run, ModelToolCall call, ToolOutcome result)
        {
            // Passages from the web or a filing are outside text: never sources for numbers, links or facts outside a checked quote
            foreach (var p in result.Passages ?? []) run.Passages.Add(p);
            if (call.Name == AssistantTools.WebSearchTool)
            {
                run.UsedMarkets = true;
                return;
            }
            using var doc = JsonDocument.Parse(result.Json);
            if (AssistantTools.MarketToolNames.Contains(call.Name))
            {
                run.UsedMarkets = true;
                AnswerChecks.CollectFacts(doc.RootElement, call.Id, run.Facts);
                AnswerChecks.CollectUrls(doc.RootElement, run.SourceUrls, run.NewsUrls);
                foreach (var credit in result.Credits ?? [])
                {
                    if (!run.Credits.Any(c => c.Kind == credit.Kind)) run.Credits.Add(credit);
                }
                if (result.Credits?.Any(c => c.Kind == AssistantTools.BargoCredit.Kind) == true) run.UsedCongress = true;
            }
            else
            {
                AnswerChecks.CollectNumbers(doc.RootElement, run.Numbers);
            }
            CollectLinks(doc.RootElement, run.Links);
            if (result.Chart != null) run.Charts[call.Id] = result.Chart;
            if (result.Action != null) run.Actions[result.Action.Id.ToString()] = result.Action;
        }

        private static void CollectLinks(JsonElement e, HashSet<string> into)
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in e.EnumerateObject())
                {
                    if (p.Name == "link" && p.Value.ValueKind == JsonValueKind.String) into.Add(p.Value.GetString()!);
                    else CollectLinks(p.Value, into);
                }
            }
            else if (e.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in e.EnumerateArray()) CollectLinks(item, into);
            }
        }

        private static AssistantReply Build(AnswerDraft draft, Run run, bool canChange)
        {
            var chart = draft.ChartKind != "none" && run.Charts.TryGetValue(draft.ChartToolCallId, out var c) ? c with { Kind = draft.ChartKind } : null;
            // The card the answer names; if it forgot to name one and there's exactly one, that one (one proposal per answer)
            var action = run.Actions.TryGetValue(draft.ActionId, out var a) ? a
                : draft.ActionId.Length == 0 && run.Actions.Count == 1 ? run.Actions.Values.First()
                : null;
            var quotes = (draft.Quotes ?? []).Select(q => run.Passages.FirstOrDefault(p => p.Id == q.PassageId) is { } p
                    ? new AssistantQuote(q.Text, p.Site, p.Title, p.Url, p.Date) : null)
                .OfType<AssistantQuote>().ToList();
            return new AssistantReply(draft.Status, draft.Answer, draft.Highlights, chart, draft.Links, draft.FollowUps, [.. run.Steps], Empty,
                action == null ? null : action with { CanConfirm = canChange },
                Sources: draft.Sources is { Count: > 0 } sources ? sources : null,
                Credits: run.Credits.Count > 0 ? [.. run.Credits] : null,
                Quotes: quotes.Count > 0 ? quotes : null,
                Web: WebPages(run.Passages, quotes));
        }

        /// <summary>
        /// Every page the search returned, the quoted ones first, once each: the answer was written after reading them, and
        /// Anthropic asks that answers shown to people cite where web results came from
        /// </summary>
        private static List<AssistantWebPage>? WebPages(IReadOnlyList<WebPassage> passages, IReadOnlyList<AssistantQuote> quotes)
        {
            var web = passages.Where(p => !p.Filing).ToList();
            if (web.Count == 0) return null;
            return [.. web.OrderByDescending(p => quotes.Any(q => q.Url == p.Url)).DistinctBy(p => p.Url)
                .Select(p => new AssistantWebPage(p.Title.Length > 0 ? p.Title : p.Site, p.Url, p.Site, p.Date))];
        }

        private static AssistantReply Short(string status, string text, Run run) => new(status, text, [], null, [], [], [.. run.Steps], Empty);

        private static readonly AssistantUsageModel Empty = new(true, 0, 0, 0, DateOnly.MinValue);

        /// <summary>
        /// Earlier exchanges as plain text: user, assistant, user, assistant… Anything out of order is dropped, so the
        /// conversation always alternates and ends with an answer before the new question.
        /// </summary>
        private static List<ModelMessage> History(List<AssistantTurn>? history)
        {
            var list = new List<ModelMessage>();
            var expectUser = true;
            foreach (var turn in history ?? [])
            {
                var text = (turn.Text ?? "").Trim();
                if (text.Length == 0) continue;
                if (expectUser && turn.Role == "user") { list.Add(new UserText(text)); expectUser = false; }
                else if (!expectUser && turn.Role == "assistant") { list.Add(new AssistantText(text)); expectUser = true; }
            }
            if (!expectUser) list.RemoveAt(list.Count - 1);
            return list;
        }

        /// <summary>The browser's date (the person's time zone) when it's within a day of the server's; otherwise the server's</summary>
        private DateOnly Today(DateOnly? fromBrowser)
        {
            var server = DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
            return fromBrowser is DateOnly d && Math.Abs(d.DayNumber - server.DayNumber) <= 1 ? d : server;
        }
    }
}
