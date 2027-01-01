using System.Text.Json;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Briefings.Queries;
using Elysian.Application.Features.Investments;
using Elysian.Application.Features.Scanners.Engine;
using Elysian.Application.Features.Sites;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Briefings
{
    /// <summary>How a briefing's facts are gathered: as the person, through the sender given</summary>
    public delegate Task<BriefingFacts> GatherFacts(GetBriefingFactsQuery query, CancellationToken cancellationToken);

    /// <summary>
    /// Builds a person's briefing from saved data, decides whether it is emailed, has the assistant write its short text
    /// (Phase 3; without a writer, code writes it all), renders the email once and saves it on the row; and, when a
    /// briefing is delivered, records what it told. Shared by the sweep and the preview.
    /// </summary>
    public class BriefingBuilder(ElysianContext context, ITenantSettings<BriefingsSettings> settings, BriefingWriter? writer = null)
    {
        public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

        /// <summary>A digest never reaches back further than this, however long since the last one</summary>
        public const int MostDaysCovered = 7;

        public static string Serialize(BriefingContent content) => JsonSerializer.Serialize(content, Json);

        public static BriefingContent? Deserialize(string? json) =>
            string.IsNullOrEmpty(json) ? null : JsonSerializer.Deserialize<BriefingContent>(json, Json);

        /// <summary>The address in the form it is confirmed and compared in</summary>
        public static string? Normalize(string? email) => string.IsNullOrWhiteSpace(email) ? null : email.Trim().ToLowerInvariant();

        /// <summary>The last digest that reached the person before <paramref name="before"/></summary>
        public Task<Briefing?> LastDeliveredAsync(string userId, DateTimeOffset before, CancellationToken cancellationToken) =>
            context.Briefings.AsNoTracking()
                .Where(b => b.UserId == userId && b.Kind == BriefingKinds.Digest && (b.State == BriefingStates.Sent || b.State == BriefingStates.OnPage)
                    && b.DueAt < before)
                .OrderByDescending(b => b.DueAt)
                .FirstOrDefaultAsync(cancellationToken);

        /// <summary>
        /// Builds the briefing into <paramref name="row"/>: Ready with its content (and its email, when it goes by email),
        /// or Skipped when there's nothing worth sending. A digest covers from the last one delivered; a preview the same,
        /// up to now, and is never emailed.
        /// </summary>
        /// <param name="dueAt">The digest's time, or the preview's own</param>
        /// <param name="writeBy">When the assistant's writing must be over, so the build ends inside its own limit; none, its own limit only</param>
        public async Task BuildAsync(Briefing row, BriefingSettings person, User user, DateOnly today, DateTimeOffset dueAt, DateTimeOffset now,
            GatherFacts gather, CancellationToken cancellationToken, DateTimeOffset? writeBy = null)
        {
            var preview = row.Kind == BriefingKinds.Preview;
            var last = await LastDeliveredAsync(person.UserId, dueAt, cancellationToken);
            // Nothing delivered yet: from where the first one that didn't arrive started, so its events come again
            var unsent = last == null ? await FirstBuiltAsync(person.UserId, dueAt, cancellationToken) : null;
            var coversFrom = CoversFrom(last?.CoversTo ?? unsent?.CoversFrom, today, person.SendAt);
            var since = MarketTime.NewYorkDate(coversFrom);
            var firstOfWeek = last == null || MarketTime.NewYorkDate(last.DueAt) < BriefingSchedule.WeekStart(today);
            var muted = await context.BriefingMutes.AsNoTracking().Where(m => m.UserId == person.UserId)
                .Select(m => m.Section + ":" + m.Symbol).ToListAsync(cancellationToken);
            var rules = BriefingRules.From(person, muted);

            var facts = await gather(new GetBriefingFactsQuery(today, since, [.. rules.Sections], firstOfWeek), cancellationToken);
            var told = await LedgerAsync(person.UserId, cancellationToken);
            var lines = await WithCorrectionsAsync(BriefingEvents.Find(facts, rules, since, told), cancellationToken);

            var compose = new ComposeContext(row.Kind, today, coversFrom, dueAt, now, rules, person.Length, firstOfWeek,
                last == null ? null : MarketTime.NewYorkDate(last.DueAt), preview || person.NothingNewLine);
            // Topic updates waiting for a digest go in the next one, once, and are a reason to send one
            var topics = await TopicUpdatesAsync(person.UserId, now, cancellationToken);
            // So are new scanner signals; one that only closed waits for a digest that's going
            var signals = BriefingSignals.Block(facts.Signals, facts.Investments, rules, since, told);
            if (signals != null) signals = await WithoutEmailedAsync(signals, person, user, now, cancellationToken);
            // And a check of their own that was met, or a day to look again
            var reasons = BriefingOwnReasons.Block(facts.Reasons, rules, today, told);
            var content = BriefingComposer.Compose(facts, lines, compose, always: preview || topics.Count > 0 || signals?.New.Count > 0 || reasons != null);
            if (content != null) content = WithBlocks(content, topics, signals, reasons);
            // Alerts held back since the last digest are noted once, in the next digest that goes
            if (content != null && await HeldAlertsNoteAsync(person.UserId, coversFrom, dueAt, cancellationToken) is string held)
            {
                content = content with { Notes = [.. content.Notes, held] };
            }

            row.BuiltAt = now;
            row.CoversFrom = coversFrom;
            row.CoversTo = dueAt;
            if (content == null)
            {
                row.State = BriefingStates.Skipped;
                row.Reason = BriefingReasons.NothingNew;
                return;
            }

            var (toEmail, reason) = preview ? (false, BriefingReasons.PageOnly) : await EmailDecisionAsync(person, user, cancellationToken);

            // The assistant's short text, checked; or code's, with why
            if (writer != null) content = await writer.WriteAsync(content, row, person, writeBy ?? DateTimeOffset.MaxValue, cancellationToken);
            // A limit reached is said once a month, in one line of the next email
            var month = BriefingWriter.MonthKey(today);
            var tellLimit = toEmail && (content.WritingNote is BriefingWritingNotes.Limit or BriefingWritingNotes.SiteLimit) && person.LimitToldMonth != month;
            if (tellLimit) content = content with { Notes = [.. content.Notes, LimitLine(content.WritingNote!, person.MonthlyLimit, today)] };

            row.Content = Serialize(content);
            row.Subject = Clip(content.Subject, 300);
            row.Preview = Clip(content.Preview, 300);
            row.ItemCount = content.Items.Count;
            row.EmailItemCount = toEmail ? content.EmailCount : 0;
            row.ToEmail = toEmail;
            row.Reason = reason;
            if (toEmail)
            {
                var token = BriefingTokens.NewStopToken();
                var site = await SiteAsync(cancellationToken) ?? throw new InvalidOperationException("No site address.");
                var email = BriefingEmail.Render(content, row.PublicId, site, token, person.ShowAmounts);
                row.HtmlBody = email.Html;
                row.TextBody = email.Text;
                row.EmailHeaders = JsonSerializer.Serialize(email.Headers, Json);
                context.BriefingStopTokens.Add(new BriefingStopToken
                {
                    UserId = person.UserId,
                    Kind = BriefingKinds.Digest,
                    TokenHash = BriefingTokens.HashStopToken(token),
                    CreatedAt = now,
                });
            }
            // Last, so a build that fails before here tells it again next time
            if (tellLimit) person.LimitToldMonth = month;
            row.State = BriefingStates.Ready;
        }

        /// <summary>
        /// The digest's signals for someone who gets the scanner email: none while that email is still to come, and what it
        /// couldn't bring otherwise. What it did bring is told already, so it isn't in the block to begin with.
        /// </summary>
        private async Task<SignalsBlockModel?> WithoutEmailedAsync(SignalsBlockModel signals, BriefingSettings person, User user, DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            if (!person.ScansOn || !(await EmailDecisionAsync(person, user, cancellationToken, BriefingKinds.Scan)).ToEmail) return signals;
            var night = await LastScanAsync(person.UserId, cancellationToken);
            if (night != null && now <= BriefingScans.SendBy(night.TradingDate))
            {
                var period = BriefingScans.Period(night.TradingDate);
                var state = await context.Briefings.AsNoTracking()
                    .Where(b => b.UserId == person.UserId && b.Kind == BriefingKinds.Scan && b.Period == period).Select(b => b.State).FirstOrDefaultAsync(cancellationToken);
                if (state is null or BriefingStates.Building or BriefingStates.Ready or BriefingStates.Sending) return null;
            }
            // A scan part way through has saved some of its signals: they're told together, in the email, once it's done
            return signals.Note == null ? signals : new SignalsBlockModel { Note = BriefingSignals.UnfinishedEmailed };
        }

        /// <summary>The newest night whose scan has finished for the person</summary>
        public Task<ScanRun?> LastScanAsync(string userId, CancellationToken cancellationToken) =>
            context.ScanRuns.AsNoTracking().Where(r => r.UserId == userId && r.Timeframe == ScanRuleFormat.Day && r.FinishedAt != null)
                .OrderByDescending(r => r.TradingDate).FirstOrDefaultAsync(cancellationToken);

        /// <summary>
        /// Builds the night's scanner briefing into <paramref name="row"/>, as the email it goes as; or Skipped when no
        /// scanner ran and no signal is being followed. Only for someone it can be emailed to.
        /// </summary>
        public async Task BuildScanAsync(Briefing row, BriefingSettings person, DateOnly day, DateTimeOffset now,
            Func<GetScanBriefingFactsQuery, CancellationToken, Task<ScanBriefingFacts?>> gather, CancellationToken cancellationToken)
        {
            var facts = await gather(new GetScanBriefingFactsQuery(day), cancellationToken);
            var last = await context.Briefings.AsNoTracking()
                .Where(b => b.UserId == person.UserId && b.Kind == BriefingKinds.Scan && b.State == BriefingStates.Sent && b.BriefingId != row.BriefingId)
                .OrderByDescending(b => b.Period).Select(b => b.Period).FirstOrDefaultAsync(cancellationToken);
            var muted = (await context.BriefingMutes.AsNoTracking().Where(m => m.UserId == person.UserId)
                .Select(m => m.Section + ":" + m.Symbol).ToListAsync(cancellationToken)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var content = facts == null ? null : BriefingScans.Compose(facts, await LedgerAsync(person.UserId, cancellationToken),
                last == null ? null : DateOnly.ParseExact(last, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), muted, row.DueAt, now);

            row.BuiltAt = now;
            if (content == null)
            {
                row.State = BriefingStates.Skipped;
                row.Reason = BriefingReasons.NothingNew;
                return;
            }
            var site = await SiteAsync(cancellationToken) ?? throw new InvalidOperationException("No site address.");
            var token = BriefingTokens.NewStopToken();
            var email = BriefingEmail.RenderScan(content, site, token);
            row.CoversFrom = content.CoversFrom;
            row.CoversTo = content.CoversTo;
            row.Content = Serialize(content);
            row.Subject = Clip(content.Subject, 300);
            row.Preview = Clip(content.Preview, 300);
            row.ItemCount = content.Scan!.New.Count + content.Scan.MoreNew;
            row.EmailItemCount = content.Scan.New.Count;
            row.ToEmail = true;
            row.HtmlBody = email.Html;
            row.TextBody = email.Text;
            row.EmailHeaders = JsonSerializer.Serialize(email.Headers, Json);
            context.BriefingStopTokens.Add(new BriefingStopToken
            {
                UserId = person.UserId,
                Kind = BriefingKinds.Scan,
                TokenHash = BriefingTokens.HashStopToken(token),
                CreatedAt = now,
            });
            row.State = BriefingStates.Ready;
        }

        /// <summary>How long a topic's update waits for a digest to carry it</summary>
        public const int TopicCarryDays = 14;

        /// <summary>
        /// Topic runs with something new that weren't emailed on their own (for the digest, or their own email couldn't go
        /// in time) and no digest has carried yet. "Run now" runs were seen on the page, so they aren't carried.
        /// </summary>
        public async Task<List<TopicCarryModel>> TopicUpdatesAsync(string userId, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var from = now.AddDays(-TopicCarryDays);
            var rows = await context.Briefings.AsNoTracking()
                .Where(b => b.UserId == userId && b.Kind == BriefingKinds.Topic && b.ItemCount > 0 && b.BuiltAt >= from && !b.Period.Contains("T")
                    && ((b.State == BriefingStates.Ready && !b.ToEmail) || b.State == BriefingStates.OnPage || b.State == BriefingStates.Late))
                .OrderBy(b => b.DueAt).ThenBy(b => b.BriefingId)
                .ToListAsync(cancellationToken);
            if (rows.Count == 0) return [];
            var keys = rows.Select(r => new TopicCarryModel { Id = r.PublicId }.Key).ToList();
            var carried = (await context.BriefingSent.AsNoTracking().Where(s => s.UserId == userId && keys.Contains(s.EventKey))
                .Select(s => s.EventKey).ToListAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
            var updates = new List<TopicCarryModel>();
            foreach (var row in rows)
            {
                if (Deserialize(row.Content)?.Topic is not { } run || run.NewCount == 0) continue;
                var update = new TopicCarryModel { Id = row.PublicId };
                if (carried.Contains(update.Key)) continue;
                var lines = run.Items.Where(i => i.Mark != TopicMarks.Same).Take(TopicCarryModel.MostLines)
                    .Select(i => $"{TopicMarks.Word(i.Mark)}: {i.Text}").ToList();
                updates.Add(update with
                {
                    TopicId = run.TopicId,
                    Title = run.Title,
                    NewCount = run.NewCount,
                    Date = MarketTime.NewYorkDate(row.DueAt),
                    Lines = lines,
                    More = run.Items.Count - lines.Count,
                    WebUsed = run.WebUsed,
                });
            }
            return updates;
        }

        /// <summary>The digest with its topic updates: they count in its subject, and a digest with nothing else says so</summary>
        public static BriefingContent WithTopics(BriefingContent content, List<TopicCarryModel> topics) => WithBlocks(content, topics, null);

        /// <summary>The digest with the blocks beside its items: topic updates, scanner signals and the person's own checks, each counted in its subject</summary>
        public static BriefingContent WithBlocks(BriefingContent content, List<TopicCarryModel> topics, SignalsBlockModel? signals, ReasonsBlockModel? reasons = null)
        {
            content = content with { TopicUpdates = topics, Signals = signals, Reasons = reasons };
            var parts = new List<string>();
            if (topics.Count > 0) parts.Add(BriefingText.Plural(topics.Count, "topic update", "topic updates"));
            if (signals is { Count: > 0 }) parts.Add(BriefingText.Plural(signals.Count, "scanner signal", "scanner signals"));
            if (reasons != null) parts.Add(BriefingText.Plural(reasons.Items.Count, "check of yours", "checks of yours"));
            if (parts.Count == 0) return content;
            var count = BriefingText.And(parts);
            return content.Items.Count == 0
                ? content with
                {
                    Subject = $"Market briefing · {BriefingComposer.SubjectDay(content.Date)} · {count}",
                    Preview = $"Nothing new in your stocks. {BriefingText.Capital(count)} inside.",
                }
                : content with { Subject = BriefingComposer.Subject(content.Date, content.Items.Count + topics.Count + (signals?.Count ?? 0) + (reasons?.Items.Count ?? 0)) };
        }

        /// <summary>"1 alert was held back since your last digest …": alerts past the day's most, or a second about a stock</summary>
        private async Task<string?> HeldAlertsNoteAsync(string userId, DateTimeOffset from, DateTimeOffset to, CancellationToken cancellationToken)
        {
            var reasons = await context.Briefings.AsNoTracking()
                .Where(b => b.UserId == userId && b.Kind == BriefingKinds.Alert && b.State == BriefingStates.Skipped
                    && (b.Reason == BriefingReasons.AlertCap || b.Reason == BriefingReasons.SameStock) && b.CreatedAt >= from && b.CreatedAt < to)
                .Select(b => b.Reason).ToListAsync(cancellationToken);
            return BriefingAlerts.DigestNote(reasons.Count(r => r == BriefingReasons.AlertCap), reasons.Count(r => r == BriefingReasons.SameStock));
        }

        /// <summary>The one line an email gives when a limit stops the assistant's writing for the rest of the month</summary>
        public static string LimitLine(string note, decimal limit, DateOnly today)
        {
            var next = new DateOnly(today.Year, today.Month, 1).AddMonths(1);
            var until = $"{BriefingText.Month(next)} 1";
            return note == BriefingWritingNotes.SiteLimit
                ? $"This site's monthly limit for the assistant's writing is reached, so digests are written by code until {until}."
                : $"Your {BriefingText.Dollars(limit)} monthly limit for the assistant's writing is reached, so digests are written by code until {until}. You can change it on the Briefings page.";
        }

        /// <summary>
        /// From where the last digest delivered stopped, but no more than a week back. With none, since the previous
        /// market day's digest time, so Monday's first covers from Friday's.
        /// </summary>
        public static DateTimeOffset CoversFrom(DateTimeOffset? lastCoveredTo, DateOnly today, TimeOnly sendAt)
        {
            var earliest = BriefingSchedule.At(today.AddDays(-MostDaysCovered), sendAt);
            var from = lastCoveredTo ?? BriefingSchedule.At(MarketCalendar.PreviousMarketDay(today), sendAt);
            return from < earliest ? earliest : from;
        }

        /// <summary>The person's first digest that was built, delivered or not</summary>
        private Task<Briefing?> FirstBuiltAsync(string userId, DateTimeOffset before, CancellationToken cancellationToken) =>
            context.Briefings.AsNoTracking()
                .Where(b => b.UserId == userId && b.Kind == BriefingKinds.Digest && b.BuiltAt != null && b.DueAt < before)
                .OrderBy(b => b.DueAt)
                .FirstOrDefaultAsync(cancellationToken);

        /// <summary>Whether a digest (or an alert) made now would be emailed, and if not, why</summary>
        public async Task<(bool ToEmail, string? Reason)> EmailDecisionAsync(BriefingSettings person, User user, CancellationToken cancellationToken,
            string kind = BriefingKinds.Digest)
        {
            var off = kind switch
            {
                BriefingKinds.Alert => !person.AlertsOn,
                BriefingKinds.Scan => !person.ScansOn,
                // A topic with its own email: the topic's own choice is its switch
                BriefingKinds.Topic => false,
                _ => !person.EmailOn,
            };
            if (off)
            {
                return (false, kind is BriefingKinds.Alert or BriefingKinds.Scan ? BriefingReasons.TurnedOff : BriefingReasons.PageOnly);
            }
            if (string.IsNullOrWhiteSpace(settings.Value.FromEmailAddress) || await SiteAsync(cancellationToken) == null)
            {
                return (false, BriefingReasons.NoSender);
            }
            if (person.ConfirmedEmail == null) return (false, BriefingReasons.NotConfirmed);
            if (Normalize(user.Email) != person.ConfirmedEmail) return (false, BriefingReasons.AddressChanged);
            return (true, null);
        }

        /// <summary>Where links in an email go: the site's setting, or its primary address</summary>
        public async Task<string?> SiteAsync(CancellationToken cancellationToken)
        {
            var site = settings.Value.SiteUrl;
            if (string.IsNullOrWhiteSpace(site)) site = await context.PrimaryUrlAsync(cancellationToken);
            return Uri.TryCreate(site, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? site!.TrimEnd('/') : null;
        }

        public string? Sender => string.IsNullOrWhiteSpace(settings.Value.FromEmailAddress) ? null : settings.Value.FromEmailAddress;

        /// <summary>Every event the person has been told, with its facts as told</summary>
        public async Task<Dictionary<string, ToldEvent>> LedgerAsync(string userId, CancellationToken cancellationToken)
        {
            var rows = await context.BriefingSent.AsNoTracking().Where(s => s.UserId == userId)
                .Select(s => new ToldEvent(s.EventKey, s.FactsHash, s.BriefingId, s.ItemNumber, s.ToldOn))
                .ToListAsync(cancellationToken);
            return rows.ToDictionary(r => r.Key, StringComparer.Ordinal);
        }

        /// <summary>A "Corrected:" line says what the earlier briefing said, from that briefing as it was saved</summary>
        private async Task<List<EventLine>> WithCorrectionsAsync(List<EventLine> lines, CancellationToken cancellationToken)
        {
            var ids = lines.Where(l => l.Line.Corrects != null).Select(l => l.Line.Corrects!.BriefingId).Distinct().ToList();
            if (ids.Count == 0) return lines;
            var saved = await context.Briefings.AsNoTracking().Where(b => ids.Contains(b.BriefingId))
                .Select(b => new { b.BriefingId, b.Content }).ToListAsync(cancellationToken);
            var contents = saved.ToDictionary(b => b.BriefingId, b => Deserialize(b.Content));
            return [.. lines.Select(l =>
            {
                if (l.Line.Corrects is not { } corrects) return l;
                var was = contents.GetValueOrDefault(corrects.BriefingId)?.Items.FirstOrDefault(i => i.Number == corrects.ItemNumber)
                    ?.Lines.FirstOrDefault(x => x.Keys.Contains(l.Line.Key))?.Text;
                return l with { Line = l.Line with { Corrects = corrects with { Was = was ?? "" } } };
            })];
        }

        /// <summary>
        /// The briefing reached the person (emailed, or shown on the page at its time): every event in it is told, with
        /// its facts as told, and each correction is kept beside the item it corrects. A preview tells nothing.
        /// </summary>
        public async Task MarkToldAsync(Briefing row, DateTimeOffset now, CancellationToken cancellationToken)
        {
            // A digest delivered, or an alert or the night's scan emailed; a preview, or an alert held back, tells nothing
            if (row.Kind is not (BriefingKinds.Digest or BriefingKinds.Alert or BriefingKinds.Scan) || Deserialize(row.Content) is not { } content) return;
            var blocks = content.TopicUpdates.Select(t => (t.Key, Hash: "carried")).Concat((content.Signals?.Keys ?? []).Concat(content.Scan?.Keys ?? []).Select(k => (Key: k, Hash: "carried")))
                .Concat((content.Reasons?.Items ?? []).Select(r => (r.Key, r.Hash))).DistinctBy(b => b.Key).ToList();
            var keys = content.Items.SelectMany(i => i.Lines).SelectMany(l => l.Keys).Concat(blocks.Select(b => b.Key)).Distinct().ToList();
            if (keys.Count == 0) return;
            var existing = await context.BriefingSent.Where(s => s.UserId == row.UserId && keys.Contains(s.EventKey))
                .ToDictionaryAsync(s => s.EventKey, StringComparer.Ordinal, cancellationToken);
            foreach (var item in content.Items)
            {
                foreach (var line in item.Lines)
                {
                    foreach (var key in line.Keys)
                    {
                        if (!existing.TryGetValue(key, out var sent))
                        {
                            sent = new BriefingSent { UserId = row.UserId, EventKey = key };
                            context.BriefingSent.Add(sent);
                            existing[key] = sent;
                        }
                        sent.FactsHash = line.Hash;
                        sent.BriefingId = row.BriefingId;
                        sent.ItemNumber = item.Number;
                        sent.ToldAt = now;
                        sent.ToldOn = content.Date;
                    }
                    if (line.Corrects is { } corrects)
                    {
                        context.BriefingCorrections.Add(new BriefingCorrection
                        {
                            UserId = row.UserId,
                            BriefingId = corrects.BriefingId,
                            ItemNumber = corrects.ItemNumber,
                            CorrectedInBriefingId = row.BriefingId,
                            CorrectedAt = now,
                            Was = Clip(corrects.Was, 1000),
                            Now = Clip(line.Text, 1000),
                        });
                    }
                }
            }

            // What the blocks beside the items carried, once each
            foreach (var (key, hash) in blocks)
            {
                if (!existing.TryGetValue(key, out var sent))
                {
                    sent = new BriefingSent { UserId = row.UserId, EventKey = key };
                    context.BriefingSent.Add(sent);
                    existing[key] = sent;
                }
                sent.FactsHash = hash;
                sent.BriefingId = row.BriefingId;
                sent.ItemNumber = 0;
                sent.ToldAt = now;
                sent.ToldOn = content.Date;
            }
        }

        private static string Clip(string text, int most) => text.Length <= most ? text : text[..(most - 1)] + "…";
    }
}
