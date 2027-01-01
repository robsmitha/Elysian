using Elysian.Application.Features.Scanners;

namespace Elysian.Application.Features.Briefings.Models
{
    // The scanner briefing (robsmitha.com docs/scanner-email-plan.md): what the night's scan found, as facts, and the
    // briefing made from them. The email and its page show the same saved words.

    /// <summary>A finished night and the person's live signals around it. A backtest's are never here.</summary>
    /// <param name="SkippedWhy">Why pairs of stock and scanner couldn't be judged, as counts by reason</param>
    public record ScanBriefingFacts(DateOnly Day, int Scanners, int Stocks, int Skipped, IReadOnlyDictionary<string, int> SkippedWhy, ScanRegime? Regime,
        IReadOnlyList<ScanSignalFact> Signals);

    public record ScanSignalFact
    {
        public int SignalId { get; init; }
        public string Symbol { get; init; } = "";
        public string? Name { get; init; }

        /// <summary>A ready-made scanner's key; null for one the person made</summary>
        public string? ScannerKey { get; init; }
        public string Scanner { get; init; } = "";
        public bool Up { get; init; } = true;
        public DateOnly FiredOn { get; init; }
        public bool FoundLate { get; init; }

        /// <summary>Held, or on the watch list, now</summary>
        public bool Held { get; init; }
        public bool Watching { get; init; }

        /// <summary>The person wrote down why they own it or watch it</summary>
        public bool HasNote { get; init; }

        // Prices are those of the day it fired
        public decimal Close { get; init; }
        public decimal? Trigger { get; init; }
        public decimal Wrong { get; init; }
        public decimal Target { get; init; }

        /// <summary>Market days the trigger stands, and market days the signal runs once started, the first one counted</summary>
        public int ValidBars { get; init; }
        public int HorizonBars { get; init; }

        public string State { get; init; } = "";
        public string? Outcome { get; init; }
        public string? Note { get; init; }
        public DateOnly? EntryDate { get; init; }
        public decimal? EntryPrice { get; init; }
        public DateOnly? ExitDate { get; init; }
        public decimal? ExitPrice { get; init; }
        public decimal? LastClose { get; init; }

        /// <summary>The New York date of the scan that closed it</summary>
        public DateOnly? ClosedOn { get; init; }
        public decimal? MarketChangePercent { get; init; }

        /// <summary>Each condition that held, and its figures</summary>
        public IReadOnlyList<(string Name, IReadOnlyDictionary<string, double> Values)> Matched { get; init; } = [];

        /// <summary>Facts on record against it the night it fired, found by rules; and what is due before its time is up, soonest first</summary>
        public IReadOnlyList<string> Against { get; init; } = [];
        public IReadOnlyList<string> Coming { get; init; } = [];

        public ScanRecordModel? Record { get; init; }
    }

    // ---- The briefing, as saved and sent

    public record ScanBriefingModel
    {
        /// <summary>The trading day scanned</summary>
        public DateOnly Day { get; init; }

        /// <summary>"Monday, January 11, 2027, from today's closing prices"</summary>
        public string When { get; init; } = "";

        /// <summary>A night with nothing new and nothing closed says so</summary>
        public string? Quiet { get; init; }

        /// <summary>"Worth a look before Tuesday's 9:30 AM open", and up to three things</summary>
        public string LookTitle { get; init; } = "";
        public List<ScanLookModel> Look { get; init; } = [];

        /// <summary>"Open tonight's scan"</summary>
        public string OpenLabel { get; init; } = "";

        public string NewTitle { get; init; } = "";
        public List<ScanNewModel> New { get; init; } = [];
        public int MoreNew { get; init; }

        public string OpenTitle { get; init; } = "";
        public List<ScanOpenModel> Open { get; init; } = [];
        public int MoreOpen { get; init; }

        public string ClosedTitle { get; init; } = "";
        public List<ScanClosedModel> Closed { get; init; } = [];
        public int MoreClosed { get; init; }

        /// <summary>The market that day, in a sentence or two; null when it couldn't be worked out</summary>
        public string? Market { get; init; }

        /// <summary>"6 scanners checked 74 stocks …", and what was skipped</summary>
        public string Checked { get; init; } = "";

        /// <summary>What this briefing records as told, the ones only counted included. The digest keeps the same record, so neither repeats the other.</summary>
        public List<string> Keys { get; init; } = [];
    }

    /// <param name="NoteSymbol">Set when the person wrote why they own the stock: the line links to it</param>
    public record ScanLookModel(string Lead, string Detail, string? NoteSymbol = null);

    /// <param name="Levels">The three prices from low to high: where it counts as wrong, where it starts or closed, and its target</param>
    /// <param name="At">Where the middle price lies between the outer two, in percent of the way</param>
    public record ScanNewModel(int SignalId, string Symbol, string? Name, bool Held, string About, string Found, List<ScanLevelModel> Levels, int At,
        List<ScanRowModel> Rows);

    /// <param name="Tone">One of <see cref="ScanTones"/></param>
    public record ScanLevelModel(string Label, string Price, string Note, string Tone);

    public record ScanRowModel(string Label, string Text);

    /// <param name="Change">"up 7.1%": the stock since the signal started; "Not started" before</param>
    /// <param name="Stand">"$0.35 from wrong"</param>
    public record ScanOpenModel(int SignalId, string Symbol, string Scanner, string Change, string? Prices, string Stand, string Tone, string Detail);

    /// <param name="Market">"S&amp;P 500: up 0.8%" over the same days</param>
    public record ScanClosedModel(int SignalId, string Symbol, string Scanner, string Result, string? Market, string What);

    public static class ScanTones
    {
        public const string Wrong = "wrong";
        public const string Now = "now";
        public const string Target = "target";
    }
}
