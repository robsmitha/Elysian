using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using FluentValidation.Results;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Elysian.Application.Features.Stays
{
    /// <param name="Host">Where the calendar is read from. The rest of its address is the other site's secret and is never sent back.</param>
    /// <param name="EventCount">Reservations in the last good read, from today on</param>
    /// <param name="Conflicts">How many of them cross a stay booked here: the same nights sold twice</param>
    public sealed record StayFeedModel(Guid Id, Guid PropertyId, string Name, string Host, DateTimeOffset? LastFetchedAt, DateTimeOffset? LastSucceededAt, string? LastError,
        int EventCount, int Conflicts);

    /// <summary>A property's calendars: the address others read its taken dates from, and the ones it reads</summary>
    /// <param name="ExportUrl">Null until the owner asks for one, or while the site has no address</param>
    /// <param name="EveryMinutes">How often the other calendars are read</param>
    /// <param name="PropertyName">For the page's title, so it needn't ask for the property as well</param>
    public sealed record StayCalendarsModel(Guid PropertyId, string? ExportUrl, IReadOnlyList<StayFeedModel> Feeds, int MaxFeeds = StayFeed.MaxPerProperty,
        int EveryMinutes = StayFeeds.EveryMinutes, string? PropertyName = null);

    /// <summary>
    /// Keeping a property's calendar in step with the other sites it is listed on. Their reservations are read
    /// from the calendar address each gives out and close the same nights here, as blocks; this property's
    /// taken nights are published at an address they read in turn.
    ///
    /// This makes a double booking rare, not impossible: the other sites read our address on their own
    /// schedule, hours apart, and we read theirs every few minutes. When a reservation from another site
    /// crosses a stay already booked here, the block takes whichever nights are still free, is marked as a
    /// conflict, and the owner is emailed once: only they can decide which guest to move.
    /// </summary>
    public class StayFeeds(ElysianContext context, IStayFeedFetcher fetcher, BookingMailer mailer, TimeProvider timeProvider, ILogger<StayFeeds> logger)
    {
        public const int EveryMinutes = 15;

        /// <summary>How long a calendar may go unread before its owner is told</summary>
        public const int FailingHours = 24;

        /// <summary>How many times a read is applied before giving up until its next turn, when something else keeps writing the same nights</summary>
        public const int MaxTries = 3;

        public const string NotACalendar = "That address didn't return a calendar. Check it is the calendar address the other site gives you, ending in .ics.";
        public const string TooMany = "A property can read up to five other calendars. Remove one first.";
        public const string Twice = "This property already reads that calendar.";
        public const string FeedNotFound = "That calendar isn't here any more.";
        public const string FromFeed = "These dates come from another site's calendar. They open again here when the reservation is removed there, or when you remove that calendar from this property.";
        public const string OtherCalendar = "another calendar";

        /// <summary>Where other sites read a property's taken dates. Under /api/, so the site's Worker passes it to the backend as it is.</summary>
        public static string ExportUrl(string site, string key) => $"{site}/api/stays/calendar/{key}.ics";

        public async Task<StayCalendarsModel> ModelAsync(StayProperty property, CancellationToken cancellationToken)
        {
            var site = property.FeedKey == null ? null : await context.PrimaryUrlAsync(cancellationToken);
            var feeds = await context.StayFeeds.AsNoTracking().Where(f => f.StayPropertyId == property.StayPropertyId).OrderBy(f => f.CreatedAt).ToListAsync(cancellationToken);
            var conflicts = await context.StayBlocks.AsNoTracking()
                .Where(b => b.StayPropertyId == property.StayPropertyId && b.StayFeedId != null && b.ConflictAt != null)
                .Select(b => b.StayFeedId!.Value).ToListAsync(cancellationToken);
            return new StayCalendarsModel(property.StayPropertyId, site == null ? null : ExportUrl(site, property.FeedKey!),
                [.. feeds.Select(f => new StayFeedModel(f.StayFeedId, f.StayPropertyId, f.Name, StayFeedAddresses.HostOf(f.Url), f.LastFetchedAt, f.LastSucceededAt, f.LastError,
                    f.EventCount, conflicts.Count(c => c == f.StayFeedId)))], PropertyName: property.Name);
        }

        /// <summary>Reads a calendar's address and says what it holds; nothing is changed</summary>
        public async Task<(StayFeedRead? Read, string? Error)> ReadAsync(string url, StayProperty property, CancellationToken cancellationToken)
        {
            var fetch = await fetcher.FetchAsync(url, cancellationToken);
            if (fetch.Text == null)
            {
                return (null, fetch.Error ?? Unreachable);
            }
            var zone = TimeZoneInfo.TryFindSystemTimeZoneById(property.TimeZone, out var found) ? found : TimeZoneInfo.Utc;
            var read = StayCalendarReader.Read(fetch.Text, zone);
            return read.IsCalendar ? (read, null) : (null, NotACalendar);
        }

        public const string Unreachable = "That address couldn't be reached.";

        /// <summary>
        /// Reads one calendar and brings its blocks level with it. A calendar that can't be read changes
        /// nothing: its blocks stay as they were, since "we couldn't ask" is not "nothing is reserved".
        /// </summary>
        /// <returns>True when it was read</returns>
        public async Task<bool> ImportAsync(StayFeed feed, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var property = await context.StayProperties.FirstOrDefaultAsync(p => p.StayPropertyId == feed.StayPropertyId, cancellationToken);
            if (property == null)
            {
                // Its property was deleted: there is nothing left to keep in step
                await RemoveAsync(feed, cancellationToken);
                return false;
            }

            var (read, error) = await ReadAsync(feed.Url, property, cancellationToken);
            if (read == null)
            {
                feed.LastFetchedAt = now;
                feed.LastError = error;
                try
                {
                    await context.SaveChangesAsync(cancellationToken);
                    await TellIfFailingAsync(feed, property, now, cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    // Another read of it wrote the same in this moment
                    await context.Entry(feed).ReloadAsync(cancellationToken);
                }
                return false;
            }

            return await ApplyAsync(feed, property, read, cancellationToken);
        }

        /// <summary>Brings a calendar's blocks level with what was just read from it, and tells the owner of any new double booking</summary>
        /// <returns>False when other writes to the same nights kept getting there first; its next turn brings it level</returns>
        public async Task<bool> ApplyAsync(StayFeed feed, StayProperty property, StayFeedRead read, CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var today = property.Today(timeProvider);
            // What is over is nobody's business any more
            var wanted = read.Events.Where(e => e.End > today).ToDictionary(e => e.Uid, StringComparer.Ordinal);

            for (var attempt = 0; ; attempt++)
            {
                try
                {
                    var blocks = await context.StayBlocks.Where(b => b.StayFeedId == feed.StayFeedId).ToListAsync(cancellationToken);

                    // 1. Reservations that are gone, or moved, give their nights back. Saved first, so the same
                    //    nights can be taken again below without the database seeing them twice.
                    foreach (var block in blocks)
                    {
                        if (block.ExternalUid == null || !wanted.TryGetValue(block.ExternalUid, out var still))
                        {
                            await context.FreeBlockNightsAsync(block.StayBlockId, cancellationToken);
                            block.IsDeleted = true;
                        }
                        else if (still.Start != block.Start || still.End != block.End)
                        {
                            await context.FreeBlockNightsAsync(block.StayBlockId, cancellationToken);
                            (block.Start, block.End, block.Note) = (still.Start, still.End, Note(still));
                        }
                        else
                        {
                            block.Note = Note(still);
                        }
                    }
                    await context.SaveChangesAsync(cancellationToken);

                    // 2. Reservations seen for the first time
                    var kept = blocks.Where(b => !b.IsDeleted).ToList();
                    foreach (var entry in wanted.Values.Where(e => kept.All(b => b.ExternalUid != e.Uid)).OrderBy(e => e.Start).ToList())
                    {
                        var block = new StayBlock
                        {
                            StayBlockId = Guid.NewGuid(), StayPropertyId = property.StayPropertyId, Start = entry.Start, End = entry.End, Note = Note(entry),
                            Source = StayBlockSources.Feed, StayFeedId = feed.StayFeedId, ExternalUid = entry.Uid,
                        };
                        context.StayBlocks.Add(block);
                        kept.Add(block);
                    }

                    // 3. Each takes whichever of its nights nobody has. One that crosses a stay booked here is a
                    //    double booking: marked, and cleared again when the nights come free.
                    if (kept.Count > 0)
                    {
                        var last = kept.Max(b => b.End);
                        var held = (await context.StayNights.Where(n => n.StayPropertyId == property.StayPropertyId && n.Night >= today && n.Night < last).ToListAsync(cancellationToken))
                            .ToDictionary(n => n.Night);
                        foreach (var block in kept.OrderBy(b => b.Start))
                        {
                            var crossed = false;
                            foreach (var night in StayNights.Between(block.Start < today ? today : block.Start, block.End))
                            {
                                if (!held.TryGetValue(night, out var holder))
                                {
                                    var mine = new StayNight { StayPropertyId = property.StayPropertyId, Night = night, StayBlockId = block.StayBlockId };
                                    context.StayNights.Add(mine);
                                    held[night] = mine;
                                }
                                else if (holder.IsGap && holder.StayBlockId != block.StayBlockId)
                                {
                                    // Only being kept free: somebody is staying there after all, and that is no double booking
                                    context.StayNights.Remove(holder);
                                    var mine = new StayNight { StayPropertyId = property.StayPropertyId, Night = night, StayBlockId = block.StayBlockId };
                                    context.StayNights.Add(mine);
                                    held[night] = mine;
                                }
                                else if (holder.StayBookingId != null)
                                {
                                    crossed = true;
                                }
                            }

                            if (crossed)
                            {
                                block.ConflictAt ??= now;
                            }
                            else
                            {
                                (block.ConflictAt, block.ConflictToldAt) = (null, null);
                            }
                        }
                    }

                    (feed.LastFetchedAt, feed.LastSucceededAt, feed.LastError, feed.EventCount, feed.ToldFailingAt) = (now, now, null, wanted.Count, null);
                    await context.SaveChangesAsync(cancellationToken);
                    break;
                }
                catch (Exception ex) when (ex is DbUpdateException || StayNights.IsDeadlock(ex))
                {
                    // A guest took one of those nights in this very moment, or another read of this calendar
                    // wrote the same thing. What wasn't saved is dropped and everything is looked at once
                    // more, now with their work among it.
                    foreach (var entry in context.ChangeTracker.Entries().Where(e => e.State != EntityState.Unchanged).ToList())
                    {
                        if (entry.State == EntityState.Added)
                        {
                            entry.State = EntityState.Detached;
                        }
                        else
                        {
                            await entry.ReloadAsync(cancellationToken);
                        }
                    }

                    if (attempt >= MaxTries - 1)
                    {
                        // Left for its next turn, a few minutes away, which starts from whatever is there by then
                        logger.LogWarning(ex, "A stays calendar couldn't be applied after {Tries} tries; other writes kept getting there first", MaxTries);
                        return false;
                    }
                    // A moment later, so that reads that collided don't all come back together
                    await Task.Delay(Random.Shared.Next(5, 40 * (attempt + 1)), cancellationToken);
                }
            }

            await context.LayGapsAsync(property, timeProvider, cancellationToken);
            await TellConflictsAsync(feed, property, cancellationToken);
            return true;
        }

        /// <summary>Emails the owner about each double booking they haven't been told of. Marked before it is sent, so it is said once.</summary>
        private async Task TellConflictsAsync(StayFeed feed, StayProperty property, CancellationToken cancellationToken)
        {
            var untold = await context.StayBlocks.Where(b => b.StayFeedId == feed.StayFeedId && b.ConflictAt != null && b.ConflictToldAt == null).ToListAsync(cancellationToken);
            foreach (var block in untold)
            {
                var stays = await context.StayBookings.AsNoTracking()
                    // A test stay is the owner trying things out: nobody is told it was double booked
                    .Where(b => b.StayPropertyId == property.StayPropertyId && !b.IsTest && StayBookingStatuses.HasNights.Contains(b.Status) && b.CheckIn < block.End && b.CheckOut > block.Start)
                    .OrderBy(b => b.CheckIn).ToListAsync(cancellationToken);
                block.ConflictToldAt = timeProvider.GetUtcNow();
                try
                {
                    await context.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    // Another read of this calendar is telling them
                    await context.Entry(block).ReloadAsync(cancellationToken);
                    continue;
                }
                if (stays.Count == 0)
                {
                    continue;
                }

                logger.LogWarning("A reservation from another calendar crosses {Count} stay(s) at a property", stays.Count);
                await mailer.TellOwnerAsync(to => StayEmails.OwnerDoubleBooked(property.Name, feed.Name, block.Start, block.End,
                    [.. stays.Select(s => new StayEmails.Crossed(s.Reference, s.GuestName, s.CheckIn, s.CheckOut, s.Status))], to, mailer.Settings), cancellationToken);
            }
        }

        /// <summary>A calendar that hasn't been readable for a day leaves its nights open here without anyone knowing: the owner is told, once per outage</summary>
        private async Task TellIfFailingAsync(StayFeed feed, StayProperty property, DateTimeOffset now, CancellationToken cancellationToken)
        {
            if (feed.ToldFailingAt != null || (feed.LastSucceededAt ?? feed.CreatedAt) > now.AddHours(-FailingHours))
            {
                return;
            }

            feed.ToldFailingAt = now;
            await context.SaveChangesAsync(cancellationToken);
            await mailer.TellOwnerAsync(to => StayEmails.OwnerFeedFailing(property.Name, feed.Name, feed.LastError ?? NotACalendar, to, mailer.Settings), cancellationToken);
        }

        /// <summary>Removes a calendar and opens the nights its reservations closed</summary>
        public async Task RemoveAsync(StayFeed feed, CancellationToken cancellationToken)
        {
            foreach (var block in await context.StayBlocks.Where(b => b.StayFeedId == feed.StayFeedId).ToListAsync(cancellationToken))
            {
                await context.FreeBlockNightsAsync(block.StayBlockId, cancellationToken);
                block.IsDeleted = true;
            }
            feed.IsDeleted = true;
            await context.SaveChangesAsync(cancellationToken);
        }

        /// <summary>What the other site calls a reservation, kept as the block's note. Somebody else's words: encoded wherever they are shown.</summary>
        private static string? Note(StayFeedEvent entry) =>
            SiteTestimonials.CleanLine(entry.Summary) is { } note ? (note.Length <= StayBlock.MaxNoteLength ? note : note[..StayBlock.MaxNoteLength]) : null;
    }

    public static class StayFeedLookups
    {
        public static async Task<StayFeed> StayFeedAsync(this ElysianContext context, Guid id, CancellationToken cancellationToken) =>
            await context.StayFeeds.FirstOrDefaultAsync(f => f.StayFeedId == id, cancellationToken) ?? throw new NotFoundException(StayFeeds.FeedNotFound);

        /// <summary>Says on each stay which other calendar has a reservation across it, if any</summary>
        public static async Task<IReadOnlyList<StayBookingModel>> WithConflictsAsync(this ElysianContext context, IReadOnlyList<StayBookingModel> stays, CancellationToken cancellationToken)
        {
            if (stays.Count == 0)
            {
                return stays;
            }
            var blocks = await context.StayBlocks.AsNoTracking().Where(b => b.ConflictAt != null)
                .Select(b => new { b.StayPropertyId, b.Start, b.End, b.StayFeedId }).ToListAsync(cancellationToken);
            if (blocks.Count == 0)
            {
                return stays;
            }

            var names = await context.StayFeeds.AsNoTracking().ToDictionaryAsync(f => f.StayFeedId, f => f.Name, cancellationToken);
            return [.. stays.Select(stay => StayBookingStatuses.HasNights.Contains(stay.Status)
                && blocks.FirstOrDefault(b => b.StayPropertyId == stay.PropertyId && b.Start < stay.CheckOut && b.End > stay.CheckIn) is { } crossing
                    ? stay with { ConflictsWith = crossing.StayFeedId is { } id && names.TryGetValue(id, out var name) ? name : StayFeeds.OtherCalendar }
                    : stay)];
        }
    }

    // ---- What the owner does

    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetStayCalendarsQuery(Guid PropertyId) : IRequest<StayCalendarsModel>;

    public class GetStayCalendarsQueryHandler(ElysianContext context, StayFeeds feeds) : IRequestHandler<GetStayCalendarsQuery, StayCalendarsModel>
    {
        public async Task<StayCalendarsModel> Handle(GetStayCalendarsQuery request, CancellationToken cancellationToken) =>
            await feeds.ModelAsync(await context.StayPropertyAsync(request.PropertyId, cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Gives a property an address other sites read its taken dates from, or a new one: the old address
    /// stops working at once, so every site that was reading it has to be given the new one.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    [Elysian.Domain.Platforms.NotInSandbox("A calendar address for other sites can't be made")]
    public record ResetStayCalendarAddressCommand(Guid PropertyId) : IRequest<StayCalendarsModel>;

    public class ResetStayCalendarAddressCommandHandler(ElysianContext context, StayFeeds feeds) : IRequestHandler<ResetStayCalendarAddressCommand, StayCalendarsModel>
    {
        public async Task<StayCalendarsModel> Handle(ResetStayCalendarAddressCommand request, CancellationToken cancellationToken)
        {
            var property = await context.StayPropertyAsync(request.PropertyId, cancellationToken);
            property.FeedKey = BookingLinkTokens.New();
            await context.SaveChangesAsync(cancellationToken);
            return await feeds.ModelAsync(property, cancellationToken);
        }
    }

    /// <summary>
    /// Starts reading another site's calendar for a property. The address is read there and then: one that
    /// can't be read, or isn't a calendar, is refused with the reason, and nothing is kept.
    /// </summary>
    /// <param name="Name">What the owner calls it: "Airbnb"</param>
    /// <param name="Url">The calendar address the other site gives out</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    [Elysian.Domain.Platforms.NotInSandbox("Airbnb, Vrbo and other calendars can't be added")]
    public record AddStayFeedCommand(Guid PropertyId, string? Name, string? Url) : IRequest<StayCalendarsModel>
    {
        // The address holds the other site's secret
        public override string ToString() => $"{nameof(AddStayFeedCommand)} {{ PropertyId = {PropertyId} }}";
    }

    public class AddStayFeedCommandValidator : AbstractValidator<AddStayFeedCommand>
    {
        public AddStayFeedCommandValidator()
        {
            RuleFor(v => v.Name)
                .Must(n => SiteTestimonials.CleanLine(n) != null).WithMessage("Give it a name, such as Airbnb.")
                .Must(n => (SiteTestimonials.CleanLine(n)?.Length ?? 0) <= StayFeed.MaxNameLength).WithMessage($"A name must be {StayFeed.MaxNameLength} characters or fewer.");
            RuleFor(v => v.Url).Custom((url, rule) =>
            {
                if (StayFeedAddresses.Problem(url == null ? null : StayFeedAddresses.Clean(url)) is { } problem)
                {
                    rule.AddFailure(problem);
                }
            });
        }
    }

    public class AddStayFeedCommandHandler(ElysianContext context, StayFeeds feeds) : IRequestHandler<AddStayFeedCommand, StayCalendarsModel>
    {
        public async Task<StayCalendarsModel> Handle(AddStayFeedCommand request, CancellationToken cancellationToken)
        {
            var property = await context.StayPropertyAsync(request.PropertyId, cancellationToken);
            var url = StayFeedAddresses.Clean(request.Url!);
            var existing = await context.StayFeeds.Where(f => f.StayPropertyId == property.StayPropertyId).Select(f => f.Url).ToListAsync(cancellationToken);
            if (existing.Contains(url, StringComparer.Ordinal))
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.Url), StayFeeds.Twice)]);
            }
            if (existing.Count >= StayFeed.MaxPerProperty)
            {
                throw new ConflictException(StayFeeds.TooMany);
            }
            // Our own address would only read back what it was given
            if (property.FeedKey != null && url.Contains(property.FeedKey, StringComparison.Ordinal))
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.Url), "That is this property's own calendar address. Paste the one the other site gives you.")]);
            }

            var (read, error) = await feeds.ReadAsync(url, property, cancellationToken);
            if (read == null)
            {
                throw new CustomValidationException([new ValidationFailure(nameof(request.Url), error)]);
            }

            var feed = new StayFeed { StayFeedId = Guid.NewGuid(), StayPropertyId = property.StayPropertyId, Name = SiteTestimonials.CleanLine(request.Name)!, Url = url };
            context.StayFeeds.Add(feed);
            await context.SaveChangesAsync(cancellationToken);
            await feeds.ApplyAsync(feed, property, read, cancellationToken);
            return await feeds.ModelAsync(property, cancellationToken);
        }
    }

    /// <summary>Stops reading a calendar. The nights its reservations closed open again.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record RemoveStayFeedCommand(Guid Id) : IRequest<StayCalendarsModel>;

    public class RemoveStayFeedCommandHandler(ElysianContext context, StayFeeds feeds) : IRequestHandler<RemoveStayFeedCommand, StayCalendarsModel>
    {
        public async Task<StayCalendarsModel> Handle(RemoveStayFeedCommand request, CancellationToken cancellationToken)
        {
            var feed = await context.StayFeedAsync(request.Id, cancellationToken);
            var property = await context.StayPropertyAsync(feed.StayPropertyId, cancellationToken);
            await feeds.RemoveAsync(feed, cancellationToken);
            return await feeds.ModelAsync(property, cancellationToken);
        }
    }

    /// <summary>Reads a calendar now, without waiting for its turn. What comes back says whether it could be read.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    [Elysian.Domain.Platforms.NotInSandbox("Airbnb, Vrbo and other calendars can't be read")]
    public record ReadStayFeedCommand(Guid Id) : IRequest<StayCalendarsModel>;

    public class ReadStayFeedCommandHandler(ElysianContext context, StayFeeds feeds) : IRequestHandler<ReadStayFeedCommand, StayCalendarsModel>
    {
        public async Task<StayCalendarsModel> Handle(ReadStayFeedCommand request, CancellationToken cancellationToken)
        {
            var feed = await context.StayFeedAsync(request.Id, cancellationToken);
            var property = await context.StayPropertyAsync(feed.StayPropertyId, cancellationToken);
            await feeds.ImportAsync(feed, cancellationToken);
            return await feeds.ModelAsync(property, cancellationToken);
        }
    }

    // ---- The job

    /// <summary>
    /// For each stays site, every fifteen minutes: reads every other calendar its properties follow, the one
    /// read longest ago first. Sent by the host's tenant-jobs queue, never from a route, so it carries no
    /// [Authorize]. Safe to run twice: a read brings the blocks level with the calendar, whatever they were.
    /// </summary>
    public record ReadStayFeedsCommand : IRequest<string>;

    public class ReadStayFeedsCommandHandler(ElysianContext context, StayFeeds feeds, ILogger<ReadStayFeedsCommandHandler> logger) : IRequestHandler<ReadStayFeedsCommand, string>
    {
        public const int MaxPerRun = 40;

        public async Task<string> Handle(ReadStayFeedsCommand request, CancellationToken cancellationToken)
        {
            var due = await context.StayFeeds.OrderBy(f => f.LastFetchedAt).Take(MaxPerRun).ToListAsync(cancellationToken);
            var (read, failed) = (0, 0);
            foreach (var feed in due)
            {
                try
                {
                    if (await feeds.ImportAsync(feed, cancellationToken))
                    {
                        read++;
                    }
                    else
                    {
                        failed++;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    // One calendar's trouble doesn't hold up the others; it is read again in a few minutes
                    failed++;
                    logger.LogError(ex, "A stays calendar couldn't be brought up to date");
                    context.ChangeTracker.Clear();
                }
            }
            return $"{read} read, {failed} not read";
        }
    }

    // ---- What other sites read

    /// <param name="Text">A calendar file</param>
    public sealed record StayCalendarFile(string Text);

    /// <summary>
    /// Public, anonymous: a property's taken dates as a calendar file, for the other sites it is listed on.
    /// Found by the secret in its address. It says when the place is taken and nothing else: no guest, no
    /// price, no reason, and nothing to tell a guest's stay from dates the owner closed beyond a word.
    /// </summary>
    public record GetStayCalendarFileQuery(string? Key) : IRequest<StayCalendarFile>
    {
        // The key stays out of request logging
        public override string ToString() => nameof(GetStayCalendarFileQuery);
    }

    public class GetStayCalendarFileQueryHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<GetStayCalendarFileQuery, StayCalendarFile>
    {
        public const string NotFound = "There is no calendar at this address.";

        public async Task<StayCalendarFile> Handle(GetStayCalendarFileQuery request, CancellationToken cancellationToken)
        {
            if (!BookingLinkTokens.IsWellFormed(request.Key))
            {
                throw new NotFoundException(NotFound);
            }
            var property = await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.FeedKey == request.Key, cancellationToken);
            // The database compares without regard to case; the key is exact
            if (property == null || !string.Equals(property.FeedKey, request.Key, StringComparison.Ordinal))
            {
                throw new NotFoundException(NotFound);
            }

            var from = property.Today(timeProvider).AddDays(-1);
            var stays = await context.StayBookings.AsNoTracking()
                // A test stay never leaves this site: no other site closes its dates for one
                .Where(b => b.StayPropertyId == property.StayPropertyId && !b.IsTest && StayBookingStatuses.HasNights.Contains(b.Status) && b.CheckOut > from)
                .Select(b => new { Id = b.StayBookingId, Start = b.CheckIn, End = b.CheckOut }).ToListAsync(cancellationToken);
            var blocks = await context.StayBlocks.AsNoTracking()
                .Where(b => b.StayPropertyId == property.StayPropertyId && b.End > from)
                .Select(b => new { Id = b.StayBlockId, b.Start, b.End }).ToListAsync(cancellationToken);

            // The nights kept free after a stay booked here, and the ones held until a guest pays to change
            // their stay (which may be coming here from another property), as they are held. Never the ones
            // after a stay read from another site: that site would read its own reservation back as longer than it is.
            var held = await context.StayNights.AsNoTracking()
                .Where(n => n.StayPropertyId == property.StayPropertyId && (n.IsGap || n.StayChangeId != null) && n.StayBookingId != null && n.Night >= from
                    && context.StayBookings.Any(b => b.StayBookingId == n.StayBookingId && !b.IsTest && StayBookingStatuses.HasNights.Contains(b.Status)))
                .OrderBy(n => n.Night).Select(n => new { Id = n.StayBookingId!.Value, n.Night }).ToListAsync(cancellationToken);
            // One entry for each run of nights: a stay can have some before it and some after, and the days between may be anybody's
            var kept = held.GroupBy(n => n.Id).SelectMany(g => g.Select((n, i) => (n.Night, Run: n.Night.DayNumber - i)).GroupBy(n => n.Run)
                .Select((run, i) => (Id: $"{g.Key:N}-free{(i == 0 ? "" : $"-{i + 1}")}", Start: run.First().Night, End: run.Last().Night.AddDays(1), Words: "Not available")));

            var entries = stays.Select(s => (Id: s.Id.ToString("N"), s.Start, s.End, Words: "Reserved"))
                .Concat(kept)
                .Concat(blocks.Select(b => (Id: b.Id.ToString("N"), b.Start, b.End, Words: "Not available")))
                .OrderBy(e => e.Start).ThenBy(e => e.Id, StringComparer.Ordinal);
            return new StayCalendarFile(StayCalendarWriter.Write(property.Name, "stays.calendar", entries, timeProvider.GetUtcNow()));
        }
    }
}
