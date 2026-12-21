namespace Elysian.Infrastructure.Assistant
{
    /// <summary>
    /// List prices in dollars per million tokens, for what a briefing's model call cost (the chat counts tokens, not
    /// dollars). From Anthropic's price list of November 2026; a 5-minute cache write is 1.25 times input. A model not
    /// listed is priced as the dearest, so a limit is never passed by pricing a call too low. The offline fake is free.
    /// </summary>
    public static class ModelPrices
    {
        public record Price(decimal Input, decimal Output, decimal CacheRead, decimal CacheWrite);

        /// <summary>The dearest list price, for a model this list doesn't know</summary>
        public static readonly Price Unknown = new(10m, 50m, 1.00m, 12.50m);

        private static readonly (string Model, Price Price)[] Known =
        [
            ("claude-fable-5-2", new(8m, 40m, 0.20m, 10m)),
            ("claude-fable-5-1", new(10m, 50m, 1.00m, 12.50m)),
            ("claude-fable-5", new(10m, 50m, 1.00m, 12.50m)),
            ("claude-opus-5-5", new(4m, 20m, 0.20m, 5m)),
            ("claude-opus-5", new(5m, 25m, 0.50m, 6.25m)),
            ("claude-opus-4-8", new(5m, 25m, 0.50m, 6.25m)),
            ("claude-opus-4-7", new(5m, 25m, 0.50m, 6.25m)),
            ("claude-sonnet-5-5", new(2m, 10m, 0.10m, 2.50m)),
            ("claude-sonnet-5", new(2m, 10m, 0.20m, 2.50m)),
            ("claude-haiku-5-5", new(0.10m, 0.50m, 0.01m, 0.125m)),
            (FakeAssistantModel.Name, new(0m, 0m, 0m, 0m)),
        ];

        /// <summary>The model's price: the longest listed name it starts with, so "claude-opus-5-5" isn't read as "claude-opus-5"</summary>
        public static Price For(string? model)
        {
            var name = (model ?? "").Trim();
            var best = Known.Where(k => name.StartsWith(k.Model, StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(k => k.Model.Length).Select(k => k.Price).FirstOrDefault();
            return best ?? Unknown;
        }

        /// <summary>What a request in a batch cost: half the list price, for every kind of token</summary>
        public static decimal BatchCost(string? model, ModelUsage usage) => decimal.Round(Cost(model, usage) / 2, 6, MidpointRounding.AwayFromZero);

        /// <summary>What a call cost, in dollars, to the sixth decimal place</summary>
        /// <summary>Anthropic's web search: $10 a thousand searches, on top of the tokens</summary>
        public const decimal WebSearchEach = 0.01m;

        public static decimal Cost(string? model, ModelUsage usage)
        {
            var price = For(model);
            var dollars = (usage.InputTokens * price.Input + usage.OutputTokens * price.Output
                + usage.CacheReadTokens * price.CacheRead + usage.CacheWriteTokens * price.CacheWrite) / 1_000_000m;
            return decimal.Round(dollars, 6, MidpointRounding.AwayFromZero);
        }
    }
}
