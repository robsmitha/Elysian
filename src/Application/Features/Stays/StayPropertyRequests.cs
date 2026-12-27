using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Sites;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Stays
{
    /// <summary>
    /// What the property requests share: reading a property back as the admin app shows it, and putting a
    /// change on the live site
    /// </summary>
    public class StayPropertyReader(ElysianContext context, IPhotoStorage photoStorage,
        IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor, SiteExtrasPublisher? publisher = null,
        Samples.SampleEdge? samples = null)
    {
        private string TenantIdentifier => multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!;

        /// <param name="onSite">What is already known about the live site; left out, it is looked at</param>
        public async Task<StayPropertyModel> ModelAsync(StayProperty property, bool? onSite, CancellationToken cancellationToken)
        {
            var photos = await context.StayPhotosAsync(photoStorage, TenantIdentifier, [property.StayPropertyId], cancellationToken);
            return property.ToModel(photos[property.StayPropertyId], onSite ?? await IsCurrentAsync(cancellationToken),
                await context.PrimaryUrlAsync(cancellationToken));
        }

        public async Task<bool> IsCurrentAsync(CancellationToken cancellationToken) =>
            publisher == null || await publisher.IsCurrentAsync(cancellationToken);

        /// <summary>
        /// Puts what was just saved on the live site, when it changes what visitors see. A site that has never
        /// been published shows nothing new until it is: that is "not on the site yet", and not an error.
        /// </summary>
        /// <param name="shown">Whether the change touched a property that is, or was, on the site</param>
        public async Task<bool?> PublishAsync(bool shown, CancellationToken cancellationToken)
        {
            if (!shown || publisher == null)
            {
                return null;
            }
            var onSite = await publisher.PublishAsync(cancellationToken);
            // A site that began with made-up places shows them only while it lists none of its own, and that
            // may just have changed. (Before its first publish the publisher has seen to it already.)
            if (onSite && samples != null)
            {
                await samples.RefreshQuietlyAsync(cancellationToken);
            }
            return onSite;
        }

        public async Task<StayPropertiesModel> ListAsync(bool? onSite, CancellationToken cancellationToken)
        {
            var properties = await context.StayProperties.AsNoTracking()
                .OrderBy(p => p.SortOrder).ThenBy(p => p.Name).ThenBy(p => p.StayPropertyId)
                .ToListAsync(cancellationToken);
            var photos = await context.StayPhotosAsync(photoStorage, TenantIdentifier, [.. properties.Select(p => p.StayPropertyId)], cancellationToken);
            return new StayPropertiesModel(
                [.. properties.Select(p => new StayPropertySummaryModel(p.StayPropertyId, p.Slug, p.Name, p.Status, p.City, p.Region, p.MaxGuests, p.Bedrooms,
                    p.Bathrooms, photos[p.StayPropertyId].FirstOrDefault(), photos[p.StayPropertyId].Count(), p.ModifiedAt, p.GalleryOnly))],
                StayProperty.MaxPerSite, onSite ?? await IsCurrentAsync(cancellationToken), await context.PrimaryUrlAsync(cancellationToken));
        }
    }

    /// <summary>Every property of the site, drafts and hidden ones too, in the order the site lists them</summary>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetStayPropertiesQuery : IRequest<StayPropertiesModel>;

    public class GetStayPropertiesQueryHandler(StayPropertyReader reader) : IRequestHandler<GetStayPropertiesQuery, StayPropertiesModel>
    {
        public Task<StayPropertiesModel> Handle(GetStayPropertiesQuery request, CancellationToken cancellationToken) => reader.ListAsync(null, cancellationToken);
    }

    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetStayPropertyQuery(Guid Id) : IRequest<StayPropertyModel>;

    public class GetStayPropertyQueryHandler(ElysianContext context, StayPropertyReader reader) : IRequestHandler<GetStayPropertyQuery, StayPropertyModel>
    {
        public async Task<StayPropertyModel> Handle(GetStayPropertyQuery request, CancellationToken cancellationToken) =>
            await reader.ModelAsync(await context.StayPropertyAsync(request.Id, cancellationToken), null, cancellationToken);
    }

    public static class StayPropertyRules
    {
        public static void Name<T>(IRuleBuilderInitial<T, string?> rule) => rule
            .Must(t => SiteTestimonials.CleanLine(t) != null).WithMessage("Give the property a name.")
            .Must(t => (SiteTestimonials.CleanLine(t)?.Length ?? 0) <= StayProperty.MaxNameLength).WithMessage($"A name must be {StayProperty.MaxNameLength} characters or fewer.")
            .Must(t => !(t ?? string.Empty).Any(char.IsControl)).WithMessage("A name must be a single line.");

        public static void Line<T>(IRuleBuilderInitial<T, string?> rule, int max, string what) => rule
            .Must(t => (SiteTestimonials.CleanLine(t)?.Length ?? 0) <= max).WithMessage($"{what} must be {max} characters or fewer.")
            .Must(t => !(t ?? string.Empty).Any(char.IsControl)).WithMessage($"{what} must be a single line.");

        public static void Text<T>(IRuleBuilderInitial<T, string?> rule, int max, string what) => rule
            .Must(t => (StayProperties.CleanText(t)?.Length ?? 0) <= max).WithMessage($"{what} must be {max:N0} characters or fewer.");
    }

    /// <summary>
    /// Starts a property as a draft with a name. Nothing about the site changes. It begins with what most
    /// places have (two guests, one bedroom, check-in at 3 PM and check-out at 11 AM) for its owner to put right.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record CreateStayPropertyCommand(string? Name) : IRequest<StayPropertyModel>;

    public class CreateStayPropertyCommandValidator : AbstractValidator<CreateStayPropertyCommand>
    {
        public CreateStayPropertyCommandValidator() => StayPropertyRules.Name(RuleFor(v => v.Name));
    }

    public class CreateStayPropertyCommandHandler(ElysianContext context, StayPropertyReader reader) : IRequestHandler<CreateStayPropertyCommand, StayPropertyModel>
    {
        public async Task<StayPropertyModel> Handle(CreateStayPropertyCommand request, CancellationToken cancellationToken)
        {
            var others = await context.StayProperties.AsNoTracking()
                .OrderByDescending(p => p.CreatedAt)
                .Select(p => new { p.SortOrder, p.TimeZone, p.Country })
                .ToListAsync(cancellationToken);
            if (others.Count >= StayProperty.MaxPerSite)
            {
                throw new ConflictException(StayProperties.TooMany);
            }

            var name = SiteTestimonials.CleanLine(request.Name)!;
            var property = new StayProperty
            {
                StayPropertyId = Guid.NewGuid(),
                Name = name,
                Slug = await context.UniqueStaySlugAsync(StayProperties.SlugFrom(name), cancellationToken),
                MaxGuests = 2,
                Bedrooms = 1,
                Beds = 1,
                Bathrooms = 1,
                // An owner's places are usually near each other: the next one starts in the last one's zone
                TimeZone = others.FirstOrDefault()?.TimeZone ?? BookingTimeZones.All[0].Id,
                Country = others.FirstOrDefault()?.Country ?? "US",
                CheckInTime = StayProperties.DefaultCheckIn,
                CheckOutTime = StayProperties.DefaultCheckOut,
                Status = StayPropertyStatuses.Draft,
                SortOrder = others.Count == 0 ? 0 : others.Max(p => p.SortOrder) + 1,
            };
            context.StayProperties.Add(property);
            await context.SaveChangesAsync(cancellationToken);
            return await reader.ModelAsync(property, true, cancellationToken);
        }
    }

    /// <summary>
    /// Saves everything about a property but its photos and whether it is on the site. A listed property is
    /// on the site as saved as soon as this returns; a draft or a hidden one changes nothing a visitor sees.
    /// </summary>
    /// <param name="Slug">The last part of its address; left out, it keeps the one it has</param>
    /// <param name="CheckInTime">On the property's own clock, as "15:00"</param>
    /// <param name="GalleryOnly">
    /// True makes it photos for the Gallery page and nothing else; false, a place to stay again. Left out, it
    /// stays as it is. Stays already made are kept either way, as they are when a place is hidden.
    /// </param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record UpdateStayPropertyCommand(Guid Id, string? Name, string? Slug, string? Summary, string? Description, string? PropertyType,
        int MaxGuests, int Bedrooms, int Beds, decimal Bathrooms, IReadOnlyList<string>? Amenities, string? HouseRules, StayAddressModel? Address,
        string? TimeZone, string? CheckInTime, string? CheckOutTime, string? CheckInInstructions, bool? GalleryOnly = null) : IRequest<StayPropertyModel>;

    public class UpdateStayPropertyCommandValidator : AbstractValidator<UpdateStayPropertyCommand>
    {
        public UpdateStayPropertyCommandValidator()
        {
            StayPropertyRules.Name(RuleFor(v => v.Name));
            RuleFor(v => v.Slug).Must(s => s == null || StayProperties.IsSlug(s))
                .WithMessage("The address can have lower-case letters, numbers and single hyphens, such as the-lake-cabin.");
            StayPropertyRules.Line(RuleFor(v => v.Summary), StayProperty.MaxSummaryLength, "The line under the name");
            StayPropertyRules.Text(RuleFor(v => v.Description), StayProperty.MaxDescriptionLength, "The description");
            StayPropertyRules.Text(RuleFor(v => v.HouseRules), StayProperty.MaxRulesLength, "The house rules");
            StayPropertyRules.Text(RuleFor(v => v.CheckInInstructions), StayProperty.MaxInstructionsLength, "The arrival instructions");
            RuleFor(v => v.PropertyType).Must(t => string.IsNullOrEmpty(t) || StayPropertyTypes.Find(t) != null).WithMessage("Choose the kind of place from the list.");
            RuleFor(v => v.MaxGuests).InclusiveBetween(1, StayProperty.MaxGuestsLimit).WithMessage($"Guests must be between 1 and {StayProperty.MaxGuestsLimit}.");
            RuleFor(v => v.Bedrooms).InclusiveBetween(0, 50).WithMessage("Bedrooms must be between 0 and 50. Use 0 for a studio.");
            RuleFor(v => v.Beds).InclusiveBetween(1, 100).WithMessage("Beds must be between 1 and 100.");
            RuleFor(v => v.Bathrooms)
                .InclusiveBetween(0, 50).WithMessage("Bathrooms must be between 0 and 50.")
                .Must(b => b * 2 == decimal.Truncate(b * 2)).WithMessage("Count bathrooms in wholes and halves, such as 1.5.");
            RuleFor(v => v.Amenities).Must(a => a == null || a.All(key => StayAmenities.Find(key) != null)).WithMessage("Choose amenities from the list.");
            RuleFor(v => v.TimeZone).Must(z => BookingTimeZones.Find(z) is { } zone && TimeZoneInfo.TryFindSystemTimeZoneById(zone.Id, out _))
                .WithMessage("Please choose a time zone from the list.");
            RuleFor(v => v.CheckInTime).Must(t => StayProperties.Clock(t) != null).WithMessage("Give the check-in time as hours and minutes, such as 15:00.");
            RuleFor(v => v.CheckOutTime).Must(t => StayProperties.Clock(t) != null).WithMessage("Give the check-out time as hours and minutes, such as 11:00.");
            When(v => v.Address != null, () =>
            {
                StayPropertyRules.Line(RuleFor(v => v.Address!.Line1), StayProperty.MaxLineLength, "The street address");
                StayPropertyRules.Line(RuleFor(v => v.Address!.Line2), StayProperty.MaxLineLength, "The second line of the address");
                StayPropertyRules.Line(RuleFor(v => v.Address!.City), 100, "The city");
                StayPropertyRules.Line(RuleFor(v => v.Address!.Region), 100, "The state");
                StayPropertyRules.Line(RuleFor(v => v.Address!.PostalCode), 20, "The ZIP code");
                // Payments are in US dollars to US accounts for now, so a property is in the United States
                RuleFor(v => v.Address!.Country).Must(c => string.IsNullOrWhiteSpace(c) || c.Trim().Equals("US", StringComparison.OrdinalIgnoreCase))
                    .WithMessage("Properties are in the United States for now.");
            });
        }
    }

    public class UpdateStayPropertyCommandHandler(ElysianContext context, StayPropertyReader reader) : IRequestHandler<UpdateStayPropertyCommand, StayPropertyModel>
    {
        public async Task<StayPropertyModel> Handle(UpdateStayPropertyCommand request, CancellationToken cancellationToken)
        {
            var property = await context.StayPropertyAsync(request.Id, cancellationToken);

            var slug = request.Slug ?? property.Slug;
            if (slug != property.Slug)
            {
                if (property.ListedAt != null)
                {
                    throw new ConflictException(StayProperties.SlugFixed);
                }
                if (await context.StayProperties.AnyAsync(p => p.StayPropertyId != property.StayPropertyId && p.Slug == slug, cancellationToken))
                {
                    throw new ConflictException(StayProperties.SlugTaken);
                }
            }

            property.Name = SiteTestimonials.CleanLine(request.Name)!;
            property.Slug = slug;
            property.Summary = SiteTestimonials.CleanLine(request.Summary);
            property.Description = StayProperties.CleanText(request.Description);
            property.PropertyType = string.IsNullOrEmpty(request.PropertyType) ? null : request.PropertyType;
            property.MaxGuests = request.MaxGuests;
            property.Bedrooms = request.Bedrooms;
            property.Beds = request.Beds;
            property.Bathrooms = request.Bathrooms;
            property.Amenities = [.. StayAmenities.InOrder(request.Amenities ?? []).Select(a => a.Key)];
            property.HouseRules = StayProperties.CleanText(request.HouseRules);
            property.AddressLine1 = SiteTestimonials.CleanLine(request.Address?.Line1);
            property.AddressLine2 = SiteTestimonials.CleanLine(request.Address?.Line2);
            property.City = SiteTestimonials.CleanLine(request.Address?.City);
            property.Region = SiteTestimonials.CleanLine(request.Address?.Region);
            property.PostalCode = SiteTestimonials.CleanLine(request.Address?.PostalCode);
            property.Country = "US";
            property.TimeZone = BookingTimeZones.Find(request.TimeZone)!.Id;
            property.CheckInTime = StayProperties.Clock(request.CheckInTime)!.Value;
            property.CheckOutTime = StayProperties.Clock(request.CheckOutTime)!.Value;
            property.CheckInInstructions = StayProperties.CleanText(request.CheckInInstructions);
            property.GalleryOnly = request.GalleryOnly ?? property.GalleryOnly;
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(property.Status == StayPropertyStatuses.Listed, cancellationToken);
            return await reader.ModelAsync(property, onSite, cancellationToken);
        }
    }

    /// <summary>
    /// Which of the site's photos a property shows, in order; the first is its cover. Photos are uploaded to
    /// the site's library as any are, then named here. Leaving one out takes it off the property and deletes
    /// nothing.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SetStayPropertyPhotosCommand(Guid Id, IReadOnlyList<Guid>? PhotoIds) : IRequest<StayPropertyModel>;

    public class SetStayPropertyPhotosCommandValidator : AbstractValidator<SetStayPropertyPhotosCommand>
    {
        public SetStayPropertyPhotosCommandValidator()
        {
            RuleFor(v => v.PhotoIds)
                .Must(ids => (ids?.Count ?? 0) <= StayProperty.MaxPhotos).WithMessage($"A property can show up to {StayProperty.MaxPhotos} photos.")
                .Must(ids => ids == null || ids.Distinct().Count() == ids.Count).WithMessage("A photo can only be on a property once.");
        }
    }

    public class SetStayPropertyPhotosCommandHandler(ElysianContext context, StayPropertyReader reader) : IRequestHandler<SetStayPropertyPhotosCommand, StayPropertyModel>
    {
        public async Task<StayPropertyModel> Handle(SetStayPropertyPhotosCommand request, CancellationToken cancellationToken)
        {
            var property = await context.StayPropertyAsync(request.Id, cancellationToken);
            var wanted = request.PhotoIds ?? [];
            var listed = property.Status == StayPropertyStatuses.Listed;

            // Only this site's photos: the tenant filter leaves out everyone else's
            if (wanted.Count > 0 && await context.Photos.CountAsync(p => wanted.Contains(p.PhotoId), cancellationToken) != wanted.Count)
            {
                throw new ConflictException(StayProperties.NoSuchPhoto);
            }
            if (listed && wanted.Count == 0)
            {
                throw new ConflictException(StayProperties.LastPhoto);
            }

            var current = await context.StayPropertyPhotos.Where(l => l.StayPropertyId == property.StayPropertyId).ToListAsync(cancellationToken);
            var byPhoto = current.ToDictionary(l => l.PhotoId);
            context.StayPropertyPhotos.RemoveRange(current.Where(l => !wanted.Contains(l.PhotoId)));
            for (var i = 0; i < wanted.Count; i++)
            {
                if (byPhoto.TryGetValue(wanted[i], out var link))
                {
                    link.SortOrder = i;
                }
                else
                {
                    context.StayPropertyPhotos.Add(new StayPropertyPhoto { StayPropertyPhotoId = Guid.NewGuid(), StayPropertyId = property.StayPropertyId, PhotoId = wanted[i], SortOrder = i });
                }
            }
            // So the list shows it as changed, and two people editing at once see each other's change
            property.ModifiedAt = DateTimeOffset.UtcNow;
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(listed, cancellationToken);
            return await reader.ModelAsync(property, onSite, cancellationToken);
        }
    }

    /// <summary>
    /// Puts a property on the site, takes it off, or sets it back to a draft. Its page is whatever was last
    /// saved. A property needs a photo that is ready before it can be listed.
    /// </summary>
    /// <param name="Status">One of <see cref="StayPropertyStatuses"/></param>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SetStayPropertyStatusCommand(Guid Id, string? Status) : IRequest<StayPropertyModel>;

    public class SetStayPropertyStatusCommandValidator : AbstractValidator<SetStayPropertyStatusCommand>
    {
        public SetStayPropertyStatusCommandValidator() =>
            RuleFor(v => v.Status).Must(s => StayPropertyStatuses.All.Contains(s)).WithMessage("Choose draft, listed or hidden.");
    }

    public class SetStayPropertyStatusCommandHandler(ElysianContext context, StayPropertyReader reader, TimeProvider timeProvider)
        : IRequestHandler<SetStayPropertyStatusCommand, StayPropertyModel>
    {
        public async Task<StayPropertyModel> Handle(SetStayPropertyStatusCommand request, CancellationToken cancellationToken)
        {
            var property = await context.StayPropertyAsync(request.Id, cancellationToken);
            var was = property.Status;
            if (was == request.Status)
            {
                return await reader.ModelAsync(property, null, cancellationToken);
            }

            if (request.Status == StayPropertyStatuses.Listed)
            {
                if (!await context.StayPropertyPhotos.AnyAsync(l => l.StayPropertyId == property.StayPropertyId, cancellationToken))
                {
                    throw new ConflictException(StayProperties.NeedsPhoto);
                }
                if (!await context.HasReadyPhotoAsync(property.StayPropertyId, cancellationToken))
                {
                    throw new ConflictException(StayProperties.PhotoNotReady);
                }
                property.ListedAt ??= timeProvider.GetUtcNow();
            }
            property.Status = request.Status!;
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(was == StayPropertyStatuses.Listed || property.Status == StayPropertyStatuses.Listed, cancellationToken);
            return await reader.ModelAsync(property, onSite, cancellationToken);
        }
    }

    /// <summary>The order the site lists its properties in. Every property is named once.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record ReorderStayPropertiesCommand(IReadOnlyList<Guid>? Ids) : IRequest<StayPropertiesModel>;

    public class ReorderStayPropertiesCommandHandler(ElysianContext context, StayPropertyReader reader) : IRequestHandler<ReorderStayPropertiesCommand, StayPropertiesModel>
    {
        public const string Changed = "Your properties changed while you were reordering them. Reload the page and try again.";

        public async Task<StayPropertiesModel> Handle(ReorderStayPropertiesCommand request, CancellationToken cancellationToken)
        {
            var ids = request.Ids ?? [];
            var properties = await context.StayProperties.ToListAsync(cancellationToken);
            if (ids.Count != properties.Count || ids.Distinct().Count() != ids.Count || properties.Any(p => !ids.Contains(p.StayPropertyId)))
            {
                throw new ConflictException(Changed);
            }

            var order = ids.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index);
            foreach (var property in properties)
            {
                property.SortOrder = order[property.StayPropertyId];
            }
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(properties.Any(p => p.Status == StayPropertyStatuses.Listed), cancellationToken);
            return await reader.ListAsync(onSite, cancellationToken);
        }
    }

    /// <summary>
    /// Deletes a property. It comes off the site at once and its address is free again. Its photos stay in
    /// the site's library.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductDelete)]
    public record DeleteStayPropertyCommand(Guid Id) : IRequest<StayPropertiesModel>;

    public class DeleteStayPropertyCommandHandler(ElysianContext context, StayPropertyReader reader, TimeProvider? timeProvider = null) : IRequestHandler<DeleteStayPropertyCommand, StayPropertiesModel>
    {
        public async Task<StayPropertiesModel> Handle(DeleteStayPropertyCommand request, CancellationToken cancellationToken)
        {
            var property = await context.StayPropertyAsync(request.Id, cancellationToken);
            var listed = property.Status == StayPropertyStatuses.Listed;

            // Someone is expecting to stay: the owner cancels those first, each on its own terms, or hides the property instead
            var today = property.Today(timeProvider ?? TimeProvider.System);
            if (await context.StayBookings.AnyAsync(b => b.StayPropertyId == property.StayPropertyId && StayBookingStatuses.HasNights.Contains(b.Status) && b.CheckOut >= today, cancellationToken))
            {
                throw new ConflictException(StayProperties.HasStays);
            }
            // Its closed dates go with it. Stays that have ended are kept, with the name it had.
            var blocks = await context.StayBlocks.Where(b => b.StayPropertyId == property.StayPropertyId).ToListAsync(cancellationToken);
            blocks.ForEach(b => b.IsDeleted = true);
            context.StayNights.RemoveRange(await context.StayNights.Where(n => n.StayPropertyId == property.StayPropertyId).ToListAsync(cancellationToken));
            context.StayRates.RemoveRange(await context.StayRates.Where(r => r.StayPropertyId == property.StayPropertyId).ToListAsync(cancellationToken));

            context.StayPropertyPhotos.RemoveRange(await context.StayPropertyPhotos.Where(l => l.StayPropertyId == property.StayPropertyId).ToListAsync(cancellationToken));
            property.IsDeleted = true;
            await context.SaveChangesAsync(cancellationToken);

            var onSite = await reader.PublishAsync(listed, cancellationToken);
            return await reader.ListAsync(onSite, cancellationToken);
        }
    }
}
