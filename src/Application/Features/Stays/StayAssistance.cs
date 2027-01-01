using System.Diagnostics;
using Elysian.Application.Exceptions;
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
    /// <summary>What a pasted listing was read as. Every part is checked by the same rules as if its owner had typed it, and left out when it doesn't pass.</summary>
    public sealed record StayListingRead(string? Name, string? Kind, string? Summary, string? Description, int? Guests, IReadOnlyList<StayRoom>? Rooms, int? FullBaths, int? HalfBaths,
        IReadOnlyList<string>? Amenities, string? City, string? State, string? CheckIn, string? CheckOut, string? Pets, string? Smoking, string? Parties, bool? Children, string? OtherRules,
        IReadOnlyList<string>? CheckoutTasks, IReadOnlyList<StayNearby>? Nearby);

    /// <param name="Address">Where its small picture can be fetched</param>
    public sealed record StayAskPhoto(int Number, string Address);

    public sealed record StayAskRoom(string Key, string Name);

    public sealed record StaySortedPhoto(int Number, string RoomKey);

    /// <param name="Answer">Null for no answer: slow, refused, cut short or unreadable</param>
    public sealed record StayAssistantSaid<T>(T? Answer, AssistantOutcome Outcome, string? Model = null, int InputTokens = 0, int OutputTokens = 0) where T : class;

    /// <summary>Asks Claude to read a listing its owner pasted, or to say which room each photo shows. Only ever a start for the owner to look over.</summary>
    public interface IStayAssistant
    {
        bool Available { get; }

        /// <summary>How many times a site may ask for each in a day</summary>
        int PerDay { get; }

        Task<StayAssistantSaid<StayListingRead>> ReadListingAsync(string listing, CancellationToken cancellationToken = default);

        Task<StayAssistantSaid<IReadOnlyList<StaySortedPhoto>>> SortPhotosAsync(IReadOnlyList<StayAskPhoto> photos, IReadOnlyList<StayAskRoom> rooms, CancellationToken cancellationToken = default);
    }

    /// <summary>Counts what is asked, and answers plainly when nothing can be</summary>
    public class StayAssistance(ElysianContext context, IStayAssistant? assistant = null, TimeProvider? timeProvider = null)
    {
        /// <summary>Whose requests these are in the usage table: the site's, not one person's</summary>
        public const string User = "stays";
        public const string ListingPrompt = "stay-listing-1", PhotosPrompt = "stay-photos-1";
        public const string NotNow = "That couldn't be done just now. Try again in a minute, or fill it in yourself.";
        public const string UsedUp = "You have used this as often as you can today. It is ready again tomorrow.";
        public const string NotHere = "This isn't switched on yet.";

        public bool Available => assistant is { Available: true };

        public async Task<T> AskAsync<T>(string prompt, Func<IStayAssistant, Task<StayAssistantSaid<T>>> ask, CancellationToken cancellationToken) where T : class
        {
            if (assistant is not { Available: true })
            {
                throw new ConflictException(NotHere);
            }
            var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
            var today = DateOnly.FromDateTime(now.UtcDateTime);
            if (await context.AssistantUsages.CountAsync(u => u.UserId == User && u.LocalDate == today && u.PromptVersion == prompt, cancellationToken) >= assistant.PerDay)
            {
                throw new ConflictException(UsedUp);
            }
            var watch = Stopwatch.StartNew();
            var said = await ask(assistant);
            // Counts, and nothing of what was sent
            context.AssistantUsages.Add(new AssistantUsage
            {
                UserId = User, LocalDate = today, StartedAt = now, FinishedAt = now + watch.Elapsed, Outcome = said.Outcome, Model = said.Model, PromptVersion = prompt,
                InputTokens = said.InputTokens, OutputTokens = said.OutputTokens, DurationMs = (int)Math.Min(int.MaxValue, watch.ElapsedMilliseconds),
            });
            await context.SaveChangesAsync(cancellationToken);
            return said.Answer ?? throw new ConflictException(NotNow);
        }
    }

    /// <param name="Filled">The keys of the pages something was put on, for the owner to look over</param>
    public sealed record StayFromListingModel(StayPropertyModel Property, IReadOnlyList<string> Filled);

    /// <summary>
    /// Starts a property from a listing its owner wrote for another site and pasted in. It is a draft: nothing
    /// is on the site until its owner has looked it over and put it there. Prices and addresses are never read.
    /// </summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record CreateStayFromListingCommand(string? Text) : IRequest<StayFromListingModel>
    {
        public override string ToString() => nameof(CreateStayFromListingCommand);
    }

    public class CreateStayFromListingCommandValidator : AbstractValidator<CreateStayFromListingCommand>
    {
        public const int MaxText = 20_000;

        public CreateStayFromListingCommandValidator() => RuleFor(v => v.Text)
            .Must(t => (t?.Trim().Length ?? 0) >= 80).WithMessage("Paste the whole listing: its title, description, rooms and rules.")
            .Must(t => (t?.Length ?? 0) <= MaxText).WithMessage($"That is too long to read at once. Paste up to {MaxText:N0} characters.");
    }

    public class CreateStayFromListingCommandHandler(ElysianContext context, StayAssistance assistance, StayPropertyReader reader) : IRequestHandler<CreateStayFromListingCommand, StayFromListingModel>
    {
        public async Task<StayFromListingModel> Handle(CreateStayFromListingCommand request, CancellationToken cancellationToken)
        {
            if (await context.StayProperties.CountAsync(cancellationToken) >= StayProperty.MaxPerSite)
            {
                throw new ConflictException(StayProperties.TooMany);
            }
            var read = await assistance.AskAsync(StayAssistance.ListingPrompt, a => a.ReadListingAsync(request.Text!, cancellationToken), cancellationToken);
            var name = SiteTestimonials.CleanLine(read.Name) is { Length: > 0 } said ? Cut(said, StayProperty.MaxNameLength) : "New property";
            var made = await new CreateStayPropertyCommandHandler(context, reader).Handle(new CreateStayPropertyCommand(name), cancellationToken);
            var property = await context.StayPropertyAsync(made.Id, cancellationToken);
            var filled = new List<string>();
            var rules = new SaveStayPropertyPagesCommandValidator();
            foreach (var (key, part) in Parts(property, read))
            {
                // Each page alone, by the rules of the page: one thing misread doesn't lose the rest
                if (rules.Validate(part).IsValid)
                {
                    SaveStayPropertyPagesCommandHandler.Apply(property, part);
                    filled.Add(key);
                }
            }
            await context.SaveChangesAsync(cancellationToken);
            return new StayFromListingModel(await reader.ModelAsync(property, null, cancellationToken), filled);
        }

        private static string Cut(string text, int most) => text.Length <= most ? text : text[..most].TrimEnd();

        private static IEnumerable<(string Key, SaveStayPropertyPagesCommand Part)> Parts(StayProperty property, StayListingRead read)
        {
            var id = property.StayPropertyId;
            var kind = StayPropertyTypes.Find(read.Kind)?.Key;
            if (read.Summary != null || read.Description != null || kind != null)
            {
                yield return ("overview", new(id, About: new StayAboutPart(property.Name, null, read.Summary is { } line ? Cut(SiteTestimonials.CleanLine(line) ?? string.Empty, StayProperty.MaxSummaryLength) : null,
                    read.Description is { } words ? Cut(words, StayProperty.MaxDescriptionLength) : null, kind, null)));
            }
            var rooms = read.Rooms is { Count: > 0 } said ? new StayRooms(said, read.FullBaths ?? 1, read.HalfBaths ?? 0) : null;
            if (rooms != null || read.Guests != null)
            {
                yield return ("rooms", new(id, Rooms: new StayRoomsPart(read.Guests ?? property.MaxGuests, rooms)));
            }
            if (read.Amenities?.Where(a => StayAmenities.Find(a) != null).ToList() is { Count: > 0 } amenities)
            {
                yield return ("amenities", new(id, Amenities: new StayAmenitiesPart(amenities, null)));
            }
            if (read.City != null || read.Nearby is { Count: > 0 })
            {
                yield return ("location", new(id, Location: new StayLocationPart(new StayAddressModel(property.AddressLine1, property.AddressLine2, read.City, read.State, property.PostalCode, property.Country),
                    property.TimeZone, property.MapOff, read.Nearby?.Take(StayDetails.MaxListed).ToList())));
            }
            var house = new StayRules(read.Pets, null, read.Children, read.Smoking, read.Parties);
            if (!house.Empty || read.OtherRules != null)
            {
                yield return ("rules", new(id, Rules: new StayRulesPart(house, read.OtherRules is { } other ? Cut(other, StayProperty.MaxRulesLength) : null)));
            }
            if (StayProperties.Clock(read.CheckIn) != null)
            {
                yield return ("arrival", new(id, Arrival: new StayArrivalPart(read.CheckIn, null, null, null, null, null, null)));
            }
            if (StayProperties.Clock(read.CheckOut) != null || read.CheckoutTasks is { Count: > 0 })
            {
                yield return ("checkout", new(id, Checkout: new StayCheckoutPart(StayProperties.Clock(read.CheckOut) != null ? read.CheckOut : PublishedStayProperties.Clock(property.CheckOutTime),
                    read.CheckoutTasks?.Take(StayDetails.MaxListed).ToList())));
            }
        }
    }

    /// <summary>Which room each of a property's photos shows, as Claude sees them. Nothing is saved: the page shows it, and its owner saves.</summary>
    [Authorize(Policy = PolicyNames.ProductWrite)]
    public record SortStayPhotosCommand(Guid Id) : IRequest<IReadOnlyDictionary<Guid, string>>;

    public class SortStayPhotosCommandHandler(ElysianContext context, StayAssistance assistance, IPhotoStorage storage, IMultiTenantContextAccessor<ElysianTenantInfo> multiTenantContextAccessor)
        : IRequestHandler<SortStayPhotosCommand, IReadOnlyDictionary<Guid, string>>
    {
        public const string NoPhotos = "Add some photos first.";

        public async Task<IReadOnlyDictionary<Guid, string>> Handle(SortStayPhotosCommand request, CancellationToken cancellationToken)
        {
            var property = await context.StayPropertyAsync(request.Id, cancellationToken);
            var photos = (await context.StayPhotosAsync(storage, multiTenantContextAccessor.MultiTenantContext.TenantInfo!.Identifier!, [property.StayPropertyId], cancellationToken))[property.StayPropertyId]
                .Where(p => p.SrcBase != null && p.Widths.Count > 0).Take(StayProperty.MaxPhotos).ToList();
            if (photos.Count == 0)
            {
                throw new ConflictException(NoPhotos);
            }
            var rooms = (property.Rooms()?.Rooms ?? []).Select(r => new StayAskRoom(r.Key, r.Name)).Concat(StayRoomKinds.Spaces.Select(s => new StayAskRoom(s.Key, s.Name))).ToList();
            var ask = photos.Select((p, i) => new StayAskPhoto(i, $"{p.SrcBase}/{p.Widths.Min()}.webp")).ToList();
            var said = await assistance.AskAsync(StayAssistance.PhotosPrompt, a => a.SortPhotosAsync(ask, rooms, cancellationToken), cancellationToken);
            var keys = rooms.Select(r => r.Key).ToHashSet();
            return said.Where(s => s.Number >= 0 && s.Number < photos.Count && keys.Contains(s.RoomKey)).DistinctBy(s => s.Number).ToDictionary(s => photos[s.Number].Id, s => s.RoomKey);
        }
    }
}
