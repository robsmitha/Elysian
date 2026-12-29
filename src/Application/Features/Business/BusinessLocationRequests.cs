using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Stays;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Features.UserManagement;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Business
{
    /// <summary>
    /// What the location requests share: reading a place back as the admin app shows it, and putting a change
    /// on the live site
    /// </summary>
    public class BusinessLocationReader(ElysianContext context, TimeProvider timeProvider, SiteExtrasPublisher? publisher = null, Samples.SampleEdge? samples = null)
    {
        /// <param name="onSite">What is already known about the live site; left out, it is looked at</param>
        public async Task<BusinessLocationModel> ModelAsync(BusinessLocation location, bool? onSite, CancellationToken cancellationToken) =>
            location.ToModel(await context.BusinessLocations.CountAsync(cancellationToken) <= 1, onSite ?? await IsCurrentAsync(cancellationToken),
                await context.PrimaryUrlAsync(cancellationToken));

        public async Task<bool> IsCurrentAsync(CancellationToken cancellationToken) =>
            publisher == null || await publisher.IsCurrentAsync(cancellationToken);

        /// <summary>
        /// Puts what was just saved on the live site, when it changes what visitors see. A site that has never
        /// been published shows nothing new until it is: that is "not on the site yet", and not an error.
        /// </summary>
        /// <param name="shown">Whether the change touched a place that is, or was, on the site</param>
        public async Task<bool?> PublishAsync(bool shown, CancellationToken cancellationToken)
        {
            if (!shown || publisher == null)
            {
                return null;
            }
            var onSite = await publisher.PublishAsync(cancellationToken);
            // A site that began with a made-up place shows it only while it has none of its own, and that may
            // just have changed. (Before its first publish the publisher has seen to it already.)
            if (onSite && samples != null)
            {
                await samples.RefreshQuietlyAsync(cancellationToken);
            }
            return onSite;
        }

        public async Task<BusinessLocationsModel> ListAsync(bool? onSite, CancellationToken cancellationToken)
        {
            var locations = await context.BusinessLocations.AsNoTracking()
                .OrderBy(l => l.SortOrder).ThenBy(l => l.Name).ThenBy(l => l.BusinessLocationId)
                .ToListAsync(cancellationToken);
            return new BusinessLocationsModel([.. locations.Select(l => l.ToSummary(timeProvider))], BusinessLocation.MaxPerSite,
                onSite ?? await IsCurrentAsync(cancellationToken), await context.PrimaryUrlAsync(cancellationToken));
        }
    }

    /// <summary>Every place of the site, hidden ones too, in the order the site lists them</summary>
    [Authorize(Policy = PolicyNames.SiteRead)]
    public record GetBusinessLocationsQuery : IRequest<BusinessLocationsModel>;

    public class GetBusinessLocationsQueryHandler(BusinessLocationReader reader) : IRequestHandler<GetBusinessLocationsQuery, BusinessLocationsModel>
    {
        public Task<BusinessLocationsModel> Handle(GetBusinessLocationsQuery request, CancellationToken cancellationToken) => reader.ListAsync(null, cancellationToken);
    }

    [Authorize(Policy = PolicyNames.SiteRead)]
    public record GetBusinessLocationQuery(Guid Id) : IRequest<BusinessLocationModel>;

    public class GetBusinessLocationQueryHandler(ElysianContext context, BusinessLocationReader reader) : IRequestHandler<GetBusinessLocationQuery, BusinessLocationModel>
    {
        public async Task<BusinessLocationModel> Handle(GetBusinessLocationQuery request, CancellationToken cancellationToken) =>
            await reader.ModelAsync(await context.BusinessLocationAsync(request.Id, cancellationToken), null, cancellationToken);
    }

    public static class BusinessLocationRules
    {
        public static void Name<T>(IRuleBuilderInitial<T, string?> rule) => rule
            .Must(t => SiteTestimonials.CleanLine(t) != null).WithMessage("Give the location a name, such as Downtown or Main Street.")
            .Must(t => (SiteTestimonials.CleanLine(t)?.Length ?? 0) <= BusinessLocation.MaxNameLength).WithMessage($"A name must be {BusinessLocation.MaxNameLength} characters or fewer.")
            .Must(t => !(t ?? string.Empty).Any(char.IsControl)).WithMessage("A name must be a single line.");

        public static void Line<T>(IRuleBuilderInitial<T, string?> rule, int max, string what) => rule
            .Must(t => (SiteTestimonials.CleanLine(t)?.Length ?? 0) <= max).WithMessage($"{what} must be {max} characters or fewer.")
            .Must(t => !(t ?? string.Empty).Any(char.IsControl)).WithMessage($"{what} must be a single line.");
    }

    /// <summary>
    /// Adds a place with a name. A site's first place is on the site at once: a business with nowhere to find
    /// it is no use to a visitor. A later one starts hidden, for its owner to fill in and then show. It begins
    /// in the zone of the site's last place, since a business's places are usually near each other.
    /// </summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record CreateBusinessLocationCommand(string? Name) : IRequest<BusinessLocationModel>;

    public class CreateBusinessLocationCommandValidator : AbstractValidator<CreateBusinessLocationCommand>
    {
        public CreateBusinessLocationCommandValidator() => BusinessLocationRules.Name(RuleFor(v => v.Name));
    }

    public class CreateBusinessLocationCommandHandler(ElysianContext context, BusinessLocationReader reader) : IRequestHandler<CreateBusinessLocationCommand, BusinessLocationModel>
    {
        public async Task<BusinessLocationModel> Handle(CreateBusinessLocationCommand request, CancellationToken cancellationToken)
        {
            var others = await context.BusinessLocations.AsNoTracking()
                .OrderByDescending(l => l.CreatedAt)
                .Select(l => new { l.SortOrder, l.TimeZone, l.Region })
                .ToListAsync(cancellationToken);
            if (others.Count >= BusinessLocation.MaxPerSite)
            {
                throw new ConflictException(BusinessLocations.TooMany);
            }

            var name = SiteTestimonials.CleanLine(request.Name)!;
            var first = others.Count == 0;
            var location = new BusinessLocation
            {
                BusinessLocationId = Guid.NewGuid(),
                Name = name,
                Slug = await context.UniqueLocationSlugAsync(BusinessLocations.SlugFrom(name), cancellationToken),
                TimeZone = others.FirstOrDefault()?.TimeZone ?? BookingTimeZones.All[0].Id,
                Region = others.FirstOrDefault()?.Region,
                Country = "US",
                IsHidden = !first,
                SortOrder = first ? 0 : others.Max(l => l.SortOrder) + 1,
            };
            context.BusinessLocations.Add(location);
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(first, cancellationToken);
            return await reader.ModelAsync(location, onSite, cancellationToken);
        }
    }

    /// <summary>
    /// Saves a place's name, address, phone number and the rest of its details: everything but its hours and
    /// whether it is shown. A shown place is on the site as saved as soon as this returns.
    /// </summary>
    /// <param name="Slug">The last part of its address on the site; left out, it keeps the one it has</param>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record UpdateBusinessLocationCommand(Guid Id, string? Name, string? Slug, BusinessAddressModel? Address, string? Phone, string? Email,
        string? TimeZone, string? ServiceArea, string? Note) : IRequest<BusinessLocationModel>;

    public class UpdateBusinessLocationCommandValidator : AbstractValidator<UpdateBusinessLocationCommand>
    {
        public UpdateBusinessLocationCommandValidator()
        {
            BusinessLocationRules.Name(RuleFor(v => v.Name));
            RuleFor(v => v.Slug).Must(s => s == null || BusinessLocations.IsSlug(s))
                .WithMessage("The address can have lower-case letters, numbers and single hyphens, such as main-street.");
            RuleFor(v => v.Phone).Must(p => string.IsNullOrWhiteSpace(p) || BusinessLocations.IsPhone(p))
                .WithMessage("Give the phone number as digits, such as (407) 555-0134.");
            RuleFor(v => v.Email)
                .Must(e => string.IsNullOrWhiteSpace(e) || (e.Trim().Length <= BusinessLocation.MaxEmailLength && UserManagementService.LooksLikeEmail(e.Trim())))
                .WithMessage("Please enter a valid email address, or leave it empty.");
            RuleFor(v => v.TimeZone).Must(z => BookingTimeZones.Find(z) is { } zone && TimeZoneInfo.TryFindSystemTimeZoneById(zone.Id, out _))
                .WithMessage("Please choose a time zone from the list.");
            BusinessLocationRules.Line(RuleFor(v => v.ServiceArea), BusinessLocation.MaxServiceAreaLength, "The area you serve");
            RuleFor(v => v.Note).Must(t => (StayProperties.CleanText(t)?.Length ?? 0) <= BusinessLocation.MaxNoteLength)
                .WithMessage($"The note must be {BusinessLocation.MaxNoteLength} characters or fewer.");
            When(v => v.Address != null, () =>
            {
                BusinessLocationRules.Line(RuleFor(v => v.Address!.Line1), BusinessLocation.MaxLineLength, "The street address");
                BusinessLocationRules.Line(RuleFor(v => v.Address!.Line2), BusinessLocation.MaxLineLength, "The second line of the address");
                BusinessLocationRules.Line(RuleFor(v => v.Address!.City), 100, "The city");
                BusinessLocationRules.Line(RuleFor(v => v.Address!.Region), 100, "The state");
                BusinessLocationRules.Line(RuleFor(v => v.Address!.PostalCode), 20, "The ZIP code");
                // Payments are in US dollars to US accounts for now, so a business is in the United States
                RuleFor(v => v.Address!.Country).Must(c => string.IsNullOrWhiteSpace(c) || c.Trim().Equals("US", StringComparison.OrdinalIgnoreCase))
                    .WithMessage("Locations are in the United States for now.");
            });
        }
    }

    public class UpdateBusinessLocationCommandHandler(ElysianContext context, BusinessLocationReader reader) : IRequestHandler<UpdateBusinessLocationCommand, BusinessLocationModel>
    {
        public async Task<BusinessLocationModel> Handle(UpdateBusinessLocationCommand request, CancellationToken cancellationToken)
        {
            var location = await context.BusinessLocationAsync(request.Id, cancellationToken);

            var slug = request.Slug ?? location.Slug;
            if (slug != location.Slug
                && await context.BusinessLocations.AnyAsync(l => l.BusinessLocationId != location.BusinessLocationId && l.Slug == slug, cancellationToken))
            {
                throw new ConflictException(BusinessLocations.SlugTaken);
            }

            location.Name = SiteTestimonials.CleanLine(request.Name)!;
            location.Slug = slug;
            location.AddressLine1 = SiteTestimonials.CleanLine(request.Address?.Line1);
            location.AddressLine2 = SiteTestimonials.CleanLine(request.Address?.Line2);
            location.City = SiteTestimonials.CleanLine(request.Address?.City);
            location.Region = SiteTestimonials.CleanLine(request.Address?.Region);
            location.PostalCode = SiteTestimonials.CleanLine(request.Address?.PostalCode);
            location.Country = "US";
            location.Phone = SiteTestimonials.CleanLine(request.Phone);
            location.Email = SiteTestimonials.CleanLine(request.Email)?.ToLowerInvariant();
            location.TimeZone = BookingTimeZones.Find(request.TimeZone)!.Id;
            location.ServiceArea = SiteTestimonials.CleanLine(request.ServiceArea);
            location.Note = StayProperties.CleanText(request.Note);
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(!location.IsHidden, cancellationToken);
            return await reader.ModelAsync(location, onSite, cancellationToken);
        }
    }

    /// <summary>
    /// Saves when a place is open: its ordinary week, and the dates that differ. Both are replaced whole. A
    /// date that has already passed is dropped: it is of no use to a visitor, and the list has a limit.
    /// </summary>
    /// <param name="Hours">Left out or empty, the place shows no hours</param>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record SaveBusinessHoursCommand(Guid Id, IReadOnlyList<HoursWindow>? Hours, IReadOnlyList<SpecialDay>? SpecialDays) : IRequest<BusinessLocationModel>;

    public class SaveBusinessHoursCommandValidator : AbstractValidator<SaveBusinessHoursCommand>
    {
        public SaveBusinessHoursCommandValidator()
        {
            RuleFor(v => v.Hours).Custom((hours, context) =>
            {
                if (BusinessHours.Problem(hours, BusinessLocation.MaxWindowsPerDay) is { } problem)
                {
                    context.AddFailure(problem);
                }
            });
            RuleFor(v => v.SpecialDays).Custom((days, context) =>
            {
                if (BusinessHours.Problem(days, BusinessLocation.MaxSpecialDays, BusinessLocation.MaxWindowsPerDay) is { } problem)
                {
                    context.AddFailure(problem);
                }
            });
        }
    }

    public class SaveBusinessHoursCommandHandler(ElysianContext context, BusinessLocationReader reader, TimeProvider timeProvider)
        : IRequestHandler<SaveBusinessHoursCommand, BusinessLocationModel>
    {
        public async Task<BusinessLocationModel> Handle(SaveBusinessHoursCommand request, CancellationToken cancellationToken)
        {
            var location = await context.BusinessLocationAsync(request.Id, cancellationToken);
            location.HoursJson = BusinessHours.WeekJson(BusinessHours.Clean(request.Hours));
            location.SpecialDaysJson = BusinessHours.SpecialJson(BusinessHours.Upcoming(BusinessHours.Clean(request.SpecialDays), location.Today(timeProvider)));
            // So the list shows it as changed even when only the hours did
            location.ModifiedAt = timeProvider.GetUtcNow();
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(!location.IsHidden, cancellationToken);
            return await reader.ModelAsync(location, onSite, cancellationToken);
        }
    }

    /// <summary>Takes a place off the site and keeps it, or puts it back. A site always shows at least one.</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record SetBusinessLocationHiddenCommand(Guid Id, bool Hidden) : IRequest<BusinessLocationModel>;

    public class SetBusinessLocationHiddenCommandHandler(ElysianContext context, BusinessLocationReader reader)
        : IRequestHandler<SetBusinessLocationHiddenCommand, BusinessLocationModel>
    {
        public async Task<BusinessLocationModel> Handle(SetBusinessLocationHiddenCommand request, CancellationToken cancellationToken)
        {
            var location = await context.BusinessLocationAsync(request.Id, cancellationToken);
            if (location.IsHidden == request.Hidden)
            {
                return await reader.ModelAsync(location, null, cancellationToken);
            }
            if (request.Hidden && !await context.BusinessLocations.AnyAsync(l => l.BusinessLocationId != location.BusinessLocationId && !l.IsHidden, cancellationToken))
            {
                throw new ConflictException(BusinessLocations.LastShown);
            }
            location.IsHidden = request.Hidden;
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(true, cancellationToken);
            return await reader.ModelAsync(location, onSite, cancellationToken);
        }
    }

    /// <summary>The order the site lists its places in. Every place is named once. The first shown one is the site's main place.</summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record ReorderBusinessLocationsCommand(IReadOnlyList<Guid>? Ids) : IRequest<BusinessLocationsModel>;

    public class ReorderBusinessLocationsCommandHandler(ElysianContext context, BusinessLocationReader reader)
        : IRequestHandler<ReorderBusinessLocationsCommand, BusinessLocationsModel>
    {
        public const string Changed = "Your locations changed while you were reordering them. Reload the page and try again.";

        public async Task<BusinessLocationsModel> Handle(ReorderBusinessLocationsCommand request, CancellationToken cancellationToken)
        {
            var ids = request.Ids ?? [];
            var locations = await context.BusinessLocations.ToListAsync(cancellationToken);
            if (ids.Count != locations.Count || ids.Distinct().Count() != ids.Count || locations.Any(l => !ids.Contains(l.BusinessLocationId)))
            {
                throw new ConflictException(Changed);
            }

            var order = ids.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index);
            foreach (var location in locations)
            {
                location.SortOrder = order[location.BusinessLocationId];
            }
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(locations.Any(l => !l.IsHidden), cancellationToken);
            return await reader.ListAsync(onSite, cancellationToken);
        }
    }

    /// <summary>
    /// Deletes a place. It comes off the site at once and its address is free again. A site keeps at least one,
    /// and at least one shown. What else may stand in the way (orders still to be collected from it) is checked
    /// by whoever knows about it, before this is sent.
    /// </summary>
    [Authorize(Policy = PolicyNames.SiteWrite)]
    public record DeleteBusinessLocationCommand(Guid Id) : IRequest<BusinessLocationsModel>;

    public class DeleteBusinessLocationCommandHandler(ElysianContext context, BusinessLocationReader reader, IEnumerable<IBusinessLocationGuard> guards)
        : IRequestHandler<DeleteBusinessLocationCommand, BusinessLocationsModel>
    {
        public async Task<BusinessLocationsModel> Handle(DeleteBusinessLocationCommand request, CancellationToken cancellationToken)
        {
            var location = await context.BusinessLocationAsync(request.Id, cancellationToken);
            var others = await context.BusinessLocations.Where(l => l.BusinessLocationId != location.BusinessLocationId).Select(l => l.IsHidden).ToListAsync(cancellationToken);
            if (others.Count == 0)
            {
                throw new ConflictException(BusinessLocations.LastOne);
            }
            if (!location.IsHidden && others.All(hidden => hidden))
            {
                throw new ConflictException(BusinessLocations.LastShown);
            }
            foreach (var guard in guards)
            {
                if (await guard.BlocksDeleteAsync(location, cancellationToken) is { } reason)
                {
                    throw new ConflictException(reason);
                }
            }

            var shown = !location.IsHidden;
            location.IsDeleted = true;
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(shown, cancellationToken);
            return await reader.ListAsync(onSite, cancellationToken);
        }
    }

    /// <summary>
    /// Something that may need a place to stay: a feature that hangs its own records on a location says so
    /// here, so deleting a place never leaves them pointing at nothing. None is registered for a site that only
    /// has a website.
    /// </summary>
    public interface IBusinessLocationGuard
    {
        /// <returns>Why the place can't be deleted, in words for its owner, or null when it can</returns>
        Task<string?> BlocksDeleteAsync(BusinessLocation location, CancellationToken cancellationToken);
    }
}
