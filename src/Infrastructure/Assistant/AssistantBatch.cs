using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Anthropic;
using Anthropic.Models.Beta.Messages;
using Anthropic.Models.Beta.Messages.Batches;
using Elysian.Infrastructure.Settings;
using Microsoft.Extensions.Options;

namespace Elysian.Infrastructure.Assistant
{
    /// <summary>One request in a batch. <paramref name="Id"/> is ours: letters, digits, "-" and "_", 64 at most.</summary>
    public record BatchRequest(string Id, ModelRequest Request);

    public static class BatchResults
    {
        public const string Succeeded = "succeeded";
        /// <summary>The request was refused as badly formed, or failed at the provider: not billed</summary>
        public const string Errored = "errored";
        public const string Canceled = "canceled";
        /// <summary>The batch's 24 hours ran out before this request was reached: not billed</summary>
        public const string Expired = "expired";
    }

    /// <param name="Result"><see cref="BatchResults"/></param>
    /// <param name="Response">The model's reply when it succeeded; null otherwise</param>
    public record BatchAnswer(string Id, string Result, ModelResponse? Response);

    /// <param name="Ended">Every request is finished one way or another; until then there are no answers</param>
    public record BatchState(bool Ended, IReadOnlyList<BatchAnswer> Answers);

    /// <summary>
    /// Requests the model answers overnight at half price (the Message Batches API), or the offline stand-in. Nothing
    /// is read until every request is done, a day at most. A batch can't hand a declined request to another model.
    /// </summary>
    public interface IAssistantBatch
    {
        /// <returns>The batch's id at the provider, to ask about later</returns>
        Task<string> SendAsync(IReadOnlyList<BatchRequest> requests, CancellationToken cancellationToken);

        Task<BatchState> ReadAsync(string batchId, CancellationToken cancellationToken);

        /// <summary>Removes the batch and its results at the provider. A failure is the caller's to ignore: they go by themselves in 29 days.</summary>
        Task ForgetAsync(string batchId, CancellationToken cancellationToken);
    }

    /// <summary>Claude's Message Batches API through the official SDK</summary>
    public partial class AnthropicAssistantBatch(IOptionsMonitor<AssistantSettings> assistant, IOptions<AnthropicSettings> anthropic) : IAssistantBatch
    {
        private AnthropicClient? client;

        private AnthropicClient Client()
        {
            if (client != null) return client;
            var key = anthropic.Value.ApiKey;
            if (string.IsNullOrWhiteSpace(key)) throw new InvalidOperationException("Anthropic__ApiKey isn't set; set it or use Assistant__Provider=fake.");
            return client = new AnthropicClient { ApiKey = key, MaxRetries = 1, Timeout = TimeSpan.FromSeconds(60) };
        }

        public async Task<string> SendAsync(IReadOnlyList<BatchRequest> requests, CancellationToken cancellationToken)
        {
            try
            {
                var batch = await Client().Beta.Messages.Batches.Create(Build(requests, assistant.CurrentValue), cancellationToken);
                return batch.ID;
            }
            catch (Exception ex) when (AnthropicAssistantModel.IsUnavailable(ex, cancellationToken))
            {
                throw new AssistantModelUnavailableException("Claude couldn't take the batch.", ex);
            }
        }

        public async Task<BatchState> ReadAsync(string batchId, CancellationToken cancellationToken)
        {
            try
            {
                var batch = await Client().Beta.Messages.Batches.Retrieve(batchId, cancellationToken: cancellationToken);
                if (batch.ProcessingStatus.Raw() != "ended") return new BatchState(false, []);
                var answers = new List<BatchAnswer>();
                await foreach (var line in Client().Beta.Messages.Batches.ResultsStreaming(batchId, cancellationToken: cancellationToken))
                {
                    answers.Add(Read(line));
                }
                return new BatchState(true, answers);
            }
            catch (Exception ex) when (AnthropicAssistantModel.IsUnavailable(ex, cancellationToken))
            {
                throw new AssistantModelUnavailableException("Claude couldn't be asked about the batch.", ex);
            }
        }

