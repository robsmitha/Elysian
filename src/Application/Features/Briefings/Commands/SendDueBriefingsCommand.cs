using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Briefings.Models;
using Elysian.Application.Features.Briefings.Queries;
using Elysian.Application.Features.Investments;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Settings;
using Finbuckle.MultiTenant.Abstractions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Elysian.Application.Features.Briefings.Commands
{
    /// <summary>
    /// The briefing sweep (robsmitha.com docs/market-briefings-review.md, Part 6), every five minutes for each site in
    /// Briefings:Tenants. Builds each person's digest from saved data in the half hour before its time, as the person,
    /// then at its time emails it or puts it on the page. A digest is one row per person and day, so a sweep that runs
    /// twice makes one; a send is claimed before it's tried and keyed by the briefing, so it goes once.
    /// </summary>
    /// <returns>Counts only, for the log</returns>
    public record SendDueBriefingsCommand : IRequest<string>;

    public class SendDueBriefingsCommandHandler(ElysianContext context, BriefingBuilder builder, IPersonScope people, IEmailService email,
        IOptions<BriefingsSettings> hostSettings, IMultiTenantContextAccessor<ElysianTenantInfo> tenants, TimeProvider clock,
        ILogger<SendDueBriefingsCommandHandler> logger, TopicRunner? topics = null) : IRequestHandler<SendDueBriefingsCommand, string>
    {
        public const string NotListed = "Skipped: briefings aren't on for this site";

        public const int MaxBuildAttempts = 3;
        public const int MaxSendAttempts = 3;

        /// <summary>Another sweep leaves a briefing it's building or sending alone for this long</summary>
        public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(4);

        /// <summary>A build stops at this, so it's over before another sweep may take it up (<see cref="RetryAfter"/>)</summary>
        public static readonly TimeSpan MostBuildTime = TimeSpan.FromMinutes(3);

        /// <summary>The assistant's writing ends this long before the build's limit, so the code version still goes in time</summary>
        public static readonly TimeSpan WritingMargin = TimeSpan.FromSeconds(20);

        /// <summary>Kept this long, then forgotten: briefings, what they told, and stop links</summary>
        public const int KeepBriefingDays = 400;
        public const int KeepStopTokenDays = 90;

        /// <summary>The saved email is needed only while a send may be retried</summary>
        public static readonly TimeSpan KeepEmailBodies = TimeSpan.FromDays(2);

        public async Task<string> Handle(SendDueBriefingsCommand request, CancellationToken cancellationToken)
        {
            if (!IsListed(hostSettings.Value, tenants)) return NotListed;

            var now = clock.GetUtcNow();
            // What's due goes first, so a digest built next starts where the last one delivered stopped. Alerts are
            // checked after the digests are built, so what a waiting digest holds isn't alerted too. Then deliver again,
            // for a digest built late and the alerts just found.
            // Topics run before the digests are built, so an update for the digest is in it.
            var (sent, onPage, late, unknown) = await DeliverDueAsync(now, cancellationToken);
            var (topicsRun, topicsQuiet) = await RunDueTopicsAsync(now, cancellationToken);
            // And the night's scan before the digests, so a digest leaves out what that email is about to bring
            var (scans, scansFailed) = await BuildScansAsync(now, cancellationToken);
            var (built, skipped, failed) = await BuildDueAsync(now, cancellationToken);
            var (alerts, held) = await CheckAlertsAsync(now, cancellationToken);
            if (built + alerts + topicsRun + scans > 0)
            {
                var again = await DeliverDueAsync(now, cancellationToken);
                (sent, onPage, late, unknown) = (sent + again.Sent, onPage + again.OnPage, late + again.Late, unknown + again.Unknown);
            }
            if (now.Minute < 5) await ForgetOldAsync(now, cancellationToken);

            var line = $"built {built}, skipped {skipped}, failed {failed}; alerts {alerts}, held {held}; topics {topicsRun}, nothing new {topicsQuiet}; scans {scans}, failed {scansFailed}; sent {sent}, on the page {onPage}, late {late}, unknown {unknown}";
            if (built + skipped + failed + alerts + held + topicsRun + topicsQuiet + scans + scansFailed + sent + onPage + late + unknown > 0) logger.LogInformation("Briefings: {Line}", line);
            return line;
        }

        public static bool IsListed(BriefingsSettings settings, IMultiTenantContextAccessor<ElysianTenantInfo> tenants) =>
            tenants.MultiTenantContext?.TenantInfo?.Identifier is string tenant && settings.Tenants.Contains(tenant, StringComparer.OrdinalIgnoreCase);

        // ---- Building

        private async Task<(int Built, int Skipped, int Failed)> BuildDueAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var everyone = await context.BriefingSettings.Where(s => s.On).ToListAsync(cancellationToken);
            var (built, skipped, failed) = (0, 0, 0);
            foreach (var person in everyone)
            {
                person.CheckedAt = now;
                person.NextDueAt = person.PausedReason == null ? BriefingSchedule.Next(person.Days, person.SendAt, now)?.DueAt : null;
                await context.SaveChangesAsync(cancellationToken);
                if (person.PausedReason != null) continue;

                var slot = BriefingSchedule.Today(person.Days, person.SendAt, now);
                if (slot == null || now < slot.BuildFrom) continue;

                var (row, gaveUp) = await TakeAsync(person.UserId, BriefingKinds.Digest, slot, now, cancellationToken);
                if (gaveUp) failed++;
                if (row == null) continue;

                switch (await BuildOneAsync(row, person, (user, writeBy, limit) => builder.BuildAsync(row, person, user, slot.Day, slot.DueAt, now,
                    (query, ct) => people.RunAsync(user.ExternalUserId, (sender, c) => sender.Send(query, c), ct), limit, writeBy), cancellationToken))
                {
                    case BriefingStates.Ready: built++; break;
                    case BriefingStates.Skipped: skipped++; break;
                    case BriefingStates.Failed: failed++; break;
                }
            }
            return (built, skipped, failed);
        }

        /// <summary>
        /// The night's scanner results, for each person who asked for them by email. A night whose scan hasn't finished has
        /// no row yet, so nothing half done is ever built; the next sweep looks again.
        /// </summary>
        private async Task<(int Built, int Failed)> BuildScansAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var everyone = await context.BriefingSettings.Where(s => s.On && s.ScansOn && s.PausedReason == null).ToListAsync(cancellationToken);
            var (built, failed) = (0, 0);
            foreach (var person in everyone)
            {
                var night = await builder.LastScanAsync(person.UserId, cancellationToken);
                if (night == null || now > BriefingScans.SendBy(night.TradingDate)) continue;
                var user = await context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.ExternalUserId == person.UserId, cancellationToken);
                if (user == null || !(await builder.EmailDecisionAsync(person, user, cancellationToken, BriefingKinds.Scan)).ToEmail) continue;

                var due = BriefingScans.DueAt(night.TradingDate, night.FinishedAt!.Value);
                var slot = new DigestSlot(night.TradingDate, due, night.FinishedAt.Value, BriefingScans.SendBy(night.TradingDate));
                var (row, gaveUp) = await TakeAsync(person.UserId, BriefingKinds.Scan, slot, now, cancellationToken);
                if (gaveUp) failed++;
                if (row == null) continue;

                switch (await BuildOneAsync(row, person, (who, _, limit) => builder.BuildScanAsync(row, person, night.TradingDate, now,
                    (query, ct) => people.RunAsync(who.ExternalUserId, (sender, c) => sender.Send(query, c), ct), limit), cancellationToken))
                {
                    case BriefingStates.Ready: built++; break;
                    case BriefingStates.Failed: failed++; break;
                }
            }
            return (built, failed);
        }

        /// <summary>
        /// The slot's row, for this sweep to build: made now, or taken up again after a try that didn't finish. None when
        /// it's built already, another sweep has it, or its time has passed; GaveUp when this is where it's given up on.
        /// </summary>
        private async Task<(Briefing? Row, bool GaveUp)> TakeAsync(string userId, string kind, DigestSlot slot, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var row = await context.Briefings.FirstOrDefaultAsync(b => b.UserId == userId && b.Kind == kind && b.Period == slot.Period, cancellationToken);
            if (row == null)
            {
                // Past its time with nothing started (the host was down, or it was turned on late): it waits for the next one
                return now > slot.SendBy ? (null, false) : (await StartAsync(userId, kind, slot, now, cancellationToken), false);
            }
            if (row.State != BriefingStates.Building || row.AttemptedAt > now - RetryAfter) return (null, false);
            if (row.Attempts >= MaxBuildAttempts || now > slot.SendBy)
            {
                row.State = BriefingStates.Failed;
                row.Reason = BriefingReasons.Failed;
                await context.SaveChangesAsync(cancellationToken);
                return (null, true);
            }
            return (await ClaimBuildAsync(row, now, cancellationToken) ? row : null, false);
        }

        /// <summary>The slot's row, made once: of two sweeps making it at once, the second finds it taken</summary>
        private async Task<Briefing?> StartAsync(string userId, string kind, DigestSlot slot, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var row = new Briefing
            {
                PublicId = BriefingTokens.NewPublicId(),
                UserId = userId,
                Kind = kind,
                Period = slot.Period,
                State = BriefingStates.Building,
                Attempts = 1,
                AttemptedAt = now,
                CreatedAt = now,
                DueAt = slot.DueAt,
                SendBy = slot.SendBy,
                CoversFrom = slot.DueAt,
                CoversTo = slot.DueAt,
            };
            context.Briefings.Add(row);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return row;
            }
            catch (DbUpdateException)
            {
                context.Entry(row).State = EntityState.Detached;
                return null;
            }
        }

        private async Task<bool> ClaimBuildAsync(Briefing row, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var attempts = row.Attempts;
            if (context.Database.IsRelational())
            {
                var claimed = await context.Briefings
                    .Where(b => b.BriefingId == row.BriefingId && b.State == BriefingStates.Building && b.Attempts == attempts)
                    .ExecuteUpdateAsync(set => set.SetProperty(b => b.Attempts, attempts + 1).SetProperty(b => b.AttemptedAt, now), cancellationToken);
                if (claimed == 0) return false;
                await context.Entry(row).ReloadAsync(cancellationToken);
                return true;
            }
            row.Attempts = attempts + 1;
            row.AttemptedAt = now;
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }

        /// <returns>The row's state after this try</returns>
        private async Task<string> BuildOneAsync(Briefing row, BriefingSettings person,
            Func<User, DateTimeOffset, CancellationToken, Task> build, CancellationToken cancellationToken)
        {
            var user = await context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.ExternalUserId == person.UserId, cancellationToken);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(MostBuildTime);
            var writeBy = clock.GetUtcNow() + MostBuildTime - WritingMargin;
            try
            {
                if (user == null) throw new ForbiddenAccessException();
                await build(user, writeBy, limit.Token);
            }
            catch (Exception ex) when (ex is ForbiddenAccessException or UnauthorizedAccessException or ModuleNotEnabledException)
            {
                // They can't see their investments any more: nothing is built for them until they turn briefings on again
                DropPending(row);
                row.State = BriefingStates.Skipped;
                row.Reason = BriefingReasons.NoAccess;
                person.PausedReason = BriefingReasons.NoAccess;
                person.NextDueAt = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // The type only: a message can carry a symbol or an address
                DropPending(row);
                logger.LogWarning("A briefing couldn't be built (try {Attempt}): {Error}", row.Attempts, ex.GetType().Name);
                if (row.Attempts >= MaxBuildAttempts)
                {
                    row.State = BriefingStates.Failed;
                    row.Reason = BriefingReasons.Failed;
                }
            }
            await context.SaveChangesAsync(cancellationToken);
            return row.State == BriefingStates.Building ? BriefingStates.Failed : row.State;
        }

        /// <summary>A build that failed part way leaves nothing behind: no stop link, and the row as it was but for its tries</summary>
        private void DropPending(Briefing row)
        {
            foreach (var entry in context.ChangeTracker.Entries<BriefingStopToken>().Where(e => e.State == EntityState.Added).ToList())
            {
                entry.State = EntityState.Detached;
            }
            var (attempts, attemptedAt) = (row.Attempts, row.AttemptedAt);
            var tracked = context.Entry(row);
            if (tracked.State == EntityState.Modified)
            {
                tracked.CurrentValues.SetValues(tracked.OriginalValues);
                row.Attempts = attempts;
                row.AttemptedAt = attemptedAt;
            }
        }

        // ---- Delivering

        private async Task<(int Sent, int OnPage, int Late, int Unknown)> DeliverDueAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var due = await context.Briefings
                .Where(b => (b.Kind == BriefingKinds.Digest || b.Kind == BriefingKinds.Alert || b.Kind == BriefingKinds.Topic || b.Kind == BriefingKinds.Scan)
                    && b.DueAt <= now
                    && (b.State == BriefingStates.Ready || b.State == BriefingStates.Sending))
                .OrderBy(b => b.DueAt)
                .ToListAsync(cancellationToken);
            var (sent, onPage, late, unknown) = (0, 0, 0, 0);
            foreach (var row in due)
            {
                switch (await DeliverAsync(row, now, cancellationToken))
                {
                    case BriefingStates.Sent: sent++; break;
                    case BriefingStates.OnPage: onPage++; break;
                    case BriefingStates.Late: late++; break;
                    case BriefingStates.Unknown: unknown++; break;
                }
            }
            return (sent, onPage, late, unknown);
        }

        /// <returns>The row's new state, or null when it was left for later</returns>
        private async Task<string?> DeliverAsync(Briefing row, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var person = await context.BriefingSettings.FirstOrDefaultAsync(s => s.UserId == row.UserId, cancellationToken);
            // Nothing if it isn't emailed: these two are never put on the page as if they had reached the person
            var emailOnly = row.Kind is BriefingKinds.Alert or BriefingKinds.Scan;
            if (person is not { On: true } || person.PausedReason != null || (row.Kind == BriefingKinds.Alert && !person.AlertsOn)
                || (row.Kind == BriefingKinds.Scan && !person.ScansOn))
            {
                // Turned off between building and its time. A send already tried may have gone: that one is Unknown.
                if (row.State == BriefingStates.Sending && row.AttemptedAt > now - RetryAfter) return null;
                row.State = row.State == BriefingStates.Sending ? BriefingStates.Unknown : BriefingStates.Skipped;
                row.Reason = BriefingReasons.TurnedOff;
                await context.SaveChangesAsync(cancellationToken);
                return row.State == BriefingStates.Unknown ? row.State : null;
            }

            if (row.Kind == BriefingKinds.Topic)
            {
                // Paused or deleted since it ran: not emailed, and its update isn't carried. Its own email turned off
                // since (the stop link): on the page, for the next digest.
                var topic = await TopicOfAsync(row, cancellationToken);
                if (topic is not { State: TopicStates.On })
                {
                    if (row.State == BriefingStates.Sending && row.AttemptedAt > now - RetryAfter) return null;
                    row.State = row.State == BriefingStates.Sending ? BriefingStates.Unknown : BriefingStates.Skipped;
                    row.Reason = BriefingReasons.TurnedOff;
                    await context.SaveChangesAsync(cancellationToken);
                    return row.State == BriefingStates.Unknown ? row.State : null;
                }
                if (row.State == BriefingStates.Ready && row.ToEmail && !topic.OwnEmail)
                {
                    return await PutOnPageAsync(row, now, BriefingReasons.PageOnly, cancellationToken);
                }
            }

            if (row.State == BriefingStates.Ready && !row.ToEmail)
            {
                return await PutOnPageAsync(row, now, row.Reason, cancellationToken);
            }

            if (row.State == BriefingStates.Sending)
            {
                if (row.AttemptedAt > now - RetryAfter) return null;
                if (now > row.SendBy || row.SendAttempts >= MaxSendAttempts)
                {
                    // Tried, and not confirmed: it may have gone. What it told comes again in the next one.
                    row.State = BriefingStates.Unknown;
                    row.Reason = BriefingReasons.SendFailed;
                    await context.SaveChangesAsync(cancellationToken);
                    return row.State;
                }
            }
            else if (now > row.SendBy)
            {
                row.State = BriefingStates.Late;
                row.Reason = BriefingReasons.TooLate;
                await context.SaveChangesAsync(cancellationToken);
                return row.State;
            }

            // The address or the sender may have changed since it was built: then a digest is on the page only. An alert
            // or a scan isn't anything if it isn't emailed: it's skipped, and what it found waits for the next digest.
            var user = await context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.ExternalUserId == row.UserId, cancellationToken);
            var (toEmail, reason) = user == null ? (false, BriefingReasons.NoAccess) : await builder.EmailDecisionAsync(person, user, cancellationToken, row.Kind);
            if (!toEmail && row.State == BriefingStates.Ready && emailOnly)
            {
                row.State = BriefingStates.Skipped;
                row.Reason = reason;
                await context.SaveChangesAsync(cancellationToken);
                return null;
            }
            if (!toEmail && row.State == BriefingStates.Ready) return await PutOnPageAsync(row, now, reason, cancellationToken);
            if (!toEmail)
            {
                // A send was tried already: Unknown, not on the page, so nothing is counted as told that may not have been
                row.State = BriefingStates.Unknown;
                row.Reason = reason;
                await context.SaveChangesAsync(cancellationToken);
                return row.State;
            }

            if (!await ClaimSendAsync(row, now, cancellationToken)) return null;
            string? id;
            try
            {
                var headers = string.IsNullOrEmpty(row.EmailHeaders) ? new Dictionary<string, string>()
                    : JsonSerializer.Deserialize<Dictionary<string, string>>(row.EmailHeaders, BriefingBuilder.Json) ?? [];
                id = await email.SendAsync(BriefingEmail.Outgoing(user!.Email, builder.Sender!, IdempotencyKey(row), row.Subject ?? "",
                    row.HtmlBody ?? "", row.TextBody ?? "", headers), cancellationToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // Left in Sending: the next sweep tries again with the same key, so it can't go twice
                logger.LogWarning("A briefing email couldn't be sent (try {Attempt}): {Error}", row.SendAttempts, ex.GetType().Name);
                return null;
            }

            row.State = BriefingStates.Sent;
            row.ProviderId = id;
            row.DeliveredAt = now;
            await builder.MarkToldAsync(row, now, cancellationToken);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // Another sweep changed it meanwhile; what this one would have recorded is dropped
                Discard();
                return null;
            }
            return row.State;
        }

        /// <summary>The email's key at the provider: a retry within a day returns the first send instead of sending again</summary>
        public static string IdempotencyKey(Briefing row) => $"briefing-{row.PublicId}";

        /// <summary>Drops what this sweep changed and didn't save, so one row's trouble doesn't reach the next</summary>
        private void Discard()
        {
            foreach (var entry in context.ChangeTracker.Entries().Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList())
            {
                if (entry.State == EntityState.Added)
                {
                    entry.State = EntityState.Detached;
                    continue;
                }
                entry.CurrentValues.SetValues(entry.OriginalValues);
                entry.State = EntityState.Unchanged;
            }
        }

        private async Task<string> PutOnPageAsync(Briefing row, DateTimeOffset now, string? reason, CancellationToken cancellationToken)
        {
            row.State = BriefingStates.OnPage;
            row.Reason = reason;
            row.ToEmail = false;
            row.DeliveredAt = now;
            await builder.MarkToldAsync(row, now, cancellationToken);
            await context.SaveChangesAsync(cancellationToken);
            return row.State;
        }

        /// <summary>Ready (or Sending, to try again) to Sending, by one sweep only</summary>
        private async Task<bool> ClaimSendAsync(Briefing row, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var (state, attempts) = (row.State, row.SendAttempts);
            var since = row.SendingSince ?? now;
            if (context.Database.IsRelational())
            {
                var claimed = await context.Briefings
                    .Where(b => b.BriefingId == row.BriefingId && b.State == state && b.SendAttempts == attempts)
                    .ExecuteUpdateAsync(set => set.SetProperty(b => b.State, BriefingStates.Sending).SetProperty(b => b.SendAttempts, attempts + 1)
                        .SetProperty(b => b.AttemptedAt, now).SetProperty(b => b.SendingSince, since), cancellationToken);
                if (claimed == 0) return false;
                await context.Entry(row).ReloadAsync(cancellationToken);
                return true;
            }
            row.State = BriefingStates.Sending;
            row.SendAttempts = attempts + 1;
            row.AttemptedAt = now;
            row.SendingSince = since;
            await context.SaveChangesAsync(cancellationToken);
            return true;
        }

        // ---- Topics (Phase 5)

        /// <summary>A topic's run stops at this: its searches and its writing, inside the sweep's own time</summary>
        public static readonly TimeSpan MostTopicTime = TimeSpan.FromSeconds(100);

        /// <summary>The most topic runs one sweep makes; the rest wait for the next, five minutes on</summary>
        public const int MostTopicRuns = 3;

        /// <summary>
        /// Each topic that's on, from an hour before its time, as the person: one row per topic and day, so a sweep that
        /// runs twice makes one. A run with something new is Ready, to be emailed at its time when the topic has its own
        /// email, or put on the page for the next digest; one with nothing new is Skipped. Briefings off, or a time missed
        /// by more than <see cref="TopicSchedule.SendWithin"/>: the topic waits for its next time.
        /// </summary>
        private async Task<(int Run, int Quiet)> RunDueTopicsAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (topics == null) return (0, 0);
            var soon = now + TopicSchedule.BuildBefore;
            var due = await context.BriefingTopics
                .Where(t => t.State == TopicStates.On && t.NextRunAt != null && t.NextRunAt <= soon)
                .OrderBy(t => t.NextRunAt).ToListAsync(cancellationToken);
            var (run, quiet, made) = (0, 0, 0);
            foreach (var topic in due)
            {
                if (made >= MostTopicRuns) break;
                var dueAt = topic.NextRunAt!.Value;
                var person = await context.BriefingSettings.FirstOrDefaultAsync(s => s.UserId == topic.UserId, cancellationToken);
                if (person is not { On: true } || person.PausedReason != null || now > dueAt + TopicSchedule.SendWithin)
                {
                    // This time is passed over: on to the next one after it (or after now, when it was missed)
                    topic.NextRunAt = TopicSchedule.Next(topic.Every, topic.Day, person?.SendAt ?? new BriefingSettings().SendAt, dueAt > now ? dueAt : now,
                        topic.ReadyMade);
                    await context.SaveChangesAsync(cancellationToken);
                    continue;
                }

                var period = TopicPeriod(topic.BriefingTopicId, MarketTime.NewYorkDate(dueAt));
                var row = await context.Briefings.FirstOrDefaultAsync(b => b.UserId == topic.UserId && b.Kind == BriefingKinds.Topic
                    && b.Period == period, cancellationToken);
                if (row == null)
                {
                    row = await StartTopicAsync(topic, period, dueAt, now, cancellationToken);
                    if (row == null) continue;
                }
                else if (row.State != BriefingStates.Building)
                {
                    // Run already: on to its next time
                    topic.NextRunAt = TopicSchedule.Next(topic.Every, topic.Day, person.SendAt, dueAt, topic.ReadyMade);
                    await context.SaveChangesAsync(cancellationToken);
                    continue;
                }
                else if (row.AttemptedAt > now - RetryAfter)
                {
                    continue;
                }
                else if (row.Attempts >= MaxBuildAttempts)
                {
                    row.State = BriefingStates.Failed;
                    row.Reason = BriefingReasons.Failed;
                    topic.NextRunAt = TopicSchedule.Next(topic.Every, topic.Day, person.SendAt, dueAt, topic.ReadyMade);
                    await context.SaveChangesAsync(cancellationToken);
                    continue;
                }
                else if (!await ClaimBuildAsync(row, now, cancellationToken))
                {
                    continue;
                }

                made++;
                switch (await RunTopicAsync(row, topic, person, dueAt, now, cancellationToken))
                {
                    case BriefingStates.Ready: run++; break;
                    case BriefingStates.Skipped: quiet++; break;
                }
            }
            return (run, quiet);
        }

        /// <summary>A topic's run on its schedule: "{topic}:{New York date}"</summary>
        public static string TopicPeriod(int topicId, DateOnly day) => $"{topicId}:{day:yyyy-MM-dd}";

        private async Task<Briefing?> StartTopicAsync(BriefingTopic topic, string period, DateTimeOffset dueAt, DateTimeOffset now, CancellationToken cancellationToken)
        {
            var row = new Briefing
            {
                PublicId = BriefingTokens.NewPublicId(),
                UserId = topic.UserId,
                Kind = BriefingKinds.Topic,
                Period = period,
                State = BriefingStates.Building,
                Attempts = 1,
                AttemptedAt = now,
                CreatedAt = now,
                DueAt = dueAt,
                SendBy = dueAt + TopicSchedule.SendWithin,
                CoversFrom = topic.LastRunAt ?? dueAt.AddDays(topic.Every == TopicEvery.Month ? -31 : -7),
                CoversTo = dueAt,
            };
            context.Briefings.Add(row);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return row;
            }
            catch (DbUpdateException)
            {
                context.Entry(row).State = EntityState.Detached;
                return null;
            }
        }

        /// <returns>The row's state after this try</returns>
        private async Task<string> RunTopicAsync(Briefing row, BriefingTopic topic, BriefingSettings person, DateTimeOffset dueAt, DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            var user = await context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.ExternalUserId == person.UserId, cancellationToken);
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(MostTopicTime);
            var writeBy = clock.GetUtcNow() + MostTopicTime - WritingMargin;
            var next = TopicSchedule.Next(topic.Every, topic.Day, person.SendAt, dueAt, topic.ReadyMade);
            try
            {
                if (user == null) throw new ForbiddenAccessException();
                await topics!.RunAsync(row, topic, person, user, new PersonAsk(people, user.ExternalUserId), MarketTime.NewYorkDate(dueAt), now, writeBy,
                    limit.Token);
                topic.NextRunAt = topic.State == TopicStates.On ? next : null;
            }
            catch (Exception ex) when (ex is ForbiddenAccessException or UnauthorizedAccessException or ModuleNotEnabledException)
            {
                // They can't see their investments: this run is skipped, and the topic waits for its next time
                DropPending(row);
                Restore(topic);
                row.State = BriefingStates.Skipped;
                row.Reason = BriefingReasons.NoAccess;
                topic.NextRunAt = next;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                // The type only: a message can carry a symbol or a search
                DropPending(row);
                Restore(topic);
                logger.LogWarning("A topic couldn't be run (try {Attempt}): {Error}", row.Attempts, ex.GetType().Name);
                if (row.Attempts >= MaxBuildAttempts)
                {
                    row.State = BriefingStates.Failed;
                    row.Reason = BriefingReasons.Failed;
                    topic.NextRunAt = next;
                }
            }
            await context.SaveChangesAsync(cancellationToken);
            return row.State == BriefingStates.Building ? BriefingStates.Failed : row.State;
        }

        /// <summary>A run that failed part way keeps nothing it found: the topic as it was</summary>
        private void Restore(BriefingTopic topic)
        {
            var tracked = context.Entry(topic);
            if (tracked.State != EntityState.Modified) return;
            tracked.CurrentValues.SetValues(tracked.OriginalValues);
            tracked.State = EntityState.Unchanged;
        }

        private async Task<BriefingTopic?> TopicOfAsync(Briefing row, CancellationToken cancellationToken)
        {
            var head = row.Period.Split(':')[0];
            if (!int.TryParse(head, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id)) return null;
            return await context.BriefingTopics.AsNoTracking().FirstOrDefaultAsync(t => t.BriefingTopicId == id && t.UserId == row.UserId, cancellationToken);
        }

        // ---- Alerts

        /// <summary>An alert check stops at this, well inside <see cref="RetryAfter"/></summary>
        public static readonly TimeSpan MostAlertTime = TimeSpan.FromMinutes(2);

        /// <summary>
        /// Once each New York quarter hour, outside the person's quiet hours, for each person with alerts on whose
        /// address is confirmed: what's new in the stocks they hold, as the person. Everything one check finds goes in one
        /// email; past the day's most, or for a stock already alerted today, it's held on the page instead.
        /// </summary>
        private async Task<(int Alerts, int Held)> CheckAlertsAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var everyone = await context.BriefingSettings.Where(s => s.On && s.AlertsOn && s.PausedReason == null).ToListAsync(cancellationToken);
            var (slotStart, period) = BriefingAlerts.Slot(now);
            var (alerts, held) = (0, 0);
            foreach (var person in everyone)
            {
                if (person.AlertsCheckedAt >= slotStart) continue;
                var muted = await context.BriefingMutes.AsNoTracking().Where(m => m.UserId == person.UserId)
                    .Select(m => m.Section + ":" + m.Symbol).ToListAsync(cancellationToken);
                var rules = AlertRules.From(person, muted);
                if (rules.Kinds.Count == 0 || BriefingAlerts.IsQuiet(now, rules)) continue;
                var user = await context.Users.AsNoTracking().FirstOrDefaultAsync(u => u.ExternalUserId == person.UserId, cancellationToken);
                if (user == null || !(await builder.EmailDecisionAsync(person, user, cancellationToken, BriefingKinds.Alert)).ToEmail) continue;

                // Checked, whatever comes of it: the next sweep in this quarter hour leaves it alone
                person.AlertsCheckedAt = now;
                await context.SaveChangesAsync(cancellationToken);
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                limit.CancelAfter(MostAlertTime);
                try
                {
                    var made = await AlertOneAsync(person, user, rules, period, now, limit.Token);
                    (alerts, held) = (alerts + made.Alerts, held + made.Held);
                }
                catch (Exception ex) when (ex is ForbiddenAccessException or UnauthorizedAccessException or ModuleNotEnabledException)
                {
                    // They can't see their investments any more: nothing more is made for them until they turn briefings on again
                    Discard();
                    person.PausedReason = BriefingReasons.NoAccess;
                    person.NextDueAt = null;
                    await context.SaveChangesAsync(cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // The type only: a message can carry a symbol
                    Discard();
                    logger.LogWarning("Alerts couldn't be checked: {Error}", ex.GetType().Name);
                }
            }
            return (alerts, held);
        }

        private async Task<(int Alerts, int Held)> AlertOneAsync(BriefingSettings person, User user, AlertRules rules, string period, DateTimeOffset now,
            CancellationToken cancellationToken)
        {
            var today = MarketTime.NewYorkDate(now);
            var facts = await people.RunAsync(user.ExternalUserId,
                (sender, c) => sender.Send(new GetBriefingAlertFactsQuery(today, [.. rules.Kinds]), c), cancellationToken);
            var told = await builder.LedgerAsync(person.UserId, cancellationToken);

            // Already in an alert today, or in a digest that's built and waiting to be emailed: not alerted (again). One
            // waiting for the page only doesn't stop an alert: alerts are how the person asked to hear at once.
            var dayStart = BriefingSchedule.At(today, TimeOnly.MinValue);
            var todays = await context.Briefings.AsNoTracking()
                .Where(b => b.UserId == person.UserId && b.Kind == BriefingKinds.Alert && b.CreatedAt >= dayStart && b.State != BriefingStates.Failed)
                .ToListAsync(cancellationToken);
            var waiting = await context.Briefings.AsNoTracking()
                .Where(b => b.UserId == person.UserId && b.Kind == BriefingKinds.Digest && b.ToEmail
                    && (b.State == BriefingStates.Ready || b.State == BriefingStates.Sending))
                .Select(b => b.Content).ToListAsync(cancellationToken);
            var skip = todays.Select(b => b.Content).Concat(waiting).SelectMany(Keys).ToHashSet(StringComparer.Ordinal);

            // An emailed digest still to come today tells what happened in quiet hours; without one, the first check after
            // them sends it
            var digestComing = person.EmailOn && BriefingSchedule.IsDigestDay(person.Days, today) && BriefingSchedule.At(today, person.SendAt) >= now;
            var since = BriefingAlerts.Since(now, rules, digestComing);
            var lines = BriefingAlerts.Find(facts, rules, now, since, told, skip);
            if (lines.Count == 0) return (0, 0);

            // The day's alerts that went, or may have: the most a day, and a second about a stock isn't sent
            var emailed = todays.Where(b => b.ToEmail && b.State is BriefingStates.Ready or BriefingStates.Sending or BriefingStates.Sent
                or BriefingStates.Unknown).ToList();
            var alertedStocks = emailed.SelectMany(b => BriefingBuilder.Deserialize(b.Content)?.Items.Select(i => i.Symbol) ?? [])
                .OfType<string>().ToHashSet(StringComparer.Ordinal);
            var fresh = lines.Where(l => !alertedStocks.Contains(l.Symbol)).ToList();
            var same = lines.Where(l => alertedStocks.Contains(l.Symbol)).ToList();
            if (fresh.Count > 0 && emailed.Count >= rules.PerDay)
            {
                return (0, await HoldAlertAsync(person, facts, lines, rules, since, now, period, BriefingReasons.AlertCap, cancellationToken) ? 1 : 0);
            }
            var alerts = fresh.Count > 0 && await StartAlertAsync(person, facts, fresh, rules, since, now, period, emailed.Count + 1, cancellationToken) ? 1 : 0;
            var held = same.Count > 0 && await HoldAlertAsync(person, facts, same, rules, since, now, period, BriefingReasons.SameStock, cancellationToken) ? 1 : 0;
            return (alerts, held);
        }

        private static IEnumerable<string> Keys(string? content) =>
            BriefingBuilder.Deserialize(content)?.Items.SelectMany(i => i.Lines).SelectMany(l => l.Keys) ?? [];

        /// <summary>The alert, rendered once and saved before its first try, due now; false when another sweep made it first</summary>
        private async Task<bool> StartAlertAsync(BriefingSettings person, BriefingAlertFacts facts, List<AlertLine> lines, AlertRules rules,
            DateTimeOffset since, DateTimeOffset now, string period, int number, CancellationToken cancellationToken)
        {
            var content = BriefingAlerts.Compose(facts, lines, rules, since, now, number);
            var site = await builder.SiteAsync(cancellationToken) ?? throw new InvalidOperationException("No site address.");
            var earliest = lines.Min(l => l.At);
            var row = AlertRow(person, content, period, now, since);
            row.State = BriefingStates.Ready;
            row.ToEmail = true;
            row.EmailItemCount = content.EmailCount;
            row.SendBy = earliest + BriefingAlerts.OnTime > now + BriefingAlerts.LeastSendTime ? earliest + BriefingAlerts.OnTime : now + BriefingAlerts.LeastSendTime;
            var token = BriefingTokens.NewStopToken();
            var email = BriefingEmail.RenderAlert(content, row.PublicId, site, token, person.ShowAmounts);
            row.HtmlBody = email.Html;
            row.TextBody = email.Text;
            row.EmailHeaders = JsonSerializer.Serialize(email.Headers, BriefingBuilder.Json);
            context.BriefingStopTokens.Add(new BriefingStopToken
            {
                UserId = person.UserId,
                Kind = BriefingKinds.Alert,
                TokenHash = BriefingTokens.HashStopToken(token),
                CreatedAt = now,
            });
            return await AddAlertAsync(row, cancellationToken);
        }

        /// <summary>An alert not emailed: on the page, and its events left for the next digest</summary>
        private async Task<bool> HoldAlertAsync(BriefingSettings person, BriefingAlertFacts facts, List<AlertLine> lines, AlertRules rules,
            DateTimeOffset since, DateTimeOffset now, string period, string reason, CancellationToken cancellationToken)
        {
            var content = BriefingAlerts.Compose(facts, lines, rules, since, now, null, reason);
            var row = AlertRow(person, content, period + "h", now, since);
            row.State = BriefingStates.Skipped;
            row.Reason = reason;
            row.SendBy = now;
            return await AddAlertAsync(row, cancellationToken);
        }

        private static Briefing AlertRow(BriefingSettings person, BriefingContent content, string period, DateTimeOffset now, DateTimeOffset since) => new()
        {
            PublicId = BriefingTokens.NewPublicId(),
            UserId = person.UserId,
            Kind = BriefingKinds.Alert,
            Period = period,
            Attempts = 1,
            AttemptedAt = now,
            CreatedAt = now,
            DueAt = now,
            BuiltAt = now,
            CoversFrom = since,
            CoversTo = now,
            Content = BriefingBuilder.Serialize(content),
            Subject = content.Subject,
            Preview = content.Preview,
            ItemCount = content.Items.Count,
        };

        private async Task<bool> AddAlertAsync(Briefing row, CancellationToken cancellationToken)
        {
            context.Briefings.Add(row);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateException)
            {
                // Another sweep made this quarter hour's alert first
                Discard();
                return false;
            }
        }

        // ---- Forgetting

        private async Task ForgetOldAsync(DateTimeOffset now, CancellationToken cancellationToken)
        {
            var bodiesBefore = now - KeepEmailBodies;
            var done = await context.Briefings
                .Where(b => b.HtmlBody != null && b.DueAt < bodiesBefore && b.State != BriefingStates.Ready && b.State != BriefingStates.Sending
                    && b.State != BriefingStates.Building)
                .ToListAsync(cancellationToken);
            foreach (var row in done)
            {
                row.HtmlBody = null;
                row.TextBody = null;
                row.EmailHeaders = null;
            }

            var briefingsBefore = now.AddDays(-KeepBriefingDays);
            var old = await context.Briefings.Where(b => b.DueAt < briefingsBefore).ToListAsync(cancellationToken);
            var oldIds = old.Select(b => b.BriefingId).ToList();
            context.Briefings.RemoveRange(old);
            context.BriefingCorrections.RemoveRange(await context.BriefingCorrections
                .Where(c => oldIds.Contains(c.BriefingId) || c.CorrectedAt < briefingsBefore).ToListAsync(cancellationToken));
            context.BriefingSent.RemoveRange(await context.BriefingSent.Where(s => s.ToldAt < briefingsBefore).ToListAsync(cancellationToken));

            var tokensBefore = now.AddDays(-KeepStopTokenDays);
            context.BriefingStopTokens.RemoveRange(await context.BriefingStopTokens.Where(t => t.CreatedAt < tokensBefore).ToListAsync(cancellationToken));
            // The cost ledger, as long as the briefings it paid for
            context.BriefingUsage.RemoveRange(await context.BriefingUsage.Where(u => u.CreatedAt < briefingsBefore).ToListAsync(cancellationToken));
            await context.SaveChangesAsync(cancellationToken);
        }
    }
}
