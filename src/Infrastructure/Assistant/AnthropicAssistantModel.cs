using System.Text.Json;
using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Beta.Messages;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// Claude through the official SDK (docs/assistant-plan.md §3): the beta messages endpoint for server-side refusal
    /// fallback, effort from settings, adaptive thinking (the default; it can't be turned off on Opus 5.5), the answer
    /// constrained by a JSON schema, and the prompt and tools cached. Responses are replayed unchanged within a question.
    /// </summary>
    public class AnthropicAssistantModel : IAssistantModel
    {
        public const string FallbackBeta = "server-side-fallback-2026-07-01";

        private readonly AnthropicClient client;
        private readonly IOptionsMonitor<AssistantSettings> options;

        public AnthropicAssistantModel(IOptionsMonitor<AssistantSettings> assistant, IOptions<AnthropicSettings> anthropic)
        {
            options = assistant;
            var settings = assistant.CurrentValue;
            var key = anthropic.Value.ApiKey;
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Anthropic__ApiKey isn't set; set it or use Assistant__Provider=fake.");
            client = new AnthropicClient
            {
                ApiKey = key,
                MaxRetries = 1,
                // Each call sets its own limit below (the planner's calls run longer than the drawer's)
                Timeout = TimeSpan.FromSeconds(Math.Max(settings.CallSeconds, 120)),
            };
        }

        public async Task<ModelResponse> CreateAsync(ModelRequest request, CancellationToken cancellationToken)
        {
            var settings = options.CurrentValue;
            var parameters = Build(request, settings);

            BetaMessage message;
            using var call = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            call.CancelAfter(TimeSpan.FromSeconds(request.CallSeconds ?? settings.CallSeconds));
            try
            {
                message = await client.Beta.Messages.Create(parameters, call.Token);
            }
            catch (AnthropicRateLimitException ex)
            {
                throw new AssistantModelUnavailableException("Claude is busy (rate limited).", ex);
            }
            catch (Anthropic5xxException ex)
            {
                throw new AssistantModelUnavailableException("Claude had a server error.", ex);
            }
            catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
            {
                throw new AssistantModelUnavailableException("Claude took too long.", ex);
            }

            return Read(message, request.Model ?? settings.Model);
        }

        /// <summary>What a reply says, in our own terms. The model's name is read as plain text so the price list knows it.</summary>
        public static ModelResponse Read(BetaMessage message, string asked)
        {
            var text = string.Concat(message.Content.Select(b => b.TryPickText(out var t) ? t.Text : ""));
            var calls = new List<ModelToolCall>();
            foreach (var block in message.Content)
            {
                if (block.TryPickToolUse(out var use))
                {
                    calls.Add(new ModelToolCall(use.ID, use.Name, JsonSerializer.SerializeToElement(use.Input)));
                }
            }
            var stop = StopWords(message) switch
            {
                "endturn" => ModelStop.EndTurn,
                "tooluse" => ModelStop.ToolUse,
                "refusal" => ModelStop.Refusal,
                "maxtokens" => ModelStop.MaxTokens,
                _ => calls.Count > 0 ? ModelStop.ToolUse : ModelStop.Other,
            };
            var usage = new ModelUsage(
                (int)message.Usage.InputTokens,
                (int)message.Usage.OutputTokens,
                (int)(message.Usage.CacheReadInputTokens ?? 0),
                (int)(message.Usage.CacheCreationInputTokens ?? 0));
            return new ModelResponse(stop, text, calls, usage, Named(message.Model.Raw(), asked), message);
        }

        /// <summary>
        /// Why it stopped, as sent but lower-case with no underscores ("end_turn" is "endturn"). Read with Raw():
        /// ToString() gives the value as JSON, quotes and all, which matches nothing.
        /// </summary>
        public static string StopWords(BetaMessage message) => (message.StopReason?.Raw() ?? "").Replace("_", "").ToLowerInvariant();

        private static string Named(string? model, string asked) => string.IsNullOrWhiteSpace(model) ? asked : model.Trim();

        /// <summary>The request, kept separate so tests can check what's sent without calling the API</summary>
        public static MessageCreateParams Build(ModelRequest request, AssistantSettings settings) => new()
        {
            Model = request.Model ?? settings.Model,
            MaxTokens = 16000,
            Betas = [FallbackBeta],
            Fallbacks = new Default(),
            System = new List<BetaTextBlockParam>
            {
                new() { Text = request.System, CacheControl = new BetaCacheControlEphemeral() },
            },
            // A request with no tools (the briefing writer) leaves the field out rather than sending an empty list
            Tools = request.Tools.Count == 0 ? null : request.Tools.Select(ToTool).ToList(),
            Messages = request.Messages.Select(ToParam).ToList(),
            OutputConfig = new BetaOutputConfig
            {
                Effort = EffortFrom(request.Effort ?? settings.Effort),
                Format = new BetaJsonOutputFormat { Schema = ToDictionary(request.AnswerSchema) },
            },
        };

        /// <summary>
        /// The same request as one of a batch's. A batch can't hand a declined request to another model, so no
        /// fallback is asked for; and it takes no tools.
        /// </summary>
        public static Anthropic.Models.Beta.Messages.Batches.Params BatchParams(ModelRequest request, AssistantSettings settings)
        {
            if (request.Tools.Count > 0) throw new ArgumentException("A batch request takes no tools.", nameof(request));
            return new()
            {
                Model = request.Model ?? settings.Model,
                MaxTokens = 16000,
                System = new List<BetaTextBlockParam>
                {
                    new() { Text = request.System, CacheControl = new BetaCacheControlEphemeral() },
                },
                Messages = request.Messages.Select(ToParam).ToList(),
                OutputConfig = new BetaOutputConfig
                {
                    Effort = EffortFrom(request.Effort ?? settings.Effort),
                    Format = new BetaJsonOutputFormat { Schema = ToDictionary(request.AnswerSchema) },
                },
            };
        }

        /// <summary>Claude was busy, broken or slow: worth trying again later, and nothing the request did wrong</summary>
        public static bool IsUnavailable(Exception ex, CancellationToken cancellationToken) =>
            ex is AnthropicRateLimitException or Anthropic5xxException || (ex is OperationCanceledException && !cancellationToken.IsCancellationRequested);

        private static BetaToolUnion ToTool(ToolDefinition tool)
        {
            var schema = tool.InputSchema;
            var properties = schema.TryGetProperty("properties", out var p)
                ? p.EnumerateObject().ToDictionary(x => x.Name, x => x.Value.Clone())
                : new Dictionary<string, JsonElement>();
            var required = schema.TryGetProperty("required", out var r)
                ? r.EnumerateArray().Select(x => x.GetString()!).ToList()
                : [];
            return new BetaTool
            {
                Name = tool.Name,
                Description = tool.Description,
                InputSchema = new InputSchema { Properties = properties, Required = required },
            };
        }

        private static BetaMessageParam ToParam(ModelMessage message) => message switch
        {
            UserText u => new BetaUserMessageParam { Content = u.Text },
            AssistantText a => new BetaAssistantMessageParam { Content = a.Text },
            AssistantResponse r => new BetaAssistantMessageParam { Content = Replay(r.Response) },
            ToolResults t => new BetaUserMessageParam
            {
                Content = t.Results.Select(x => (BetaContentBlockParam)new BetaToolResultBlockParam
                {
                    ToolUseID = x.ToolCallId,
                    Content = x.Content,
                    IsError = x.IsError,
                }).ToList(),
            },
            _ => throw new ArgumentOutOfRangeException(nameof(message)),
        };

        /// <summary>Every block of an earlier response, rebuilt as its param type and in order (thinking signatures kept)</summary>
        private static List<BetaContentBlockParam> Replay(ModelResponse response)
        {
            if (response.Raw is not BetaMessage message)
            {
                return [new BetaTextBlockParam { Text = response.Text }];
            }
            var blocks = new List<BetaContentBlockParam>();
            foreach (var b in message.Content)
            {
                if (b.TryPickText(out var text)) blocks.Add(new BetaTextBlockParam { Text = text.Text });
                else if (b.TryPickThinking(out var thinking)) blocks.Add(new BetaThinkingBlockParam { Thinking = thinking.Thinking, Signature = thinking.Signature });
                else if (b.TryPickRedactedThinking(out var redacted)) blocks.Add(new BetaRedactedThinkingBlockParam { Data = redacted.Data });
                else if (b.TryPickToolUse(out var use)) blocks.Add(new BetaToolUseBlockParam { ID = use.ID, Name = use.Name, Input = use.Input });
                else if (b.TryPickFallback(out var fallback)) blocks.Add(new BetaFallbackBlockParam
                {
                    From = new BetaFallbackInfoParam { Model = fallback.From.Model },
                    To = new BetaFallbackInfoParam { Model = fallback.To.Model },
                    Trigger = JsonSerializer.SerializeToElement(fallback.Trigger),
                });
            }
            return blocks;
        }

        private static Effort EffortFrom(string value) => value switch
        {
            "medium" => Effort.Medium,
            "high" => Effort.High,
            "xhigh" => Effort.Xhigh,
            "max" => Effort.Max,
            _ => Effort.Low,
        };

        private static Dictionary<string, JsonElement> ToDictionary(JsonElement schema) =>
            schema.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
    }
}