        public async Task ForgetAsync(string batchId, CancellationToken cancellationToken) =>
            await Client().Beta.Messages.Batches.Delete(batchId, cancellationToken: cancellationToken);

        /// <summary>The batch as the SDK sends it, kept separate so tests can check it without calling the API</summary>
        public static BatchCreateParams Build(IReadOnlyList<BatchRequest> requests, AssistantSettings settings)
        {
            foreach (var request in requests)
            {
                if (!ValidId().IsMatch(request.Id)) throw new ArgumentException("A batch request's id may hold letters, digits, - and _ only, 64 at most.", nameof(requests));
            }
            if (requests.Select(r => r.Id).Distinct(StringComparer.Ordinal).Count() != requests.Count)
            {
                throw new ArgumentException("Two requests in a batch can't share an id.", nameof(requests));
            }
            return new BatchCreateParams
            {
                Requests = [.. requests.Select(r => new Request { CustomID = r.Id, Params = AnthropicAssistantModel.BatchParams(r.Request, settings) })],
            };
        }

        /// <summary>One line of a batch's results, in our own terms</summary>
        public static BatchAnswer Read(BetaMessageBatchIndividualResponse line)
        {
            if (line.Result.TryPickSucceeded(out var done))
            {
                return new BatchAnswer(line.CustomID, BatchResults.Succeeded, AnthropicAssistantModel.Read(done.Message, ""));
            }
            var result = line.Result.TryPickExpired(out _) ? BatchResults.Expired : line.Result.TryPickCanceled(out _) ? BatchResults.Canceled : BatchResults.Errored;
            return new BatchAnswer(line.CustomID, result, null);
        }

        [GeneratedRegex("^[a-zA-Z0-9_-]{1,64}$")]
        private static partial Regex ValidId();
    }

    /// <summary>
    /// The offline stand-in (Assistant__Provider = fake): a batch is answered as it is sent and kept in memory, so
    /// local dev and tests run the whole night with no key and no cost. A batch from before the process restarted is
    /// gone, and reads as ended with no answers.
    /// </summary>
    public class FakeAssistantBatch : IAssistantBatch
    {
        private readonly ConcurrentDictionary<string, List<BatchAnswer>> sent = new(StringComparer.Ordinal);

        /// <summary>Tests: a batch stays unfinished until this is cleared</summary>
        public bool Holding { get; set; }

        /// <summary>Every batch sent, oldest first, as its requests</summary>
        public List<IReadOnlyList<BatchRequest>> Batches { get; } = [];

        public List<string> Forgotten { get; } = [];

        /// <summary>Tests: answers a request in place of the stand-in's own answer; null leaves it to the stand-in</summary>
        public Func<BatchRequest, BatchAnswer?>? Answer { get; set; }

        public Task<string> SendAsync(IReadOnlyList<BatchRequest> requests, CancellationToken cancellationToken)
        {
            var id = $"fakebatch_{Guid.NewGuid():N}";
            lock (Batches) Batches.Add(requests);
            sent[id] = [.. requests.Select(r => Answer?.Invoke(r) ?? new BatchAnswer(r.Id, BatchResults.Succeeded, FakeAssistantModel.Scanner(r.Request)))];
            return Task.FromResult(id);
        }

        public Task<BatchState> ReadAsync(string batchId, CancellationToken cancellationToken) =>
            Task.FromResult(Holding ? new BatchState(false, []) : new BatchState(true, sent.TryGetValue(batchId, out var answers) ? answers : []));

        public Task ForgetAsync(string batchId, CancellationToken cancellationToken)
        {
            sent.TryRemove(batchId, out _);
            lock (Forgotten) Forgotten.Add(batchId);
            return Task.CompletedTask;
        }
    }
}
