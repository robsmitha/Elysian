namespace Elysian.Application.Features.Investments.Models
{
    /// <summary>Where a report is, for the panel on a stock's page</summary>
    public static class PreviewStages
    {
        /// <summary>No report near enough to show</summary>
        public const string None = "none";
        public const string Before = "before";

        /// <summary>Its day has come or gone, and no results are seen yet</summary>
        public const string Due = "due";
        public const string After = "after";
    }

    /// <summary>What to know before a report, and what happened after it (robsmitha.com docs/market-daily-plan.md, Release 3)</summary>
    /// <param name="ReportOn">The day it is expected, or the day results came out</param>
    /// <param name="When">before-open, during or after-close; null when not known</param>
    /// <param name="MovedFrom">The day first given for this report, when it has moved</param>
    /// <param name="ReactionPercent">After it: the first day of trading on the results against the close before</param>
    /// <param name="Quarters">The last reported quarters against estimates, newest first</param>
    /// <param name="Business">The last 4 quarters from its SEC filings, newest first</param>
    /// <param name="Signals">The person's open signals whose days include the report</param>
    /// <param name="Pending">Parts that couldn't be read this time: "quarters", "business"</param>
    public record EarningsPreviewModel(string Symbol, string Stage, DateOnly? ReportOn = null, string? When = null, DateOnly? MovedFrom = null,
        ExpectedModel? Eps = null, ExpectedModel? Revenue = null, DateOnly? EstimatesFrom = null, decimal? ReactionPercent = null, DateOnly? ReactionOn = null,
        IReadOnlyList<EpsModel>? Quarters = null, ResultMovesModel? Moves = null, IReadOnlyList<BusinessQuarterModel>? Business = null,
        IReadOnlyList<PreviewSignalModel>? Signals = null, IReadOnlyList<string>? Pending = null, int? RetryAfterSeconds = null);

    /// <param name="Estimate">What analysts expect now, or did before the results</param>
    /// <param name="First">What they expected when it was first seen, when that differs</param>
    public record ExpectedModel(decimal? Estimate, decimal? First, decimal? Actual);

    /// <summary>How far the price moved on past results, either way</summary>
    /// <param name="Median">The middle move; null under <see cref="Enough"/> results</param>
    /// <param name="OrdinaryDay">The middle move of the last year's other days</param>
    /// <param name="TimeNotKnown">Results left out because the time of day isn't known</param>
    /// <param name="NoPrice">Results left out because a closing price is missing</param>
    public record ResultMovesModel(IReadOnlyList<ResultMoveModel> Results, decimal? Median, decimal? Smallest, decimal? Largest, decimal? OrdinaryDay,
        int TimeNotKnown, int NoPrice, int Enough);

    /// <param name="MovePercent">With its sign: what happened, never what will</param>
    public record ResultMoveModel(DateOnly ReportedOn, string When, DateOnly TradedOn, decimal MovePercent);

    public record BusinessQuarterModel(DateOnly End, decimal? Revenue, decimal? RevenueGrowth, decimal? GrossMargin, decimal? OperatingMargin);

    public record PreviewSignalModel(int SignalId, string Line);
}
