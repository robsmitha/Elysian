using Elysian.Application.Features.Briefings.Models;

namespace Elysian.Application.Features.Briefings
{
    /// <summary>
    /// Questions to ask about a briefing or one of its items (robsmitha.com docs/market-briefings-review.md, Part 4 §3),
    /// written by code from what the item is, so they cost nothing. Facts only: none asks what to buy or sell, or why
    /// anything moved. Tapping one sends it; "Ask about this" fills in the first and waits.
    /// </summary>
    public static class BriefingStarters
    {
        public static List<string> ForBriefing(BriefingContent content) =>
        [
            "What has changed since this briefing?",
            content.Items.Any(i => i.Owned) ? "How have my holdings done since this briefing?" : "How have these stocks done since this briefing?",
            "What's coming up this week?",
        ];

        public static List<string> ForItem(BriefingItemModel item)
        {
            if (item.Topic == BriefingTopics.Economy)
            {
                return ["What did the last CPI report show?", "When are the next CPI and jobs reports?", "What's the Fed's rate now?"];
            }
            if (item.Topic == BriefingTopics.Congress)
            {
                return ["Which members traded these stocks, and when?", "How long did they take to disclose these trades?",
                    "What did these members vote on around then?"];
            }
            var s = item.Symbol;
            if (s == null) return ["What has changed since this briefing?"];
            return item.Lines.FirstOrDefault()?.Kind switch
            {
                BriefingEventKinds.Filing =>
                    [$"What does {s}'s 8-K say?", $"What else has {s} filed lately?", $"How has {s} done since it filed?"],
                BriefingEventKinds.EarningsResult =>
                    [$"How did {s}'s results compare with the estimate?", $"Has {s} beaten estimates in earlier quarters?", $"How has {s} done since it reported?"],
                BriefingEventKinds.EarningsSoon =>
                    [$"What did {s} report last quarter?", $"Has {s} beaten estimates lately?", $"How has {s} done this year against SPY?"],
                BriefingEventKinds.BigMove =>
                    [$"What was filed or published about {s} that day?", $"How has {s} done this month against SPY?", $"Where is {s} now against its 52-week high and low?"],
                BriefingEventKinds.NewHigh or BriefingEventKinds.NewLow =>
                    [$"Where is {s} now against its 52-week high and low?", $"How has {s} done this year against SPY?", $"What has {s} filed lately?"],
                BriefingEventKinds.InsiderBuy or BriefingEventKinds.InsidersSeveral =>
                    ["How big is this purchase against what they held?", $"Have other insiders bought or sold {s} this year?", $"How has {s} done since the purchase?"],
                BriefingEventKinds.DividendDeclared or BriefingEventKinds.DividendChanged or BriefingEventKinds.DividendSpecial or BriefingEventKinds.ExDividendSoon =>
                    [$"How has {s}'s dividend changed over the past year?", item.Owned ? $"What would my dividend from {s} be?" : $"When does {s} go ex-dividend?",
                        $"How has {s} done this year against SPY?"],
                BriefingEventKinds.OverLimit or BriefingEventKinds.BackUnderLimit =>
                    ["How concentrated is my portfolio?", $"What share of my portfolio is {s} now?", $"How has {s} done since I bought it?"],
                _ => [$"How has {s} done since this briefing?", $"What has {s} filed lately?", $"How has {s} done this year against SPY?"],
            };
        }
    }
}
