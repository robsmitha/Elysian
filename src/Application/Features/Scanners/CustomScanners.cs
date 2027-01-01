using Elysian.Application.Exceptions;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Scanners
{
    /// <summary>
    /// The key a page knows a scanner by: a ready-made one's own key, or "mine-" and its number for one the person
    /// made. A number in a key is only ever looked up among the asker's own scanners.
    /// </summary>
    public static class ScannerKeys
    {
        public const string Own = "mine-";

        public static string For(Scanner scanner) => scanner.Key ?? Own + scanner.ScannerId;

        public static int? OwnId(string? key) =>
            key != null && key.StartsWith(Own, StringComparison.Ordinal) && int.TryParse(key.AsSpan(Own.Length), out var id) && id > 0 ? id : null;
    }

    public static class CustomWords
    {
        public const string Why = "Your own rule.";
        public const string TooMany = "You have 40 scanners, which is the most. Archive one of your own first.";
        public const string ReadyMade = "A ready-made scanner's rule can't be changed or archived. Turn it off, or make your own.";
        public const string Tried = "The rule replayed over the newest 60 market days of your stocks, each day judged on the bars up to that day and "
            + "nothing later. Nothing was saved. Sixty days is one short stretch of one market: it shows how often the rule matches, not how it does.";
        public const string NothingToTryOn = "None of your stocks has enough saved bars for this rule yet.";
    }

    /// <param name="NDefault">The look-back used when none is given; null when one has to be given</param>
    public record FormIndicatorModel(string Key, string Label, bool TakesN, int? NDefault, int NMin, int NMax);

    public record FormChoiceModel(string Key, string Label);

    /// <summary>
    /// What the "new scanner" form offers, from the same lists the rule reader checks against, so the form can't offer
    /// something the reader refuses
    /// </summary>
    /// <param name="Build">Whether the assistant can draft a rule from words here; null where it isn't offered</param>
    public record ScannerFormModel(IReadOnlyList<FormIndicatorModel> Indicators, IReadOnlyList<FormChoiceModel> Operators, int MaxConditions, int MaxName,
        int MaxHorizon, string Notice, BuildOfferModel? Build = null);

    /// <param name="Errors">What to change, in plain words; empty when the rule can be read</param>
    /// <param name="CantTry">Why it can be saved but not tried, when that is so</param>
    /// <param name="Matches">What matched in the 60 days, newest first, each followed as far as the bars go</param>
    public record TryScannerModel(IReadOnlyList<string> Errors, IReadOnlyList<string> Rules, string? Trigger, string? Invalidation, string? Target,
        int? HorizonBars, string? CantTry, DateOnly? FromDay, DateOnly? ThroughDay, int Stocks, int StockDays, IReadOnlyList<SignalLineModel> Matches,
        ScanRecordModel? Record, IReadOnlyDictionary<string, int> SkippedWhy, string Says, string Notice);

    public static class ScannerForm
    {
        private static readonly (string Key, string Label)[] Labels =
        [
            ("close", "Close"), ("open", "Open"), ("high", "High"), ("low", "Low"), ("volume", "Volume"),
            ("sma", "Average of closes (SMA)"), ("ema", "Weighted average of closes (EMA)"), ("volume_sma", "Average volume"),
            ("highest", "Highest high of the last bars"), ("lowest", "Lowest low of the last bars"),
            ("rsi", "RSI"), ("atr", "ATR: its usual daily range"), ("adx", "ADX: how strong the trend is"),
            ("return", "Change over the last bars, in percent"), ("return_vs", "Change over the last bars less SPY's, in points"),
            ("range_position", "Where the close sits in the day's range (0 low, 1 high)"),
            ("macd", "MACD line"), ("macd_signal", "MACD signal line"),
            ("bb_upper", "Upper Bollinger band"), ("bb_lower", "Lower Bollinger band"), ("bb_width_rank", "How narrow the Bollinger bands are (0 narrowest, 1 widest)"),
            ("keltner_upper", "Upper Keltner channel"), ("keltner_lower", "Lower Keltner channel"),
            ("stoch_k", "Stochastic %K"), ("stoch_d", "Stochastic %D"), ("obv", "On-balance volume"),
            ("sector_rank", "Place among the 11 sector funds by change (1 strongest)"),
            ("hammer", "Hammer candle (1 when the day is one)"), ("bullish_engulfing", "Bullish engulfing candle (1 when the day is one)"),
            ("bearish_engulfing", "Bearish engulfing candle (1 when the day is one)"),
            ("support_atr", "Distance from the low to an earlier turning-point low, in ATR"),
            ("resistance_atr", "Distance from the high to an earlier turning-point high, in ATR"),
        ];

        private static readonly (string Key, string Label)[] OperatorLabels =
        [
            (">", "is above"), (">=", "is at or above"), ("<", "is below"), ("<=", "is at or below"),
            ("crosses_above", "crosses above"), ("crosses_below", "crosses below"),
            ("within_percent", "is within a percent of"), ("within_atr", "is within a multiple of ATR of"),
        ];

        public static ScannerFormModel Model()
        {
            var indicators = Labels.Where(l => ScanRuleFormat.IndicatorList.ContainsKey(l.Key)).Select(l =>
            {
                var takes = ScanRuleFormat.IndicatorList[l.Key].Settings.Contains("n");
                var (least, most, fallback) = ScanRuleFormat.NLimits(l.Key);
                return new FormIndicatorModel(l.Key, l.Label, takes, takes ? fallback : null, takes ? least : 0, takes ? most : 0);
            }).ToList();
            return new ScannerFormModel(indicators, [.. OperatorLabels.Where(o => ScanRuleFormat.Operators.Contains(o.Key)).Select(o => new FormChoiceModel(o.Key, o.Label))],
                ScanRuleFormat.MaxConditions, 80, 120, ScannerWords.Notice);
        }
    }

    /// <summary>What the "new scanner" form offers</summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record GetScannerFormQuery : IRequest<ScannerFormModel>;

    public class GetScannerFormQueryHandler(ScannerPages pages, ScanBuilder builder) : IRequestHandler<GetScannerFormQuery, ScannerFormModel>
    {
        public async Task<ScannerFormModel> Handle(GetScannerFormQuery request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var offer = await builder.OfferAsync(cancellationToken);
            return ScannerForm.Model() with { Build = offer.Available ? offer : null };
        }
    }

    /// <summary>
    /// "Try it on the last 60 days": reads a rule that may not be saved, says what is wrong with it or what it means in
    /// sentences, and replays it over the newest 60 market days of the person's stocks. Reads only: nothing is saved.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetRead)]
    public record TryScannerQuery(string RuleJson) : IRequest<TryScannerModel>;

    public class TryScannerQueryHandler(ScannerPages pages, BacktestService backtests) : IRequestHandler<TryScannerQuery, TryScannerModel>
    {
        public async Task<TryScannerModel> Handle(TryScannerQuery request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var none = new Dictionary<string, int>();
            if (ScanRuleFormat.Parse(request.RuleJson, out var errors) is not ScanRule rule)
            {
                return new TryScannerModel(errors, [], null, null, null, null, null, null, null, 0, 0, [], null, none, CustomWords.Tried, ScannerWords.Notice);
            }
            var (sentences, trigger, invalidation, target) = (RuleWords.Sentences(rule), RuleWords.Trigger(rule), RuleWords.Invalidation(rule), RuleWords.Target(rule));
            if (ScanRuleFormat.CantReplay(rule))
            {
                return new TryScannerModel([], sentences, trigger, invalidation, target, rule.HorizonBars, BacktestWords.UsesFacts, null, null, 0, 0, [], null, none,
                    CustomWords.Tried, ScannerWords.Notice);
            }

            var tried = await backtests.TryAsync(pages.UserId, rule, cancellationToken);
            var names = new Dictionary<int, string> { [0] = rule.Name };
            // Shown as what they are: replays, never live signals
            foreach (var outcome in tried.Found) outcome.Signal.Source = Signal.Backtest;
            var matches = tried.Found.OrderByDescending(o => o.Signal.FiredOn).ThenBy(o => o.Signal.Symbol, StringComparer.Ordinal)
                .Select(o => ScannerPages.Line(o, names, null)).ToList();
            return new TryScannerModel([], sentences, trigger, invalidation, target, rule.HorizonBars, tried.Stocks == 0 ? CustomWords.NothingToTryOn : null,
                tried.FromDay, tried.ThroughDay, tried.Stocks, tried.StockDays, matches,
                ScannerPages.Record(tried.Found.Select(o => (false, o.State, o.Outcome, o.ResultR))), tried.Skipped, CustomWords.Tried, ScannerWords.Notice);
        }
    }

    /// <summary>
    /// Saves a rule as one of the person's own scanners. With no key it is a new scanner, off until they turn it on. With
    /// the key of one of their own, a changed rule becomes its next version: the earlier version and every signal it
    /// found stay as they were. A rule that can't be read is refused with what to change.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record SaveScannerCommand(string? Key, string RuleJson) : IRequest<ScannerPageModel>;

    public class SaveScannerCommandHandler(ElysianContext context, ScannerPages pages, ISender sender, TimeProvider clock)
        : IRequestHandler<SaveScannerCommand, ScannerPageModel>
    {
        public async Task<ScannerPageModel> Handle(SaveScannerCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var userId = pages.UserId;
            if (ScanRuleFormat.Parse(request.RuleJson, out var errors) is not ScanRule rule)
            {
                throw new CustomValidationException([.. errors.Select(e => new ValidationFailure("Rule", e))]);
            }
            var json = ScanRuleFormat.Canonical(request.RuleJson);
            var hash = ScanRuleFormat.Hash(json);
            var now = clock.GetUtcNow();

            Scanner scanner;
            var next = 1;
            if (string.IsNullOrEmpty(request.Key))
            {
                if (await context.Scanners.CountAsync(s => s.UserId == userId && s.ArchivedAt == null, cancellationToken) >= Scanner.MaxPerPerson)
                {
                    throw new ConflictException(CustomWords.TooMany);
                }
                scanner = new Scanner { UserId = userId, Key = null, Name = rule.Name, IsOn = false, Lists = Scanner.AllLists, CreatedAt = now, UpdatedAt = now };
                context.Scanners.Add(scanner);
                await context.SaveChangesAsync(cancellationToken);
            }
            else
            {
                if (ReadyMadeScanners.Find(request.Key) != null) throw new ConflictException(CustomWords.ReadyMade);
                var id = ScannerKeys.OwnId(request.Key) ?? throw new NotFoundException();
                scanner = await context.Scanners.FirstOrDefaultAsync(s => s.ScannerId == id && s.UserId == userId && s.Key == null && s.ArchivedAt == null,
                    cancellationToken) ?? throw new NotFoundException();
                var latest = await context.ScannerVersions.AsNoTracking().Where(v => v.UserId == userId && v.ScannerId == id)
                    .OrderByDescending(v => v.Version).FirstOrDefaultAsync(cancellationToken);
                // The same rule again is not a new version
                if (latest?.RuleHash == hash) return await sender.Send(new GetScannerQuery(ScannerKeys.For(scanner)), cancellationToken);
                next = (latest?.Version ?? 0) + 1;
                scanner.Name = rule.Name;
                scanner.UpdatedAt = now;
            }

            context.ScannerVersions.Add(new ScannerVersion
            {
                UserId = userId, ScannerId = scanner.ScannerId, Version = next, RuleJson = json, RuleHash = hash, Engine = Indicators.Version,
                Timeframe = rule.Timeframe, Direction = rule.Direction, CreatedAt = now,
            });
            await context.SaveChangesAsync(cancellationToken);
            return await sender.Send(new GetScannerQuery(ScannerKeys.For(scanner)), cancellationToken);
        }
    }

    /// <summary>
    /// Archives one of the person's own scanners: it is turned off and leaves their list. Its page, its versions and
    /// every signal it found stay, and an open signal of its is still followed to its outcome.
    /// </summary>
    [Authorize(Policy = PolicyNames.BudgetWrite)]
    public record ArchiveScannerCommand(string Key) : IRequest<ScannerListModel>;

    public class ArchiveScannerCommandHandler(ElysianContext context, ScannerPages pages, TimeProvider clock) : IRequestHandler<ArchiveScannerCommand, ScannerListModel>
    {
        public async Task<ScannerListModel> Handle(ArchiveScannerCommand request, CancellationToken cancellationToken)
        {
            pages.RequireAvailable();
            var userId = pages.UserId;
            if (ReadyMadeScanners.Find(request.Key) != null) throw new ConflictException(CustomWords.ReadyMade);
            var id = ScannerKeys.OwnId(request.Key) ?? throw new NotFoundException();
            var scanner = await context.Scanners.FirstOrDefaultAsync(s => s.ScannerId == id && s.UserId == userId && s.Key == null, cancellationToken)
                ?? throw new NotFoundException();
            if (scanner.ArchivedAt == null)
            {
                var now = clock.GetUtcNow();
                scanner.ArchivedAt = now;
                scanner.IsOn = false;
                scanner.UpdatedAt = now;
                await context.SaveChangesAsync(cancellationToken);
            }
            return new(true, await pages.ScannersAsync(cancellationToken), ScannerWords.Notice);
        }
    }
}
