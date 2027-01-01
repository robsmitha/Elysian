using Elysian.Application.Exceptions;
using Elysian.Application.Features.Testimonials;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Stays
{
    /// <param name="ShowsOn">When it goes on the site by itself; null once it has been decided</param>
    /// <param name="Reference">The stay it is about; null on one brought in</param>
    public sealed record StayReviewModel(Guid Id, Guid PropertyId, string PropertyName, string Name, int? Stars, string Text, DateOnly StayedOn, string Source, string Status,
        string? Reply, DateTimeOffset At, DateTimeOffset? ShowsOn, Guid? BookingId, string? Reference);

    /// <param name="Average">Null while any guest's review is left off, or there are none</param>
    public sealed record StayReviewScoreModel(Guid PropertyId, string PropertyName, decimal? Average, int Guests, int LeftOff, int Brought);

    public sealed record StayReviewsModel(IReadOnlyList<StayReviewModel> Items, IReadOnlyList<StayReviewScoreModel> Scores, int WaitDays = StayReviews.WaitDays);

    public static class StayReviews
    {
        /// <summary>A guest's review goes on the site by itself after this long, unless its owner left it off</summary>
        public const int WaitDays = 7;
        public const int AskDaysAfter = 2;
        public const int AskUntilDays = 14;

        /// <summary>How long after leaving a guest can still write one</summary>
        public const int OpenDays = 90;
        public const int MostPublished = 40;

        public const string NotFound = "That review isn't here any more.";
        public const string NotOpen = "A review can be left once your stay is over, and once for each stay.";
        public const string GuestsOwn = "A guest wrote this one, so it can be left off your site but not deleted.";
        public const string TooMany = "This property has as many reviews as a site can hold.";

        public static async Task<bool> CanReviewAsync(this ElysianContext context, StayBooking booking, DateOnly today, CancellationToken cancellationToken) =>
            booking.Status == StayBookingStatuses.Confirmed && !booking.IsTest && today >= booking.CheckOut && today <= booking.CheckOut.AddDays(OpenDays)
            && !await context.StayReviews.AnyAsync(r => r.StayBookingId == booking.StayBookingId, cancellationToken);

        /// <summary>
        /// The average of what guests who booked here gave. None once one of theirs is left off: an average of the
        /// ones a host picked would say something untrue. Ones from other sites are never in it.
        /// </summary>
        public static decimal? Average(IEnumerable<StayReview> reviews)
        {
            var guests = reviews.Where(r => r.Source == StayReviewSources.Guest).ToList();
            var shown = guests.Where(r => r.Status == StayReviewStatuses.Shown && r.Stars != null).Select(r => (decimal)r.Stars!.Value).ToList();
            return shown.Count == 0 || guests.Any(r => r.Status == StayReviewStatuses.Off) ? null : Math.Round(shown.Average(), 1, MidpointRounding.AwayFromZero);
        }

        public static async Task<StayReviewsModel> StayReviewsAsync(this ElysianContext context, CancellationToken cancellationToken)
        {
            var reviews = await context.StayReviews.AsNoTracking().OrderByDescending(r => r.CreatedAt).ToListAsync(cancellationToken);
            var properties = await context.StayProperties.AsNoTracking().Where(p => !p.GalleryOnly).OrderBy(p => p.SortOrder).Select(p => new { p.StayPropertyId, p.Name }).ToListAsync(cancellationToken);
            var names = properties.ToDictionary(p => p.StayPropertyId, p => p.Name);
            var bookingIds = reviews.Where(r => r.StayBookingId != null).Select(r => r.StayBookingId!.Value).ToList();
            var references = await context.StayBookings.AsNoTracking().Where(b => bookingIds.Contains(b.StayBookingId)).ToDictionaryAsync(b => b.StayBookingId, b => b.Reference, cancellationToken);
            var byProperty = reviews.ToLookup(r => r.StayPropertyId);
            return new StayReviewsModel(
                [.. reviews.Select(r => new StayReviewModel(r.StayReviewId, r.StayPropertyId, names.GetValueOrDefault(r.StayPropertyId, string.Empty), r.Name, r.Stars, r.Text, r.StayedOn, r.Source, r.Status,
                    r.Reply, r.CreatedAt, r.Status == StayReviewStatuses.Waiting ? r.CreatedAt.AddDays(WaitDays) : null, r.StayBookingId,
                    r.StayBookingId is { } id ? references.GetValueOrDefault(id) : null))],
                [.. properties.Select(p =>
                {
                    var all = byProperty[p.StayPropertyId].ToList();
                    var guests = all.Where(r => r.Source == StayReviewSources.Guest).ToList();
                    return new StayReviewScoreModel(p.StayPropertyId, p.Name, Average(all), guests.Count(r => r.Status == StayReviewStatuses.Shown),
                        guests.Count(r => r.Status == StayReviewStatuses.Off), all.Count - guests.Count);
                })]);
        }
    }

    /// <summary>Asking guests for reviews, and putting them on the site when nobody has said otherwise</summary>
    public class StayReviewWork(ElysianContext context, StayPayments payments, StayPropertyReader reader, TimeProvider timeProvider)
    {
        public StayPayments Payments => payments;

        /// <summary>Two days after a guest leaves they are asked, once</summary>
        public async Task<int> AskAsync(CancellationToken cancellationToken)
        {
            var now = timeProvider.GetUtcNow();
            var day = DateOnly.FromDateTime(now.UtcDateTime);
            var (from, to) = (day.AddDays(-StayReviews.AskUntilDays), day.AddDays(1 - StayReviews.AskDaysAfter));
            var left = await context.StayBookings
                .Where(b => b.Status == StayBookingStatuses.Confirmed && !b.IsTest && b.GuestEmail != null && b.ReviewAskedAt == null && b.CheckOut >= from && b.CheckOut <= to)
                .OrderBy(b => b.CheckOut).Take(200).ToListAsync(cancellationToken);
            if (left.Count == 0 || await Sites.SiteAddress.PrimaryUrlAsync(context, cancellationToken) == null)
            {
                return 0;
            }
            var asked = 0;
            foreach (var booking in left)
            {
                if (await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == booking.StayPropertyId, cancellationToken) is not { } property
                    || property.Today(timeProvider) is var today && (today < booking.CheckOut.AddDays(StayReviews.AskDaysAfter) || !await context.CanReviewAsync(booking, today, cancellationToken)))
                {
                    continue;
                }
                booking.ReviewAskedAt = now;
                try
                {
                    await context.SaveChangesAsync(cancellationToken);
                }
                catch (DbUpdateConcurrencyException)
                {
                    await context.Entry(booking).ReloadAsync(cancellationToken);
                    continue;
                }
                await payments.TellAsync(booking, (stay, link) => StayEmails.GuestReviewAsked(stay, link!, payments.MailSettings), null, cancellationToken);
                asked++;
            }
            return asked;
        }

        public async Task<int> ShowAsync(CancellationToken cancellationToken)
        {
            var before = timeProvider.GetUtcNow().AddDays(-StayReviews.WaitDays);
            var due = await context.StayReviews.Where(r => r.Status == StayReviewStatuses.Waiting && r.CreatedAt <= before).ToListAsync(cancellationToken);
            if (due.Count == 0)
            {
                return 0;
            }
            due.ForEach(r => r.Status = StayReviewStatuses.Shown);
            await context.SaveChangesAsync(cancellationToken);
            await reader.PublishAsync(true, cancellationToken);
            return due.Count;
        }

        public async Task<StayReviewsModel> SavedAsync(Guid propertyId, CancellationToken cancellationToken)
        {
            await context.SaveChangesAsync(cancellationToken);
            await reader.PublishAsync(await context.StayProperties.AnyAsync(p => p.StayPropertyId == propertyId && p.Status == StayPropertyStatuses.Listed, cancellationToken), cancellationToken);
            return await context.StayReviewsAsync(cancellationToken);
        }
    }

    /// <summary>Public, anonymous: a guest whose stay is over says how it was. Once for each stay.</summary>
    public record LeaveStayReviewCommand(string? Token, int Stars, string? Text) : IRequest<StayGuestBookingModel>
    {
        public override string ToString() => nameof(LeaveStayReviewCommand);
    }

    public class LeaveStayReviewCommandValidator : AbstractValidator<LeaveStayReviewCommand>
    {
        public LeaveStayReviewCommandValidator()
        {
            RuleFor(v => v.Stars).InclusiveBetween(1, 5).WithMessage("Choose from one to five stars.");
            RuleFor(v => v.Text)
                .Must(t => StayProperties.CleanText(t) != null).WithMessage("Say a few words about your stay.")
                .Must(t => (StayProperties.CleanText(t)?.Length ?? 0) <= StayReview.MaxTextLength).WithMessage($"A review must be {StayReview.MaxTextLength:N0} characters or fewer.");
        }
    }

    public class LeaveStayReviewCommandHandler(ElysianContext context, StayPayments payments, StayRequests requests) : IRequestHandler<LeaveStayReviewCommand, StayGuestBookingModel>
    {
        public async Task<StayGuestBookingModel> Handle(LeaveStayReviewCommand request, CancellationToken cancellationToken)
        {
            var booking = await context.StayByTokenAsync(request.Token, cancellationToken);
            if (!await context.CanReviewAsync(booking, await requests.TodayAsync(booking, cancellationToken), cancellationToken)
                || !await context.StayProperties.AnyAsync(p => p.StayPropertyId == booking.StayPropertyId, cancellationToken))
            {
                throw new ConflictException(StayReviews.NotOpen);
            }
            var first = booking.GuestName.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "A guest";
            var review = new StayReview
            {
                StayReviewId = Guid.NewGuid(), StayPropertyId = booking.StayPropertyId, StayBookingId = booking.StayBookingId, Name = first.Length > 60 ? first[..60] : first, Stars = request.Stars,
                Text = StayProperties.CleanText(request.Text)!, StayedOn = new DateOnly(booking.CheckIn.Year, booking.CheckIn.Month, 1), Source = StayReviewSources.Guest, Status = StayReviewStatuses.Waiting,
            };
            context.StayReviews.Add(review);
            try
            {
                await context.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                // The same review sent twice at once: the other one is kept
                context.Entry(review).State = EntityState.Detached;
                throw new ConflictException(StayReviews.NotOpen);
            }
            await payments.TellAsync(booking, null, (stay, to) => StayEmails.OwnerReviewed(stay, request.Stars, review.Text, StayReviews.WaitDays, to, payments.MailSettings), cancellationToken);
            return await payments.GuestModelAsync(booking, null, cancellationToken);
        }
    }

    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetStayReviewsQuery : IRequest<StayReviewsModel>;

    public class GetStayReviewsQueryHandler(ElysianContext context) : IRequestHandler<GetStayReviewsQuery, StayReviewsModel>
    {
        public Task<StayReviewsModel> Handle(GetStayReviewsQuery request, CancellationToken cancellationToken) => context.StayReviewsAsync(cancellationToken);
    }

    /// <summary>Shows a review, leaves it off, or answers it. Its words are never changed.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SetStayReviewCommand(Guid Id, string? Status, string? Reply) : IRequest<StayReviewsModel>;

    public class SetStayReviewCommandValidator : AbstractValidator<SetStayReviewCommand>
    {
        public SetStayReviewCommandValidator()
        {
            RuleFor(v => v.Status).Must(s => s is StayReviewStatuses.Waiting or StayReviewStatuses.Shown or StayReviewStatuses.Off).WithMessage("Choose whether it is shown.");
            StayPropertyRules.Text(RuleFor(v => v.Reply), StayReview.MaxReplyLength, "A reply");
        }
    }

    public class SetStayReviewCommandHandler(ElysianContext context, StayReviewWork work) : IRequestHandler<SetStayReviewCommand, StayReviewsModel>
    {
        public async Task<StayReviewsModel> Handle(SetStayReviewCommand request, CancellationToken cancellationToken)
        {
            var review = await context.StayReviews.FirstOrDefaultAsync(r => r.StayReviewId == request.Id, cancellationToken) ?? throw new NotFoundException(StayReviews.NotFound);
            (review.Status, review.Reply) = (request.Status!, StayProperties.CleanText(request.Reply));
            return await work.SavedAsync(review.StayPropertyId, cancellationToken);
        }
    }

    /// <summary>Brings in a review a guest left on another site. It is shown as from there, and never counted in the average.</summary>
    /// <param name="StayedOn">Any day of the month they stayed</param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record BringStayReviewCommand(Guid PropertyId, string? Name, int? Stars, string? Text, DateOnly StayedOn, string? Source) : IRequest<StayReviewsModel>;

    public class BringStayReviewCommandValidator : AbstractValidator<BringStayReviewCommand>
    {
        public BringStayReviewCommandValidator()
        {
            RuleFor(v => v.Name).Must(n => SiteTestimonials.CleanLine(n) is { Length: <= 60 }).WithMessage("Give the guest's first name, up to 60 characters.");
            RuleFor(v => v.Stars).Must(s => s is null or (>= 1 and <= 5)).WithMessage("Stars must be between one and five, or left out.");
            RuleFor(v => v.Text).Must(t => StayProperties.CleanText(t) is { Length: <= StayReview.MaxTextLength }).WithMessage($"Paste what the guest wrote, up to {StayReview.MaxTextLength:N0} characters.");
            RuleFor(v => v.Source).Must(s => s != null && StayReviewSources.Brought.Contains(s)).WithMessage("Say which site it is from.");
            RuleFor(v => v.StayedOn).Must(d => d.Year is >= 2005 and <= 2100).WithMessage("Say which month they stayed.");
        }
    }

    public class BringStayReviewCommandHandler(ElysianContext context, StayReviewWork work) : IRequestHandler<BringStayReviewCommand, StayReviewsModel>
    {
        public async Task<StayReviewsModel> Handle(BringStayReviewCommand request, CancellationToken cancellationToken)
        {
            var property = await context.StayPropertyAsync(request.PropertyId, cancellationToken);
            if (await context.StayReviews.CountAsync(r => r.StayPropertyId == property.StayPropertyId, cancellationToken) >= StayReview.MaxPerProperty)
            {
                throw new ConflictException(StayReviews.TooMany);
            }
            context.StayReviews.Add(new StayReview
            {
                StayReviewId = Guid.NewGuid(), StayPropertyId = property.StayPropertyId, Name = SiteTestimonials.CleanLine(request.Name)!, Stars = request.Stars, Text = StayProperties.CleanText(request.Text)!,
                StayedOn = new DateOnly(request.StayedOn.Year, request.StayedOn.Month, 1), Source = request.Source!, Status = StayReviewStatuses.Shown,
            });
            return await work.SavedAsync(property.StayPropertyId, cancellationToken);
        }
    }

    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record DeleteStayReviewCommand(Guid Id) : IRequest<StayReviewsModel>;

    public class DeleteStayReviewCommandHandler(ElysianContext context, StayReviewWork work) : IRequestHandler<DeleteStayReviewCommand, StayReviewsModel>
    {
        public async Task<StayReviewsModel> Handle(DeleteStayReviewCommand request, CancellationToken cancellationToken)
        {
            var review = await context.StayReviews.FirstOrDefaultAsync(r => r.StayReviewId == request.Id, cancellationToken) ?? throw new NotFoundException(StayReviews.NotFound);
            if (review.Source == StayReviewSources.Guest)
            {
                throw new ConflictException(StayReviews.GuestsOwn);
            }
            context.StayReviews.Remove(review);
            return await work.SavedAsync(review.StayPropertyId, cancellationToken);
        }
    }
}
