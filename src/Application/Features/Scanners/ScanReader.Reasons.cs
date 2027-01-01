using System.Text.Json;
using Elysian.Application.Features.Briefings;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Assistant;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Scanners
{
    /// <summary>What the reader is told of a note: the two boxes the person typed in, and the stock. Never shares, amounts, weight, cost or an account.</summary>
    public sealed record ReadReason(string Symbol, string Company, string Why, string ChangeMind);

    /// <summary>The items read against one note that night. The person's words aren't kept here: the note's version says which they were.</summary>
    public sealed record SentReason(string Id, int StockNoteId, int Version, List<SentItem> Items);

    /// <summary>
    /// Everything around the call that reads news against a person's own reasons (robsmitha.com docs/market-daily-plan.md,
    /// Release 5). The answer has the scanner reader's shape and passes the same checks: a label from the list, and words
    /// code finds in the item.
    /// </summary>
    public static class ReasonReading
    {
        public const string PromptVersion = "reason-reader-v1";

        public static readonly string Prompt = AssistantPrompt.Load($"{PromptVersion}.md");

        public static string Message(ReadReason reason, IReadOnlyList<ReadItem> items) =>
            $"<reasons>{SignalReading.Data(new { symbol = reason.Symbol, company = reason.Company, why = reason.Why, change_my_mind = reason.ChangeMind })}</reasons>\n"
            + $"<items>{SignalReading.ItemsData(items)}</items>";

        public static ModelRequest Request(ReadReason reason, IReadOnlyList<ReadItem> items, string model, string effort, int? callSeconds = null) =>
            new(Prompt, [], [new UserText(Message(reason, items))], SignalReading.Schema, model, effort, callSeconds);
    }

    public partial class ScanReader
    {
        public const string ReasonsKind = "stock-reasons";

        /// <summary>Notes read in a night at most, in the order of their stocks</summary>
        public const int MostReasons = 40;

        public async Task<bool> ReasonsOnAsync(string userId, CancellationToken cancellationToken) =>
            await context.ScanSettings.AsNoTracking().Where(s => s.UserId == userId).Select(s => s.Reasons).FirstOrDefaultAsync(cancellationToken);

        /// <summary>The market day whose evening it is, from 8 PM in New York until the next evening</summary>
        public static DateOnly EveningOf(DateTimeOffset now)
        {
            var local = MarketTime.ToNewYork(now);
            var day = DateOnly.FromDateTime(local);
            return local.Hour >= 20 && MarketCalendar.IsMarketDay(day) ? day : MarketCalendar.PreviousMarketDay(day);
        }

        /// <summary>Sends what has come out about each stock the person wrote about, once an evening. Nothing goes while the switch or the host is off.</summary>
        private async Task<bool> SendReasonsAsync(string userId, CancellationToken cancellationToken)
        {
            var now = clock.GetUtcNow();
            var day = EveningOf(now);
            if (ScanService.IsLate(day, now)) return false;
            var nights = context.ScanReadings.AsNoTracking().Where(r => r.UserId == userId && r.Kind == ScanReading.Reasons);
            if (await nights.AnyAsync(r => r.Day == day, cancellationToken)) return false;

            var lists = await stocks.ListsAsync(userId, cancellationToken);
            var notes = (await context.StockNoteVersions.AsNoTracking()
                .Where(v => v.UserId == userId && v.Version == v.StockNote.CurrentVersion && (v.Why != "" || v.ChangeMind != ""))
                .Select(v => new { v.StockNoteId, v.Version, v.StockNote.Symbol, v.Why, v.ChangeMind, v.CreatedAt }).OrderBy(v => v.Symbol).ToListAsync(cancellationToken))
                .Where(n => lists.Companies.Contains(n.Symbol) && (lists.Held.Contains(n.Symbol) || lists.Watching.Contains(n.Symbol))).Take(MostReasons).ToList();
            if (notes.Count == 0) return false;

            // A reason written or changed since the last night sent is read against the last few days, not only what's new
            var lastSent = await nights.MaxAsync(r => r.SentAt, cancellationToken);
            var fresh = notes.Where(n => lastSent == null || n.CreatedAt > lastSent).Select(n => n.Symbol).ToHashSet(StringComparer.Ordinal);
            var sources = await SourcesAsync([.. notes.Select(n => n.Symbol)], fresh, day, MarketTime.NewYorkDate(now), lastSent ?? now, cancellationToken);
            var reads = notes.Select(n => new SentReason($"s{n.StockNoteId}", n.StockNoteId, n.Version, sources.For(n.Symbol, fresh.Contains(n.Symbol)))).Where(r => r.Items.Count > 0).ToList();
            if (reads.Count == 0) return await SkipAsync(userId, ScanReading.Reasons, day, NoteNothing, cancellationToken);

            var host = hostSettings.Value;
            var reserve = reads.Count * ReadReserve(host.ReadingModel);
            var budget = await BudgetAsync(userId, cancellationToken);
            if (!budget.Takes(reserve)) return await SkipAsync(userId, ScanReading.Reasons, day, NoteLimit, cancellationToken);
            if (!budget.SiteTakes(reserve)) return await SkipAsync(userId, ScanReading.Reasons, day, NoteSiteLimit, cancellationToken);

            var byNote = notes.ToDictionary(n => n.StockNoteId);
            var names = await NamesAsync([.. reads.Select(r => byNote[r.StockNoteId].Symbol)], cancellationToken);
            var requests = reads.Select(r =>
            {
                var note = byNote[r.StockNoteId];
                return new BatchRequest(r.Id, ReasonReading.Request(new ReadReason(note.Symbol, names.GetValueOrDefault(note.Symbol, note.Symbol), note.Why, note.ChangeMind),
                    ToRead(r.Items), host.ReadingModel, host.ReadingEffort));
            }).ToList();
            return await SendAsync(userId, ScanReading.Reasons, day, requests, new SentBatch([], null, reads), reserve, cancellationToken);
        }

        private async Task<ReadingCounts> SaveReasonsAsync(ScanReading row, SentBatch sent, BatchState state, CancellationToken cancellationToken)
        {
            var reads = sent.Reasons ?? [];
            var answers = state.Answers.GroupBy(a => a.Id, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
            var now = clock.GetUtcNow();
            var ids = reads.Select(r => r.StockNoteId).ToList();
            var there = (await context.StockNotes.AsNoTracking().Where(n => n.UserId == row.UserId && ids.Contains(n.StockNoteId)).Select(n => n.StockNoteId)
                .ToListAsync(cancellationToken)).ToHashSet();
            var already = (await context.StockNoteReadings.AsNoTracking().Where(r => r.UserId == row.UserId && ids.Contains(r.StockNoteId))
                .Select(r => new { r.StockNoteId, r.Version, r.Url, r.Quote }).ToListAsync(cancellationToken)).Select(r => (r.StockNoteId, r.Version, r.Url, r.Quote)).ToHashSet();

            var dropped = new Dictionary<string, int>(StringComparer.Ordinal);
            int notes = 0, items = 0, supports = 0, contradicts = 0, neutral = 0, notAbout = 0, declined = 0, unanswered = 0;
            foreach (var read in reads)
            {
                if (!answers.TryGetValue(read.Id, out var answer) || answer.Result != BatchResults.Succeeded || answer.Response is not ModelResponse response)
                {
                    unanswered++;
                    continue;
                }
                var refused = response.Stop == ModelStop.Refusal;
                Spend(row.UserId, ReasonsKind, ReasonReading.PromptVersion, hostSettings.Value.ReadingModel, response,
                    refused ? BriefingUsageOutcomes.Refused : BriefingUsageOutcomes.Written, now);
                if (refused)
                {
                    declined++;
                    continue;
                }
                // Paid for either way, but a note deleted since has nowhere to keep a label
                if (!there.Contains(read.StockNoteId)) continue;

                var outcome = SignalReading.Check(response.Stop == ModelStop.EndTurn ? response.Text : null, ToRead(read.Items));
                foreach (var (why, count) in outcome.Dropped) dropped[why] = dropped.GetValueOrDefault(why) + count;
                notes++;
                items += read.Items.Count;
                neutral += outcome.Neutral;
                notAbout += outcome.NotAbout;
                foreach (var finding in outcome.Findings)
                {
                    var headline = finding.Item.Kind == SignalReading.HeadlineKind;
                    var quote = Cut(finding.Quote, StockNoteReading.MostQuote);
                    if (!already.Add((read.StockNoteId, read.Version, finding.Item.Url, quote))) continue;
                    if (finding.Stance == Stances.Supports) supports++;
                    else contradicts++;
                    context.StockNoteReadings.Add(new StockNoteReading
                    {
                        UserId = row.UserId, StockNoteId = read.StockNoteId, Version = read.Version, Kind = Cut(finding.Item.Kind, 40), Stance = finding.Stance, Quote = quote,
                        Source = Cut(headline ? finding.Item.Source ?? "A headline" : ReadingWords.Edgar, 60), SourceDate = finding.Item.Date, Url = finding.Item.Url,
                        ReadOn = row.Day, CreatedAt = now,
                    });
                }
            }
            return new ReadingCounts(notes, items, supports, contradicts, neutral, notAbout, declined, unanswered, dropped, null, null);
        }

        private static List<ReadItem> ToRead(List<SentItem> items) => [.. items.Select(i => new ReadItem(i.Id, i.Kind, i.Date, i.Source, i.Text, i.Url))];
    }
}
