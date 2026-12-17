using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Investments.Commands;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Infrastructure.Services.Market
{
    /// <summary>
    /// Two years of daily closes, real splits and dividends from Massive (see docs/investments-data-plan.md, Phase
    /// 5). Closes are raw, as the market reported them each day, like the ones the evening close job saves from
    /// Finnhub, so both fit one column; splits are applied when a chart is drawn. Massive's bar wins over Finnhub's
    /// for the same day. Only <see cref="RunAsync"/> (the history job) calls Massive.
    /// </summary>
    public class MarketHistoryService(PlatformContext context, IMassiveClient massive, MarketApiLimiter limiter, MarketJobPacing pacing,
        TimeProvider clock) : IMarketHistory
    {
        /// <summary>A run stops starting calls after this, so runs every 10 minutes never overlap</summary>
        public static readonly TimeSpan RunFor = TimeSpan.FromMinutes(4);

        /// <summary>Massive's free plan gets a day's bars from 8:15 PM ET; asking from 8:30 leaves room</summary>
        public static readonly TimeOnly DayIsOut = new(20, 30);

        /// <summary>Symbols filled in per run: 12 ranges and their batch's splits and dividends fit 4 minutes at 4 a minute</summary>
        public const int BackfillPerRun = 12;

        public const int JobEveryMinutes = 10;
        public const int MissedDaysPerRun = 3;
        public const int MissedDaysBack = 30;
        public const int SymbolsPerCall = 50;
        public const int ActionDaysBack = 7;
        public const int ActionDaysBackWeekly = 90;
        public const int MaxPages = 5;
        public const int MaxAttempts = 5;

        /// <summary>A symbol no one has held or watched for this long is no longer kept up; its closes stay</summary>
        public static readonly TimeSpan ForgetAfter = TimeSpan.FromDays(90);
        public static readonly TimeSpan NotFoundRetry = TimeSpan.FromDays(30);

        /// <summary>The daily look at splits and dividends, marked in MarketDataCache</summary>
        public const string ActionsEndpoint = "massive-actions";

        /// <summary>
        /// Splits Massive lists that haven't happened yet, one entry a symbol, for the market briefings (Phase 6). Kept
        /// apart from MarketSplits, whose every split divides the closes before it.
        /// </summary>
        public const string AnnouncedSplitsEndpoint = "massive-splits-announced";

        /// <summary>The same split recorded by the close job (inferred) and by Massive within this many days is one split</summary>
        public const int SameSplitDays = 7;

        private DateTimeOffset deadline;
        private bool stopped;
        private string? stopReason;

        public async Task<string> RunAsync(IReadOnlyCollection<string> symbols, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            deadline = now + RunFor;
            stopped = false;
            stopReason = null;
            var today = MarketTime.NewYorkDate(now);
            var newestOut = NewestDayOut(now);
            var line = new List<string>();

            await TrackAsync(symbols, now, cancellationToken);

            // 2 and 3: the newest grouped day, then days missed
            var done = await context.MarketHistorySymbols.Where(s => s.State == MarketHistorySymbol.Done).Select(s => s.Symbol).ToListAsync(cancellationToken);
            var differed = 0;
            if (done.Count > 0)
            {
                var wanted = done.ToHashSet(StringComparer.OrdinalIgnoreCase);
                var newest = await GroupedDayAsync(newestOut, wanted, isNewest: true, cancellationToken);
                if (newest.Saved is int bars) line.Add($"grouped {newestOut:MMM d} ({bars} bars)");
                else if (newest.NotYet) line.Add($"{newestOut:MMM d} not out yet");
                differed += newest.Differed;

                var missed = await MissedDaysAsync(newestOut, cancellationToken);
                var mended = 0;
                foreach (var day in missed)
                {
                    if (stopped) break;
                    var result = await GroupedDayAsync(day, wanted, isNewest: false, cancellationToken);
                    if (result.Saved != null) mended++;
                    differed += result.Differed;
                }
                if (mended > 0) line.Add($"mended {mended} missed day(s)");

                // 4: splits and dividends, once a day once the newest day is saved
                if (!stopped && await context.MarketHistoryDays.AnyAsync(d => d.TradingDate == newestOut, cancellationToken))
                {
                    var actions = await DailyActionsAsync(done, now, today, cancellationToken);
                    if (actions != null) line.Add(actions);
                }
            }

            // 5: two years for symbols waiting
            if (!stopped)
            {
                var (filled, notFound, failed, backfillDiffered) = await BackfillAsync(now, today, cancellationToken);
                differed += backfillDiffered;
                if (filled > 0) line.Add($"backfilled {filled}");
                if (notFound > 0) line.Add($"{notFound} not on Massive");
                if (failed > 0) line.Add($"{failed} failed");
            }
            var waiting = await context.MarketHistorySymbols.CountAsync(s => s.State == MarketHistorySymbol.Waiting, cancellationToken);
            if (waiting > 0) line.Add($"{waiting} waiting");
            if (differed > 0) line.Add($"{differed} close(s) differed from Finnhub's by more than 2%");
            if (stopReason != null) line.Add(stopReason);

            return line.Count == 0 ? "Nothing to do" : string.Join("; ", line);
        }

        /// <summary>Today once its bars are out (8:30 PM ET on a weekday), otherwise the weekday before</summary>
        public static DateOnly NewestDayOut(DateTimeOffset now)
        {
            var newYork = MarketTime.ToNewYork(now);
            var today = DateOnly.FromDateTime(newYork);
            return MarketTime.IsWeekday(today) && TimeOnly.FromDateTime(newYork) >= DayIsOut ? today : MarketTime.PreviousWeekday(today);
        }

        /// <summary>The first day asked for when a symbol's history is filled in: Massive's free plan stops at exactly 2 years</summary>
        public static DateOnly BackfillFrom(DateOnly today) => today.AddYears(-2);

        /// <summary>1. New symbols wait for their two years; known ones are marked as still needed, once a day; old ones are forgotten</summary>
        private async Task TrackAsync(IReadOnlyCollection<string> symbols, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var wanted = symbols.Select(InvestmentMath.Normalize).Where(InvestmentMath.IsSymbol).Distinct().ToList();
            var known = await context.MarketHistorySymbols.Where(s => wanted.Contains(s.Symbol)).ToDictionaryAsync(s => s.Symbol, cancellationToken);
            foreach (var symbol in wanted)
            {
                if (!known.TryGetValue(symbol, out var row))
                {
                    context.MarketHistorySymbols.Add(new MarketHistorySymbol { Symbol = symbol, State = MarketHistorySymbol.Waiting, NeededAt = now });
                }
                else if (row.NeededAt < now.AddDays(-1))
                {
                    row.NeededAt = now;
                }
            }
            var forget = now - ForgetAfter;
            context.MarketHistorySymbols.RemoveRange(await context.MarketHistorySymbols.Where(s => s.NeededAt < forget).ToListAsync(cancellationToken));
            await context.SaveChangesAsync(cancellationToken);
        }

        private record GroupedResult(int? Saved, bool NotYet, int Differed);

        /// <summary>One day's bars for every symbol whose history is done, unless that day is saved already</summary>
        private async Task<GroupedResult> GroupedDayAsync(DateOnly day, HashSet<string> wanted, bool isNewest, CancellationToken cancellationToken)
        {
            if (await context.MarketHistoryDays.AnyAsync(d => d.TradingDate == day, cancellationToken)) return new(null, false, 0);
            if (!await TakeAsync(cancellationToken)) return new(null, false, 0);

            var result = await massive.GetGroupedDayAsync(day, wanted, cancellationToken);
            var now = clock.GetUtcNow();
            switch (result.Outcome)
            {
                case MassiveOutcome.NotYet when isNewest:
                    return new(null, true, 0);
                case MassiveOutcome.NotYet:
                    // A day before the newest that still isn't out had no trading (a holiday Massive answers this way)
                    context.MarketHistoryDays.Add(new MarketHistoryDay { TradingDate = day, Bars = 0, FetchedAt = now });
                    await context.SaveChangesAsync(cancellationToken);
                    return new(0, false, 0);
                case MassiveOutcome.Ok:
                    var differed = await SaveClosesAsync(result.Value!.Closes.Select(c => (c.Key, new DailyBar(day, c.Value))), now, cancellationToken);
                    // A holiday answers with no bars, and is recorded so it isn't asked for again
                    context.MarketHistoryDays.Add(new MarketHistoryDay { TradingDate = day, Bars = result.Value.Closes.Count, FetchedAt = now });
                    await context.SaveChangesAsync(cancellationToken);
                    return new(result.Value.Closes.Count, false, differed);
                default:
                    await NoteFailureAsync(result.Outcome, cancellationToken);
                    return new(null, false, 0);
            }
        }

        /// <summary>
        /// 3. Weekdays in the last 30 days, after the first day the job saved and before the newest, that weren't
        /// saved: a night the job was down mends itself. Oldest first, a few a run.
        /// </summary>
        private async Task<List<DateOnly>> MissedDaysAsync(DateOnly newestOut, CancellationToken cancellationToken)
        {
            var since = newestOut.AddDays(-MissedDaysBack);
            var saved = await context.MarketHistoryDays.Where(d => d.TradingDate >= since).Select(d => d.TradingDate).ToListAsync(cancellationToken);
            var first = await context.MarketHistoryDays.OrderBy(d => d.TradingDate).Select(d => (DateOnly?)d.TradingDate).FirstOrDefaultAsync(cancellationToken);
            if (first == null) return [];

            var missed = new List<DateOnly>();
            for (var day = (first.Value > since ? first.Value : since).AddDays(1); day < newestOut && missed.Count < MissedDaysPerRun; day = day.AddDays(1))
            {
                if (MarketTime.IsWeekday(day) && !saved.Contains(day)) missed.Add(day);
            }
            return missed;
        }

        /// <summary>
        /// 4. Once a day: new splits and dividends for every symbol whose history is done, from 7 days back (90 on
        /// Saturdays, for one Massive records late). 2 calls per 50 symbols.
        /// </summary>
        private async Task<string?> DailyActionsAsync(List<string> done, DateTimeOffset now, DateOnly today, CancellationToken cancellationToken)
        {
            var marker = await context.MarketData.FirstOrDefaultAsync(e => e.Endpoint == ActionsEndpoint && e.Key == "US", cancellationToken);
            if (marker != null && marker.FreshUntil > now) return null;

            var from = today.AddDays(today.DayOfWeek == DayOfWeek.Saturday ? -ActionDaysBackWeekly : -ActionDaysBack);
            var splits = 0;
            var dividends = 0;
            foreach (var batch in done.Order().Chunk(SymbolsPerCall))
            {
                var found = await ActionsAsync(batch, from, today, cancellationToken);
                if (found == null) return null;
                splits += found.Value.Splits;
                dividends += found.Value.Dividends;
            }

            if (marker == null)
            {
                marker = new MarketDataEntry { Endpoint = ActionsEndpoint, Key = "US", Json = "{}" };
                context.MarketData.Add(marker);
            }
            marker.FetchedAt = now;
            marker.FreshUntil = now.AddHours(20);
            await context.SaveChangesAsync(cancellationToken);
            return $"checked splits and dividends ({splits} split(s), {dividends} dividend(s))";
        }

        /// <summary>Splits and dividends for one batch of symbols, saved; null when a call couldn't be made or failed</summary>
        private async Task<(int Splits, int Dividends)?> ActionsAsync(IReadOnlyCollection<string> symbols, DateOnly from, DateOnly today,
            CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var splits = new List<CorporateSplit>();
            string? next = null;
            for (var page = 0; page < MaxPages; page++)
            {
                if (!await TakeAsync(cancellationToken)) return null;
                var result = await massive.GetSplitsAsync(symbols, from, next, cancellationToken);
                if (result.Outcome != MassiveOutcome.Ok)
                {
                    await NoteFailureAsync(result.Outcome, cancellationToken);
                    return null;
                }
                splits.AddRange(result.Value!.Items);
                next = result.Value.Next;
                if (next == null) break;
            }

            var dividends = new List<CorporateDividend>();
            next = null;
            for (var page = 0; page < MaxPages; page++)
            {
                if (!await TakeAsync(cancellationToken)) return null;
                var result = await massive.GetDividendsAsync(symbols, from, next, cancellationToken);
                if (result.Outcome != MassiveOutcome.Ok)
                {
                    await NoteFailureAsync(result.Outcome, cancellationToken);
                    return null;
                }
                dividends.AddRange(result.Value!.Items);
                next = result.Value.Next;
                if (next == null) break;
            }

            var asked = symbols.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var savedSplits = await SaveSplitsAsync([.. splits.Where(s => asked.Contains(s.Symbol) && s.Date <= today)], now, cancellationToken);
            await SaveAnnouncedSplitsAsync(symbols, [.. splits.Where(s => asked.Contains(s.Symbol) && s.Date > today)], now, cancellationToken);
            var savedDividends = await SaveDividendsAsync([.. dividends.Where(d => asked.Contains(d.Symbol))], now, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            return (savedSplits, savedDividends);
        }

        /// <summary>
        /// A split from Massive is a fact: it replaces the close job's guess for the same split (an inferred row within
        /// a week of it), so a split is never applied twice. Announced splits that haven't happened aren't saved:
        /// every close before them would be divided too soon.
        /// </summary>
        private async Task<int> SaveSplitsAsync(List<CorporateSplit> splits, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (splits.Count == 0) return 0;
            var symbols = splits.Select(s => s.Symbol).Distinct().ToList();
            var existing = await context.MarketSplits.Where(s => symbols.Contains(s.Symbol)).ToListAsync(cancellationToken);
            var added = 0;
            foreach (var split in splits.DistinctBy(s => (s.Symbol, s.Date)))
            {
                var same = existing.FirstOrDefault(s => s.Symbol == split.Symbol && s.EffectiveDate == split.Date);
                if (same == null)
                {
                    same = new MarketSplit { Symbol = split.Symbol, EffectiveDate = split.Date, DetectedAt = now };
                    context.MarketSplits.Add(same);
                    existing.Add(same);
                    added++;
                }
                same.Factor = split.Factor;
                same.Source = MarketSplit.FromMassive;

                foreach (var guess in existing.Where(s => s.Symbol == split.Symbol && s.Source == MarketSplit.Inferred && s != same
                    && Math.Abs(s.EffectiveDate.DayNumber - split.Date.DayNumber) <= SameSplitDays).ToList())
                {
                    context.MarketSplits.Remove(guess);
                    existing.Remove(guess);
                }
            }
            return added;
        }

        private sealed record SavedAnnouncement(DateOnly D, decimal F, decimal? From, decimal? To);

        private static readonly System.Text.Json.JsonSerializerOptions AnnouncedJson = new(System.Text.Json.JsonSerializerDefaults.Web);

        /// <summary>
        /// Each asked symbol's splits still to come, as Massive lists them now: a cancelled one drops off, and a symbol
        /// with none has no entry
        /// </summary>
        private async Task SaveAnnouncedSplitsAsync(IReadOnlyCollection<string> symbols, List<CorporateSplit> coming, DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            var keys = symbols.Select(InvestmentMath.Normalize).Distinct().ToList();
            var existing = await context.MarketData.Where(e => e.Endpoint == AnnouncedSplitsEndpoint && keys.Contains(e.Key))
                .ToDictionaryAsync(e => e.Key, cancellationToken);
            foreach (var symbol in keys)
            {
                var theirs = coming.Where(s => string.Equals(s.Symbol, symbol, StringComparison.OrdinalIgnoreCase)).DistinctBy(s => s.Date)
                    .OrderBy(s => s.Date).Select(s => new SavedAnnouncement(s.Date, s.Factor, s.From, s.To)).ToList();
                existing.TryGetValue(symbol, out var entry);
                if (theirs.Count == 0)
                {
                    if (entry != null) context.MarketData.Remove(entry);
                    continue;
                }
                if (entry == null)
                {
                    entry = new MarketDataEntry { Endpoint = AnnouncedSplitsEndpoint, Key = symbol };
                    context.MarketData.Add(entry);
                }
                entry.Json = System.Text.Json.JsonSerializer.Serialize(theirs, AnnouncedJson);
                entry.FetchedAt = now;
                entry.FreshUntil = now.AddDays(2);
            }
        }

        private async Task<int> SaveDividendsAsync(List<CorporateDividend> dividends, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (dividends.Count == 0) return 0;
            var ids = dividends.Select(d => d.Id).Distinct().ToList();
            var existing = await context.MarketDividends.Where(d => ids.Contains(d.Id)).ToDictionaryAsync(d => d.Id, cancellationToken);
            var added = 0;
            foreach (var d in dividends.DistinctBy(d => d.Id))
            {
                if (!existing.TryGetValue(d.Id, out var row))
                {
                    row = new MarketDividend { Id = d.Id };
                    context.MarketDividends.Add(row);
                    existing[d.Id] = row;
                    added++;
                }
                row.Symbol = d.Symbol;
                row.ExDividendDate = d.ExDividendDate;
                row.PayDate = d.PayDate;
                row.RecordDate = d.RecordDate;
                row.DeclarationDate = d.DeclarationDate;
                row.CashAmount = d.CashAmount;
                row.Currency = d.Currency;
                row.Frequency = d.Frequency;
                row.DistributionType = d.DistributionType;
                row.SavedAt = now;
            }
            return added;
        }

        /// <summary>
        /// 5. Symbols waiting for their two years, SPY first, then in the order they were needed. The batch's splits
        /// and dividends come first, so a symbol is only marked done with its splits saved and its chart is never
        /// drawn with a split's jump in it.
        /// </summary>
        private async Task<(int Filled, int NotFound, int Failed, int Differed)> BackfillAsync(DateTimeOffset now, DateOnly today, CancellationToken cancellationToken)
        {
            var queue = await QueueAsync(now, cancellationToken);
            var batch = queue.Take(BackfillPerRun).ToList();
            if (batch.Count == 0) return (0, 0, 0, 0);

            var from = BackfillFrom(today);
            if (await ActionsAsync([.. batch.Select(s => s.Symbol)], from, today, cancellationToken) == null) return (0, 0, 0, 0);

            var newestOut = NewestDayOut(clock.GetUtcNow());
            int filled = 0, notFound = 0, failed = 0, differed = 0;
            foreach (var row in batch)
            {
                if (!await TakeAsync(cancellationToken)) break;
                var (outcome, different) = await FillAsync(row, from, today, newestOut, cancellationToken);
                switch (outcome)
                {
                    case MarketHistorySymbol.Done:
                        filled++;
                        differed += different;
                        break;
                    case MarketHistorySymbol.NotFound:
                        notFound++;
                        break;
                    case MarketHistorySymbol.Failed:
                        failed++;
                        break;
                }
                await context.SaveChangesAsync(cancellationToken);
                if (stopped) break;
            }
            return (filled, notFound, failed, differed);
        }

        /// <summary>
        /// One symbol's two years from Massive, the call already taken. Returns done, not-found or failed (this try
        /// failed; the row says when to try again), or null when Massive refused and the run stops.
        /// </summary>
        private async Task<(string? Outcome, int Differed)> FillAsync(MarketHistorySymbol row, DateOnly from, DateOnly today, DateOnly newestOut,
            CancellationToken cancellationToken)
        {
            var result = await massive.GetDailyBarsAsync(row.Symbol, from, today, cancellationToken);
            var at = clock.GetUtcNow();
            switch (result.Outcome)
            {
                case MassiveOutcome.Ok when result.Value!.Bars.Count > 0:
                    // A bar for a day that isn't out yet would be a partial day's; the grouped day saves it tonight
                    var differed = await SaveClosesAsync(result.Value.Bars.Where(b => b.Date <= newestOut).Select(b => (row.Symbol, b)), at, cancellationToken);
                    row.State = MarketHistorySymbol.Done;
                    row.BackfilledFrom = from;
                    row.BackfilledAt = at;
                    row.Attempts = 0;
                    row.NextTryAt = null;
                    return (MarketHistorySymbol.Done, differed);
                case MassiveOutcome.Ok or MassiveOutcome.NotFound:
                    // No bars and a 200, or a 404: Massive doesn't have it (a mutual fund). Asked again in 30 days.
                    row.State = MarketHistorySymbol.NotFound;
                    row.Attempts = 0;
                    row.NextTryAt = at + NotFoundRetry;
                    return (MarketHistorySymbol.NotFound, 0);
                case MassiveOutcome.Failed or MassiveOutcome.NotYet:
                    row.Attempts++;
                    if (row.Attempts >= MaxAttempts)
                    {
                        row.State = MarketHistorySymbol.Failed;
                        row.NextTryAt = at + NotFoundRetry;
                    }
                    else
                    {
                        row.NextTryAt = at + TimeSpan.FromHours(Math.Pow(2, row.Attempts - 1));
                    }
                    return (MarketHistorySymbol.Failed, 0);
                default:
                    await NoteFailureAsync(result.Outcome, cancellationToken);
                    return (null, 0);
            }
        }

        /// <summary>False when another instance saved the same row first; what it saved is read instead</summary>
        private async Task<bool> SavedAsync(CancellationToken cancellationToken)
        {
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateException)
            {
                context.ChangeTracker.Clear();
                return false;
            }
        }

        /// <summary>How long a question waits for Massive's calls before leaving a symbol's history to the job</summary>
        public static readonly TimeSpan FillNowWithin = TimeSpan.FromSeconds(8);

        public async Task<SymbolHistory> FillNowAsync(string symbol, DateOnly today, CancellationToken cancellationToken)
        {
            var wanted = InvestmentMath.Normalize(symbol);
            var now = clock.GetUtcNow();
            var row = await context.MarketHistorySymbols.FirstOrDefaultAsync(s => s.Symbol == wanted, cancellationToken);
            if (row == null)
            {
                row = new MarketHistorySymbol { Symbol = wanted, State = MarketHistorySymbol.Waiting, NeededAt = now };
                context.MarketHistorySymbols.Add(row);
            }
            else if (row.NeededAt < now.AddDays(-1))
            {
                row.NeededAt = now;
            }
            if (!await SavedAsync(cancellationToken)) return await GetAsync(wanted, true, today, cancellationToken);

            var due = (row.State == MarketHistorySymbol.Waiting && (row.NextTryAt == null || row.NextTryAt <= now))
                || ((row.State == MarketHistorySymbol.NotFound || row.State == MarketHistorySymbol.Failed) && row.NextTryAt <= now);
            if (!due) return await GetAsync(wanted, true, today, cancellationToken);

            deadline = now + FillNowWithin;
            stopped = false;
            caller = MarketCaller.Page;
            try
            {
                var from = BackfillFrom(today);
                // Splits first, as the job does, so no close is read before its split is known
                if (await ActionsAsync([wanted], from, today, cancellationToken) != null && await TakeAsync(cancellationToken))
                {
                    await FillAsync(row, from, today, NewestDayOut(clock.GetUtcNow()), cancellationToken);
                    await SavedAsync(cancellationToken);
                }
            }
            catch (DbUpdateException)
            {
                // The job, or another question, saved the same symbol's closes at the same time: theirs are read
                context.ChangeTracker.Clear();
            }
            finally
            {
                caller = MarketCaller.Job;
            }
            var history = await GetAsync(wanted, true, today, cancellationToken);
            // Massive's minute was used up: asking again in a minute tries again, rather than waiting for the job
            return stopped && history.State == HistoryStates.Loading ? history with { ReadyInMinutes = 1 } : history;
        }

        /// <summary>Symbols due a backfill, in the order they'll get it: SPY first (every page compares with it), then by when they were needed</summary>
        private async Task<List<MarketHistorySymbol>> QueueAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var due = await context.MarketHistorySymbols
                .Where(s => (s.State == MarketHistorySymbol.Waiting && (s.NextTryAt == null || s.NextTryAt <= now))
                    || ((s.State == MarketHistorySymbol.NotFound || s.State == MarketHistorySymbol.Failed) && s.NextTryAt <= now))
                .ToListAsync(cancellationToken);
            return [.. due.OrderBy(s => s.Symbol == InvestmentMath.MarketSymbol ? 0 : 1).ThenBy(s => s.NeededAt).ThenBy(s => s.Symbol)];
        }

        /// <summary>
        /// Saves raw closes as Massive's, replacing Finnhub's for the same day. A Finnhub close more than 2% off
        /// Massive's that isn't a split's ratio is counted for the log; Massive's is kept either way.
        /// </summary>
        /// <returns>How many differed</returns>
        private async Task<int> SaveClosesAsync(IEnumerable<(string Symbol, DailyBar Bar)> bars, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var list = bars.Select(b => (Symbol: InvestmentMath.Normalize(b.Symbol), b.Bar)).ToList();
            if (list.Count == 0) return 0;
            var symbols = list.Select(b => b.Symbol).Distinct().ToList();
            var first = list.Min(b => b.Bar.Date);
            var last = list.Max(b => b.Bar.Date);
            var existing = await context.MarketCloses.Where(c => symbols.Contains(c.Symbol) && c.TradingDate >= first && c.TradingDate <= last)
                .ToDictionaryAsync(c => (c.Symbol, c.TradingDate), cancellationToken);

            var differed = 0;
            foreach (var (symbol, bar) in list)
            {
                if (existing.TryGetValue((symbol, bar.Date), out var close))
                {
                    if (close.Source != MarketClose.FromMassive && close.Close > 0 && Math.Abs(bar.Close / close.Close - 1) > 0.02m
                        && SaveMarketClosesCommandHandler.SplitRatio(close.Close / bar.Close) == null)
                    {
                        differed++;
                    }
                    if (close.Source == MarketClose.FromMassive && close.Close == bar.Close) continue;
                    close.Close = bar.Close;
                    close.Source = MarketClose.FromMassive;
                    close.SavedAt = now;
                }
                else
                {
                    close = new MarketClose { Symbol = symbol, TradingDate = bar.Date, Close = bar.Close, Source = MarketClose.FromMassive, SavedAt = now };
                    context.MarketCloses.Add(close);
                    existing[(symbol, bar.Date)] = close;
                }
            }
            await context.SaveChangesAsync(cancellationToken);
            return differed;
        }

        /// <summary>
        /// One of Massive's 4 calls a minute, waiting for room until the run's time is up. False stops the run's calls.
        /// </summary>
        private async Task<bool> TakeAsync(CancellationToken cancellationToken)
        {
            while (!stopped)
            {
                if (clock.GetUtcNow() >= deadline)
                {
                    stopped = true;
                    break;
                }
                if (await limiter.TakeAsync(MarketProvider.Massive, 1, caller, cancellationToken) == 1) return true;
                var wait = await limiter.TimeUntilRoomAsync(MarketProvider.Massive, caller, cancellationToken);
                if (clock.GetUtcNow() + wait >= deadline)
                {
                    stopped = true;
                    break;
                }
                await pacing.WaitAsync(wait, cancellationToken);
            }
            return false;
        }

        /// <summary>The job's, except while a question fills a symbol now</summary>
        private MarketCaller caller = MarketCaller.Job;

        /// <summary>A 429 blocks Massive for a minute (it sends no Retry-After); a refused key stops the run</summary>
        private async Task NoteFailureAsync(MassiveOutcome outcome, CancellationToken cancellationToken)
        {
            if (outcome == MassiveOutcome.RateLimited)
            {
                await limiter.BlockAsync(MarketProvider.Massive, TimeSpan.FromMinutes(1), cancellationToken);
                stopReason ??= "Massive said too many calls";
                stopped = true;
            }
            else if (outcome == MassiveOutcome.Refused)
            {
                stopReason ??= "Massive refused the key";
                stopped = true;
            }
        }

        public async Task<IReadOnlyList<CorporateDividend>> GetDividendsForAsync(IReadOnlyCollection<string> symbols, DateOnly exFrom,
            CancellationToken cancellationToken)
        {
            var wanted = symbols.Select(InvestmentMath.Normalize).Distinct().ToList();
            if (wanted.Count == 0) return [];
            var rows = await context.MarketDividends.AsNoTracking()
                .Where(d => wanted.Contains(d.Symbol) && d.ExDividendDate >= exFrom)
                .OrderBy(d => d.ExDividendDate).ThenBy(d => d.Symbol)
                .ToListAsync(cancellationToken);
            return [.. rows.Select(d => new CorporateDividend(d.Id, d.Symbol, d.ExDividendDate, d.PayDate, d.RecordDate, d.DeclarationDate,
                d.CashAmount, d.Currency, d.Frequency, d.DistributionType))];
        }

        public async Task<IReadOnlyList<(DateOnly ExDate, decimal Amount)>> GetDividendsAsync(string symbol, DateOnly after, DateOnly through,
            CancellationToken cancellationToken)
        {
            var wanted = InvestmentMath.Normalize(symbol);
            var rows = await context.MarketDividends.AsNoTracking()
                .Where(d => d.Symbol == wanted && d.ExDividendDate > after && d.ExDividendDate <= through && d.Currency == "USD")
                .OrderBy(d => d.ExDividendDate).Select(d => new { d.ExDividendDate, d.CashAmount }).ToListAsync(cancellationToken);
            return [.. rows.Select(d => (d.ExDividendDate, d.CashAmount))];
        }

        public async Task<SymbolHistory> GetAsync(string symbol, bool tracked, DateOnly today, CancellationToken cancellationToken)
        {
            var wanted = InvestmentMath.Normalize(symbol);
            var row = await context.MarketHistorySymbols.AsNoTracking().FirstOrDefaultAsync(s => s.Symbol == wanted, cancellationToken);
            var dividends = await context.MarketDividends.AsNoTracking().Where(d => d.Symbol == wanted)
                .OrderBy(d => d.ExDividendDate).ToListAsync(cancellationToken);
            var last = dividends.LastOrDefault(d => d.ExDividendDate <= today);
            var next = dividends.FirstOrDefault(d => d.ExDividendDate > today);

            string state;
            int? minutes = null;
            switch (row?.State)
            {
                case MarketHistorySymbol.Done:
                    state = HistoryStates.Ready;
                    break;
                case MarketHistorySymbol.NotFound:
                    state = HistoryStates.NotOnMassive;
                    break;
                case MarketHistorySymbol.Failed:
                    state = HistoryStates.Unavailable;
                    break;
                case null when !tracked:
                    state = HistoryStates.NotTracked;
                    break;
                default:
                    state = HistoryStates.Loading;
                    minutes = await ReadyInMinutesAsync(row, clock.GetUtcNow(), cancellationToken);
                    break;
            }
            return new SymbolHistory(state, minutes, Dividend(last), Dividend(next));
        }

        /// <summary>
        /// Roughly how long until a waiting symbol is filled in: its place in the queue, 12 a run every 10 minutes. A
        /// symbol not tracked yet joins at the back on the next run.
        /// </summary>
        private async Task<int> ReadyInMinutesAsync(MarketHistorySymbol? row, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var queue = await QueueAsync(now, cancellationToken);
            var place = row == null ? queue.Count : queue.FindIndex(s => s.Symbol == row.Symbol);
            var minutes = (Math.Max(place, 0) / BackfillPerRun + 1) * JobEveryMinutes;
            if (row?.NextTryAt is DateTimeOffset retry && retry > now) minutes = Math.Max(minutes, (int)Math.Ceiling((retry - now).TotalMinutes) + JobEveryMinutes);
            return minutes;
        }

        private static CorporateDividend? Dividend(MarketDividend? d) => d == null ? null
            : new CorporateDividend(d.Id, d.Symbol, d.ExDividendDate, d.PayDate, d.RecordDate, d.DeclarationDate, d.CashAmount, d.Currency, d.Frequency,
                d.DistributionType);
    }
}
