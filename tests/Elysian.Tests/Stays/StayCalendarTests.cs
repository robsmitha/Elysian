using System.Text.Json;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Stays;
using Elysian.Application.Features.Testimonials;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace Elysian.Tests.Stays
{
    /// <summary>
    /// Rates, closed dates and stays an owner enters: who has which nights, what a stay costs, and what a
    /// visitor's page is told. It is 10 in the morning on Thursday 24 December 2026 in New York.
    /// </summary>
    public class StayCalendarTests : IDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 12, 24, 15, 0, 0, TimeSpan.Zero);
        private static readonly DateOnly Today = new(2026, 12, 24);
        private static readonly ElysianTenantInfo Site = TestHost.Tenant with { Platform = PlatformNames.Stays, Runtime = RuntimeNames.Cloud, TemplateKey = "haven", TemplateVersion = 1 };
        private const string LiveContent = """{"theme":{"palette":"paper","accent":null,"font":"sans"},"text":{},"links":{},"categories":[]}""";

        private readonly TestHost host = new();
        private readonly PlatformContext platform;
        private readonly Edge edge = new();
        private readonly TimeProvider clock;
        private readonly Guid photoId = Guid.NewGuid();
        private DateTimeOffset now = Now;

        public StayCalendarTests()
        {
            var time = new Mock<TimeProvider>();
            time.Setup(c => c.GetUtcNow()).Returns(() => now);
            time.Setup(c => c.LocalTimeZone).Returns(TimeZoneInfo.Utc);
            clock = time.Object;

            platform = new PlatformContext(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            platform.Tenants.Add(Site with { });
            platform.SaveChanges();
            host.Context.SiteContentVersions.Add(new SiteContentVersion { Version = 1, Json = LiveContent, TemplateKey = "haven", TemplateVersion = 1 });
            host.Context.Photos.Add(new Photo
            {
                PhotoId = photoId, Category = StayProperties.PhotoCategory, Status = PhotoStatus.Ready, Version = 1, Width = 2400, Height = 1600, VariantWidths = [480, 960],
                OriginalBlobName = "o", OriginalFileName = "a.jpg",
            });
            host.Context.SaveChanges();
        }

        public void Dispose()
        {
            host.Dispose();
            platform.Dispose();
        }

        private static DateOnly Jan(int day) => new(2027, 1, day);

        // ---- What it costs

        [Fact]
        public async Task A_new_property_has_no_price_and_cant_be_booked_until_it_does()
        {
            var property = await ListedAsync("The Lake Cabin", priced: false);

            var pricing = await PricingAsync(property);
            Assert.Equal(((long?)null, 1, 30, 1, 365), (pricing.NightlyCents, pricing.MinNights, pricing.MaxNights, pricing.MinNoticeDays, pricing.MaxAdvanceDays));
            Assert.Equal([5, 6], pricing.WeekendNights);
            Assert.Null(pricing.FromCents);

            var availability = await AvailabilityAsync("the-lake-cabin");
            Assert.False(availability.Bookable);
            Assert.Null(availability.FromCents);
            var quote = await QuoteAsync("the-lake-cabin", Jan(4), Jan(8));
            Assert.Equal((false, StayQuoteProblems.NotBookable), (quote.Ok, quote.Problem));
        }

        [Fact]
        public async Task Saving_a_listed_propertys_price_puts_the_first_price_on_the_site_and_a_drafts_changes_nothing()
        {
            var listed = await ListedAsync("The Lake Cabin", priced: false);
            var draft = await CreateAsync("Not yet");
            var calls = edge.Calls.Count;

            await SavePricingAsync(draft, nightly: 30000);
            Assert.Equal(calls, edge.Calls.Count);

            var saved = await SavePricingAsync(listed, nightly: 20000, weekend: 25000, cleaning: 7500, minNights: 2,
                taxes: [new StayTax("  Occupancy   tax ", 8.5m)]);

            Assert.True(saved.OnSite);
            Assert.Equal((20000L, 25000L, 7500L, 2, 20000L, "usd"), (saved.NightlyCents!.Value, saved.WeekendCents!.Value, saved.CleaningCents, saved.MinNights, saved.FromCents!.Value, saved.Currency));
            Assert.Equal([new StayTax("Occupancy tax", 8.5m)], saved.Taxes);
            using var stays = JsonDocument.Parse(edge.Stays[edge.Stays.Keys.Max()]);
            var published = stays.RootElement.GetProperty("properties")[0];
            Assert.Equal((20000L, "usd", 2), (published.GetProperty("fromCents").GetInt64(), published.GetProperty("currency").GetString(), published.GetProperty("minNights").GetInt32()));
            // What it costs to clean and what tax is added are told when a guest asks for a price, not published
            Assert.DoesNotContain("7500", edge.Stays[edge.Stays.Keys.Max()]);

            // Taking the price away closes it to booking and says so on the site
            await SavePricingAsync(listed, nightly: null);
            Assert.DoesNotContain("fromCents", edge.Stays[edge.Stays.Keys.Max()]);
        }

        [Fact]
        public void A_price_is_checked_before_it_is_saved()
        {
            var validator = new SaveStayPricingCommandValidator();
            string? Problem(SaveStayPricingCommand command) => validator.Validate(command).Errors.FirstOrDefault()?.ErrorMessage;
            var good = new SaveStayPricingCommand(Guid.NewGuid(), 20000, 25000, [5, 6], 7500, [new StayTax("Occupancy tax", 8.5m)], 2, 14, 1, 365, []);

            Assert.Null(Problem(good));
            Assert.Null(Problem(good with { NightlyCents = null, WeekendCents = null, WeekendNights = null, Taxes = null, CheckInDays = null, CleaningCents = 0, MinNoticeDays = 0 }));
            Assert.Equal(StayPricingRules.RateRange, Problem(good with { NightlyCents = 99 }));
            Assert.Equal(StayPricingRules.RateRange, Problem(good with { NightlyCents = 10_000_001 }));
            Assert.Equal("Set the nightly rate before a weekend rate.", Problem(good with { NightlyCents = null }));
            Assert.NotNull(Problem(good with { WeekendCents = 1 }));
            Assert.NotNull(Problem(good with { WeekendNights = [7] }));
            Assert.NotNull(Problem(good with { WeekendNights = [5, 5] }));
            Assert.NotNull(Problem(good with { CheckInDays = [-1] }));
            Assert.NotNull(Problem(good with { CleaningCents = -1 }));
            Assert.NotNull(Problem(good with { Taxes = [.. Enumerable.Repeat(new StayTax("Tax", 1m), 6)] }));
            Assert.NotNull(Problem(good with { Taxes = [new StayTax(" ", 8.5m)] }));
            Assert.NotNull(Problem(good with { Taxes = [new StayTax("Tax", 0m)] }));
            Assert.NotNull(Problem(good with { Taxes = [new StayTax("Tax", 50.5m)] }));
            Assert.NotNull(Problem(good with { Taxes = [new StayTax("Tax", 8.1234m)] }));
            Assert.NotNull(Problem(good with { MinNights = 0 }));
            Assert.Equal("The longest stay can't be shorter than the shortest.", Problem(good with { MinNights = 7, MaxNights = 3 }));
            Assert.NotNull(Problem(good with { MaxNights = 366 }));
            Assert.NotNull(Problem(good with { MinNoticeDays = -1 }));
            Assert.NotNull(Problem(good with { MaxAdvanceDays = 731 }));
            Assert.Equal("The calendar has to open further ahead than the notice you ask for.", Problem(good with { MinNoticeDays = 30, MaxAdvanceDays = 30 }));
        }

        [Fact]
        public async Task Seasonal_rates_are_added_changed_and_deleted_and_belong_to_their_own_property()
        {
            var property = await ListedAsync("The Lake Cabin");
            var other = await ListedAsync("The Barn");

            var pricing = await SeasonAsync(property, null, " Summer ", new(2027, 6, 1), new(2027, 8, 31), 30000, 35000, 3);
            var summer = Assert.Single(pricing.Seasons);
            Assert.Equal(("Summer", new DateOnly(2027, 6, 1), new DateOnly(2027, 8, 31), 30000L, (long?)35000L, (int?)3),
                (summer.Name, summer.FirstNight, summer.LastNight, summer.NightlyCents, summer.WeekendCents, summer.MinNights));

            pricing = await SeasonAsync(property, summer.Id, "High summer", new(2027, 7, 1), new(2027, 8, 31), 32000, null, null);
            Assert.Equal(("High summer", 32000L), (Assert.Single(pricing.Seasons).Name, pricing.Seasons[0].NightlyCents));
            Assert.Empty((await PricingAsync(other)).Seasons);

            // Another property's rate can't be changed or deleted by naming it here
            await Assert.ThrowsAsync<NotFoundException>(() => SeasonAsync(other, summer.Id, "Mine now", new(2027, 7, 1), new(2027, 8, 31), 100, null, null));
            await Assert.ThrowsAsync<NotFoundException>(() => new DeleteStaySeasonCommandHandler(host.Context, Reader(), clock).Handle(new DeleteStaySeasonCommand(other.Id, summer.Id), default));

            // A cheaper season to come is the first price a visitor sees
            pricing = await SeasonAsync(property, null, "Spring", new(2027, 3, 1), new(2027, 3, 31), 15000, null, null);
            Assert.Equal(15000, pricing.FromCents);
            Assert.Equal(["Spring", "High summer"], pricing.Seasons.Select(s => s.Name));
            Assert.Contains("\"fromCents\":15000", edge.Stays[edge.Stays.Keys.Max()]);

            pricing = await new DeleteStaySeasonCommandHandler(host.Context, Reader(), clock).Handle(new DeleteStaySeasonCommand(property.Id, pricing.Seasons[0].Id), default);
            Assert.Equal(["High summer"], pricing.Seasons.Select(s => s.Name));
            Assert.Equal(20000, pricing.FromCents);

            var validator = new SaveStaySeasonCommandValidator();
            Assert.False(validator.Validate(new SaveStaySeasonCommand(property.Id, null, " ", Jan(1), Jan(31), 30000, null, null)).IsValid);
            Assert.False(validator.Validate(new SaveStaySeasonCommand(property.Id, null, "Winter", Jan(31), Jan(1), 30000, null, null)).IsValid);
            Assert.False(validator.Validate(new SaveStaySeasonCommand(property.Id, null, "Winter", Jan(1), new(2029, 1, 2), 30000, null, null)).IsValid);
            Assert.False(validator.Validate(new SaveStaySeasonCommand(property.Id, null, "Winter", Jan(1), Jan(31), 50, null, null)).IsValid);
            Assert.False(validator.Validate(new SaveStaySeasonCommand(property.Id, null, "Winter", Jan(1), Jan(31), 30000, null, 0)).IsValid);
            Assert.True(validator.Validate(new SaveStaySeasonCommand(property.Id, null, "One night", Jan(1), Jan(1), 30000, null, null)).IsValid);
        }

        [Fact]
        public async Task A_property_has_only_so_many_seasonal_rates()
        {
            var property = await CreateAsync("The Lake Cabin");
            for (var i = 0; i < StayRate.MaxPerProperty; i++)
            {
                host.Context.StayRates.Add(new StayRate { StayRateId = Guid.NewGuid(), StayPropertyId = property.Id, Name = $"Rate {i}", FirstNight = Jan(1), LastNight = Jan(2), NightlyRateCents = 10000 });
            }
            await host.Context.SaveChangesAsync();

            Assert.Equal(StayPricingRules.TooManySeasons,
                (await Assert.ThrowsAsync<ConflictException>(() => SeasonAsync(property, null, "One more", Jan(1), Jan(2), 10000, null, null))).Message);
        }

        // ---- Who has which nights

        [Fact]
        public async Task A_stay_takes_its_nights_up_to_the_day_it_ends_so_another_can_start_that_day()
        {
            var property = await ListedAsync("The Lake Cabin");

            var first = await BookAsync(property, Jan(4), Jan(8), "Ana Reyes");
            Assert.Equal([Jan(4), Jan(5), Jan(6), Jan(7)], await NightsAsync(property));
            Assert.Equal((4, StayBookingStatuses.Confirmed, StayBookingSources.Owner, "The Lake Cabin"), (first.Nights, first.Status, first.Source, first.PropertyName));
            Assert.Matches("^S[A-HJ-NP-Z2-9]{7}$", first.Reference);

            // The day Ana leaves, someone else arrives; the day she arrives, someone else has left
            await BookAsync(property, Jan(8), Jan(10), "Ben Ode");
            await BookAsync(property, Jan(2), Jan(4), "Cy Dunn");
            Assert.Equal(8, (await NightsAsync(property)).Count);

            // Any shared night is refused, whichever way the two overlap, and nothing of the refused stay is kept
            foreach (var (checkIn, checkOut) in new[] { (Jan(7), Jan(9)), (Jan(1), Jan(3)), (Jan(5), Jan(6)), (Jan(1), Jan(12)), (Jan(9), Jan(11)) })
            {
                Assert.Equal(StayNights.NotFree, (await Assert.ThrowsAsync<ConflictException>(() => BookAsync(property, checkIn, checkOut, "Late"))).Message);
            }
            Assert.Equal(3, await host.OtherContext().StayBookings.CountAsync());
            Assert.Equal(8, await host.OtherContext().StayNights.CountAsync());

            // Another property's nights are its own
            var barn = await ListedAsync("The Barn");
            await BookAsync(barn, Jan(4), Jan(8), "Dee");
            Assert.Equal(4, (await NightsAsync(barn)).Count);
        }

        [Fact]
        public async Task Closed_dates_take_nights_as_a_stay_does_and_opening_them_gives_the_nights_back()
        {
            var property = await ListedAsync("The Lake Cabin");

            var block = await new CreateStayBlockCommandHandler(host.Context).Handle(new CreateStayBlockCommand(property.Id, Jan(10), Jan(15), "  New   roof "), default);
            Assert.Equal((5, "New roof", StayBlockSources.Owner), (block.Nights, block.Note, block.Source));
            Assert.Equal([Jan(10), Jan(11), Jan(12), Jan(13), Jan(14)], await NightsAsync(property));

            // Neither a stay nor more closed dates can cross it, and a stay can end the day it starts or start the day it ends
            await Assert.ThrowsAsync<ConflictException>(() => BookAsync(property, Jan(13), Jan(16), "Ana"));
            await Assert.ThrowsAsync<ConflictException>(() => new CreateStayBlockCommandHandler(host.Context).Handle(new CreateStayBlockCommand(property.Id, Jan(14), Jan(20), null), default));
            await BookAsync(property, Jan(8), Jan(10), "Ana");
            await BookAsync(property, Jan(15), Jan(17), "Ben");
            // Nor can dates be closed over a stay
            await Assert.ThrowsAsync<ConflictException>(() => new CreateStayBlockCommandHandler(host.Context).Handle(new CreateStayBlockCommand(property.Id, Jan(16), Jan(18), null), default));

            await new DeleteStayBlockCommandHandler(host.Context).Handle(new DeleteStayBlockCommand(block.Id), default);
            Assert.Equal([Jan(8), Jan(9), Jan(15), Jan(16)], await NightsAsync(property));
            await Assert.ThrowsAsync<NotFoundException>(() => new DeleteStayBlockCommandHandler(host.Context).Handle(new DeleteStayBlockCommand(block.Id), default));
            await BookAsync(property, Jan(10), Jan(15), "Cy");

            var validator = new CreateStayBlockCommandValidator();
            Assert.False(validator.Validate(new CreateStayBlockCommand(property.Id, Jan(10), Jan(10), null)).IsValid);
            Assert.False(validator.Validate(new CreateStayBlockCommand(property.Id, Jan(10), new(2029, 1, 12), null)).IsValid);
            Assert.False(validator.Validate(new CreateStayBlockCommand(property.Id, Jan(10), Jan(12), new string('a', StayBlock.MaxNoteLength + 1))).IsValid);
        }

        [Fact]
        public async Task Cancelling_a_stay_gives_its_nights_back_once_and_keeps_the_stay()
        {
            var property = await ListedAsync("The Lake Cabin");
            var booking = await BookAsync(property, Jan(4), Jan(8), "Ana Reyes");

            var cancelled = await new CancelStayBookingCommandHandler(host.Context, clock).Handle(new CancelStayBookingCommand(booking.Id, " Plans  changed "), default);

            Assert.Equal((StayBookingStatuses.Cancelled, (DateTimeOffset?)Now, "Plans changed"), (cancelled.Status, cancelled.CancelledAt, cancelled.CancelReason));
            Assert.Empty(await NightsAsync(property));
            Assert.Equal(StayBookings.AlreadyCancelled,
                (await Assert.ThrowsAsync<ConflictException>(() => new CancelStayBookingCommandHandler(host.Context, clock).Handle(new CancelStayBookingCommand(booking.Id), default))).Message);
            // The nights are anyone's again, and the cancelled stay is still on record
            await BookAsync(property, Jan(4), Jan(8), "Ben Ode");
            Assert.Equal(2, await host.Context.StayBookings.CountAsync());
            await Assert.ThrowsAsync<NotFoundException>(() => new CancelStayBookingCommandHandler(host.Context, clock).Handle(new CancelStayBookingCommand(Guid.NewGuid()), default));
        }

        [Fact]
        public async Task A_stay_the_owner_enters_costs_what_the_rates_say_unless_the_owner_names_a_price()
        {
            var property = await ListedAsync("The Lake Cabin");
            await SavePricingAsync(property, nightly: 20000, weekend: 25000, cleaning: 7500, minNights: 5, taxes: [new StayTax("Occupancy tax", 8.5m)]);

            // Two nights, where guests must take five, last week: the rules made for guests don't bind the owner
            var byRates = await BookAsync(property, new(2026, 12, 14), new(2026, 12, 16), "Ana Reyes", email: " Ana@Example.com ", phone: " 555  0100 ", note: "Paid by cheque.\r\n\r\n\r\nKnows the dog.");
            Assert.Equal(40000 + 7500 + 3400, byRates.TotalCents);
            Assert.Equal((2, 40000L), (byRates.Quote!.Nights, byRates.Quote.NightsCents));
            Assert.Equal(("ana@example.com", "555 0100", "Paid by cheque.\n\nKnows the dog."), (byRates.GuestEmail, byRates.GuestPhone, byRates.OwnerNote));
            Assert.Null(byRates.GuestNote);

            var agreed = await BookAsync(property, Jan(4), Jan(8), "Family", total: 0);
            Assert.Equal((0L, (StayQuote?)null), (agreed.TotalCents, agreed.Quote));

            // With no rates there is nothing to work a price out from
            var unpriced = await ListedAsync("The Barn", priced: false);
            var free = await BookAsync(unpriced, Jan(4), Jan(8), "Ben");
            Assert.Equal((0L, (StayQuote?)null), (free.TotalCents, free.Quote));

            var noted = await new SetStayBookingNoteCommandHandler(host.Context).Handle(new SetStayBookingNoteCommand(agreed.Id, " Bringing two dogs. "), default);
            Assert.Equal("Bringing two dogs.", noted.OwnerNote);

            var validator = new CreateOwnerStayBookingCommandValidator();
            var good = new CreateOwnerStayBookingCommand(property.Id, Jan(4), Jan(8), 2, "Ana", null, null, null);
            Assert.True(validator.Validate(good).IsValid);
            Assert.False(validator.Validate(good with { GuestName = " " }).IsValid);
            Assert.False(validator.Validate(good with { CheckOut = Jan(4) }).IsValid);
            Assert.False(validator.Validate(good with { CheckOut = new(2028, 1, 6) }).IsValid);
            Assert.False(validator.Validate(good with { Guests = 0 }).IsValid);
            Assert.False(validator.Validate(good with { GuestEmail = "not an email" }).IsValid);
            Assert.False(validator.Validate(good with { TotalCents = -1 }).IsValid);
        }

        [Fact]
        public async Task The_calendar_shows_what_has_a_night_in_the_range_and_the_lists_show_what_is_coming_and_what_is_over()
        {
            var property = await ListedAsync("The Lake Cabin");
            var december = await BookAsync(property, new(2026, 12, 28), Jan(2), "Ana");
            var january = await BookAsync(property, Jan(10), Jan(12), "Ben");
            var cancelled = await BookAsync(property, Jan(20), Jan(22), "Cy");
            await new CancelStayBookingCommandHandler(host.Context, clock).Handle(new CancelStayBookingCommand(cancelled.Id), default);
            var old = await BookAsync(property, new(2026, 11, 1), new(2026, 11, 5), "Dee");
            var block = await new CreateStayBlockCommandHandler(host.Context).Handle(new CreateStayBlockCommand(property.Id, Jan(30), new(2027, 2, 3), null), default);

            // Left to itself: this month and the eleven after it
            var calendar = await new GetStayCalendarQueryHandler(host.Context, clock).Handle(new GetStayCalendarQuery(property.Id), default);
            Assert.Equal((new DateOnly(2026, 12, 1), new DateOnly(2027, 12, 1), Today), (calendar.From, calendar.To, calendar.Today));
            Assert.Equal([december.Id, january.Id], calendar.Bookings.Select(b => b.Id));
            Assert.Equal([block.Id], calendar.Blocks.Select(b => b.Id));

            // One month: a stay that only ends in it has no night in it when it ends on the first, and one that starts before it and runs into it does
            var jan = await new GetStayCalendarQueryHandler(host.Context, clock).Handle(new GetStayCalendarQuery(property.Id, Jan(2), new(2027, 2, 1)), default);
            Assert.Equal([january.Id], jan.Bookings.Select(b => b.Id));
            Assert.Equal([block.Id], jan.Blocks.Select(b => b.Id));
            var newYear = await new GetStayCalendarQueryHandler(host.Context, clock).Handle(new GetStayCalendarQuery(property.Id, Jan(1), Jan(2)), default);
            Assert.Equal([december.Id], newYear.Bookings.Select(b => b.Id));
            await Assert.ThrowsAsync<NotFoundException>(() => new GetStayCalendarQueryHandler(host.Context, clock).Handle(new GetStayCalendarQuery(Guid.NewGuid()), default));

            var upcoming = await new GetStayBookingsQueryHandler(host.Context, clock).Handle(new GetStayBookingsQuery(), default);
            Assert.Equal("upcoming", upcoming.Range);
            Assert.Equal([december.Id, january.Id], upcoming.Items.Select(b => b.Id));
            var past = await new GetStayBookingsQueryHandler(host.Context, clock).Handle(new GetStayBookingsQuery("PAST"), default);
            Assert.Equal("past", past.Range);
            Assert.Equal([cancelled.Id, old.Id], past.Items.Select(b => b.Id));

            Assert.Equal("Ana", (await new GetStayBookingQueryHandler(host.Context).Handle(new GetStayBookingQuery(december.Id), default)).GuestName);
        }

        // ---- What a visitor's page is told

        [Fact]
        public async Task A_visitor_is_told_which_nights_are_taken_and_the_rules_and_nothing_about_who()
        {
            var property = await ListedAsync("The Lake Cabin");
            await SavePricingAsync(property, nightly: 20000, minNights: 2, maxNights: 14, notice: 2, advance: 90, checkInDays: [6, 5]);
            await BookAsync(property, Jan(4), Jan(8), "Ana Reyes", email: "ana@example.com");
            await new CreateStayBlockCommandHandler(host.Context).Handle(new CreateStayBlockCommand(property.Id, new(2026, 12, 20), new(2026, 12, 26), "Family"), default);
            // Past the end of the calendar: not a visitor's business yet
            await BookAsync(property, new(2027, 6, 1), new(2027, 6, 5), "Far off");

            var availability = await AvailabilityAsync("the-lake-cabin");

            Assert.Equal(("the-lake-cabin", true, Today, new DateOnly(2026, 12, 26), new DateOnly(2027, 3, 24)), (availability.Slug, availability.Bookable, availability.Today, availability.FirstCheckIn, availability.LastCheckOut));
            Assert.Equal((2, 14, 2, 20000L, "usd"), (availability.MinNights, availability.MaxNights, availability.MaxGuests, availability.FromCents!.Value, availability.Currency));
            Assert.Equal([5, 6], availability.CheckInDays);
            // From today on, in order: the rest of the closed dates, then the stay
            Assert.Equal([Today, new DateOnly(2026, 12, 25), Jan(4), Jan(5), Jan(6), Jan(7)], availability.Taken);
            var json = JsonSerializer.Serialize(availability);
            Assert.DoesNotContain("Ana", json);
            Assert.DoesNotContain("Family", json);
            Assert.DoesNotContain("example.com", json);
        }

        [Fact]
        public async Task A_visitor_is_quoted_from_the_propertys_own_rates_or_told_why_not()
        {
            var property = await ListedAsync("The Lake Cabin");
            await SavePricingAsync(property, nightly: 20000, weekend: 25000, cleaning: 7500, minNights: 2, taxes: [new StayTax("Occupancy tax", 8.5m)]);
            await BookAsync(property, Jan(10), Jan(12), "Ana");

            var quote = await QuoteAsync("the-lake-cabin", Jan(4), Jan(8));
            Assert.True(quote.Ok);
            Assert.Equal((80000L, 7500L, 6800L, 94300L), (quote.Quote!.NightsCents, quote.Quote.CleaningCents, quote.Quote.TaxCents, quote.Quote.TotalCents));

            // Ending the day another stay starts is fine; sharing a night is not
            Assert.True((await QuoteAsync("the-lake-cabin", Jan(8), Jan(10))).Ok);
            var taken = await QuoteAsync("the-lake-cabin", Jan(8), Jan(11));
            Assert.Equal((false, StayQuoteProblems.Taken, GetStayQuoteQueryHandler.NotAvailable), (taken.Ok, taken.Problem, taken.Message));
            Assert.Equal(StayQuoteProblems.TooShort, (await QuoteAsync("the-lake-cabin", Jan(4), Jan(5))).Problem);
            Assert.Equal(StayQuoteProblems.Guests, (await QuoteAsync("the-lake-cabin", Jan(4), Jan(8), guests: 3)).Problem);

            Assert.False(new GetStayQuoteQueryValidator().Validate(new GetStayQuoteQuery("the-lake-cabin", default, Jan(8), 2)).IsValid);
        }

        [Fact]
        public async Task Only_a_property_that_is_on_the_site_answers_and_only_to_its_own_site()
        {
            var listed = await ListedAsync("The Lake Cabin");
            await CreateAsync("A draft");
            var hidden = await ListedAsync("The Barn");
            await new SetStayPropertyStatusCommandHandler(host.Context, Reader(), clock).Handle(new SetStayPropertyStatusCommand(hidden.Id, StayPropertyStatuses.Hidden), default);

            Assert.True((await AvailabilityAsync("the-lake-cabin")).Bookable);
            foreach (var slug in new[] { "a-draft", "the-barn", "no-such-place", "" })
            {
                await Assert.ThrowsAsync<NotFoundException>(() => AvailabilityAsync(slug));
                await Assert.ThrowsAsync<NotFoundException>(() => QuoteAsync(slug, Jan(4), Jan(8)));
            }

            // Another site asking for the same address finds nothing, and sees none of these nights or stays
            await BookAsync(listed, Jan(4), Jan(8), "Ana");
            var (theirs, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Other" });
            await Assert.ThrowsAsync<NotFoundException>(() => new GetStayAvailabilityQueryHandler(theirs, clock).Handle(new GetStayAvailabilityQuery("the-lake-cabin"), default));
            Assert.Empty(await theirs.StayNights.ToListAsync());
            Assert.Empty((await new GetStayBookingsQueryHandler(theirs, clock).Handle(new GetStayBookingsQuery(), default)).Items);
            await Assert.ThrowsAsync<NotFoundException>(() => new GetStayCalendarQueryHandler(theirs, clock).Handle(new GetStayCalendarQuery(listed.Id), default));
            await Assert.ThrowsAsync<NotFoundException>(() => new CreateStayBlockCommandHandler(theirs).Handle(new CreateStayBlockCommand(listed.Id, Jan(20), Jan(22), null), default));
            await Assert.ThrowsAsync<NotFoundException>(() => new CreateOwnerStayBookingCommandHandler(theirs, clock).Handle(new CreateOwnerStayBookingCommand(listed.Id, Jan(20), Jan(22), 2, "Them", null, null, null), default));
        }

        [Fact]
        public async Task Today_is_the_date_where_the_property_is()
        {
            var property = await ListedAsync("The Lake Cabin");
            // Half past eleven at night on the 24th in New York is already the 25th in London, and still the 24th here
            now = new DateTimeOffset(2026, 12, 25, 4, 30, 0, TimeSpan.Zero);
            Assert.Equal(Today, (await AvailabilityAsync("the-lake-cabin")).Today);

            await new UpdateStayPropertyCommandHandler(host.Context, Reader()).Handle(new UpdateStayPropertyCommand(property.Id, property.Name, null, null, null, null, 2, 1, 1, 1, [], null, null,
                "Pacific/Honolulu", "15:00", "11:00", null), default);
            now = new DateTimeOffset(2026, 12, 25, 9, 30, 0, TimeSpan.Zero);
            Assert.Equal(Today, (await AvailabilityAsync("the-lake-cabin")).Today);
            now = new DateTimeOffset(2026, 12, 25, 10, 30, 0, TimeSpan.Zero);
            Assert.Equal(new DateOnly(2026, 12, 25), (await AvailabilityAsync("the-lake-cabin")).Today);
        }

        // ---- Deleting a property

        [Fact]
        public async Task A_property_with_a_stay_to_come_cant_be_deleted_and_one_without_takes_its_calendar_with_it()
        {
            var property = await ListedAsync("The Lake Cabin");
            await SeasonAsync(property, null, "Summer", new(2027, 6, 1), new(2027, 8, 31), 30000, null, null);
            await BookAsync(property, new(2026, 11, 1), new(2026, 11, 5), "Long gone");
            var coming = await BookAsync(property, Jan(4), Jan(8), "Ana");
            await new CreateStayBlockCommandHandler(host.Context).Handle(new CreateStayBlockCommand(property.Id, Jan(20), Jan(25), null), default);

            Assert.Equal(StayProperties.HasStays, (await Assert.ThrowsAsync<ConflictException>(() => DeleteAsync(property))).Message);
            Assert.Single((await new GetStayPropertiesQueryHandler(Reader()).Handle(new GetStayPropertiesQuery(), default)).Items);

            await new CancelStayBookingCommandHandler(host.Context, clock).Handle(new CancelStayBookingCommand(coming.Id), default);
            await DeleteAsync(property);

            Assert.Empty(await host.Context.StayNights.ToListAsync());
            Assert.Empty(await host.Context.StayBlocks.ToListAsync());
            Assert.Empty(await host.Context.StayRates.ToListAsync());
            // The stays that were are still on record, with the name the place had
            Assert.Equal(["The Lake Cabin", "The Lake Cabin"], (await new GetStayBookingsQueryHandler(host.Context, clock).Handle(new GetStayBookingsQuery("past"), default)).Items.Select(b => b.PropertyName));
        }

        // ---- Helpers

        private async Task<List<DateOnly>> NightsAsync(StayPropertyModel property) =>
            await host.OtherContext().StayNights.Where(n => n.StayPropertyId == property.Id).OrderBy(n => n.Night).Select(n => n.Night).ToListAsync();

        private static IPhotoStorage Storage() => new Mock<IPhotoStorage>().Object;

        private SiteExtrasPublisher Publisher()
        {
            var accessor = new Mock<IMultiTenantContextAccessor<ElysianTenantInfo>>();
            accessor.Setup(a => a.MultiTenantContext).Returns(() => new MultiTenantContext<ElysianTenantInfo>(Site));
            return new SiteExtrasPublisher(host.Context, platform, edge, accessor.Object, NullLogger<SiteExtrasPublisher>.Instance);
        }

        private StayPropertyReader Reader() => new(host.Context, Storage(), host.TenantAccessor, Publisher());

        private Task<StayPropertyModel> CreateAsync(string name) =>
            new CreateStayPropertyCommandHandler(host.Context, Reader()).Handle(new CreateStayPropertyCommand(name), default);

        private async Task<StayPropertyModel> ListedAsync(string name, bool priced = true)
        {
            var property = await CreateAsync(name);
            await new SetStayPropertyPhotosCommandHandler(host.Context, Reader()).Handle(new SetStayPropertyPhotosCommand(property.Id, [photoId]), default);
            property = await new SetStayPropertyStatusCommandHandler(host.Context, Reader(), clock).Handle(new SetStayPropertyStatusCommand(property.Id, StayPropertyStatuses.Listed), default);
            if (priced)
            {
                await SavePricingAsync(property, nightly: 20000);
            }
            return property;
        }

        private Task<StayPropertiesModel> DeleteAsync(StayPropertyModel property) =>
            new DeleteStayPropertyCommandHandler(host.Context, Reader(), clock).Handle(new DeleteStayPropertyCommand(property.Id), default);

        private Task<StayPricingModel> PricingAsync(StayPropertyModel property) =>
            new GetStayPricingQueryHandler(host.Context, Reader(), clock).Handle(new GetStayPricingQuery(property.Id), default);

        private Task<StayPricingModel> SavePricingAsync(StayPropertyModel property, long? nightly, long? weekend = null, long cleaning = 0, int minNights = 1, int maxNights = 30,
            int notice = 1, int advance = 365, IReadOnlyList<StayTax>? taxes = null, IReadOnlyList<int>? checkInDays = null) =>
            new SaveStayPricingCommandHandler(host.Context, Reader(), clock).Handle(
                new SaveStayPricingCommand(property.Id, nightly, weekend, null, cleaning, taxes, minNights, maxNights, notice, advance, checkInDays), default);

        private Task<StayPricingModel> SeasonAsync(StayPropertyModel property, Guid? id, string name, DateOnly first, DateOnly last, long nightly, long? weekend, int? minNights) =>
            new SaveStaySeasonCommandHandler(host.Context, Reader(), clock).Handle(new SaveStaySeasonCommand(property.Id, id, name, first, last, nightly, weekend, minNights), default);

        /// <summary>A request of its own, as each booking is: what one leaves half done, the next never sees</summary>
        private async Task<StayBookingModel> BookAsync(StayPropertyModel property, DateOnly checkIn, DateOnly checkOut, string guest, string? email = null, string? phone = null,
            string? note = null, long? total = null)
        {
            await using var context = host.OtherContext(audited: true);
            return await new CreateOwnerStayBookingCommandHandler(context, clock).Handle(
                new CreateOwnerStayBookingCommand(property.Id, checkIn, checkOut, 2, guest, email, phone, note, total), default);
        }

        private Task<StayAvailabilityModel> AvailabilityAsync(string slug) =>
            new GetStayAvailabilityQueryHandler(host.Context, clock).Handle(new GetStayAvailabilityQuery(slug), default);

        private Task<StayQuoteModel> QuoteAsync(string slug, DateOnly checkIn, DateOnly checkOut, int guests = 2) =>
            new GetStayQuoteQueryHandler(host.Context, clock).Handle(new GetStayQuoteQuery(slug, checkIn, checkOut, guests), default);

        private sealed class Edge : ISiteContentEdge
        {
            public List<string> Calls { get; } = [];
            public Dictionary<int, string> Written { get; } = [];
            public Dictionary<int, string> Stays { get; } = [];

            public Task WriteVersionAsync(string tenantIdentifier, int version, string templateKey, int templateVersion, string json, CancellationToken cancellationToken)
            {
                Calls.Add($"write {version}");
                Written[version] = json;
                return Task.CompletedTask;
            }

            public Task WriteStaysAsync(string tenantIdentifier, int version, string json, CancellationToken cancellationToken)
            {
                Calls.Add($"stays {version}");
                Stays[version] = json;
                return Task.CompletedTask;
            }

            public Task PointToVersionAsync(string tenantIdentifier, int version, CancellationToken cancellationToken)
            {
                Calls.Add($"point {version}");
                return Task.CompletedTask;
            }
        }
    }
}
