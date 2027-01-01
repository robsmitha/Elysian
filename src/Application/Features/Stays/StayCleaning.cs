using System.Globalization;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Testimonials;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Stays
{
    public sealed record StayCleanTick(string Text, bool Done);

    public sealed record StayCleanerModel(Guid Id, string Name, string Email, string? Phone);

    /// <param name="AfterStay">It follows a guest who leaves, wherever they booked</param>
    /// <param name="NextArrival">The next guest at that property</param>
    /// <param name="CleanerNote">The cleaner's words: plain text, encoded wherever it is shown</param>
    public sealed record StayCleanModel(Guid Id, Guid PropertyId, string PropertyName, DateOnly Day, string What, string Status, Guid? CleanerId, string? CleanerName, bool AfterStay,
        DateOnly? NextArrival, string? Note, string? CleanerNote, IReadOnlyList<StayCleanTick> Checklist, IReadOnlyList<Guid> Photos, DateTimeOffset? AskedAt, DateTimeOffset? DoneAt);

    public sealed record StayCleanPlace(Guid Id, string Name, DateOnly Today, Guid? CleanerId, IReadOnlyList<string> Tasks);

    public sealed record StayCleaningModel(IReadOnlyList<StayCleanModel> Cleans, IReadOnlyList<StayCleanerModel> Cleaners, IReadOnlyList<StayCleanPlace> Properties, int AskDays = StayCleaning.AskDays);

    /// <summary>One clean as its cleaner sees it, from the link in their email. Never who stays, their number, or what they paid.</summary>
    /// <param name="DoorCode">Only on the day, and only to somebody who said yes</param>
    public sealed record StayCleanPageModel(string PropertyName, IReadOnlyList<string> Address, string? Directions, string What, DateOnly Day, string When, string? Note, string Status,
        IReadOnlyList<StayCleanTick> Checklist, string? DoorCode, bool CodeOnTheDay, string? CleanerNote, int Photos, int MostPhotos = StayCleanPhoto.MaxPerClean)
    {
        public override string ToString() => nameof(StayCleanPageModel);
    }

    public sealed record StayCleanPhotoFile(string ContentType, byte[] Content);

    public static class StayCleaning
    {
        public const string Path = "/cleaning";
        public const string AfterStay = "Clean after a stay";

        /// <summary>Cleans are added this far ahead</summary>
        public const int DaysAhead = 60;

        /// <summary>A property's own cleaner is asked by themselves this long before. The owner can ask sooner.</summary>
        public const int AskDays = 14;

        /// <summary>
        /// Gives a property's usual cleaner and list to the cleans already waiting after its stays. One somebody
        /// was asked about keeps what they were told, and one given to somebody else stays theirs.
        /// </summary>
        public static async Task UseCleaningAsync(this ElysianContext context, StayProperty property, Guid? cleanerBefore, DateOnly today, CancellationToken cancellationToken)
        {
            var waiting = await context.StayCleans.Where(c => c.StayPropertyId == property.StayPropertyId && c.Status == StayCleanStatuses.Open && c.AskedAt == null && c.Day >= today
                && (c.StayBookingId != null || c.StayBlockId != null)).ToListAsync(cancellationToken);
            var list = StayDetails.WriteList(property.CleaningTasks().Select(t => new StayCleanTick(t, false)).ToList());
            foreach (var clean in waiting)
            {
                clean.ChecklistJson = list;
                if (clean.StayCleanerId == null || clean.StayCleanerId == cleanerBefore)
                {
                    clean.StayCleanerId = property.StayCleanerId;
                }
            }
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                // The sweep asked somebody in this moment, so that clean keeps what they were told. The page itself is saved.
                foreach (var entry in context.ChangeTracker.Entries<StayClean>().ToList())
                {
                    entry.State = EntityState.Detached;
                }
            }
        }
        public const int LinkDays = 14;
        public const int MaxOwnJobs = 500;

        public const string CleanerNotFound = "That cleaner isn't here any more. Choose another.";
        public const string NotFound = "That job isn't here any more.";
        public const string TooManyCleaners = "You have 50 cleaners, which is the most a site can hold.";
        public const string NoCleaner = "Choose who should do it first.";
        public const string NoSite = "Your site has no address yet, so there is no page for the link to open. Publish your site first.";
        public const string LinkOver = "This link doesn't work any more. Ask whoever sent it to you.";
        public const string NotNeeded = "This job isn't needed any more. There is nothing for you to do.";
        public const string TooManyPhotos = "That is as many photos as one job can hold.";
        public const string NotPhoto = "That isn't a photo we can take. Send a JPEG, PNG or WebP picture.";

        private static readonly CultureInfo English = CultureInfo.GetCultureInfo("en-US");

        public static readonly IReadOnlyList<string> Over = [StayCleanStatuses.Done, StayCleanStatuses.Cancelled];
        internal static readonly IReadOnlyList<string> Told = [StayCleanStatuses.Asked, StayCleanStatuses.Accepted, StayCleanStatuses.Started];

        public static string DayWords(DateOnly day) => day.ToString("dddd, MMMM d", English);

        public static IReadOnlyList<StayCleanTick> Checklist(this StayClean clean) => StayDetails.Read<List<StayCleanTick>>(clean.ChecklistJson) ?? [];

        /// <summary>"Friday, January 8. Guests leave by 11 AM, and the next arrive at 3 PM that day."</summary>
        public static string When(StayClean clean, StayProperty property, DateOnly? next)
        {
            var leaving = clean.StayBookingId != null || clean.StayBlockId != null ? $"Guests leave by {StayDetails.Hour(property.CheckOutTime)}" : null;
            var arriving = next is not { } day ? null : day == clean.Day ? $"the next arrive at {StayDetails.Hour(property.CheckInTime)} that day" : $"the next arrive on {DayWords(day)}";
            var rest = (leaving, arriving) switch
            {
                ({ } l, { } a) => $" {l}, and {a}.",
                ({ } l, null) => $" {l}.",
                (null, { } a) => $" {char.ToUpperInvariant(a[0])}{a[1..]}.",
                _ => string.Empty,
            };
            return $"{DayWords(clean.Day)}.{rest}";
        }

        /// <summary>The days somebody arrives, wherever they booked</summary>
        internal static async Task<ILookup<Guid, DateOnly>> ArrivalsAsync(this ElysianContext context, DateOnly from, CancellationToken cancellationToken)
        {
            var stays = await context.StayBookings.AsNoTracking().Where(b => b.Status == StayBookingStatuses.Confirmed && !b.IsTest && b.CheckIn >= from)
                .Select(b => new { b.StayPropertyId, Day = b.CheckIn }).ToListAsync(cancellationToken);
            var blocks = (await context.StayBlocks.AsNoTracking().Where(b => b.StayFeedId != null && b.Start >= from).ToListAsync(cancellationToken)).Where(b => b.IsSomebodyStaying())
                .Select(b => new { b.StayPropertyId, Day = b.Start });
            return stays.Concat(blocks).ToLookup(a => a.StayPropertyId, a => a.Day);
        }

        internal static DateOnly? NextAfter(this ILookup<Guid, DateOnly> arrivals, Guid propertyId, DateOnly day) =>
            arrivals[propertyId].Where(d => d >= day).Select(d => (DateOnly?)d).DefaultIfEmpty(null).Min();

        /// <summary>What a picture's first bytes say it is, whatever its sender said</summary>
        public static string? PhotoType(ReadOnlySpan<byte> bytes) =>
            bytes.Length > 12 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF ? "image/jpeg"
            : bytes.Length > 12 && bytes[..8].SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ? "image/png"
            : bytes.Length > 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes.Slice(8, 4).SequenceEqual("WEBP"u8) ? "image/webp" : null;

        public static async Task<StayCleaningModel> StayCleaningAsync(this ElysianContext context, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            var from = DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime).AddDays(-30);
            var properties = await context.StayProperties.AsNoTracking().Where(p => !p.GalleryOnly).OrderBy(p => p.SortOrder).ThenBy(p => p.Name).ToListAsync(cancellationToken);
            var names = properties.ToDictionary(p => p.StayPropertyId, p => p.Name);
            var cleaners = await context.StayCleaners.AsNoTracking().OrderBy(c => c.Name).ToListAsync(cancellationToken);
            var who = cleaners.ToDictionary(c => c.StayCleanerId, c => c.Name);
            var cleans = await context.StayCleans.AsNoTracking().Where(c => c.Day >= from).OrderBy(c => c.Day).ThenBy(c => c.CreatedAt).ToListAsync(cancellationToken);
            var ids = cleans.Select(c => c.StayCleanId).ToList();
            var photos = (await context.StayCleanPhotos.AsNoTracking().Where(p => ids.Contains(p.StayCleanId)).OrderBy(p => p.SentAt).Select(p => new { p.StayCleanId, p.StayCleanPhotoId })
                .ToListAsync(cancellationToken)).ToLookup(p => p.StayCleanId, p => p.StayCleanPhotoId);
            var arrivals = await context.ArrivalsAsync(from, cancellationToken);
            return new StayCleaningModel(
                [.. cleans.Where(c => names.ContainsKey(c.StayPropertyId)).Select(c => new StayCleanModel(c.StayCleanId, c.StayPropertyId, names[c.StayPropertyId], c.Day, c.What, c.Status, c.StayCleanerId,
                    c.StayCleanerId is { } id ? who.GetValueOrDefault(id) : null, c.StayBookingId != null || c.StayBlockId != null, arrivals.NextAfter(c.StayPropertyId, c.Day), c.Note, c.CleanerNote,
                    c.Checklist(), [.. photos[c.StayCleanId]], c.AskedAt, c.DoneAt))],
                [.. cleaners.Select(c => new StayCleanerModel(c.StayCleanerId, c.Name, c.Email, c.Phone))],
                [.. properties.Select(p => new StayCleanPlace(p.StayPropertyId, p.Name, p.Today(timeProvider), p.StayCleanerId, p.CleaningTasks()))]);
        }

        /// <summary>The clean a cleaner's key opens, or an answer that says nothing about whether there is one</summary>
        internal static async Task<(StayClean Clean, StayProperty Property)> CleanByTokenAsync(this ElysianContext context, string? token, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            var hash = BookingLinkTokens.IsWellFormed(token) ? BookingLinkTokens.Hash(token!) : throw new NotFoundException(LinkOver);
            var clean = await context.StayCleans.FirstOrDefaultAsync(c => c.TokenHash == hash, cancellationToken) ?? throw new NotFoundException(LinkOver);
            var property = await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == clean.StayPropertyId, cancellationToken) ?? throw new NotFoundException(LinkOver);
            if (property.Today(timeProvider) > clean.Day.AddDays(LinkDays))
            {
                throw new NotFoundException(LinkOver);
            }
            return clean.Status == StayCleanStatuses.Cancelled ? throw new NotFoundException(NotNeeded) : (clean, property);
        }

        internal static async Task<StayCleanPageModel> CleanPageAsync(this ElysianContext context, StayClean clean, StayProperty property, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            var yes = clean.Status is StayCleanStatuses.Accepted or StayCleanStatuses.Started or StayCleanStatuses.Done;
            var today = property.Today(timeProvider);
            var onTheDay = today == clean.Day || (today == clean.Day.AddDays(1) && clean.Status == StayCleanStatuses.Started);
            var next = (await context.ArrivalsAsync(clean.Day, cancellationToken)).NextAfter(property.StayPropertyId, clean.Day);
            return new StayCleanPageModel(property.Name, StayGuests.AddressLines(property) ?? [], yes ? property.CheckInInstructions : null, clean.What, clean.Day, When(clean, property, next), clean.Note, clean.Status,
                clean.Checklist(), yes && onTheDay ? property.DoorCode : null, property.DoorCode != null && !(yes && onTheDay) && today <= clean.Day, clean.CleanerNote,
                await context.StayCleanPhotos.CountAsync(p => p.StayCleanId == clean.StayCleanId, cancellationToken));
        }
    }

    /// <summary>Keeps the list of cleans level with who is staying, and writes to whoever does them</summary>
    public class StayCleans(ElysianContext context, BookingMailer mailer, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, TimeProvider timeProvider)
    {
        private const int MostEmailsARun = 20;

        private string SiteName => multiTenantContextAccessor.MultiTenantContext.TenantInfo?.Name ?? multiTenantContextAccessor.MultiTenantContext.TenantInfo?.Identifier ?? string.Empty;

        /// <summary>
        /// Adds a clean for each guest who leaves in the next sixty days, moves the ones whose stay moved, and
        /// calls off the ones whose stay was. It works out what is missing each time, so a run that never
        /// happened is made up for by the next, and nobody is asked twice.
        /// </summary>
        public async Task<int> SyncAsync(CancellationToken cancellationToken)
        {
            var (changed, emails) = (0, 0);
            (changed, emails) = await LetGoOfMovedAsync(cancellationToken);
            foreach (var property in await context.StayProperties.AsNoTracking().Where(p => !p.GalleryOnly).ToListAsync(cancellationToken))
            {
                var today = property.Today(timeProvider);
                var last = today.AddDays(StayCleaning.DaysAhead);
                var stays = await context.StayBookings.AsNoTracking().Where(b => b.StayPropertyId == property.StayPropertyId && b.Status == StayBookingStatuses.Confirmed && !b.IsTest && b.CheckOut >= today)
                    .Select(b => new { b.StayBookingId, b.CheckIn, b.CheckOut }).ToListAsync(cancellationToken);
                var blocks = (await context.StayBlocks.AsNoTracking().Where(b => b.StayPropertyId == property.StayPropertyId && b.StayFeedId != null && b.End >= today).ToListAsync(cancellationToken))
                    // One that lies over a stay booked here is that stay, read back from the other site
                    .Where(b => b.IsSomebodyStaying() && !stays.Any(s => s.CheckIn < b.End && b.Start < s.CheckOut)).DistinctBy(b => b.End).ToList();
                var leaving = stays.Select(s => (Key: s.StayBookingId, Booking: (Guid?)s.StayBookingId, Block: (Guid?)null, Day: s.CheckOut))
                    .Concat(blocks.Select(b => (Key: b.StayBlockId, Booking: (Guid?)null, Block: (Guid?)b.StayBlockId, Day: b.End))).ToDictionary(l => l.Key);

                var keys = leaving.Keys.ToList();
                var there = await context.StayCleans.Where(c => c.StayPropertyId == property.StayPropertyId && (c.StayBookingId != null || c.StayBlockId != null)
                    && (c.Day >= today || keys.Contains((c.StayBookingId ?? c.StayBlockId)!.Value))).ToListAsync(cancellationToken);
                var tell = new List<Func<Task>>();
                foreach (var clean in there.Where(c => !StayCleaning.Over.Contains(c.Status)))
                {
                    var told = StayCleaning.Told.Contains(clean.Status);
                    if (!leaving.TryGetValue((clean.StayBookingId ?? clean.StayBlockId)!.Value, out var now))
                    {
                        if (clean.Day > today || (clean.Day == today && clean.Status != StayCleanStatuses.Started))
                        {
                            var day = clean.Day;
                            clean.Status = StayCleanStatuses.Cancelled;
                            changed++;
                            if (told)
                            {
                                tell.Add(() => TellOffAsync(clean, property, day, cancellationToken));
                            }
                        }
                    }
                    else if (now.Day != clean.Day && clean.Status != StayCleanStatuses.Started)
                    {
                        clean.Day = now.Day;
                        changed++;
                        if (told)
                        {
                            tell.Add(() => AskAsync(clean, property, moved: true, cancellationToken));
                        }
                    }
                }

                var have = there.Select(c => (c.StayBookingId ?? c.StayBlockId)!.Value).ToHashSet();
                var tasks = property.CleaningTasks();
                foreach (var one in leaving.Values.Where(l => l.Day <= last && !have.Contains(l.Key)))
                {
                    context.StayCleans.Add(new StayClean
                    {
                        StayCleanId = Guid.NewGuid(), StayPropertyId = property.StayPropertyId, StayBookingId = one.Booking, StayBlockId = one.Block, Day = one.Day, What = StayCleaning.AfterStay,
                        StayCleanerId = property.StayCleanerId, Status = StayCleanStatuses.Open, ChecklistJson = StayDetails.WriteList(tasks.Select(t => new StayCleanTick(t, false)).ToList()),
                    });
                    changed++;
                }
                try
                {
                    await context.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateException)
                {
                    // Another run is doing the same, or a cleaner answered in this moment: the next run sees how it stands
                    foreach (var entry in context.ChangeTracker.Entries<StayClean>().ToList())
                    {
                        entry.State = EntityState.Detached;
                    }
                    continue;
                }
                foreach (var send in tell)
                {
                    await send();
                    emails++;
                }

                var askBy = today.AddDays(StayCleaning.AskDays);
                foreach (var clean in await context.StayCleans.Where(c => c.StayPropertyId == property.StayPropertyId && c.Status == StayCleanStatuses.Open && c.StayCleanerId != null && c.AskedAt == null
                    && c.Day >= today && c.Day <= askBy).OrderBy(c => c.Day).ToListAsync(cancellationToken))
                {
                    if (emails >= MostEmailsARun)
                    {
                        break;
                    }
                    if (await AskAsync(clean, property, moved: false, cancellationToken))
                    {
                        emails++;
                    }
                }
            }
            return changed;
        }

        /// <summary>Asks a clean's cleaner with a new link; the one before stops working. False when there is nobody to ask, or nowhere for the link to lead.</summary>
        public async Task<bool> AskAsync(StayClean clean, StayProperty property, bool moved, CancellationToken cancellationToken)
        {
            if (clean.StayCleanerId is not { } id || await context.StayCleaners.AsNoTracking().FirstOrDefaultAsync(c => c.StayCleanerId == id, cancellationToken) is not { } cleaner
                || await context.PrimaryUrlAsync(cancellationToken) is not { } site)
            {
                return false;
            }
            var token = BookingLinkTokens.New();
            (clean.TokenHash, clean.Status, clean.AskedAt) = (BookingLinkTokens.Hash(token), StayCleanStatuses.Asked, timeProvider.GetUtcNow());
            try
            {
                // Marked first, so a run cut short and run again doesn't ask twice
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateConcurrencyException)
            {
                await context.Entry(clean).ReloadAsync(cancellationToken);
                return false;
            }
            var next = (await context.ArrivalsAsync(clean.Day, cancellationToken)).NextAfter(property.StayPropertyId, clean.Day);
            var (when, link) = (StayCleaning.When(clean, property, next), $"{site}{StayCleaning.Path}#c={token}");
            await SendAsync(property, clean.Day, () => moved ? StayEmails.CleanerMoved(cleaner.Email, cleaner.Name, property.Name, when, link, SiteName, mailer.Settings)
                : StayEmails.CleanerAsked(cleaner.Email, cleaner.Name, property.Name, clean.What, when, clean.Note, link, SiteName, mailer.Settings), cancellationToken);
            return true;
        }

        /// <summary>Tells whoever was going to do it that it is off</summary>
        /// <summary>
        /// A stay moved to another property leaves the clean it had behind: it is called off there and no
        /// longer the stay's, so that the other property can have one of its own, and so can this one if the stay comes back.
        /// </summary>
        private async Task<(int Changed, int Emails)> LetGoOfMovedAsync(CancellationToken cancellationToken)
        {
            var behind = await context.StayCleans.Where(c => c.StayBookingId != null
                && context.StayBookings.Any(b => b.StayBookingId == c.StayBookingId && b.StayPropertyId != c.StayPropertyId)).ToListAsync(cancellationToken);
            if (behind.Count == 0)
            {
                return (0, 0);
            }
            var tell = new List<StayClean>();
            foreach (var clean in behind)
            {
                clean.StayBookingId = null;
                if (!StayCleaning.Over.Contains(clean.Status) && clean.Status != StayCleanStatuses.Started)
                {
                    if (StayCleaning.Told.Contains(clean.Status))
                    {
                        tell.Add(clean);
                    }
                    clean.Status = StayCleanStatuses.Cancelled;
                }
            }
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // Another run is doing the same, or a cleaner answered in this moment: the next run sees how it stands
                foreach (var entry in context.ChangeTracker.Entries<StayClean>().ToList())
                {
                    entry.State = EntityState.Detached;
                }
                return (0, 0);
            }
            foreach (var clean in tell)
            {
                if (await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == clean.StayPropertyId, cancellationToken) is { } property && clean.Day >= property.Today(timeProvider))
                {
                    await TellOffAsync(clean, property, clean.Day, cancellationToken);
                }
            }
            return (behind.Count, tell.Count);
        }

        public async Task TellOffAsync(StayClean clean, StayProperty property, DateOnly day, CancellationToken cancellationToken, Guid? cleanerId = null)
        {
            if ((cleanerId ?? clean.StayCleanerId) is { } id && await context.StayCleaners.AsNoTracking().FirstOrDefaultAsync(c => c.StayCleanerId == id, cancellationToken) is { } cleaner)
            {
                await SendAsync(property, day, () => StayEmails.CleanerCalledOff(cleaner.Email, cleaner.Name, property.Name, $"{StayCleaning.DayWords(day)}.", SiteName, mailer.Settings), cancellationToken);
            }
        }

        public async Task TellOwnerAsync(StayClean clean, StayProperty property, string what, CancellationToken cancellationToken)
        {
            var who = clean.StayCleanerId is { } id ? await context.StayCleaners.AsNoTracking().Where(c => c.StayCleanerId == id).Select(c => c.Name).FirstOrDefaultAsync(cancellationToken) : null;
            await mailer.TellOwnerAsync(to => StayEmails.OwnerClean(to, property.Name, $"{who ?? "Your cleaner"} {what}", StayCleaning.DayWords(clean.Day), clean.CleanerNote, mailer.Settings), cancellationToken);
        }

        private Task<bool> SendAsync(StayProperty property, DateOnly day, Func<Interfaces.OutgoingEmail> email, CancellationToken cancellationToken) =>
            mailer.TellClientAsync(property.Slug, new DateTimeOffset(day.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero), email, cancellationToken);
    }

    // ---- The owner's page

    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetStayCleaningQuery : IRequest<StayCleaningModel>;

    public class GetStayCleaningQueryHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<GetStayCleaningQuery, StayCleaningModel>
    {
        public Task<StayCleaningModel> Handle(GetStayCleaningQuery request, CancellationToken cancellationToken) => context.StayCleaningAsync(timeProvider, cancellationToken);
    }

    /// <summary>Adds somebody who cleans, or changes one</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveStayCleanerCommand(Guid? Id, string? Name, string? Email, string? Phone) : IRequest<StayCleaningModel>
    {
        public override string ToString() => $"{nameof(SaveStayCleanerCommand)} {{ Id = {Id} }}";
    }

    public class SaveStayCleanerCommandValidator : AbstractValidator<SaveStayCleanerCommand>
    {
        public SaveStayCleanerCommandValidator()
        {
            RuleFor(v => v.Name).Must(n => SiteTestimonials.CleanLine(n) is { Length: <= 80 }).WithMessage("Give their name, up to 80 characters.");
            RuleFor(v => v.Email).Must(e => !string.IsNullOrWhiteSpace(e)).WithMessage("They need an email address: that is how they are asked.").EmailAddress().MaximumLength(254)
                .WithMessage("That email address doesn't look right.");
            RuleFor(v => v.Phone).Must(p => (SiteTestimonials.CleanLine(p)?.Length ?? 0) <= 40).WithMessage("A phone number must be 40 characters or fewer.");
        }
    }

    public class SaveStayCleanerCommandHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<SaveStayCleanerCommand, StayCleaningModel>
    {
        public async Task<StayCleaningModel> Handle(SaveStayCleanerCommand request, CancellationToken cancellationToken)
        {
            StayCleaner cleaner;
            if (request.Id is { } id)
            {
                cleaner = await context.StayCleaners.FirstOrDefaultAsync(c => c.StayCleanerId == id, cancellationToken) ?? throw new NotFoundException(StayCleaning.CleanerNotFound);
            }
            else
            {
                if (await context.StayCleaners.CountAsync(cancellationToken) >= StayCleaner.MaxPerSite)
                {
                    throw new ConflictException(StayCleaning.TooManyCleaners);
                }
                context.StayCleaners.Add(cleaner = new StayCleaner { StayCleanerId = Guid.NewGuid() });
            }
            (cleaner.Name, cleaner.Email, cleaner.Phone) = (SiteTestimonials.CleanLine(request.Name)!, request.Email!.Trim().ToLowerInvariant(), SiteTestimonials.CleanLine(request.Phone));
            await context.SaveChangesAsync(cancellationToken);
            return await context.StayCleaningAsync(timeProvider, cancellationToken);
        }
    }

    /// <summary>Removes a cleaner. What they were going to do needs somebody else, and their links stop working.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DeleteStayCleanerCommand(Guid Id) : IRequest<StayCleaningModel>;

    public class DeleteStayCleanerCommandHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<DeleteStayCleanerCommand, StayCleaningModel>
    {
        public async Task<StayCleaningModel> Handle(DeleteStayCleanerCommand request, CancellationToken cancellationToken)
        {
            var cleaner = await context.StayCleaners.FirstOrDefaultAsync(c => c.StayCleanerId == request.Id, cancellationToken) ?? throw new NotFoundException(StayCleaning.CleanerNotFound);
            (await context.StayProperties.Where(p => p.StayCleanerId == cleaner.StayCleanerId).ToListAsync(cancellationToken)).ForEach(p => p.StayCleanerId = null);
            foreach (var clean in await context.StayCleans.Where(c => c.StayCleanerId == cleaner.StayCleanerId && !StayCleaning.Over.Contains(c.Status)).ToListAsync(cancellationToken))
            {
                (clean.StayCleanerId, clean.Status, clean.TokenHash, clean.AskedAt) = (null, StayCleanStatuses.Open, null, null);
            }
            context.StayCleaners.Remove(cleaner);
            await context.SaveChangesAsync(cancellationToken);
            return await context.StayCleaningAsync(timeProvider, cancellationToken);
        }
    }

    /// <summary>Adds a job of the owner's own, or changes who does one, its day and what is said about it</summary>
    /// <param name="Day">Kept as it is on one that follows a stay</param>
    /// <param name="Ask">Email them now. Somebody new is always asked.</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveStayCleanCommand(Guid? Id, Guid PropertyId, DateOnly Day, string? What, Guid? CleanerId, string? Note, bool Ask = false) : IRequest<StayCleaningModel>;

    public class SaveStayCleanCommandValidator : AbstractValidator<SaveStayCleanCommand>
    {
        public SaveStayCleanCommandValidator()
        {
            RuleFor(v => v.What).Must(w => SiteTestimonials.CleanLine(w) is { Length: <= 80 }).WithMessage("Say what needs doing, in 80 characters or fewer.");
            StayPropertyRules.Text(RuleFor(v => v.Note), StayClean.MaxNoteLength, "The note");
            RuleFor(v => v.Day).Must(d => d.Year is >= 2020 and < 2200).WithMessage("Choose a day.");
            RuleFor(v => v.CleanerId).Must((v, id) => !v.Ask || id != null).WithMessage(StayCleaning.NoCleaner);
        }
    }

    public class SaveStayCleanCommandHandler(ElysianContext context, StayCleans cleans, TimeProvider timeProvider) : IRequestHandler<SaveStayCleanCommand, StayCleaningModel>
    {
        public async Task<StayCleaningModel> Handle(SaveStayCleanCommand request, CancellationToken cancellationToken)
        {
            if (request.CleanerId is { } cleanerId && !await context.StayCleaners.AnyAsync(c => c.StayCleanerId == cleanerId, cancellationToken))
            {
                throw new ConflictException(StayCleaning.CleanerNotFound);
            }
            StayClean clean;
            if (request.Id is { } id)
            {
                clean = await context.StayCleans.FirstOrDefaultAsync(c => c.StayCleanId == id, cancellationToken) ?? throw new NotFoundException(StayCleaning.NotFound);
            }
            else
            {
                await context.StayPropertyAsync(request.PropertyId, cancellationToken);
                if (await context.StayCleans.CountAsync(c => c.StayBookingId == null && c.StayBlockId == null, cancellationToken) >= StayCleaning.MaxOwnJobs)
                {
                    throw new ConflictException("You have a lot of jobs here already. Remove some old ones first.");
                }
                context.StayCleans.Add(clean = new StayClean { StayCleanId = Guid.NewGuid(), StayPropertyId = request.PropertyId, Status = StayCleanStatuses.Open });
            }
            var property = await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == clean.StayPropertyId, cancellationToken) ?? throw new NotFoundException(StayProperties.NotFound);
            if (request.Ask && await context.PrimaryUrlAsync(cancellationToken) == null)
            {
                throw new ConflictException(StayCleaning.NoSite);
            }
            var (before, day, told) = (clean.StayCleanerId, clean.Day, StayCleaning.Told.Contains(clean.Status));
            clean.What = SiteTestimonials.CleanLine(request.What)!;
            clean.Note = StayProperties.CleanText(request.Note);
            if (clean.StayBookingId == null && clean.StayBlockId == null)
            {
                clean.Day = request.Day;
            }
            clean.StayCleanerId = request.CleanerId;
            var someoneElse = request.Id != null && before != request.CleanerId;
            if (someoneElse)
            {
                (clean.Status, clean.TokenHash, clean.AskedAt) = (StayCleanStatuses.Open, null, null);
            }
            await context.SaveStayAsync(cancellationToken);
            if (someoneElse && told && before != null)
            {
                await cleans.TellOffAsync(clean, property, day, cancellationToken, before);
            }
            var moved = !someoneElse && told && clean.Day != day;
            if (request.CleanerId != null && (request.Ask || moved || (someoneElse && told)))
            {
                await cleans.AskAsync(clean, property, moved, cancellationToken);
            }
            return await context.StayCleaningAsync(timeProvider, cancellationToken);
        }
    }

    /// <summary>The owner marks a job done, not needed, or to do after all</summary>
    /// <param name="Status">"done", "cancelled" or "open"</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SetStayCleanStatusCommand(Guid Id, string? Status) : IRequest<StayCleaningModel>;

    public class SetStayCleanStatusCommandValidator : AbstractValidator<SetStayCleanStatusCommand>
    {
        public SetStayCleanStatusCommandValidator() =>
            RuleFor(v => v.Status).Must(s => s is StayCleanStatuses.Done or StayCleanStatuses.Cancelled or StayCleanStatuses.Open).WithMessage("Choose what to mark it as.");
    }

    public class SetStayCleanStatusCommandHandler(ElysianContext context, StayCleans cleans, TimeProvider timeProvider) : IRequestHandler<SetStayCleanStatusCommand, StayCleaningModel>
    {
        public async Task<StayCleaningModel> Handle(SetStayCleanStatusCommand request, CancellationToken cancellationToken)
        {
            var clean = await context.StayCleans.FirstOrDefaultAsync(c => c.StayCleanId == request.Id, cancellationToken) ?? throw new NotFoundException(StayCleaning.NotFound);
            var told = StayCleaning.Told.Contains(clean.Status);
            if (clean.Status != request.Status)
            {
                clean.Status = request.Status!;
                clean.DoneAt = request.Status == StayCleanStatuses.Done ? timeProvider.GetUtcNow() : null;
                if (request.Status == StayCleanStatuses.Open)
                {
                    (clean.TokenHash, clean.StartedAt) = (null, null);
                    // The owner opened it again themselves, so they say when somebody is asked
                    clean.AskedAt = timeProvider.GetUtcNow();
                }
                await context.SaveStayAsync(cancellationToken);
                if (told && request.Status != StayCleanStatuses.Done
                    && await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == clean.StayPropertyId, cancellationToken) is { } property)
                {
                    await cleans.TellOffAsync(clean, property, clean.Day, cancellationToken);
                }
            }
            return await context.StayCleaningAsync(timeProvider, cancellationToken);
        }
    }

    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetStayCleanPhotoQuery(Guid Id) : IRequest<StayCleanPhotoFile>;

    public class GetStayCleanPhotoQueryHandler(ElysianContext context) : IRequestHandler<GetStayCleanPhotoQuery, StayCleanPhotoFile>
    {
        public async Task<StayCleanPhotoFile> Handle(GetStayCleanPhotoQuery request, CancellationToken cancellationToken) =>
            await context.StayCleanPhotos.AsNoTracking().Where(p => p.StayCleanPhotoId == request.Id).Select(p => new StayCleanPhotoFile(p.ContentType, p.Content)).FirstOrDefaultAsync(cancellationToken)
                ?? throw new NotFoundException("That photo isn't here any more.");
    }

    // ---- The cleaner's page. Public, anonymous: the key in the link is what opens it.

    public record GetStayCleanPageQuery(string? Token) : IRequest<StayCleanPageModel>
    {
        public override string ToString() => nameof(GetStayCleanPageQuery);
    }

    public class GetStayCleanPageQueryHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<GetStayCleanPageQuery, StayCleanPageModel>
    {
        public async Task<StayCleanPageModel> Handle(GetStayCleanPageQuery request, CancellationToken cancellationToken)
        {
            var (clean, property) = await context.CleanByTokenAsync(request.Token, timeProvider, cancellationToken);
            return await context.CleanPageAsync(clean, property, timeProvider, cancellationToken);
        }
    }

    /// <summary>A cleaner says yes or no, that they have begun or finished, what they ticked, and what they found</summary>
    /// <param name="Action">"yes", "no", "start", "done", or null to keep the ticks and the note alone</param>
    /// <param name="Ticks">One for each line of the list, in its order; left out, kept as they are</param>
    /// <param name="Note">Left out, kept as it is</param>
    public record UpdateStayCleanCommand(string? Token, string? Action, IReadOnlyList<bool>? Ticks = null, string? Note = null) : IRequest<StayCleanPageModel>
    {
        public override string ToString() => nameof(UpdateStayCleanCommand);
    }

    public class UpdateStayCleanCommandValidator : AbstractValidator<UpdateStayCleanCommand>
    {
        public UpdateStayCleanCommandValidator()
        {
            RuleFor(v => v.Action).Must(a => a is null or "yes" or "no" or "start" or "done").WithMessage("Something went wrong. Reload the page and try again.");
            StayPropertyRules.Text(RuleFor(v => v.Note), StayClean.MaxNoteLength, "What you found");
        }
    }

    public class UpdateStayCleanCommandHandler(ElysianContext context, StayCleans cleans, TimeProvider timeProvider) : IRequestHandler<UpdateStayCleanCommand, StayCleanPageModel>
    {
        public async Task<StayCleanPageModel> Handle(UpdateStayCleanCommand request, CancellationToken cancellationToken)
        {
            var (clean, property) = await context.CleanByTokenAsync(request.Token, timeProvider, cancellationToken);
            var (before, noteBefore, now) = (clean.Status, clean.CleanerNote, timeProvider.GetUtcNow());
            clean.Status = (request.Action, clean.Status) switch
            {
                ("yes", StayCleanStatuses.Asked or StayCleanStatuses.Declined or StayCleanStatuses.Open) => StayCleanStatuses.Accepted,
                ("no", StayCleanStatuses.Asked or StayCleanStatuses.Accepted or StayCleanStatuses.Open) => StayCleanStatuses.Declined,
                ("start", StayCleanStatuses.Accepted or StayCleanStatuses.Asked) => StayCleanStatuses.Started,
                ("done", StayCleanStatuses.Accepted or StayCleanStatuses.Started or StayCleanStatuses.Asked) => StayCleanStatuses.Done,
                _ => clean.Status,
            };
            if (request.Action == "start" && clean.Status != before)
            {
                clean.StartedAt = now;
            }
            if (request.Action == "done" && clean.Status != before)
            {
                clean.DoneAt = now;
            }
            if (request.Ticks != null && clean.Checklist() is { Count: > 0 } list && request.Ticks.Count == list.Count)
            {
                clean.ChecklistJson = StayDetails.WriteList(list.Select((t, i) => t with { Done = request.Ticks[i] }).ToList());
            }
            if (request.Note != null)
            {
                clean.CleanerNote = StayProperties.CleanText(request.Note);
            }
            await context.SaveStayAsync(cancellationToken);
            if (clean.Status == StayCleanStatuses.Declined && before != StayCleanStatuses.Declined)
            {
                await cleans.TellOwnerAsync(clean, property, "can't do it", cancellationToken);
            }
            else if (clean.CleanerNote != null && ((clean.Status == StayCleanStatuses.Done && before != StayCleanStatuses.Done) || (clean.CleanerNote != noteBefore && before == StayCleanStatuses.Done)))
            {
                // Once, when they finish, and not each time a word is saved along the way
                await cleans.TellOwnerAsync(clean, property, "found something", cancellationToken);
            }
            return await context.CleanPageAsync(clean, property, timeProvider, cancellationToken);
        }
    }

    /// <summary>A photo from a cleaner, made small in their browser. Kept in the database, and never where the public can reach it.</summary>
    /// <param name="Content">Base64</param>
    public record AddStayCleanPhotoCommand(string? Token, string? Content) : IRequest<StayCleanPageModel>
    {
        public override string ToString() => nameof(AddStayCleanPhotoCommand);
    }

    public class AddStayCleanPhotoCommandValidator : AbstractValidator<AddStayCleanPhotoCommand>
    {
        public AddStayCleanPhotoCommandValidator() => RuleFor(v => v.Content).NotEmpty().WithMessage(StayCleaning.NotPhoto)
            .Must(c => c == null || c.Length <= StayCleanPhoto.MaxBytes * 4 / 3 + 8).WithMessage("That photo is too large. Try a smaller one.");
    }

    public class AddStayCleanPhotoCommandHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<AddStayCleanPhotoCommand, StayCleanPageModel>
    {
        public async Task<StayCleanPageModel> Handle(AddStayCleanPhotoCommand request, CancellationToken cancellationToken)
        {
            var (clean, property) = await context.CleanByTokenAsync(request.Token, timeProvider, cancellationToken);
            var bytes = new byte[request.Content!.Length * 3 / 4 + 4];
            if (!Convert.TryFromBase64String(request.Content, bytes, out var length) || length > StayCleanPhoto.MaxBytes || StayCleaning.PhotoType(bytes.AsSpan(0, length)) is not { } type)
            {
                throw new ConflictException(StayCleaning.NotPhoto);
            }
            if (await context.StayCleanPhotos.CountAsync(p => p.StayCleanId == clean.StayCleanId, cancellationToken) >= StayCleanPhoto.MaxPerClean)
            {
                throw new ConflictException(StayCleaning.TooManyPhotos);
            }
            context.StayCleanPhotos.Add(new StayCleanPhoto { StayCleanPhotoId = Guid.NewGuid(), StayCleanId = clean.StayCleanId, ContentType = type, Content = bytes[..length], SentAt = timeProvider.GetUtcNow() });
            await context.SaveChangesAsync(cancellationToken);
            return await context.CleanPageAsync(clean, property, timeProvider, cancellationToken);
        }
    }
}
