using System.Text.Json;
using Anthropic.Models.Beta.Messages;
using Elysian.Infrastructure.Assistant;

namespace Elysian.Tests.Assistant
{
    /// <summary>
    /// What is read from Claude's reply: the model's name as plain text, so the price list knows it and spend is counted at
    /// that model's price, and why it stopped. No call is made; the replies are made up.
    /// </summary>
    public class AnthropicResponseTests
    {
        private static BetaMessage Reply(string model, string stop, string content = """[{"type":"text","text":"Done."}]""") =>
            JsonSerializer.Deserialize<BetaMessage>($$"""
                {"id":"msg_1","type":"message","role":"assistant","model":"{{model}}","stop_reason":"{{stop}}","stop_sequence":null,
                 "usage":{"input_tokens":1000,"output_tokens":200,"cache_read_input_tokens":3000,"cache_creation_input_tokens":400},
                 "content":{{content}}}
                """)!;

        [Theory]
        [InlineData("claude-opus-5-5")]
        [InlineData("claude-haiku-5-5")]
        [InlineData("claude-opus-4-8")]
        public void The_models_name_is_read_as_plain_text_and_priced_as_that_model(string model)
        {
            var response = AnthropicAssistantModel.Read(Reply(model, "end_turn"), "asked-for");

            Assert.Equal(model, response.Model);
            Assert.NotEqual(ModelPrices.Unknown, ModelPrices.For(response.Model));
            Assert.Equal(ModelPrices.For(model), ModelPrices.For(response.Model));
        }

        [Fact]
        public void Spend_is_counted_at_the_answering_models_price()
        {
            var response = AnthropicAssistantModel.Read(Reply("claude-haiku-5-5", "end_turn"), "claude-opus-5-5");

            Assert.Equal(new ModelUsage(1000, 200, 3000, 400), response.Usage);
            // 1000 in at $0.10, 200 out at $0.50, 3000 read at $0.01 and 400 written at $0.125, each per million
            Assert.Equal(0.00028m, ModelPrices.Cost(response.Model, response.Usage));
        }

        [Theory]
        [InlineData("end_turn", ModelStop.EndTurn)]
        [InlineData("refusal", ModelStop.Refusal)]
        [InlineData("max_tokens", ModelStop.MaxTokens)]
        [InlineData("pause_turn", ModelStop.Other)]
        public void Why_it_stopped_is_read(string stop, ModelStop expected)
        {
            Assert.Equal(expected, AnthropicAssistantModel.Read(Reply("claude-opus-5-5", stop), "asked-for").Stop);
        }

        [Theory]
        [InlineData("pause_turn", "pauseturn")]
        [InlineData("refusal", "refusal")]
        [InlineData("end_turn", "endturn")]
        public void The_stop_words_carry_no_quotes(string stop, string expected)
        {
            Assert.Equal(expected, AnthropicAssistantModel.StopWords(Reply("claude-opus-5-5", stop)));
        }

        [Theory]
        [InlineData("end_turn", "endturn")]
        [InlineData("refusal", "refusal")]
        [InlineData("max_tokens", "maxtokens")]
        public void The_contact_spam_check_reads_why_it_stopped_the_same_way(string stop, string expected)
        {
            Assert.Equal(expected, Elysian.Infrastructure.Services.AnthropicContactSpamClassifier.StopWords(Reply("claude-haiku-5-5", stop)));
        }

        [Fact]
        public void A_tool_call_is_read_with_its_input()
        {
            var response = AnthropicAssistantModel.Read(Reply("claude-opus-5-5", "tool_use",
                """[{"type":"tool_use","id":"toolu_1","name":"get_quote","input":{"symbol":"ACME"}}]"""), "asked-for");

            Assert.Equal(ModelStop.ToolUse, response.Stop);
            var call = Assert.Single(response.ToolCalls);
            Assert.Equal("get_quote", call.Name);
            Assert.Equal("ACME", call.Input.GetProperty("symbol").GetString());
        }
    }
}
