using System.Globalization;
using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.Scanners
{
    public static class ScannerWords
    {
        /// <summary>On every scanner page</summary>
        public const string Notice = "Past results don't predict future ones. Options can lose their whole value. Not advice.";

        public const string NotAvailable = "Market scanners aren't on for this site.";
        public const string FromBacktest = "Found by a backtest: the rule replayed over saved bars, after the fact. It was never a live signal, "
            + "and the counts on this page are the backtest's, kept apart from the live ones.";
        public const string WrittenByCode = "Written by code";
        public const string NextNight = "It's checked after the next market close.";

        public static string Date(DateOnly day) => day.ToString("MMM d", CultureInfo.InvariantCulture);

        public static string Dollars(decimal value) => "$" + value.ToString("#,0.00", CultureInfo.InvariantCulture);

        public static string Percent(decimal value) => (value > 0 ? "+" : value < 0 ? "\u2212" : "") + Math.Abs(value).ToString("0.##", CultureInfo.InvariantCulture) + "%";

        public static string Count(int n, string one, string many) => n == 1 ? $"1 {one}" : $"{n} {many}";

        /// <summary>What happened to a signal, in a phrase: the same wording for a hit, a miss and one that ran out of time</summary>
        public static string State(Signal signal, SignalOutcome outcome, DateOnly? asOf)
        {
            switch (outcome.State)
            {
                case OutcomeStates.Waiting:
                    return signal.TriggerLevel is decimal trigger ? $"trigger {Dollars(trigger)} not yet traded" : "counts from the next open";
                case OutcomeStates.Open:
                    var left = DaysLeft(signal, outcome, asOf);
                    return $"entered at {Dollars(outcome.EntryPrice ?? 0)} on {Date(outcome.EntryDate ?? signal.FiredOn)}" + (left is int days ? $", {Count(days, "day", "days")} left" : "");
                case OutcomeStates.Unsettled:
                    return $"touched both levels on {Date(outcome.UnsettledOn ?? outcome.LastDay)}: not settled yet";
            }
            var result = outcome.ResultPercent is decimal percent ? ", " + Percent(percent) : "";
            var on = outcome.ExitDate is DateOnly exit ? " on " + Date(exit) : "";
            return outcome.Outcome switch
            {
                Outcomes.HitTarget => $"reached its target{on}{result}",
                Outcomes.Invalidated => $"invalidated{on}{result}" + (outcome.Note == SignalTracker.BothTouched ? " (both levels touched)" : ""),
                Outcomes.Expired => $"ran out of time{on}{result}",
                Outcomes.NeverTriggered => "never triggered: " + (outcome.Note ?? SignalTracker.NotTraded),
                Outcomes.NoData => "no data: " + (outcome.Note ?? SignalTracker.NoBars),
                _ => "closed",
            };
        }

        /// <summary>Market days left in the horizon, counted from the last day looked at</summary>
        public static int? DaysLeft(Signal signal, SignalOutcome outcome, DateOnly? asOf)
        {
            if (outcome.State != OutcomeStates.Open || outcome.EntryDate is not DateOnly entered) return null;
            var held = MarketCalendar.MarketDaysBetween(entered, asOf is DateOnly day && day > outcome.LastDay ? day : outcome.LastDay) + 1;
            return Math.Max(0, signal.HorizonBars - held);
        }
    }

    // ---- What the pages are given

    /// <summary>
    /// How a scanner's signals have turned out. The rate is over signals that were entered and have an exit; those that
    /// never triggered, lost their data or were found late are counted beside it, never inside it and never left out.
    /// </summary>
    /// <param name="Closed">Entered and exited: reached the target, invalidated, or ran out of time</param>
    /// <param name="RangeLow">The low end of the range the true rate plausibly lies in (Wilson, 95%), in percent</param>
    /// <param name="Caution">"too few to say" under 10 closed, "early" under 30</param>
    /// <param name="AverageR">The average result in units of risk over the closed ones</param>
    public record ScanRecordModel(int Signals, int Open, int Closed, int Hits, int Invalidated, int Expired, int NeverTriggered, int NoData, int FoundLate,
        int? HitPercent, int? RangeLow, int? RangeHigh, string? Caution, decimal? AverageR);

    /// <param name="Rules">The rule as sentences, built by code from the rule itself</param>
    /// <param name="Caution">Set for a scanner that is popular but not well supported by research</param>
    /// <param name="Custom">One the person made: its rule can be changed, which makes a new version, and it can be archived</param>
    /// <param name="RuleJson">A custom scanner's rule, for the form that changes it; null for a ready-made one</param>
    /// <param name="WeeklyAgrees">Its rule already asks the weekly trend to agree, so there is no weekly copy to make of it</param>
    public record ScannerModel(string Key, int? ScannerId, int Number, string Name, string Direction, string Why, string? Caution, bool On, int? Version,
        IReadOnlyList<string> Rules, string Trigger, string Invalidation, string Target, int HorizonBars, ScanRecordModel Record,
        bool Custom = false, bool Archived = false, string? RuleJson = null, bool WeeklyAgrees = false);

    /// <param name="Line">The signal in one line, built by code</param>
    /// <param name="Held">The person held the stock when it fired</param>
    /// <param name="Backtest">Found by replaying the rule over saved bars, after the fact: never a live signal</param>
    /// <param name="Traded">The person marked it "I traded this"</param>
    /// <param name="Disagrees">How many facts on record the night it fired pointed against it</param>
    /// <param name="StateLine">Where it stands, in words: the part of <paramref name="Line"/> that says so, on its own</param>
    /// <param name="ReadAgainst">How many headlines or filing passages the assistant labelled as pointing against it: shown beside it, never part of it</param>
    public record SignalLineModel(int SignalId, string Symbol, int ScannerId, string Scanner, string Direction, DateOnly FiredOn, bool FoundLate, bool Held,
        decimal Close, string TriggerKind, decimal? Trigger, decimal Invalidation, decimal Target, int HorizonBars, int? DaysLeft, string State,
        string? Outcome, DateOnly? EntryDate, decimal? EntryPrice, DateOnly? ExitDate, decimal? ExitPrice, decimal? ResultPercent, decimal? ResultR,
        decimal? LastClose, string? Note, string Line, bool Backtest, bool Traded, int Disagrees = 0, string StateLine = "", int ReadAgainst = 0);

    public record SectorModel(string Symbol, string Name, decimal ChangePercent);

    /// <param name="Lines">The market's state in plain phrases, each a fact with its figure</param>
    /// <param name="Sectors">The 11 sector funds by their change over 20 market days, strongest first</param>
    public record RegimeModel(decimal? SpyClose, decimal? SpySma200, decimal? SpySma50, int? Advancers, int? Decliners, IReadOnlyList<string> Lines,
        IReadOnlyList<SectorModel> Sectors);

    /// <param name="SkippedWhy">Why pairs of stock and scanner couldn't be judged, as counts by reason</param>
    public record ScanNightModel(DateOnly Day, bool Late, int Scanners, int Stocks, int Checked, int Skipped, int NewSignals, int Closed, int StillOpen,
        IReadOnlyDictionary<string, int> SkippedWhy, DateTimeOffset? FinishedAt);

    /// <param name="Available">False when scanners aren't on for this site: the page says so and shows nothing else</param>
    /// <param name="Summary">The night in a few sentences</param>
    /// <param name="SummaryBy">Who wrote the summary: code, or the assistant when its version passed every check against code's facts</param>
    /// <param name="SummaryFacts">Code's own summary, when the one shown is the assistant's</param>
    /// <param name="Week">The newest weekly review, for a week after it is made</param>
    /// <param name="NeedsALook">New signals on stocks the person holds or with a fact on record against them, signals whose trigger traded on the night's day, and signals that closed on it</param>
    public record ScanOverviewModel(bool Available, bool AnyOn, ScanNightModel? Night, RegimeModel? Regime, IReadOnlyList<string> Summary, string SummaryBy,
        IReadOnlyList<SignalLineModel> NeedsALook, IReadOnlyList<SignalLineModel> New, IReadOnlyList<SignalLineModel> Open,
        IReadOnlyList<SignalLineModel> Closed, IReadOnlyList<ScannerModel> Scanners, string Notice, IReadOnlyList<string>? SummaryFacts = null,
        WeekReviewModel? Week = null);

    /// <param name="Day">The week's last market day</param>
    /// <param name="Lines">The review in sentences</param>
    /// <param name="Facts">Code's sentences, when the review shown is the assistant's: what it was written from and checked against</param>
    public record WeekReviewModel(DateOnly Day, IReadOnlyList<string> Lines, string By, IReadOnlyList<string> Facts);

    public record ScannerListModel(bool Available, IReadOnlyList<ScannerModel> Scanners, string Notice);

    /// <param name="Signals">Live signals, newest first</param>
    /// <param name="Backtest">The newest replay of the rule over saved bars: its own figures, never mixed with the live ones</param>
    /// <param name="BacktestSignals">What the replay found, newest first</param>
    /// <param name="ByTrade">The live record split by the person's "I traded this" marks; null until they have made one here</param>
    /// <param name="ByContext">The live record split by what was on record the night each fired; null until a fact has pointed for or against one</param>
    /// <param name="ByReading">The live record of signals the assistant read the night they fired, split by whether it labelled anything against them; null until one was read</param>
    public record ScannerPageModel(ScannerModel Scanner, IReadOnlyList<SignalLineModel> Signals, BacktestModel Backtest,
        IReadOnlyList<SignalLineModel> BacktestSignals, TradedSplitModel? ByTrade, string Notice, ContextSplitModel? ByContext = null,
        ReadingSplitModel? ByReading = null, IReadOnlyList<FactSplitModel>? ByFact = null, string? ByFactExplain = null);

    public record ConditionModel(string Name, string Explain, IReadOnlyDictionary<string, double> Values);

    public record LevelModel(string Label, decimal? Price, string Method);

    public record ChartBarModel(DateOnly Date, decimal Open, decimal High, decimal Low, decimal Close, decimal Volume);

    /// <param name="SpyChangePercent">SPY's change over the same days, for comparison with doing nothing</param>
    /// <param name="HighSince">The highest and lowest prices from the entry to the end of the horizon</param>
    public record OutcomeModel(string State, string? Outcome, DateOnly? EntryDate, decimal? EntryPrice, bool EnteredAtOpen, DateOnly? ExitDate,
        decimal? ExitPrice, int BarsHeld, decimal? ResultPercent, decimal? ResultR, decimal? HighSince, decimal? LowSince, decimal? HorizonClose,
        decimal? SpyChangePercent, decimal? DividendPerShare, decimal? ResultWithDividendPercent, string? Note, DateOnly LastDay, bool Complete);

    /// <param name="FiredLine">"Fired on the daily close of Oct 6"</param>
    /// <param name="Bars">Daily bars for the chart, in the prices of the firing day, so the levels line up with them</param>
    /// <param name="BarsNote">Says so when a split means the chart's prices differ from today's</param>
    /// <param name="ThisStock">How this scanner's signals on this stock have turned out; <paramref name="AllStocks"/> on every stock</param>
    /// <param name="ScannerKey">The ready-made scanner it came from, for a link to that scanner's page</param>
    /// <param name="BacktestNote">Set for a signal a backtest found: says so, and that the figures beside it are the backtest's</param>
    /// <param name="Mark">The person's "I traded this", when they made one</param>
    /// <param name="CanMark">False for a backtest's match, which was never there to trade</param>
    /// <param name="Context">What was on record the night it fired, facts against it first</param>
    /// <param name="InWindow">What was due between the firing day and the end of its time, soonest first</param>
    /// <param name="WouldChange">One line built by code from the invalidation level and the first thing due</param>
    /// <param name="Options">Facts for someone weighing an option on the stock; null for a backtest's match</param>
    /// <param name="Read">Headlines and filing passages the assistant labelled for or against it, each with the item's own words, against first</param>
    /// <param name="ReadSummary">How many items were read the night it fired and how they were labelled; null when it wasn't read that night</param>
    /// <param name="ReadNote">What a label is and isn't; null when nothing was read</param>
    public record SignalPageModel(SignalLineModel Signal, string? ScannerKey, int Version, string FiredLine, IReadOnlyList<ConditionModel> Conditions,
        IReadOnlyList<LevelModel> Levels, decimal RewardToRisk, ExpectedMove? Expected, RegimeModel? Regime, ScanRecordModel ThisStock,
        ScanRecordModel AllStocks, OutcomeModel Outcome, IReadOnlyList<ChartBarModel> Bars, string? BarsNote, string RecordHash, string? BacktestNote, TradeMarkModel? Mark, bool CanMark,
        string MarkNote, string Notice, IReadOnlyList<ContextModel>? Context = null, IReadOnlyList<ContextModel>? InWindow = null, string? WouldChange = null,
        string? ContextNote = null, OptionsModel? Options = null, IReadOnlyList<ContextModel>? Read = null, string? ReadSummary = null, string? ReadNote = null);

    /// <param name="Ways">How a stock can reach its target and an option still lose: fixed text</param>
    /// <param name="RecordNote">That every result on the page is the stock's, not an option's</param>
    public record OptionsModel(string About, IReadOnlyList<OptionsFact> Facts, string WaysTitle, IReadOnlyList<OptionsCaution> Ways, string RecordNote);

    // ---- Requests

    /// <summary>The scanners page: the newest night scanned for the person, their signals by how much attention each needs, and their scanners</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetScanOverviewQuery : IRequest<ScanOverviewModel>;

    public class GetScanOverviewQueryHandler(ScannerPages pages) : IRequestHandler<GetScanOverviewQuery, ScanOverviewModel>
    {
        public Task<ScanOverviewModel> Handle(GetScanOverviewQuery request, CancellationToken cancellationToken) => pages.OverviewAsync(cancellationToken);
    }

    /// <summary>Every ready-made scanner, with whether the person has it on and its record</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetScannersQuery : IRequest<ScannerListModel>;

    public class GetScannersQueryHandler(ScannerPages pages) : IRequestHandler<GetScannersQuery, ScannerListModel>
    {
        public async Task<ScannerListModel> Handle(GetScannersQuery request, CancellationToken cancellationToken) =>
            new(pages.Available, pages.Available ? await pages.ScannersAsync(cancellationToken) : [], ScannerWords.Notice);
    }

    /// <summary>One scanner: its rule in sentences, its record, and every signal it has fired, newest first, whatever the outcome</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetScannerQuery(string Key) : IRequest<ScannerPageModel>;

    public class GetScannerQueryHandler(ScannerPages pages, BacktestService backtests) : IRequestHandler<GetScannerQuery, ScannerPageModel>
    {
        public async Task<ScannerPageModel> Handle(GetScannerQuery request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var scanner = (await pages.ScannersAsync(cancellationToken, withArchived: true)).FirstOrDefault(s => s.Key == request.Key) ?? throw new NotFoundException();
            var signals = scanner.ScannerId is int id ? await pages.SignalsAsync(o => o.Signal.ScannerId == id, ScannerPages.MostSignals, cancellationToken) : [];
            var backtest = await backtests.ModelAsync(pages.UserId, scanner.ScannerId, scanner.RuleJson ?? ReadyMadeScanners.Find(scanner.Key)?.RuleJson, cancellationToken);
            var replayed = scanner.ScannerId is int scannerId
                ? await pages.SignalsAsync(o => o.Signal.ScannerId == scannerId, ScannerPages.MostSignals, cancellationToken, Signal.Backtest)
                : [];
            var byTrade = scanner.ScannerId is int mine ? await pages.ByTradeAsync(mine, cancellationToken) : null;
            var byContext = scanner.ScannerId is int theirs ? await pages.ByContextAsync(theirs, cancellationToken) : null;
            var byReading = scanner.ScannerId is int read ? await pages.ByReadingAsync(read, cancellationToken) : null;
            var byFact = scanner.ScannerId is int facts ? await pages.ByFactAsync(facts, cancellationToken) : null;
            return new ScannerPageModel(scanner, signals, backtest, replayed, byTrade, ScannerWords.Notice, byContext, byReading,
                byFact, byFact == null && backtest.ByFact == null ? null : FactSplitWords.Explain);
        }
    }

    /// <summary>
    /// Turns a ready-made scanner on or off for the person. Turning one on for the first time makes their copy of it,
    /// with its rule as version 1. Off keeps its page and every signal it found.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SetScannerStateCommand(string Key, bool On) : IRequest<ScannerListModel>;

    public class SetScannerStateCommandHandler(ElysianContext context, ScannerPages pages, TimeProvider clock) : IRequestHandler<SetScannerStateCommand, ScannerListModel>
    {
        public async Task<ScannerListModel> Handle(SetScannerStateCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var userId = pages.UserId;
            var now = clock.GetUtcNow();

            // One of the person's own: it has its rule already, so this only turns it on or off
            if (ScannerKeys.OwnId(request.Key) is int ownId)
            {
                var own = await context.Scanners.FirstOrDefaultAsync(s => s.ScannerId == ownId && s.UserId == userId && s.Key == null && s.ArchivedAt == null,
                    cancellationToken) ?? throw new NotFoundException();
                if (own.IsOn != request.On)
                {
                    own.IsOn = request.On;
                    if (request.On) own.TurnedOnAt = now;
                    own.UpdatedAt = now;
                    await context.SaveChangesAsync(cancellationToken);
                }
                return new(true, await pages.ScannersAsync(cancellationToken), ScannerWords.Notice);
            }
            var made = ReadyMadeScanners.Find(request.Key) ?? throw new NotFoundException();

            var scanner = await context.Scanners.FirstOrDefaultAsync(s => s.UserId == userId && s.Key == made.Key, cancellationToken);
            if (scanner == null)
            {
                if (!request.On) return new(true, await pages.ScannersAsync(cancellationToken), ScannerWords.Notice);
                scanner = new Scanner { UserId = userId, Key = made.Key, Name = made.Name, Lists = made.Lists ?? Scanner.AllLists, CreatedAt = now, UpdatedAt = now };
                context.Scanners.Add(scanner);
                await context.SaveChangesAsync(cancellationToken);
            }

            if (request.On && !await context.ScannerVersions.AnyAsync(v => v.UserId == userId && v.ScannerId == scanner.ScannerId, cancellationToken))
            {
                var rule = ScanRuleFormat.Parse(made.RuleJson, out var errors)
                    ?? throw new InvalidOperationException("A ready-made scanner's rule didn't pass its own check: " + string.Join(" ", errors));
                var json = ScanRuleFormat.Canonical(made.RuleJson);
                context.ScannerVersions.Add(new ScannerVersion
                {
                    UserId = userId, ScannerId = scanner.ScannerId, Version = 1, RuleJson = json, RuleHash = ScanRuleFormat.Hash(json),
                    Engine = Indicators.Version, Timeframe = rule.Timeframe, Direction = rule.Direction, CreatedAt = now,
                });
            }

            if (scanner.IsOn != request.On || scanner.ArchivedAt != null)
            {
                scanner.IsOn = request.On;
                scanner.ArchivedAt = null;
                // Nights before this are never scanned for it as if it had been on
                if (request.On) scanner.TurnedOnAt = now;
                scanner.UpdatedAt = now;
            }
            await context.SaveChangesAsync(cancellationToken);
            return new(true, await pages.ScannersAsync(cancellationToken), ScannerWords.Notice);
        }
    }

    /// <summary>One signal with what it recorded when it fired, how it turned out, and the bars for its chart. Someone else's is "not found".</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetSignalQuery(int SignalId) : IRequest<SignalPageModel>;

    public class GetSignalQueryHandler(ScannerPages pages) : IRequestHandler<GetSignalQuery, SignalPageModel>
    {
        public Task<SignalPageModel> Handle(GetSignalQuery request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            return pages.SignalAsync(request.SignalId, cancellationToken);
        }
    }

    /// <summary>
    /// The night's scan (<see cref="TenantJobCatalog.MarketScan"/>), for the sites in Scanners:Tenants: each person with a
    /// scanner on, or a signal still open, is scanned as themselves, so the checks their own pages make run for them here
    /// too. A run with no new day saved reads a few small tables and stops.
    /// </summary>
    /// <returns>Counts only, for the log: never a stock</returns>
    public record RunMarketScanCommand : IRequest<string>;

    public class RunMarketScanCommandHandler(ElysianContext context, IPersonScope people, IOptions<ScannersSettings> hostSettings,
        IMultiTenantContextAccessor<ElysianTenantInfo> tenants, ILogger<RunMarketScanCommandHandler> logger) : IRequestHandler<RunMarketScanCommand, string>
    {
        public const string NotListed = "Skipped: scanners aren't on for this site";
        public const string NothingToDo = "Nothing to do";

        public async Task<string> Handle(RunMarketScanCommand request, CancellationToken cancellationToken)
        {
            if (!ScannerPages.IsListed(hostSettings.Value, tenants)) return NotListed;

            var on = await context.Scanners.AsNoTracking().Where(s => s.IsOn && s.ArchivedAt == null).Select(s => s.UserId).Distinct().ToListAsync(cancellationToken);
            var open = await context.SignalOutcomes.AsNoTracking().Where(o => !o.Complete && o.Signal.Source == Signal.Live)
                .Select(o => o.UserId).Distinct().ToListAsync(cancellationToken);
            var queued = await context.BacktestRuns.AsNoTracking().Where(r => r.State == BacktestRun.Queued || r.State == BacktestRun.Running)
                .Select(r => r.UserId).Distinct().ToListAsync(cancellationToken);
            // A batch still out is asked about even when its owner has since turned every scanner off
            var reading = await context.ScanReadings.AsNoTracking().Where(r => r.State == ScanReading.Sent).Select(r => r.UserId).Distinct().ToListAsync(cancellationToken);
            // And someone who asked only for news to be read against their reasons
            var reasons = await context.ScanSettings.AsNoTracking().Where(s => s.Reasons).Select(s => s.UserId).ToListAsync(cancellationToken);
            var scanning = on.Union(open).Union(queued).Union(reading).Order(StringComparer.Ordinal).ToList();
            // Someone with no scanner on isn't scanned: a night with no rule in it would only say the day was done
            var everyone = scanning.Union(reasons).Order(StringComparer.Ordinal).ToList();
            if (everyone.Count == 0) return NothingToDo;

            var total = ScanCounts.None;
            var (scanned, failed, waiting) = (0, 0, 0);
            foreach (var userId in everyone)
            {
                try
                {
                    var scans = scanning.Contains(userId);
                    var counts = await people.RunAsync(userId, (sender, token) => scans ? sender.Send(new ScanMyStocksCommand(), token) : sender.Send(new ReadMyReasonsCommand(), token),
                        cancellationToken);
                    if (counts.Days > 0) scanned++;
                    if (counts.Waiting) waiting++;
                    total = total with
                    {
                        Days = total.Days + counts.Days, Checked = total.Checked + counts.Checked, Skipped = total.Skipped + counts.Skipped,
                        NewSignals = total.NewSignals + counts.NewSignals, Closed = total.Closed + counts.Closed, StillOpen = total.StillOpen + counts.StillOpen,
                        Backtests = total.Backtests + counts.Backtests, Read = total.Read + counts.Read,
                    };
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // Someone who has left the site, or whose scan failed: the others still get theirs. The type only: no person, no stock.
                    failed++;
                    logger.LogWarning("A person's market scan failed: {Kind}", e.GetType().Name);
                }
            }
            if (total.Days == 0 && failed == 0 && waiting == 0 && total.Backtests == 0 && total.Read == 0) return NothingToDo;

            var summary = $"Scanned {total.Days} days for {scanned} of {everyone.Count} people: {total.Checked} checked, {total.Skipped} skipped, "
                + $"{total.NewSignals} new signals, {total.Closed} closed, {total.StillOpen} still open"
                + (waiting > 0 ? $", {waiting} waiting for a day's bars" : "") + (total.Backtests > 0 ? $", {ScannerWords.Count(total.Backtests, "backtest", "backtests")} run" : "")
                + (total.Read > 0 ? $", {ScannerWords.Count(total.Read, "reading batch", "reading batches")} sent or collected" : "")
                + (failed > 0 ? $", {failed} failed" : "");
            logger.LogInformation("Market scan: {Summary}", summary);
            return summary;
        }
    }

    /// <summary>One person's scan, sent as that person by the night's job: the policy and the module are checked for them like any request of theirs</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record ScanMyStocksCommand : IRequest<ScanCounts>;

    public class ScanMyStocksCommandHandler(ScanService scans, BacktestService backtests, ScannerPages pages, ScanReader reader,
        ILogger<ScanMyStocksCommandHandler> logger) : IRequestHandler<ScanMyStocksCommand, ScanCounts>
    {
        public async Task<ScanCounts> Handle(ScanMyStocksCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var counts = await scans.ScanAsync(pages.UserId, cancellationToken);
            // After the night's own work, so a long replay never holds it up
            counts = counts with { Backtests = await backtests.RunQueuedAsync(pages.UserId, cancellationToken) };
            try
            {
                // Last, and on its own: nothing the assistant's reading does or fails to do can undo the night's scan
                var read = await reader.RunAsync(pages.UserId, cancellationToken);
                counts = counts with { Read = read.Sent + read.Collected };
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogWarning("Scanner reading failed: {Kind}", e.GetType().Name);
            }
            return counts;
        }
    }

    /// <summary>The same evening for someone with no scanner on who asked for news to be read against their reasons: the reading alone</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record ReadMyReasonsCommand : IRequest<ScanCounts>;

    public class ReadMyReasonsCommandHandler(ScannerPages pages, ScanReader reader) : IRequestHandler<ReadMyReasonsCommand, ScanCounts>
    {
        public async Task<ScanCounts> Handle(ReadMyReasonsCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var read = await reader.RunAsync(pages.UserId, cancellationToken);
            return ScanCounts.None with { Read = read.Sent + read.Collected };
        }
    }

    // ---- What the requests share

    public class ScannerPages(ElysianContext context, IClaimsPrincipalAccessor principal, IMarketBars market, IOptions<ScannersSettings> hostSettings,
        IMultiTenantContextAccessor<ElysianTenantInfo> tenants)
    {
        public const int MostSignals = 200;
        public const int ClosedShownDays = 7;

        /// <summary>A week's review stays on the page until the next one: the nights of the week after it</summary>
        public const int WeekShownDays = 7;
        public const int ChartBarsBefore = 130;
        public const int SectorDays = 20;

        public static bool IsListed(ScannersSettings settings, IMultiTenantContextAccessor<ElysianTenantInfo> tenants) =>
            tenants.MultiTenantContext?.TenantInfo?.Identifier is string tenant && settings.Tenants.Contains(tenant, StringComparer.OrdinalIgnoreCase);

        public bool Available => IsListed(hostSettings.Value, tenants);

        /// <summary>The most stocks and funds one person's scanners run over</summary>
        public int MaxSymbols => Math.Max(1, hostSettings.Value.MaxSymbols);

        public string UserId => principal.UserId ?? throw new ForbiddenAccessException();

        public void RequireAvailable()
        {
            if (!Available) throw new ConflictException(ScannerWords.NotAvailable);
        }

        private sealed record RecordRow(int ScannerId, string Symbol, bool FoundLate, string State, string? Outcome, decimal? ResultR);

        public static ScanRecordModel Record(IEnumerable<(bool FoundLate, string State, string? Outcome, decimal? ResultR)> rows)
        {
            var all = rows.ToList();
            var live = all.Where(r => !r.FoundLate).ToList();
            var closed = live.Where(r => r.State == OutcomeStates.Closed && Outcomes.Counts(r.Outcome)).ToList();
            var hits = closed.Count(r => r.Outcome == Outcomes.HitTarget);
            var range = SignalMath.Range(hits, closed.Count);
            var risks = closed.Where(r => r.ResultR != null).Select(r => r.ResultR!.Value).ToList();
            return new ScanRecordModel(all.Count, live.Count(r => r.State != OutcomeStates.Closed), closed.Count, hits,
                closed.Count(r => r.Outcome == Outcomes.Invalidated), closed.Count(r => r.Outcome == Outcomes.Expired),
                live.Count(r => r.Outcome == Outcomes.NeverTriggered), live.Count(r => r.Outcome == Outcomes.NoData), all.Count(r => r.FoundLate),
                closed.Count == 0 ? null : (int)Math.Round(100m * hits / closed.Count, MidpointRounding.AwayFromZero), range?.Low, range?.High,
                closed.Count == 0 ? null : SignalMath.Caution(closed.Count),
                risks.Count == 0 ? null : Math.Round(risks.Average(), 2, MidpointRounding.AwayFromZero));
        }

        /// <param name="withArchived">Also the person's own scanners they archived: a page of one still opens</param>
        public async Task<List<ScannerModel>> ScannersAsync(CancellationToken cancellationToken, bool withArchived = false)
        {
            var userId = UserId;
            var mine = await context.Scanners.AsNoTracking().Where(s => s.UserId == userId).ToListAsync(cancellationToken);
            var versions = (await context.ScannerVersions.AsNoTracking().Where(v => v.UserId == userId).ToListAsync(cancellationToken))
                .GroupBy(v => v.ScannerId).ToDictionary(g => g.Key, g => g.OrderByDescending(v => v.Version).First());
            var rows = await context.SignalOutcomes.AsNoTracking().Where(o => o.UserId == userId && o.Signal.Source == Signal.Live)
                .Select(o => new RecordRow(o.Signal.ScannerId, o.Signal.Symbol, o.Signal.FoundLate, o.State, o.Outcome, o.ResultR)).ToListAsync(cancellationToken);
            var byScanner = rows.ToLookup(r => r.ScannerId);

            var models = new List<ScannerModel>();
            foreach (var made in ReadyMadeScanners.All)
            {
                var scanner = mine.FirstOrDefault(s => s.Key == made.Key);
                var version = scanner != null ? versions.GetValueOrDefault(scanner.ScannerId) : null;
                // The person's own version is the rule that runs for them; the catalog's is what turning it on would give
                var rule = ScanRuleFormat.Parse(version?.RuleJson ?? made.RuleJson, out _) ?? ScanRuleFormat.Parse(made.RuleJson, out _);
                if (rule == null) continue;
                var record = Record(scanner == null ? [] : byScanner[scanner.ScannerId].Select(r => (r.FoundLate, r.State, r.Outcome, r.ResultR)));
                models.Add(new ScannerModel(made.Key, scanner?.ScannerId, made.Number, made.Name, rule.Direction, made.Why, made.Caution,
                    scanner is { IsOn: true, ArchivedAt: null }, version?.Version, RuleWords.Sentences(rule), RuleWords.Trigger(rule),
                    RuleWords.Invalidation(rule), RuleWords.Target(rule), rule.HorizonBars, record, WeeklyAgrees: rule.WeeklyAgrees));
            }

            // The person's own, oldest first, after the ready-made ones
            var number = 100;
            foreach (var scanner in mine.Where(s => s.Key == null).OrderBy(s => s.ScannerId))
            {
                number++;
                if (scanner.ArchivedAt != null && !withArchived) continue;
                if (versions.GetValueOrDefault(scanner.ScannerId) is not ScannerVersion version || ScanRuleFormat.Parse(version.RuleJson, out _) is not ScanRule rule) continue;
                var record = Record(byScanner[scanner.ScannerId].Select(r => (r.FoundLate, r.State, r.Outcome, r.ResultR)));
                models.Add(new ScannerModel(ScannerKeys.For(scanner), scanner.ScannerId, number, scanner.Name, rule.Direction, CustomWords.Why, null,
                    scanner is { IsOn: true, ArchivedAt: null }, version.Version, RuleWords.Sentences(rule), RuleWords.Trigger(rule),
                    RuleWords.Invalidation(rule), RuleWords.Target(rule), rule.HorizonBars, record, true, scanner.ArchivedAt != null, version.RuleJson,
                    rule.WeeklyAgrees));
            }
            return models;
        }

        public async Task<List<SignalLineModel>> SignalsAsync(System.Linq.Expressions.Expression<Func<SignalOutcome, bool>> which, int most,
            CancellationToken cancellationToken, string source = Signal.Live)
        {
            var userId = UserId;
            var rows = await context.SignalOutcomes.AsNoTracking().Include(o => o.Signal).Where(o => o.UserId == userId && o.Signal.Source == source)
                .Where(which).OrderByDescending(o => o.Signal.FiredOn).ThenBy(o => o.Signal.Symbol).Take(most).ToListAsync(cancellationToken);
            var names = await NamesAsync(userId, cancellationToken);
            var traded = await TradedAsync(userId, cancellationToken);
            var disagrees = await DisagreesAsync(userId, cancellationToken);
            var read = await ReadAgainstAsync(userId, cancellationToken);
            return [.. rows.Select(o => Line(o, names, null, traded, disagrees, read))];
        }

        /// <summary>For each of the person's signals with a fact on record against it, how many. Facts found by rules only: the assistant's labels are counted apart.</summary>
        public async Task<Dictionary<int, int>> DisagreesAsync(string userId, CancellationToken cancellationToken) =>
            await context.SignalContexts.AsNoTracking().Where(c => c.UserId == userId && c.Stance == Stances.Contradicts && c.By == SignalContext.ByRule)
                .GroupBy(c => c.SignalId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);

        /// <summary>For each of the person's signals, how many items the assistant labelled as pointing against it</summary>
        public async Task<Dictionary<int, int>> ReadAgainstAsync(string userId, CancellationToken cancellationToken) =>
            await context.SignalContexts.AsNoTracking().Where(c => c.UserId == userId && c.Stance == Stances.Contradicts && c.By == SignalContext.ByModel)
                .GroupBy(c => c.SignalId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);

        /// <summary>
        /// A scanner's live signals that the assistant read the night they fired, split by whether it labelled anything
        /// as pointing against them that night. This is the test of whether its labels tell signals apart; a label found
        /// on a later night isn't counted, since by then the outcome may be known. Null until one has been read.
        /// </summary>
        public async Task<ReadingSplitModel?> ByReadingAsync(int scannerId, CancellationToken cancellationToken)
        {
            var userId = UserId;
            var labels = await context.SignalContexts.AsNoTracking()
                .Where(c => c.UserId == userId && c.Signal.ScannerId == scannerId && c.Signal.Source == Signal.Live && c.By == SignalContext.ByModel
                    && c.FoundOn == c.Signal.FiredOn)
                .Select(c => new { c.SignalId, c.Kind, c.Stance }).ToListAsync(cancellationToken);
            var read = labels.Where(l => l.Kind == ScanReader.ReadingRow).Select(l => l.SignalId).ToHashSet();
            if (read.Count == 0) return null;
            var against = labels.Where(l => l.Stance == Stances.Contradicts && read.Contains(l.SignalId)).Select(l => l.SignalId).ToHashSet();
            var rows = await context.SignalOutcomes.AsNoTracking()
                .Where(o => o.UserId == userId && o.Signal.ScannerId == scannerId && o.Signal.Source == Signal.Live)
                .Select(o => new { o.SignalId, o.Signal.FoundLate, o.State, o.Outcome, o.ResultR }).ToListAsync(cancellationToken);
            ScanRecordModel Of(Func<int, bool> which) => Record(rows.Where(r => which(r.SignalId)).Select(r => (r.FoundLate, r.State, r.Outcome, r.ResultR)));
            return new ReadingSplitModel(Of(against.Contains), Of(id => read.Contains(id) && !against.Contains(id)), ReadingWords.Split);
        }

        /// <summary>
        /// A scanner's live record split by what was on record the night each signal fired. Null until a fact has
        /// pointed for or against one of them: three rows that are all "neither" say nothing.
        /// </summary>
        public async Task<ContextSplitModel?> ByContextAsync(int scannerId, CancellationToken cancellationToken)
        {
            var userId = UserId;
            var stances = await context.SignalContexts.AsNoTracking()
                .Where(c => c.UserId == userId && c.Signal.ScannerId == scannerId && c.Signal.Source == Signal.Live && c.Stance != Stances.Neutral
                    && c.By == SignalContext.ByRule)
                .Select(c => new { c.SignalId, c.Stance }).ToListAsync(cancellationToken);
            if (stances.Count == 0) return null;
            var against = stances.Where(s => s.Stance == Stances.Contradicts).Select(s => s.SignalId).ToHashSet();
            var with = stances.Where(s => s.Stance == Stances.Supports && !against.Contains(s.SignalId)).Select(s => s.SignalId).ToHashSet();
            var rows = await context.SignalOutcomes.AsNoTracking()
                .Where(o => o.UserId == userId && o.Signal.ScannerId == scannerId && o.Signal.Source == Signal.Live)
                .Select(o => new { o.SignalId, o.Signal.FoundLate, o.State, o.Outcome, o.ResultR }).ToListAsync(cancellationToken);
            ScanRecordModel Of(Func<int, bool> which) => Record(rows.Where(r => which(r.SignalId)).Select(r => (r.FoundLate, r.State, r.Outcome, r.ResultR)));
            return new ContextSplitModel(Of(against.Contains), Of(with.Contains), Of(id => !against.Contains(id) && !with.Contains(id)), ContextWords.Split);
        }

        /// <summary>
        /// A scanner's live signals split by short interest, and by company quality: one with a mark against it the night it
        /// fired, or one that was read and had none. A signal where it couldn't be read is in neither. Null until one was read.
        /// </summary>
        public async Task<IReadOnlyList<FactSplitModel>?> ByFactAsync(int scannerId, CancellationToken cancellationToken)
        {
            var userId = UserId;
            string[] kinds = [ContextKinds.ShortInterest, ContextKinds.Quality];
            var rows = await (from c in context.SignalContexts.AsNoTracking()
                              join o in context.SignalOutcomes.AsNoTracking() on c.SignalId equals o.SignalId
                              where c.UserId == userId && o.UserId == userId && kinds.Contains(c.Kind) && c.By == SignalContext.ByRule
                                  && o.Signal.ScannerId == scannerId && o.Signal.Source == Signal.Live && o.Signal.Direction == "up"
                              select new { c.Kind, c.Stance, o.Signal.FoundLate, o.State, o.Outcome, o.ResultR }).ToListAsync(cancellationToken);
            if (rows.Count == 0) return null;
            return [.. kinds.Select(kind =>
            {
                ScanRecordModel Of(bool against) => Record(rows.Where(r => r.Kind == kind && (r.Stance == Stances.Contradicts) == against)
                    .Select(r => (r.FoundLate, r.State, r.Outcome, r.ResultR)));
                var (marked, not) = (Of(true), Of(false));
                return new FactSplitModel(kind, marked, not, FactSplitWords.Verdict(marked, not));
            })];
        }

        /// <summary>The person's signals they marked "I traded this"</summary>
        public async Task<HashSet<int>> TradedAsync(string userId, CancellationToken cancellationToken) =>
            [.. await context.SignalMarks.AsNoTracking().Where(m => m.UserId == userId).Select(m => m.SignalId).ToListAsync(cancellationToken)];

        /// <summary>A scanner's live record split by the person's marks; null until they have marked one of its signals</summary>
        public async Task<TradedSplitModel?> ByTradeAsync(int scannerId, CancellationToken cancellationToken)
        {
            var userId = UserId;
            var traded = await TradedAsync(userId, cancellationToken);
            if (traded.Count == 0) return null;
            var rows = await context.SignalOutcomes.AsNoTracking()
                .Where(o => o.UserId == userId && o.Signal.ScannerId == scannerId && o.Signal.Source == Signal.Live)
                .Select(o => new { o.SignalId, o.Signal.FoundLate, o.State, o.Outcome, o.ResultR }).ToListAsync(cancellationToken);
            if (!rows.Any(r => traded.Contains(r.SignalId))) return null;
            return new TradedSplitModel(
                Record(rows.Where(r => traded.Contains(r.SignalId)).Select(r => (r.FoundLate, r.State, r.Outcome, r.ResultR))),
                Record(rows.Where(r => !traded.Contains(r.SignalId)).Select(r => (r.FoundLate, r.State, r.Outcome, r.ResultR))), MarkWords.Split);
        }

        private async Task<Dictionary<int, string>> NamesAsync(string userId, CancellationToken cancellationToken) =>
            await context.Scanners.AsNoTracking().Where(s => s.UserId == userId).ToDictionaryAsync(s => s.ScannerId, s => s.Name, cancellationToken);

        public static SignalDetail? Detail(Signal signal)
        {
            try
            {
                return JsonSerializer.Deserialize<SignalDetail>(signal.DetailJson, ScanService.Json);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        public static SignalLineModel Line(SignalOutcome outcome, IReadOnlyDictionary<int, string> names, DateOnly? asOf, IReadOnlySet<int>? traded = null,
            IReadOnlyDictionary<int, int>? disagrees = null, IReadOnlyDictionary<int, int>? readAgainst = null)
        {
            var signal = outcome.Signal;
            var name = names.GetValueOrDefault(signal.ScannerId, "A scanner");
            var state = ScannerWords.State(signal, outcome, asOf);
            var against = disagrees?.GetValueOrDefault(signal.SignalId) ?? 0;
            var line = $"{signal.Symbol} \u00b7 {name} \u00b7 {signal.Direction} \u00b7 {ScannerWords.Count(signal.HorizonBars, "day", "days")} \u00b7 {state}"
                + (signal.FoundLate ? " \u00b7 found late" : "") + (signal.Source == Signal.Backtest ? " \u00b7 backtest" : "")
                + (against > 0 ? $" \u00b7 {ScannerWords.Count(against, "thing disagrees", "things disagree")}" : "");
            return new SignalLineModel(signal.SignalId, signal.Symbol, signal.ScannerId, name, signal.Direction, signal.FiredOn, signal.FoundLate,
                Detail(signal)?.Held ?? false, signal.CloseAtFire, signal.TriggerKind, signal.TriggerLevel, signal.InvalidationLevel, signal.TargetLevel,
                signal.HorizonBars, ScannerWords.DaysLeft(signal, outcome, asOf), outcome.State, outcome.Outcome, outcome.EntryDate, outcome.EntryPrice,
                outcome.ExitDate, outcome.ExitPrice, outcome.ResultPercent, outcome.ResultR, outcome.LastClose, outcome.Note, line, signal.Source == Signal.Backtest,
                traded?.Contains(signal.SignalId) ?? false, against, state, readAgainst?.GetValueOrDefault(signal.SignalId) ?? 0);
        }

        public async Task<ScanOverviewModel> OverviewAsync(CancellationToken cancellationToken)
        {
            if (!Available) return new(false, false, null, null, [], ScannerWords.WrittenByCode, [], [], [], [], [], ScannerWords.Notice);
            var userId = UserId;
            var scanners = await ScannersAsync(cancellationToken);
            var run = await context.ScanRuns.AsNoTracking().Where(r => r.UserId == userId && r.FinishedAt != null)
                .OrderByDescending(r => r.TradingDate).FirstOrDefaultAsync(cancellationToken);
            if (run == null)
            {
                var first = scanners.Any(s => s.On) ? "Your scanners are on. " + ScannerWords.NextNight : "No scanner is on yet. Turn one on to have your stocks checked each night.";
                return new(true, scanners.Any(s => s.On), null, null, [first], ScannerWords.WrittenByCode, [], [], [], [], scanners, ScannerWords.Notice);
            }

            var day = run.TradingDate;
            var since = day.AddDays(-ClosedShownDays);
            var rows = await context.SignalOutcomes.AsNoTracking().Include(o => o.Signal)
                .Where(o => o.UserId == userId && o.Signal.Source == Signal.Live
                    && (o.State != OutcomeStates.Closed || o.Signal.FiredOn == day || (o.ExitDate != null && o.ExitDate >= since) || o.LastDay >= since))
                .OrderByDescending(o => o.Signal.FiredOn).ThenBy(o => o.Signal.Symbol).Take(MostSignals).ToListAsync(cancellationToken);
            var names = await NamesAsync(userId, cancellationToken);
            var traded = await TradedAsync(userId, cancellationToken);
            var disagrees = await DisagreesAsync(userId, cancellationToken);
            var readAgainst = await ReadAgainstAsync(userId, cancellationToken);
            var lines = rows.Select(o => (Outcome: o, Line: Line(o, names, day, traded, disagrees, readAgainst))).ToList();

            var fresh = lines.Where(l => l.Outcome.Signal.FiredOn == day).Select(l => l.Line).ToList();
            var open = lines.Where(l => l.Outcome.State != OutcomeStates.Closed && l.Outcome.Signal.FiredOn != day).Select(l => l.Line).ToList();
            var closed = lines.Where(l => l.Outcome.State == OutcomeStates.Closed && l.Outcome.Signal.FiredOn != day)
                .OrderByDescending(l => l.Outcome.ExitDate ?? l.Outcome.LastDay).Select(l => l.Line).ToList();
            var look = lines.Where(l => (l.Outcome.Signal.FiredOn == day && (l.Line.Held || l.Line.Disagrees > 0 || l.Line.ReadAgainst > 0)) || l.Outcome.EntryDate == day
                    || (l.Outcome.State == OutcomeStates.Closed && (l.Outcome.ExitDate ?? l.Outcome.LastDay) == day) || l.Outcome.State == OutcomeStates.Unsettled)
                .Select(l => l.Line).ToList();

            var skippedWhy = Read<Dictionary<string, int>>(run.SkippedJson) ?? [];
            var night = new ScanNightModel(day, run.Late, run.Scanners, run.Stocks, run.Checked, run.Skipped, run.NewSignals, run.Closed, run.StillOpen,
                skippedWhy, run.FinishedAt);
            var regime = await RegimeAsync(Read<ScanRegime>(run.RegimeJson), day, cancellationToken);
            var byCode = Summary(night, fresh, closed.Where(c => c.ExitDate == day).ToList());

            // The assistant's version of the night, and the newest week's review, when there is one
            var weekSince = day.AddDays(-WeekShownDays);
            var written = await context.ScanOverviews.AsNoTracking()
                .Where(o => o.UserId == userId && ((o.Kind == ScanReading.Night && o.Day == day) || (o.Kind == ScanReading.Week && o.Day >= weekSince)))
                .OrderByDescending(o => o.Day).ToListAsync(cancellationToken);
            static List<string>? Assistants(ScanOverview? row) =>
                row?.WrittenBy == ScanOverview.ByAssistant && Read<List<string>>(row.WrittenJson) is { Count: > 0 } sentences ? sentences : null;
            var byAssistant = Assistants(written.FirstOrDefault(o => o.Kind == ScanReading.Night));
            WeekReviewModel? week = null;
            if (written.FirstOrDefault(o => o.Kind == ScanReading.Week) is ScanOverview review && Read<List<string>>(review.LinesJson) is { Count: > 0 } facts)
            {
                var theirs = Assistants(review);
                week = new WeekReviewModel(review.Day, theirs ?? facts, theirs == null ? ScannerWords.WrittenByCode : ReadingWords.ByAssistant, theirs == null ? [] : facts);
            }
            return new(true, scanners.Any(s => s.On), night, regime, byAssistant ?? byCode,
                byAssistant == null ? ScannerWords.WrittenByCode : ReadingWords.ByAssistant, look, fresh, open, closed, scanners, ScannerWords.Notice,
                byAssistant == null ? null : byCode, week);
        }

        private static T? Read<T>(string? json) where T : class
        {
            if (string.IsNullOrEmpty(json)) return null;
            try
            {
                return JsonSerializer.Deserialize<T>(json, ScanService.Json);
            }
            catch (JsonException)
            {
                return null;
            }
        }

        /// <summary>The night in sentences, from its counts: a quiet night says so</summary>
        public static List<string> Summary(ScanNightModel night, IReadOnlyList<SignalLineModel> fresh, IReadOnlyList<SignalLineModel> closedToday)
        {
            var lines = new List<string>();
            var checkedLine = $"{ScannerWords.Count(night.Stocks, "stock", "stocks")} checked against {ScannerWords.Count(night.Scanners, "scanner", "scanners")}"
                + $" on the close of {ScannerWords.Date(night.Day)}.";
            if (night.Scanners == 0) lines.Add($"No scanner was on for the close of {ScannerWords.Date(night.Day)}.");
            else if (fresh.Count == 0) lines.Add("Nothing matched tonight. " + checkedLine);
            else
            {
                var up = fresh.Count(f => f.Direction == ScanRuleFormat.Up);
                lines.Add($"{ScannerWords.Count(fresh.Count, "new signal", "new signals")}: {up} up, {fresh.Count - up} down. " + checkedLine);
                var against = fresh.Count(f => f.Disagrees > 0);
                if (against > 0)
                {
                    lines.Add($"{ScannerWords.Count(against, "of them has", "of them have")} a fact on record that points the other way. "
                        + (against == 1 ? "It is" : "They are") + " under \"Needs a look\".");
                }
            }
            if (night.Late) lines.Add("This day was scanned after the next market day had opened, so its signals are marked \"found late\" and kept out of the hit rate.");
            if (closedToday.Count > 0)
            {
                var hits = closedToday.Count(c => c.Outcome == Outcomes.HitTarget);
                var wrong = closedToday.Count(c => c.Outcome == Outcomes.Invalidated);
                var other = closedToday.Count - hits - wrong;
                lines.Add($"{ScannerWords.Count(closedToday.Count, "signal", "signals")} closed: {hits} reached the target, {wrong} invalidated, {other} ran out of time or never triggered.");
            }
            if (night.StillOpen > 0) lines.Add($"{ScannerWords.Count(night.StillOpen, "signal is", "signals are")} still open.");
            if (night.Skipped > 0)
            {
                var why = string.Join("; ", night.SkippedWhy.OrderByDescending(w => w.Value).ThenBy(w => w.Key, StringComparer.Ordinal).Take(3).Select(w => $"{w.Value}: {w.Key}"));
                lines.Add($"{ScannerWords.Count(night.Skipped, "check", "checks")} couldn't be made" + (why.Length > 0 ? $" ({why})." : "."));
            }
            return lines;
        }

        /// <summary>The market's state on the night's day in plain phrases, and the sector funds in order of strength, from saved bars</summary>
        private async Task<RegimeModel?> RegimeAsync(ScanRegime? saved, DateOnly day, CancellationToken cancellationToken)
        {
            var funds = await market.GetAsync([.. SectorFunds.Names.Keys], day.AddDays(-SectorDays * 2 - 10), day, cancellationToken);
            var sectors = new List<SectorModel>();
            foreach (var (symbol, name) in SectorFunds.Names)
            {
                if (!funds.TryGetValue(symbol, out var history)) continue;
                var bars = MarketBars.Adjusted(history.Bars, history.Splits, day);
                if (bars.Count <= SectorDays || bars[^1].Date != day || bars[^(SectorDays + 1)].Close <= 0) continue;
                var then = bars[^(SectorDays + 1)].Close;
                sectors.Add(new SectorModel(symbol, name, Math.Round((bars[^1].Close - then) / then * 100, 2, MidpointRounding.AwayFromZero)));
            }
            sectors = [.. sectors.OrderByDescending(s => s.ChangePercent).ThenBy(s => s.Symbol, StringComparer.Ordinal)];
            if (saved == null && sectors.Count == 0) return null;

            var lines = new List<string>();
            if (saved?.SpyClose is decimal close)
            {
                if (saved.SpySma200 is decimal long200)
                {
                    lines.Add($"SPY closed at {ScannerWords.Dollars(close)}, {(close > long200 ? "above" : close < long200 ? "under" : "at")} its 200-day average of {ScannerWords.Dollars(long200)}.");
                }
                if (saved.SpySma50 is decimal mid50)
                {
                    lines.Add($"It is {(close > mid50 ? "above" : close < mid50 ? "under" : "at")} its 50-day average of {ScannerWords.Dollars(mid50)}.");
                }
            }
            if (saved is { Advancers: int rose, Decliners: int fell })
            {
                lines.Add($"{rose.ToString("#,0", CultureInfo.InvariantCulture)} stocks and funds rose and {fell.ToString("#,0", CultureInfo.InvariantCulture)} fell (a rough count of everything that traded).");
            }
            return new RegimeModel(saved?.SpyClose, saved?.SpySma200, saved?.SpySma50, saved?.Advancers, saved?.Decliners, lines, sectors);
        }

        public async Task<SignalPageModel> SignalAsync(int signalId, CancellationToken cancellationToken)
        {
            var userId = UserId;
            var outcome = await context.SignalOutcomes.AsNoTracking().Include(o => o.Signal)
                .FirstOrDefaultAsync(o => o.SignalId == signalId && o.UserId == userId, cancellationToken) ?? throw new NotFoundException();
            var signal = outcome.Signal;
            var names = await NamesAsync(userId, cancellationToken);
            var version = await context.ScannerVersions.AsNoTracking().Where(v => v.ScannerVersionId == signal.ScannerVersionId && v.UserId == userId)
                .Select(v => v.Version).FirstOrDefaultAsync(cancellationToken);
            var from = await context.Scanners.AsNoTracking().FirstOrDefaultAsync(s => s.ScannerId == signal.ScannerId && s.UserId == userId, cancellationToken);
            var key = from == null ? null : ScannerKeys.For(from);
            var detail = Detail(signal);

            var rows = await context.SignalOutcomes.AsNoTracking()
                .Where(o => o.UserId == userId && o.Signal.ScannerId == signal.ScannerId && o.Signal.Source == signal.Source)
                .Select(o => new RecordRow(o.Signal.ScannerId, o.Signal.Symbol, o.Signal.FoundLate, o.State, o.Outcome, o.ResultR)).ToListAsync(cancellationToken);
            var all = Record(rows.Select(r => (r.FoundLate, r.State, r.Outcome, r.ResultR)));
            var here = Record(rows.Where(r => r.Symbol == signal.Symbol).Select(r => (r.FoundLate, r.State, r.Outcome, r.ResultR)));

            // The chart: about six months before the firing day, and on to the end of the horizon or the newest bar saved
            // A live signal's options facts rank its volatility within the year before it, so its bars are read from further back
            var replayed = signal.Source == Signal.Backtest;
            var through = signal.FiredOn.AddDays((signal.ValidBars + signal.HorizonBars) * 2 + 14);
            var chartFrom = signal.FiredOn.AddDays(-ChartBarsBefore * 3 / 2);
            var history = (await market.GetAsync([signal.Symbol], replayed ? chartFrom : signal.FiredOn.AddDays(-OptionsFacts.DaysToRead), through, cancellationToken))
                .GetValueOrDefault(signal.Symbol);
            var bars = history == null ? [] : MarketBars.InPricesOf(history.Bars, history.Splits, signal.FiredOn);
            var last = outcome.Complete && outcome.EntryDate != null ? outcome.LastDay : through;
            var chart = bars.Where(b => b.Date >= chartFrom && b.Date <= last).Select(b => new ChartBarModel(b.Date, b.Open, b.High, b.Low, b.Close, b.Volume)).ToList();
            var splitLater = history?.Splits.Any(s => s.Date > signal.FiredOn) ?? false;

            var levels = new List<LevelModel>
            {
                new("Trigger", signal.TriggerLevel, detail?.TriggerMethod ?? ""),
                new("Invalidation", signal.InvalidationLevel, detail?.InvalidationMethod ?? ""),
                new("Target", signal.TargetLevel, detail?.TargetMethod ?? ""),
            };
            var regime = detail?.Regime is ScanRegime saved
                ? new RegimeModel(saved.SpyClose, saved.SpySma200, saved.SpySma50, saved.Advancers, saved.Decliners, [], [])
                : null;
            var mark = await context.SignalMarks.AsNoTracking().Where(m => m.UserId == userId && m.SignalId == signal.SignalId)
                .Select(m => new TradeMarkModel(m.TradedOn, m.Note, m.MarkedAt)).FirstOrDefaultAsync(cancellationToken);

            // What was on record that night: facts against it first, then for it, then the rest; what is due, soonest first
            var facts = await context.SignalContexts.AsNoTracking().Where(c => c.UserId == userId && c.SignalId == signal.SignalId)
                .OrderBy(c => c.SignalContextId).ToListAsync(cancellationToken);
            static int Rank(string stance) => stance == Stances.Contradicts ? 0 : stance == Stances.Supports ? 1 : 2;
            ContextModel Row(SignalContext c) => new(c.Kind, c.Stance, c.Line, c.Source, c.SourceDate, c.InWindow, c.Url, c.By, c.Quote, c.FoundOn);
            // What the assistant read is kept apart from what rules found, here and in every count
            var labelled = facts.Where(c => c.By == SignalContext.ByModel).ToList();
            facts = [.. facts.Where(c => c.By != SignalContext.ByModel)];
            var read = labelled.Where(c => c.Kind != ScanReader.ReadingRow).OrderBy(c => Rank(c.Stance)).ThenByDescending(c => c.FoundOn).Select(Row).ToList();
            var readAgainst = labelled.Count(c => c.Stance == Stances.Contradicts);
            var onRecord = facts.Where(c => !c.InWindow).OrderBy(c => Rank(c.Stance)).Select(Row).ToList();
            var due = facts.Where(c => c.InWindow).OrderBy(c => c.SourceDate).Select(Row).ToList();
            var against = facts.Count(c => c.Stance == Stances.Contradicts);

            OptionsModel? options = null;
            if (!replayed)
            {
                var held = rows.Count == 0 ? [] : await context.SignalOutcomes.AsNoTracking()
                    .Where(o => o.UserId == userId && o.Signal.ScannerId == signal.ScannerId && o.Signal.Source == Signal.Live && !o.Signal.FoundLate
                        && o.State == OutcomeStates.Closed && o.Outcome == Outcomes.HitTarget)
                    .Select(o => o.BarsHeld).ToListAsync(cancellationToken);
                var results = facts.Where(c => c.InWindow && c.Kind == ContextKinds.EarningsDate).OrderBy(c => c.SourceDate).FirstOrDefault();
                options = new OptionsModel(OptionsWords.About,
                    OptionsFacts.Build(signal.FiredOn, signal.CloseAtFire, signal.TargetLevel, signal.ValidBars, signal.HorizonBars, detail?.Expected, held,
                        results == null ? null : (results.Line, results.Source, results.SourceDate),
                        [.. bars.Where(b => b.Date <= signal.FiredOn).Select(b => (double)b.Close)]),
                    OptionsWords.CanLose, OptionsWords.Ways, OptionsWords.RecordIsThePrice);
            }
            return new SignalPageModel(Line(outcome, names, null, mark == null ? null : new HashSet<int> { signal.SignalId },
                    against == 0 ? null : new Dictionary<int, int> { [signal.SignalId] = against },
                    readAgainst == 0 ? null : new Dictionary<int, int> { [signal.SignalId] = readAgainst }), key, version,
                $"{(replayed ? "Matched" : "Fired")} on the daily close of {ScannerWords.Date(signal.FiredOn)}, {signal.FiredOn.Year}",
                [.. (detail?.Conditions ?? []).Select(c => new ConditionModel(c.Name, c.Explain, c.Values))], levels, detail?.RewardToRisk ?? 0, detail?.Expected,
                regime, here, all,
                new OutcomeModel(outcome.State, outcome.Outcome, outcome.EntryDate, outcome.EntryPrice, outcome.EnteredAtOpen, outcome.ExitDate, outcome.ExitPrice,
                    outcome.BarsHeld, outcome.ResultPercent, outcome.ResultR, outcome.HighSince, outcome.LowSince, outcome.HorizonClose, outcome.SpyChangePercent,
                    outcome.DividendPerShare, outcome.ResultWithDividendPercent, outcome.Note, outcome.LastDay, outcome.Complete),
                chart, splitLater ? "The stock has split since. Prices here are those of the day the signal fired, so its levels line up with the bars." : null,
                signal.RecordHash, replayed ? ScannerWords.FromBacktest : null, mark, !replayed, MarkWords.RecordOnly, ScannerWords.Notice,
                onRecord, due, replayed ? null : ContextWords.WouldChange(signal.Direction, signal.InvalidationLevel, due.FirstOrDefault()?.Line),
                replayed ? ContextWords.NoneForBacktest : ContextWords.Note, options, read, labelled.FirstOrDefault(c => c.Kind == ScanReader.ReadingRow)?.Line,
                labelled.Count == 0 ? null : ReadingWords.Note);
        }
    }
}
