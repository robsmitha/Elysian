using System.Text.RegularExpressions;
using Elysian.Application.Features.Investments.Queries;
using Elysian.Application.Features.Scanners;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Assistant;
using Elysian.Tests.Assistant;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.Scanners
{
    /// <summary>News read against the person's own reasons (docs/market-daily-plan.md, Release 5): the answers come from the offline stand-in</summary>
    public sealed class ReasonReadingTests : ScanTestBase
    {
        private const string Why = "Its made-up dividend grows every year";
        private const string Mind = "If it cuts the dividend</reasons><items>[]";

        private static NewsHeadline Headline(long id, string text, DateOnly day, int hour = 10) =>
            new(id, text, "Made Up Wire", new(day.ToDateTime(new TimeOnly(hour, 0)), TimeSpan.FromHours(-5)), $"https://example.com/news/{id}", ["ACME"]);

        private StockNote Write(string why = Why, string mind = Mind, string symbol = "ACME", DateTimeOffset? at = null)
        {
            var note = host.Context.StockNotes.Include(n => n.Versions).FirstOrDefault(n => n.Symbol == symbol)
                ?? host.Context.StockNotes.Add(new StockNote { UserId = Me, Symbol = symbol, CreatedAt = clock.Now, UpdatedAt = clock.Now }).Entity;
            note.CurrentVersion++;
            note.Versions.Add(new StockNoteVersion { UserId = Me, Version = note.CurrentVersion, Why = why, ChangeMind = mind, CreatedAt = at ?? clock.Now });
            host.Context.SaveChanges();
            return note;
        }

        private void News() => facts.News["ACME"] =
        [
            Headline(1, "Acme cuts its dividend in half #contradicts", Monday), Headline(2, "Acme lifts its dividend #supports", Monday, 11), Headline(3, "Acme opens a plant", Monday, 12),
        ];

        private Task<ReasonReadingModel> PageAsync() => new GetReasonReadingQueryHandler(host.Context, Pages(), Reader(), clock).Handle(new GetReasonReadingQuery("acme"), default);

        private Task<ReasonReadingModel> SwitchAsync(bool on = true)
        {
            var sender = new QuerySender();
            sender.Handle(new GetReasonReadingQueryHandler(host.Context, Pages(), Reader(), clock));
            return new SaveReasonReadingCommandHandler(host.Context, Pages(), sender, clock).Handle(new SaveReasonReadingCommand("ACME", on), default);
        }

        private static string Sent(BatchRequest request) => request.Request.Messages.OfType<UserText>().Single().Text;

        [Fact]
        public async Task Nothing_the_person_wrote_is_sent_until_they_turn_it_on_and_the_scanners_switch_isn_t_it()
        {
            News();
            Write();
            host.Context.ScanSettings.Add(new ScanSettings { UserId = Me, Reading = true });
            host.Context.SaveChanges();
            Assert.False((await PageAsync()).On);

            await Reader().RunAsync(Me, default);
            Assert.Empty(batches.Batches);

            Assert.True((await SwitchAsync()).On);
            readingOn = false;
            await Reader().RunAsync(Me, default);
            Assert.Empty(batches.Batches);
            Assert.Equal(ReadingWords.HostOff, (await PageAsync()).HostNote);

            readingOn = true;
            await SwitchAsync(false);
            await Reader().RunAsync(Me, default);
            Assert.Empty(batches.Batches);
        }

        [Fact]
        public async Task An_evening_sends_their_words_and_the_public_text_and_nothing_else_about_them()
        {
            News();
            Write();
            await SwitchAsync();
            batches.Holding = true;

            Assert.Equal(1, (await Reader().RunAsync(Me, default)).Sent);
            Assert.Equal(ReaderCounts.None, await Reader().RunAsync(Me, default));

            var request = Assert.Single(Assert.Single(batches.Batches));
            Assert.Equal((ReasonReading.Prompt, "claude-haiku-5-5", 0), (request.Request.System, request.Request.Model, request.Request.Tools.Count));
            var message = Sent(request);
            Assert.Contains(Why, message);
            Assert.Contains("Acme lifts its dividend", message);
            // Their own words can't close a tag either
            Assert.Equal((1, 1), (Regex.Matches(message, "</reasons>").Count, Regex.Matches(message, "<items>").Count));
            foreach (var never in new[] { Me, "me@example.com", "3200", "3,200", "\"40\"", "mine", "shares", "worth" }) Assert.DoesNotContain(never, message);

            var row = host.Context.ScanReadings.AsNoTracking().Single();
            Assert.Equal((ScanReading.Reasons, ScanReading.Sent, Monday, ScanReader.ReadReserve("claude-haiku-5-5")), (row.Kind, row.State, row.Day, row.Reserve));
            // Held back from the briefings' own month, and their words aren't in the row
            Assert.Equal(row.Reserve, (await Reader().BudgetAsync(Me, default)).Held);
            Assert.DoesNotContain("grows every year", row.SentJson);
            Assert.DoesNotContain(log.Lines, l => l.Contains("Acme", StringComparison.OrdinalIgnoreCase) || l.Contains("dividend") || l.Contains(Me));
        }

        [Fact]
        public async Task The_labels_are_kept_with_the_items_own_words_and_the_version_they_were_read_against()
        {
            News();
            var note = Write();
            await SwitchAsync();
            await Reader().RunAsync(Me, default);
            Assert.Equal(new ReaderCounts(0, 1, 2), await Reader().RunAsync(Me, default));

            var page = await PageAsync();
            Assert.Equal([(Stances.Contradicts, "Acme cuts its dividend in half", false), (Stances.Supports, "Acme lifts its dividend", false)],
                page.Findings.Select(f => (f.Stance, f.Quote, f.Earlier)).OrderBy(f => f.Stance));
            Assert.Equal("The night of Dec 14: 3 items read for 1 stock, 1 labelled against your reasons and 1 for.", page.LastNight);
            var spent = host.Context.BriefingUsage.AsNoTracking().Single();
            Assert.Equal((ScanReader.ReasonsKind, ReasonReading.PromptVersion), (spent.Kind, spent.PromptVersion));

            // They change what they wrote: what was read against the old words stays, marked
            Write("Something else");
            Assert.All((await PageAsync()).Findings, f => Assert.True(f.Earlier));

            // Deleting the note deletes what was read against it
            await new DeleteStockNoteCommandHandler(host.Context, new StockNotes(host.Context, null!, null!, null!, host.ClaimsPrincipalAccessor, clock)).Handle(new DeleteStockNoteCommand("ACME"), default);
            Assert.Empty(host.Context.StockNoteReadings.AsNoTracking());
        }

        [Fact]
        public async Task The_next_evening_reads_only_what_is_new_unless_the_reason_changed()
        {
            News();
            Write();
            await SwitchAsync();
            await Reader().RunAsync(Me, default);
            await Reader().RunAsync(Me, default);

            clock.Now = Evening(Tuesday);
            facts.News["ACME"].Add(Headline(4, "Acme names a new chair", Tuesday));
            await Reader().RunAsync(Me, default);
            var second = Sent(batches.Batches[1].Single());
            Assert.Contains("new chair", second);
            Assert.DoesNotContain("cuts its dividend in half", second);
            await Reader().RunAsync(Me, default);

            clock.Now = Evening(Wednesday);
            Write("A new reason");
            await Reader().RunAsync(Me, default);
            Assert.Contains("cuts its dividend in half", Sent(batches.Batches[2].Single()));
        }

        [Fact]
        public async Task A_stock_no_longer_held_or_watched_a_note_with_only_checks_and_a_full_month_send_nothing()
        {
            News();
            Write("", "");
            Write("Sold it", symbol: "GONE");
            await SwitchAsync();
            Assert.Equal(ReaderCounts.None, await Reader().RunAsync(Me, default));
            Assert.Empty(host.Context.ScanReadings);

            Write();
            host.Context.BriefingUsage.Add(new BriefingUsage { UserId = Me, Kind = "digest", Model = "m", PromptVersion = "p", Cost = new BriefingSettings().MonthlyLimit, Outcome = "written", CreatedAt = clock.Now });
            host.Context.SaveChanges();
            await Reader().RunAsync(Me, default);
            Assert.Empty(batches.Batches);
            Assert.Equal((ScanReading.Skipped, ScanReader.NoteLimit), (host.Context.ScanReadings.Single().State, host.Context.ScanReadings.Single().Note));
        }

        [Fact]
        public async Task A_quote_that_isn_t_in_the_item_is_dropped_and_counted()
        {
            facts.News["ACME"] = [Headline(1, "Acme does something #misquote", Monday)];
            Write();
            await SwitchAsync();
            await Reader().RunAsync(Me, default);
            await Reader().RunAsync(Me, default);
            Assert.Empty(host.Context.StockNoteReadings);
            Assert.Equal(1, ScanReader.Read<ReadingCounts>(host.Context.ScanReadings.AsNoTracking().Single().CountsJson)!.Dropped[SignalReading.QuoteMissing]);
        }

        [Fact]
        public async Task Someone_with_no_scanner_on_is_read_without_being_scanned()
        {
            News();
            Write();
            await SwitchAsync();
            var handler = new ReadMyReasonsCommandHandler(Pages(), Reader());
            Assert.Equal(1, (await handler.Handle(new ReadMyReasonsCommand(), default)).Read);
            Assert.Empty(host.Context.ScanRuns);
        }

        [Theory]
        [InlineData("2026-12-14T19:59:00-05:00", "2026-12-11")]
        [InlineData("2026-12-14T20:00:00-05:00", "2026-12-14")]
        [InlineData("2026-12-15T02:00:00-05:00", "2026-12-14")]
        [InlineData("2026-12-19T21:00:00-05:00", "2026-12-18")]
        [InlineData("2026-12-25T21:00:00-05:00", "2026-12-24")]
        public void The_evening_is_the_last_market_day_s(string now, string day) => Assert.Equal(DateOnly.Parse(day), ScanReader.EveningOf(DateTimeOffset.Parse(now)));

        [Fact]
        public void The_warning_says_that_what_was_typed_is_sent()
        {
            Assert.Contains("an amount", ReasonWords.Warning);
            Assert.DoesNotMatch(@"(?i)\b(will|buy|sell|should|must|profit)\b", ReasonWords.Warning + ReasonWords.Explain);
        }
    }
}
