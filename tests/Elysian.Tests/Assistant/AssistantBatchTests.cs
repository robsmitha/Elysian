using System.Text.Json;
using Anthropic.Models.Beta.Messages.Batches;
using Elysian.Application.Features.Scanners;
using Elysian.Infrastructure.Assistant;
using Elysian.Infrastructure.Settings;

namespace Elysian.Tests.Assistant
{
    /// <summary>
    /// Requests sent to Claude as a batch (half price, answered within a day): what is sent, how a line of results is
    /// read, and the offline stand-in. No call is made; the replies are made up.
    /// </summary>
    public class AssistantBatchTests
    {
        private static readonly AssistantSettings Settings = new() { Model = "claude-opus-5-5", Effort = "low" };

        private static BatchRequest Reading(string id, string text = "Made-up Co raises its outlook #supports") => new(id, SignalReading.Request(
            new ReadSignal("MADE", "Made-up Co", "up", new DateOnly(2026, 12, 14)),
            [new ReadItem("n1", SignalReading.HeadlineKind, new DateOnly(2026, 12, 14), "Made-up Wire", text, null)], "claude-haiku-5-5", "low"));

        [Fact]
        public void A_batch_carries_each_request_under_its_id_with_the_model_asked_for_and_nothing_a_batch_refuses()
        {
            var built = AnthropicAssistantBatch.Build([Reading("r1"), Reading("r2")], Settings);

            Assert.Equal(["r1", "r2"], built.Requests.Select(r => r.CustomID));
            var json = JsonSerializer.Serialize(built.Requests[0]);
            using var sent = JsonDocument.Parse(json);
            var body = sent.RootElement.GetProperty("params");
            Assert.Equal("claude-haiku-5-5", body.GetProperty("model").GetString());
            Assert.Equal("low", body.GetProperty("output_config").GetProperty("effort").GetString());
            Assert.Equal("json_schema", body.GetProperty("output_config").GetProperty("format").GetProperty("type").GetString());
            Assert.True(body.GetProperty("max_tokens").GetInt32() > 0);
            // The instructions are marked for the cache, so a night's requests share them
            Assert.Equal("ephemeral", body.GetProperty("system")[0].GetProperty("cache_control").GetProperty("type").GetString());
            // A batch takes no fallback list, no stream and no speed setting, and these requests have no tools and no thinking setting
            foreach (var refused in new[] { "fallbacks", "stream", "speed", "tools", "thinking", "betas" }) Assert.False(body.TryGetProperty(refused, out _), refused);
        }

        [Theory]
        [InlineData("has space")]
        [InlineData("dot.ted")]
        [InlineData("")]
        public void An_id_a_batch_would_refuse_is_caught_before_anything_is_sent(string id)
        {
            Assert.Throws<ArgumentException>(() => AnthropicAssistantBatch.Build([Reading(id)], Settings));
        }

        [Fact]
        public void Two_requests_can_t_share_an_id()
        {
            Assert.Throws<ArgumentException>(() => AnthropicAssistantBatch.Build([Reading("r1"), Reading("r1")], Settings));
        }

        [Fact]
        public void A_request_with_tools_is_never_batched()
        {
            var withTool = new ModelRequest("s", [new ToolDefinition("t", "d", JsonDocument.Parse("""{"type":"object","properties":{}}""").RootElement)],
                [new UserText("hi")], SignalReading.Schema);
            Assert.Throws<ArgumentException>(() => AnthropicAssistantBatch.Build([new BatchRequest("r1", withTool)], Settings));
        }

        [Fact]
        public void A_line_that_succeeded_is_read_with_its_model_its_tokens_and_why_it_stopped()
        {
            var line = JsonSerializer.Deserialize<BetaMessageBatchIndividualResponse>("""
                {"custom_id":"r7","result":{"type":"succeeded","message":
                  {"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","stop_reason":"end_turn","stop_sequence":null,
                   "usage":{"input_tokens":900,"output_tokens":120,"cache_read_input_tokens":2000,"cache_creation_input_tokens":0},
                   "content":[{"type":"text","text":"{\"items\":[]}"}]}}}
                """)!;

            var answer = AnthropicAssistantBatch.Read(line);

            Assert.Equal(("r7", BatchResults.Succeeded), (answer.Id, answer.Result));
            Assert.Equal((ModelStop.EndTurn, "claude-haiku-5-5", "{\"items\":[]}"), (answer.Response!.Stop, answer.Response.Model, answer.Response.Text));
            Assert.Equal(new ModelUsage(900, 120, 2000, 0), answer.Response.Usage);
            // Half the list price: 900 in at $0.10, 120 out at $0.50 and 2000 read at $0.01, each per million, then halved
            Assert.Equal(0.000085m, ModelPrices.BatchCost(answer.Response.Model, answer.Response.Usage));
        }

        [Theory]
        [InlineData("""{"type":"expired"}""", BatchResults.Expired)]
        [InlineData("""{"type":"canceled"}""", BatchResults.Canceled)]
        [InlineData("""{"type":"errored","error":{"type":"error","error":{"type":"invalid_request_error","message":"made up"}}}""", BatchResults.Errored)]
        public void A_line_that_didn_t_succeed_says_so_and_carries_no_answer(string result, string expected)
        {
            var line = JsonSerializer.Deserialize<BetaMessageBatchIndividualResponse>($$"""{"custom_id":"r1","result":{{result}}}""")!;

            var answer = AnthropicAssistantBatch.Read(line);

            Assert.Equal(("r1", expected), (answer.Id, answer.Result));
            Assert.Null(answer.Response);
        }

        [Fact]
        public async Task The_stand_in_answers_a_batch_offline_and_forgets_it_when_told()
        {
            var fake = new FakeAssistantBatch { Holding = true };
            var id = await fake.SendAsync([Reading("r1"), Reading("r2", "Made-up Co names a new plant manager")], default);

            Assert.False((await fake.ReadAsync(id, default)).Ended);
            fake.Holding = false;
            var state = await fake.ReadAsync(id, default);

            Assert.True(state.Ended);
            Assert.Equal(["r1", "r2"], state.Answers.Select(a => a.Id));
            Assert.All(state.Answers, a => Assert.Equal(BatchResults.Succeeded, a.Result));
            Assert.Contains("\"supports\"", state.Answers[0].Response!.Text);
            Assert.Contains("\"neutral\"", state.Answers[1].Response!.Text);

            await fake.ForgetAsync(id, default);
            Assert.Equal([id], fake.Forgotten);
            // A batch that is gone reads as ended with nothing in it: the night falls back to code's version
            var gone = await fake.ReadAsync(id, default);
            Assert.True(gone.Ended);
            Assert.Empty(gone.Answers);
        }
    }
}
