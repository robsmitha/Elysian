using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Testimonials;
using Elysian.Domain.Data;
using Elysian.Domain.Security;
using Elysian.Infrastructure.Context;
using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Application.Features.Stays
{
    /// <summary>What a property says beyond its description and its prices, for the pages it is edited on</summary>
    /// <param name="Rooms">Null until its owner has filled them in: the counts on the property then stand alone</param>
    /// <param name="MapReady">A picture of the area has been drawn</param>
    /// <param name="MapsOffered">This platform can draw one</param>
    /// <param name="DoorCode">Private. Shown to whoever can edit the property, and to a guest two days before they arrive.</param>
    /// <param name="PhotoRooms">Which room each photo is filed under, for the photos that are</param>
    public sealed record StayPropertyDetailsModel(string? PermitNumber, StayRooms? Rooms, IReadOnlyList<string> Featured, StayRules Rules, bool MapOff, bool MapReady,
        bool MapsOffered, IReadOnlyList<StayNearby> Nearby, string? CheckInUntil, string? EntryMethod, string? DoorCode, string? WifiName, string? WifiPassword, StayGuide Guide,
        IReadOnlyList<string> CheckoutTasks, IReadOnlyList<string> CleaningTasks, Guid? CleanerId, IReadOnlyDictionary<Guid, string> PhotoRooms)
    {
        // Door codes and passwords stay out of logs
        public override string ToString() => nameof(StayPropertyDetailsModel);
    }

    /// <summary>What the pages offer to choose from</summary>
    /// <param name="Assistant">Photos can be sorted into rooms for the owner</param>
    public sealed record StayPageChoicesModel(IReadOnlyList<StayBedKind> Beds, IReadOnlyList<StaySpace> Spaces, IReadOnlyList<StayEntryMethod> EntryMethods,
        int ArrivalHours = StayArrivals.HoursBefore, bool Assistant = false);

    /// <summary>Everything the pages of one property show</summary>
    /// <param name="Next">The next guest to arrive, or the one who is there</param>
    /// <param name="Missing">What it still needs, as the keys of the pages to do it on</param>
    public sealed record StayPropertyPagesModel(StayPropertyModel Property, StayPricingModel Pricing, StayPropertyDetailsModel Details, StayPageChoicesModel Choices,
        StayNextModel? Next, IReadOnlyList<string> Missing);

    /// <param name="Here">They are there: from the day after they arrive, since on the day itself they are still on their way, to the day they leave</param>
    public sealed record StayNextModel(Guid Id, string GuestName, DateOnly CheckIn, DateOnly CheckOut, int Guests, bool Here);

    // ---- One record for each page. Each saves everything on its page, and nothing that isn't.

    /// <param name="Slug">Left out, it keeps the one it has</param>
    public sealed record StayAboutPart(string? Name, string? Slug, string? Summary, string? Description, string? PropertyType, string? PermitNumber, bool GalleryOnly = false);

    public sealed record StayRoomsPart(int MaxGuests, StayRooms? Rooms);

    public sealed record StayAmenitiesPart(IReadOnlyList<string>? Amenities, IReadOnlyList<string>? Featured);

    public sealed record StayLocationPart(StayAddressModel? Address, string? TimeZone, bool MapOff, IReadOnlyList<StayNearby>? Nearby);

    /// <param name="Else">Anything else, in the owner's own words</param>
    public sealed record StayRulesPart(StayRules? Rules, string? Else);

    public sealed record StayPricesPart(long? NightlyCents, long? WeekendCents, IReadOnlyList<int>? WeekendNights, StayDiscounts? Discounts);

    public sealed record StayFeesPart(long CleaningCents, int? ExtraGuestAfter, long ExtraGuestCents, long PetFeeCents, string? PetFeePer, long SecurityDepositCents,
        IReadOnlyList<StayTax>? Taxes);

    /// <param name="BookBy">"18:00": later than this, a guest has to book a day further ahead. Null for any time.</param>
    public sealed record StayBookingPart(int MinNights, int MaxNights, int MinNoticeDays, int MaxAdvanceDays, IReadOnlyList<int>? CheckInDays, IReadOnlyList<int>? CheckOutDays,
        string? BookBy, int GapNights);

    public sealed record StayArrivalPart(string? CheckInTime, string? CheckInUntil, string? EntryMethod, string? DoorCode, string? WifiName, string? WifiPassword, string? Instructions)
    {
        public override string ToString() => nameof(StayArrivalPart);
    }

    public sealed record StayCheckoutPart(string? CheckOutTime, IReadOnlyList<string>? Tasks);

    /// <param name="CleanerId">Who is asked first; null for nobody</param>
    public sealed record StayCleaningPart(IReadOnlyList<string>? Tasks, Guid? CleanerId);

    /// <summary>
    /// Saves the pages given and leaves the rest of the property alone, so two people on two pages never undo
    /// each other. A listed property is on the site as saved as soon as this returns.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SaveStayPropertyPagesCommand(Guid Id, StayAboutPart? About = null, StayRoomsPart? Rooms = null, StayAmenitiesPart? Amenities = null,
        StayLocationPart? Location = null, StayRulesPart? Rules = null, StayPricesPart? Prices = null, StayFeesPart? Fees = null, StayBookingPart? Booking = null,
        StayArrivalPart? Arrival = null, StayGuide? Guide = null, StayCheckoutPart? Checkout = null, StayCleaningPart? Cleaning = null) : IRequest<StayPropertyPagesModel>
    {
        // Door codes and passwords stay out of request logging
        public override string ToString() => $"{nameof(SaveStayPropertyPagesCommand)} {{ Id = {Id} }}";
    }

    public class SaveStayPropertyPagesCommandValidator : AbstractValidator<SaveStayPropertyPagesCommand>
    {
        private static bool Clock(string? time) => string.IsNullOrEmpty(time) || StayProperties.Clock(time) != null;
        private static bool Percent(int? percent) => percent is null or (>= 1 and <= 90);

        public SaveStayPropertyPagesCommandValidator()
        {
            When(v => v.About != null, () =>
            {
                StayPropertyRules.Name(RuleFor(v => v.About!.Name));
                RuleFor(v => v.About!.Slug).Must(s => s == null || StayProperties.IsSlug(s))
                    .WithMessage("The address can have lower-case letters, numbers and single hyphens, such as the-lake-cabin.");
                StayPropertyRules.Line(RuleFor(v => v.About!.Summary), StayProperty.MaxSummaryLength, "The line under the name");
                StayPropertyRules.Text(RuleFor(v => v.About!.Description), StayProperty.MaxDescriptionLength, "The description");
                StayPropertyRules.Line(RuleFor(v => v.About!.PermitNumber), 80, "The permit number");
                RuleFor(v => v.About!.PropertyType).Must(t => string.IsNullOrEmpty(t) || StayPropertyTypes.Find(t) != null).WithMessage("Choose the kind of place from the list.");
            });
            When(v => v.Rooms != null, () =>
            {
                RuleFor(v => v.Rooms!.MaxGuests).InclusiveBetween(1, StayProperty.MaxGuestsLimit).WithMessage($"Guests must be between 1 and {StayProperty.MaxGuestsLimit}.");
                When(v => v.Rooms!.Rooms != null, () =>
                {
                    RuleFor(v => v.Rooms!.Rooms!.Rooms)
                        .Must(r => r is { Count: <= StayRoomKinds.MaxRooms }).WithMessage($"A property can have up to {StayRoomKinds.MaxRooms} rooms.")
                        .Must(r => r == null || r.Select(x => x.Key).Distinct().Count() == r.Count).WithMessage("Two rooms have the same key. Reload the page and try again.")
                        .Must(r => r == null || r.Sum(x => x.Beds?.Sum(b => b.Count) ?? 0) is >= 1 and <= 100).WithMessage("Say which beds there are. A property needs at least one.");
                    RuleForEach(v => v.Rooms!.Rooms!.Rooms).ChildRules(room =>
                    {
                        room.RuleFor(r => r.Key).Must(k => StayProperties.IsSlug(k) && k.Length <= 40).WithMessage("Something went wrong with that room. Reload the page and try again.");
                        room.RuleFor(r => r.Kind).Must(k => k is StayRoomKinds.Bedroom or StayRoomKinds.Other).WithMessage("Choose what kind of room it is.");
                        room.RuleFor(r => r.Name).Must(n => SiteTestimonials.CleanLine(n) is { Length: <= StayRoomKinds.MaxNameLength })
                            .WithMessage($"Give each room a name of {StayRoomKinds.MaxNameLength} characters or fewer.");
                        room.RuleFor(r => r.Beds).Must(b => b != null && b.All(x => StayRoomKinds.Bed(x.Kind) != null && x.Count is >= 1 and <= 20)).WithMessage("Choose beds from the list, up to 20 of each.");
                    });
                    RuleFor(v => v.Rooms!.Rooms!.FullBaths).InclusiveBetween(0, 50).WithMessage("Full bathrooms must be between 0 and 50.");
                    RuleFor(v => v.Rooms!.Rooms!.HalfBaths).InclusiveBetween(0, 50).WithMessage("Half bathrooms must be between 0 and 50.");
                });
            });
            When(v => v.Amenities != null, () =>
            {
                RuleFor(v => v.Amenities!.Amenities).Must(a => a == null || a.All(key => StayAmenities.Find(key) != null)).WithMessage("Choose amenities from the list.");
                RuleFor(v => v.Amenities!.Featured).Must(f => (f?.Count ?? 0) <= StayDetails.MaxFeatured).WithMessage($"Up to {StayDetails.MaxFeatured} can be shown first.");
            });
            When(v => v.Location != null, () =>
            {
                RuleFor(v => v.Location!.TimeZone).Must(z => BookingTimeZones.Find(z) is { } zone && TimeZoneInfo.TryFindSystemTimeZoneById(zone.Id, out _))
                    .WithMessage("Please choose a time zone from the list.");
                When(v => v.Location!.Address != null, () =>
                {
                    StayPropertyRules.Line(RuleFor(v => v.Location!.Address!.Line1), StayProperty.MaxLineLength, "The street address");
                    StayPropertyRules.Line(RuleFor(v => v.Location!.Address!.Line2), StayProperty.MaxLineLength, "The second line of the address");
                    StayPropertyRules.Line(RuleFor(v => v.Location!.Address!.City), 100, "The city");
                    StayPropertyRules.Line(RuleFor(v => v.Location!.Address!.Region), 100, "The state");
                    StayPropertyRules.Line(RuleFor(v => v.Location!.Address!.PostalCode), 20, "The ZIP code");
                });
                RuleFor(v => v.Location!.Nearby).Must(n => (n?.Count ?? 0) <= StayDetails.MaxListed).WithMessage($"Up to {StayDetails.MaxListed} places nearby can be listed.");
                RuleForEach(v => v.Location!.Nearby).ChildRules(place =>
                {
                    place.RuleFor(p => p.Name).Must(n => SiteTestimonials.CleanLine(n) is { Length: <= 80 }).WithMessage("Give each place a name of 80 characters or fewer.");
                    place.RuleFor(p => p.Away).Must(a => (SiteTestimonials.CleanLine(a)?.Length ?? 0) <= 40).WithMessage("How far away it is must be 40 characters or fewer.");
                });
            });
            When(v => v.Rules != null, () =>
            {
                StayPropertyRules.Text(RuleFor(v => v.Rules!.Else), StayProperty.MaxRulesLength, "Anything else");
                When(v => v.Rules!.Rules != null, () =>
                {
                    RuleFor(v => v.Rules!.Rules!.Pets).Must(p => p is null or StayRules.Yes or StayRules.No or StayRules.Ask).WithMessage("Say whether pets are welcome.");
                    RuleFor(v => v.Rules!.Rules!.MaxPets).Must(n => n is null or (>= 1 and <= StayRules.MostPets)).WithMessage($"The most pets must be between 1 and {StayRules.MostPets}.");
                    RuleFor(v => v.Rules!.Rules!.Smoking).Must(p => p is null or StayRules.Yes or StayRules.No or StayRules.Outside).WithMessage("Say whether people can smoke.");
                    RuleFor(v => v.Rules!.Rules!.Parties).Must(p => p is null or StayRules.Yes or StayRules.No or StayRules.Ask).WithMessage("Say whether parties are allowed.");
                    RuleFor(v => v.Rules!.Rules!.QuietFrom).Must(Clock).WithMessage("Give the time quiet hours begin, such as 22:00.")
                        .Must((v, from) => string.IsNullOrEmpty(from) == string.IsNullOrEmpty(v.Rules!.Rules!.QuietTo)).WithMessage("Quiet hours need a time they begin and a time they end.");
                    RuleFor(v => v.Rules!.Rules!.QuietTo).Must(Clock).WithMessage("Give the time quiet hours end, such as 08:00.");
                });
            });
            When(v => v.Prices != null, () =>
            {
                RuleFor(v => v.Prices!.NightlyCents).Must(c => c == null || StayPricingRules.IsRate(c)).WithMessage(StayPricingRules.RateRange);
                RuleFor(v => v.Prices!.WeekendCents).Must(c => c == null || StayPricingRules.IsRate(c)).WithMessage("A weekend rate must be between $1 and $100,000.")
                    .Must((v, c) => c == null || v.Prices!.NightlyCents != null).WithMessage("Set the nightly rate before a weekend rate.");
                RuleFor(v => v.Prices!.WeekendNights).Must(StayPricingRules.AreDays).WithMessage("Choose the weekend nights from the days of the week.");
                When(v => v.Prices!.Discounts != null, () =>
                {
                    RuleFor(v => v.Prices!.Discounts!.WeekPercent).Must(Percent).WithMessage("A discount must be between 1% and 90%.");
                    RuleFor(v => v.Prices!.Discounts!.MonthPercent).Must(Percent).WithMessage("A discount must be between 1% and 90%.");
                    RuleFor(v => v.Prices!.Discounts!.LastMinutePercent).Must(Percent).WithMessage("A discount must be between 1% and 90%.")
                        .Must((v, p) => (p == null) == (v.Prices!.Discounts!.LastMinuteDays == null)).WithMessage("Say how many days before check-in, and how much it takes off.");
                    RuleFor(v => v.Prices!.Discounts!.LastMinuteDays).Must(d => d is null or (>= 1 and <= 60)).WithMessage("Last minute must be between 1 and 60 days before check-in.");
                    RuleFor(v => v.Prices!.Discounts!.EarlyPercent).Must(Percent).WithMessage("A discount must be between 1% and 90%.")
                        .Must((v, p) => (p == null) == (v.Prices!.Discounts!.EarlyMonths == null)).WithMessage("Say how many months ahead, and how much it takes off.");
                    RuleFor(v => v.Prices!.Discounts!.EarlyMonths).Must(m => m is null or (>= 1 and <= 18)).WithMessage("Booked early must be between 1 and 18 months ahead.");
                });
            });
            When(v => v.Fees != null, () =>
            {
                RuleFor(v => v.Fees!.CleaningCents).InclusiveBetween(0, StayPricingRules.MaxFeeCents).WithMessage("A cleaning fee must be between $0 and $10,000.");
                RuleFor(v => v.Fees!.ExtraGuestAfter).Must(n => n is null or (>= 1 and <= StayProperty.MaxGuestsLimit)).WithMessage("Say how many guests the price is for.")
                    .Must((v, n) => (n != null) == (v.Fees!.ExtraGuestCents > 0)).WithMessage("An extra guest's price needs both how many guests come first and how much each one after costs.");
                RuleFor(v => v.Fees!.ExtraGuestCents).InclusiveBetween(0, StayPricingRules.MaxFeeCents).WithMessage("The price of an extra guest must be between $0 and $10,000.");
                RuleFor(v => v.Fees!.PetFeeCents).InclusiveBetween(0, StayPricingRules.MaxFeeCents).WithMessage("A pet fee must be between $0 and $10,000.");
                RuleFor(v => v.Fees!.PetFeePer).Must(p => p is null or StayPer.Stay or StayPer.Night or StayPer.Pet).WithMessage("Choose what the pet fee is charged by.");
                RuleFor(v => v.Fees!.SecurityDepositCents).Must(c => c is 0 or (>= StayPricingRules.MinDepositCents and <= StayPricingRules.MaxFeeCents)).WithMessage(StayPricingRules.DepositRange);
                RuleFor(v => v.Fees!.Taxes).Must(t => (t?.Count ?? 0) <= StayPricingRules.MaxTaxes).WithMessage($"A property can have up to {StayPricingRules.MaxTaxes} taxes.");
                RuleForEach(v => v.Fees!.Taxes).ChildRules(StayPricingRules.Tax);
            });
            When(v => v.Booking != null, () =>
            {
                RuleFor(v => v.Booking!.MinNights).InclusiveBetween(1, StayBooking.MaxNights).WithMessage($"The shortest stay must be between 1 and {StayBooking.MaxNights} nights.");
                RuleFor(v => v.Booking!.MaxNights).InclusiveBetween(1, StayBooking.MaxNights).WithMessage($"The longest stay must be between 1 and {StayBooking.MaxNights} nights.")
                    .Must((v, max) => max >= v.Booking!.MinNights).WithMessage("The longest stay can't be shorter than the shortest.");
                RuleFor(v => v.Booking!.MinNoticeDays).InclusiveBetween(0, StayPricingRules.MaxNoticeDays).WithMessage($"Notice must be between 0 and {StayPricingRules.MaxNoticeDays} days. Use 0 to let a guest arrive today.");
                RuleFor(v => v.Booking!.MaxAdvanceDays).InclusiveBetween(1, StayPricingRules.MaxAdvanceDays).WithMessage($"How far ahead must be between 1 and {StayPricingRules.MaxAdvanceDays} days.")
                    .Must((v, days) => days > v.Booking!.MinNoticeDays).WithMessage("The calendar has to open further ahead than the notice you ask for.");
                RuleFor(v => v.Booking!.CheckInDays).Must(StayPricingRules.AreDays).WithMessage("Choose the days a stay can start from the days of the week.");
                RuleFor(v => v.Booking!.CheckOutDays).Must(StayPricingRules.AreDays).WithMessage("Choose the days a stay can end from the days of the week.");
                RuleFor(v => v.Booking!.BookBy).Must(Clock).WithMessage("Give the latest time to book, such as 18:00.");
                RuleFor(v => v.Booking!.GapNights).InclusiveBetween(0, StayDetails.MostGapNights).WithMessage($"Nights kept free must be between 0 and {StayDetails.MostGapNights}.");
            });
            When(v => v.Arrival != null, () =>
            {
                RuleFor(v => v.Arrival!.CheckInTime).Must(t => StayProperties.Clock(t) != null).WithMessage("Give the check-in time as hours and minutes, such as 15:00.");
                RuleFor(v => v.Arrival!.CheckInUntil).Must(Clock).WithMessage("Give the latest time as hours and minutes, such as 22:00.");
                RuleFor(v => v.Arrival!.EntryMethod).Must(m => string.IsNullOrEmpty(m) || StayDetails.EntryMethods.Any(e => e.Key == m)).WithMessage("Choose how guests get in from the list.");
                StayPropertyRules.Line(RuleFor(v => v.Arrival!.DoorCode), 60, "The door code");
                StayPropertyRules.Line(RuleFor(v => v.Arrival!.WifiName), 60, "The wifi name");
                StayPropertyRules.Line(RuleFor(v => v.Arrival!.WifiPassword), 100, "The wifi password");
                StayPropertyRules.Text(RuleFor(v => v.Arrival!.Instructions), StayProperty.MaxInstructionsLength, "Finding it and parking");
            });
            When(v => v.Guide != null, () =>
            {
                RuleFor(v => v.Guide!.Pages).Must(p => (p?.Count ?? 0) <= StayGuide.MaxPages).WithMessage($"A house guide can have up to {StayGuide.MaxPages} pages.");
                RuleForEach(v => v.Guide!.Pages).ChildRules(page =>
                {
                    page.RuleFor(p => p.Title).Must(t => SiteTestimonials.CleanLine(t) is { Length: <= StayGuide.MaxTitleLength })
                        .WithMessage($"Give each page a title of {StayGuide.MaxTitleLength} characters or fewer.");
                    page.RuleFor(p => p.Text).Must(t => StayProperties.CleanText(t) is { Length: <= StayGuide.MaxTextLength })
                        .WithMessage($"Each page needs some words, up to {StayGuide.MaxTextLength:N0} characters.");
                });
                StayPropertyRules.Line(RuleFor(v => v.Guide!.ContactName), 80, "The name");
                StayPropertyRules.Line(RuleFor(v => v.Guide!.ContactPhone), 40, "The phone number");
                StayPropertyRules.Text(RuleFor(v => v.Guide!.Safety), StayGuide.MaxTextLength, "What to know to be safe");
            });
            When(v => v.Checkout != null, () =>
            {
                RuleFor(v => v.Checkout!.CheckOutTime).Must(t => StayProperties.Clock(t) != null).WithMessage("Give the check-out time as hours and minutes, such as 11:00.");
                List(RuleFor(v => v.Checkout!.Tasks));
            });
            When(v => v.Cleaning != null, () => List(RuleFor(v => v.Cleaning!.Tasks), 40));
        }

        private static void List(IRuleBuilderInitial<SaveStayPropertyPagesCommand, IReadOnlyList<string>?> rule, int most = StayDetails.MaxListed) => rule
            .Must(t => (t?.Count ?? 0) <= most).WithMessage($"A list can have up to {most} lines.")
            .Must(t => t == null || t.All(line => (SiteTestimonials.CleanLine(line)?.Length ?? 0) <= StayDetails.MaxLineLength)).WithMessage($"Each line must be {StayDetails.MaxLineLength} characters or fewer.");
    }

    /// <param name="maps">Left out on a host that draws no maps</param>
    public class SaveStayPropertyPagesCommandHandler(ElysianContext context, StayPropertyReader reader, TimeProvider timeProvider, StayMaps? maps = null)
        : IRequestHandler<SaveStayPropertyPagesCommand, StayPropertyPagesModel>
    {
        public async Task<StayPropertyPagesModel> Handle(SaveStayPropertyPagesCommand request, CancellationToken cancellationToken)
        {
            var property = await context.StayPropertyAsync(request.Id, cancellationToken);
            var (gapBefore, cleanerBefore) = (property.GapNights, property.StayCleanerId);
            if (request.About is { } about)
            {
                await context.SetSlugAsync(property, about.Slug, cancellationToken);
            }
            if (request.Cleaning?.CleanerId is { } cleanerId && !await context.StayCleaners.AnyAsync(c => c.StayCleanerId == cleanerId, cancellationToken))
            {
                throw new ConflictException(StayCleaning.CleanerNotFound);
            }
            Apply(property, request);
            if (request.Location != null && maps != null)
            {
                await maps.DrawAsync(property, cancellationToken);
            }
            await context.SaveChangesAsync(cancellationToken);
            if (property.GapNights != gapBefore)
            {
                await context.LayGapsAsync(property, timeProvider, cancellationToken);
            }
            if (request.Cleaning != null)
            {
                await context.UseCleaningAsync(property, cleanerBefore, property.Today(timeProvider), cancellationToken);
            }

            // The door code, the guide and the cleaning list are on no page of the site
            var shows = request.About != null || request.Rooms != null || request.Amenities != null || request.Location != null || request.Rules != null || request.Prices != null
                || request.Fees != null || request.Booking != null || request.Arrival != null || request.Checkout != null;
            var onSite = await reader.PublishAsync(shows && property.Status == StayPropertyStatuses.Listed, cancellationToken);
            return await reader.PagesAsync(property, onSite, timeProvider, cancellationToken);
        }

        /// <summary>Puts checked pages on a property. What it does not touch is as it was.</summary>
        public static void Apply(StayProperty property, SaveStayPropertyPagesCommand request)
        {
            if (request.About is { } about)
            {
                property.Name = SiteTestimonials.CleanLine(about.Name)!;
                property.Summary = SiteTestimonials.CleanLine(about.Summary);
                property.Description = StayProperties.CleanText(about.Description);
                property.PropertyType = string.IsNullOrEmpty(about.PropertyType) ? null : about.PropertyType;
                property.PermitNumber = SiteTestimonials.CleanLine(about.PermitNumber);
                property.GalleryOnly = about.GalleryOnly;
            }
            if (request.Rooms is { } rooms)
            {
                property.MaxGuests = rooms.MaxGuests;
                if (rooms.Rooms is { } list)
                {
                    list = list with { Rooms = [.. list.Rooms.Select(r => r with { Name = SiteTestimonials.CleanLine(r.Name)!, Beds = [.. r.Beds.GroupBy(b => b.Kind).Select(g => new StayBed(g.Key, g.Sum(b => b.Count)))] })] };
                    property.RoomsJson = StayDetails.Write(list);
                    (property.Bedrooms, property.Beds, property.Bathrooms) = (list.Bedrooms, list.Beds, list.Bathrooms);
                }
            }
            if (request.Amenities is { } amenities)
            {
                property.Amenities = [.. StayAmenities.InOrder(amenities.Amenities ?? []).Select(a => a.Key)];
                property.FeaturedJson = StayDetails.WriteList((amenities.Featured ?? []).Where(property.Amenities.Contains).Distinct().ToList());
            }
            if (request.Location is { } location)
            {
                property.AddressLine1 = SiteTestimonials.CleanLine(location.Address?.Line1);
                property.AddressLine2 = SiteTestimonials.CleanLine(location.Address?.Line2);
                property.City = SiteTestimonials.CleanLine(location.Address?.City);
                property.Region = SiteTestimonials.CleanLine(location.Address?.Region);
                property.PostalCode = SiteTestimonials.CleanLine(location.Address?.PostalCode);
                property.Country = "US";
                property.TimeZone = BookingTimeZones.Find(location.TimeZone)!.Id;
                property.MapOff = location.MapOff;
                property.NearbyJson = StayDetails.WriteList((location.Nearby ?? []).Select(n => new StayNearby(SiteTestimonials.CleanLine(n.Name)!, SiteTestimonials.CleanLine(n.Away))).ToList());
            }
            if (request.Rules is { } rules)
            {
                var kept = rules.Rules ?? new StayRules();
                kept = kept with { MaxPets = kept.Pets is StayRules.Yes or StayRules.Ask ? kept.MaxPets : null, QuietFrom = Blank(kept.QuietFrom), QuietTo = Blank(kept.QuietTo) };
                property.RulesJson = kept.Empty ? null : StayDetails.Write(kept);
                property.HouseRules = StayProperties.CleanText(rules.Else);
            }
            if (request.Prices is { } prices)
            {
                property.NightlyRateCents = prices.NightlyCents;
                property.WeekendRateCents = prices.WeekendCents;
                property.WeekendNights = [.. (prices.WeekendNights ?? [5, 6]).Order()];
                property.DiscountsJson = prices.Discounts is { Empty: false } discounts ? StayDetails.Write(discounts) : null;
            }
            if (request.Fees is { } fees)
            {
                property.CleaningFeeCents = fees.CleaningCents;
                property.ExtraGuestAfter = fees.ExtraGuestAfter;
                property.ExtraGuestCents = fees.ExtraGuestCents;
                property.PetFeeCents = fees.PetFeeCents;
                property.PetFeePer = fees.PetFeeCents > 0 ? fees.PetFeePer ?? StayPer.Stay : null;
                property.SecurityDepositCents = fees.SecurityDepositCents;
                property.TaxesJson = StayPricingRead.TaxesJson([.. (fees.Taxes ?? []).Select(t => t with { Name = SiteTestimonials.CleanLine(t.Name)! })]);
            }
            if (request.Booking is { } booking)
            {
                property.MinNights = booking.MinNights;
                property.MaxNights = booking.MaxNights;
                property.MinNoticeDays = booking.MinNoticeDays;
                property.MaxAdvanceDays = booking.MaxAdvanceDays;
                property.CheckInDays = [.. (booking.CheckInDays ?? []).Order()];
                property.CheckOutDaysJson = StayDetails.WriteList((booking.CheckOutDays ?? []).Order().ToList());
                property.BookBy = StayProperties.Clock(booking.BookBy);
                property.GapNights = booking.GapNights;
            }
            if (request.Arrival is { } arrival)
            {
                property.CheckInTime = StayProperties.Clock(arrival.CheckInTime)!.Value;
                property.CheckInUntil = StayProperties.Clock(arrival.CheckInUntil);
                property.EntryMethod = Blank(arrival.EntryMethod);
                property.DoorCode = SiteTestimonials.CleanLine(arrival.DoorCode);
                property.WifiName = SiteTestimonials.CleanLine(arrival.WifiName);
                property.WifiPassword = SiteTestimonials.CleanLine(arrival.WifiPassword);
                property.CheckInInstructions = StayProperties.CleanText(arrival.Instructions);
            }
            if (request.Guide is { } guide)
            {
                guide = new StayGuide([.. (guide.Pages ?? []).Select(p => new StayGuidePage(SiteTestimonials.CleanLine(p.Title)!, StayProperties.CleanText(p.Text)!))],
                    SiteTestimonials.CleanLine(guide.ContactName), SiteTestimonials.CleanLine(guide.ContactPhone), StayProperties.CleanText(guide.Safety));
                property.GuideJson = guide.Empty ? null : StayDetails.Write(guide);
            }
            if (request.Checkout is { } checkout)
            {
                property.CheckOutTime = StayProperties.Clock(checkout.CheckOutTime)!.Value;
                property.CheckoutJson = StayDetails.WriteList(Lines(checkout.Tasks));
            }
            if (request.Cleaning is { } cleaning)
            {
                property.CleaningJson = StayDetails.WriteList(Lines(cleaning.Tasks));
                property.StayCleanerId = cleaning.CleanerId;
            }
        }

        private static List<string> Lines(IReadOnlyList<string>? lines) => [.. (lines ?? []).Select(SiteTestimonials.CleanLine).Where(l => l != null).Select(l => l!)];

        private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
    }

    [Authorize(Policy = PolicyNames.ProductRead)]
    public record GetStayPropertyPagesQuery(Guid Id) : IRequest<StayPropertyPagesModel>;

    public class GetStayPropertyPagesQueryHandler(ElysianContext context, StayPropertyReader reader, TimeProvider timeProvider) : IRequestHandler<GetStayPropertyPagesQuery, StayPropertyPagesModel>
    {
        public async Task<StayPropertyPagesModel> Handle(GetStayPropertyPagesQuery request, CancellationToken cancellationToken) =>
            await reader.PagesAsync(await context.StayPropertyAsync(request.Id, cancellationToken), null, timeProvider, cancellationToken);
    }

    /// <param name="Quote">Null while it has no nightly rate</param>
    public sealed record StayPricePreviewModel(StayQuote? Quote);

    /// <summary>
    /// What a guest would pay for a stay about a month away, with prices and fees that are typed and not saved
    /// yet, so an owner sees what a change does before making it. Nothing is stored.
    /// </summary>
    /// <param name="Nights">How long the example stay is</param>
    [Authorize(Policy = PolicyNames.ProductRead)]
    public record PreviewStayPriceQuery(Guid Id, int Nights, StayPricesPart? Prices = null, StayFeesPart? Fees = null) : IRequest<StayPricePreviewModel>;

    public class PreviewStayPriceQueryValidator : AbstractValidator<PreviewStayPriceQuery>
    {
        public PreviewStayPriceQueryValidator()
        {
            RuleFor(v => v.Nights).InclusiveBetween(1, 60).WithMessage("Choose from 1 to 60 nights.");
            RuleFor(v => v).Custom((v, context) =>
            {
                foreach (var failure in new SaveStayPropertyPagesCommandValidator().Validate(new SaveStayPropertyPagesCommand(v.Id, Prices: v.Prices, Fees: v.Fees)).Errors)
                {
                    context.AddFailure(failure);
                }
            });
        }
    }

    public class PreviewStayPriceQueryHandler(ElysianContext context, TimeProvider timeProvider) : IRequestHandler<PreviewStayPriceQuery, StayPricePreviewModel>
    {
        public async Task<StayPricePreviewModel> Handle(PreviewStayPriceQuery request, CancellationToken cancellationToken)
        {
            // Read apart from the context, so what is put on it here can never be saved
            var property = await context.StayProperties.AsNoTracking().FirstOrDefaultAsync(p => p.StayPropertyId == request.Id, cancellationToken)
                ?? throw new NotFoundException(StayProperties.NotFound);
            SaveStayPropertyPagesCommandHandler.Apply(property, new SaveStayPropertyPagesCommand(request.Id, Prices: request.Prices, Fees: request.Fees));
            var today = property.Today(timeProvider);
            var arrive = today.AddDays(30);
            arrive = arrive.AddDays((DayOfWeek.Friday - arrive.DayOfWeek + 7) % 7);
            var guests = Math.Min(property.MaxGuests, property.ExtraGuestAfter ?? 2);
            return new StayPricePreviewModel(StayQuoteCalculator.Quote(property.Pricing(), await context.SeasonsAsync(property.StayPropertyId, cancellationToken), arrive,
                arrive.AddDays(request.Nights), guests, today, forOwner: true).Quote);
        }
    }

    /// <summary>
    /// Starts a new property from one there is: its kind, prices, fees, rules, amenities, house guide and
    /// lists. Never its photos, its address, its door code or its wifi, which are that place's alone.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record CopyStayPropertyCommand(Guid Id, string? Name) : IRequest<StayPropertyModel>;

    public class CopyStayPropertyCommandValidator : AbstractValidator<CopyStayPropertyCommand>
    {
        public CopyStayPropertyCommandValidator() => StayPropertyRules.Name(RuleFor(v => v.Name));
    }

    public class CopyStayPropertyCommandHandler(ElysianContext context, StayPropertyReader reader) : IRequestHandler<CopyStayPropertyCommand, StayPropertyModel>
    {
        public async Task<StayPropertyModel> Handle(CopyStayPropertyCommand request, CancellationToken cancellationToken)
        {
            var from = await context.StayPropertyAsync(request.Id, cancellationToken);
            var others = await context.StayProperties.Select(p => p.SortOrder).ToListAsync(cancellationToken);
            if (others.Count >= StayProperty.MaxPerSite)
            {
                throw new ConflictException(StayProperties.TooMany);
            }

            var name = SiteTestimonials.CleanLine(request.Name)!;
            var copy = (StayProperty)context.Entry(from).CurrentValues.ToObject();
            copy.StayPropertyId = Guid.NewGuid();
            copy.Name = name;
            copy.Slug = await context.UniqueStaySlugAsync(StayProperties.SlugFrom(name), cancellationToken);
            copy.Status = StayPropertyStatuses.Draft;
            copy.SortOrder = others.Max() + 1;
            (copy.ListedAt, copy.FeedKey, copy.MapKey, copy.PermitNumber) = (null, null, null, null);
            (copy.AddressLine1, copy.AddressLine2, copy.City, copy.Region, copy.PostalCode) = (null, null, null, null, null);
            (copy.DoorCode, copy.WifiName, copy.WifiPassword, copy.CheckInInstructions, copy.NearbyJson) = (null, null, null, null, null);
            context.StayProperties.Add(copy);
            context.StayRates.AddRange((await context.StayRates.AsNoTracking().Where(r => r.StayPropertyId == from.StayPropertyId).ToListAsync(cancellationToken)).Select(r => new StayRate
            {
                StayRateId = Guid.NewGuid(), StayPropertyId = copy.StayPropertyId, Name = r.Name, FirstNight = r.FirstNight, LastNight = r.LastNight,
                NightlyRateCents = r.NightlyRateCents, WeekendRateCents = r.WeekendRateCents, MinNights = r.MinNights,
            }));
            await context.SaveChangesAsync(cancellationToken);
            return await reader.ModelAsync(copy, true, cancellationToken);
        }
    }
}
