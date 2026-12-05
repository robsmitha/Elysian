using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;

namespace Elysian.Tests.Booking
{
    public class SlotCalculatorTests
    {
        private static readonly DateTimeOffset Now = new(2026, 11, 27, 17, 0, 0, TimeSpan.Zero);
        // A Saturday, two weeks out. Eastern time is five hours behind UTC in December.
        private static readonly DateOnly Saturday = new(2026, 12, 12);
        private static readonly TimeSpan Eastern = TimeSpan.FromHours(-5);

        private static DateTimeOffset At(DateOnly date, int hour, int minute = 0) => new(date.Year, date.Month, date.Day, hour, minute, 0, Eastern);

        private static CalendarEvent Booking(DateOnly date, int hour, int minutes = 60) =>
            CalendarEvent.Timed(At(date, hour), At(date, hour).AddMinutes(minutes)) with { IsBooking = true };

        private static List<string> Times(BookingSettings settings, DateOnly date, int minutes = 60, params CalendarEvent[] events)
        {
            var slots = SlotCalculator.GetSlots(BookingRules.FromSettings(settings), TimeSpan.FromMinutes(minutes), date, date, events, Now);
            return slots.TryGetValue(date, out var times) ? [.. times.Select(t => t.ToOffset(Eastern).ToString("H:mm"))] : [];
        }

        [Fact]
        public void A_site_that_has_set_nothing_offers_mornings_and_evenings_every_day()
        {
            var settings = new BookingSettings();

            Assert.Equal(["7:30", "8:00", "8:30", "9:00", "9:30", "10:00", "10:30", "16:00", "16:30", "17:00", "17:30", "18:00"], Times(settings, Saturday));
            for (var day = 0; day < 7; day++)
            {
                Assert.Equal(12, Times(settings, Saturday.AddDays(day)).Count);
            }
            // Finished by 8 PM: three hours can start at 5 at the latest
            Assert.Equal("17:00", Times(settings, Saturday, 180).Last());
            // A week's notice, three months out
            Assert.Empty(Times(settings, new DateOnly(2026, 12, 3)));
            Assert.NotEmpty(Times(settings, new DateOnly(2026, 12, 4)));
            Assert.NotEmpty(Times(settings, new DateOnly(2027, 2, 27)));
            Assert.Empty(Times(settings, new DateOnly(2027, 2, 28)));
        }

        [Fact]
        public void A_site_that_has_set_nothing_loses_the_day_to_anything_on_the_calendar()
        {
            var settings = new BookingSettings();

            Assert.Empty(Times(settings, Saturday, 60, Booking(Saturday, 8)));
            Assert.Empty(Times(settings, Saturday, 60, CalendarEvent.Timed(At(Saturday, 13), At(Saturday, 14))));
            Assert.Empty(Times(settings, Saturday, 60, CalendarEvent.AllDay(Saturday, Saturday.AddDays(1)) with { IsFree = true }));
            // The day before and the day after are untouched
            Assert.Equal(12, Times(settings, Saturday.AddDays(1), 60, CalendarEvent.AllDay(Saturday, Saturday.AddDays(1))).Count);
        }

        [Fact]
        public void Only_the_days_switched_on_are_offered()
        {
            var settings = new BookingSettings { Days = ["saturday", "Sunday"] };

            Assert.NotEmpty(Times(settings, Saturday));
            Assert.NotEmpty(Times(settings, Saturday.AddDays(1)));
            Assert.Empty(Times(settings, Saturday.AddDays(2)));
            Assert.Empty(Times(settings, Saturday.AddDays(-1)));
        }

        [Fact]
        public void A_day_takes_sessions_up_to_its_limit_around_the_ones_it_has()
        {
            var settings = new BookingSettings { MaxSessionsPerDay = 2 };

            // One booked at 8: its own hour is gone, the rest of the day is open
            Assert.Equal(["9:00", "9:30", "10:00", "10:30", "16:00", "16:30", "17:00", "17:30", "18:00"], Times(settings, Saturday, 60, Booking(Saturday, 8)));
            // Two booked: the day is full
            Assert.Empty(Times(settings, Saturday, 60, Booking(Saturday, 8), Booking(Saturday, 16)));
            // No limit at all
            settings.MaxSessionsPerDay = 0;
            Assert.Equal(["10:00", "10:30", "18:00"], Times(settings, Saturday, 60, Booking(Saturday, 8), Booking(Saturday, 9), Booking(Saturday, 16), Booking(Saturday, 17)));
        }

        [Fact]
        public void Time_is_kept_clear_around_a_session()
        {
            var settings = new BookingSettings { MaxSessionsPerDay = 2, BufferMinutes = 60 };

            // Booked 8 to 9: nothing may end after 7, or start before 10
            Assert.Equal(["10:00", "10:30", "16:00", "16:30", "17:00", "17:30", "18:00"], Times(settings, Saturday, 60, Booking(Saturday, 8)));
        }

        [Fact]
        public void Other_events_can_take_only_their_own_time()
        {
            var settings = new BookingSettings { OtherEvents = "BlockTime" };
            var dentist = CalendarEvent.Timed(At(Saturday, 9), At(Saturday, 10));

            Assert.Equal(["7:30", "8:00", "10:00", "10:30", "16:00", "16:30", "17:00", "17:30", "18:00"], Times(settings, Saturday, 60, dentist));
            // Marked Free, timed or all day: it takes nothing
            Assert.Equal(12, Times(settings, Saturday, 60, dentist with { IsFree = true }).Count);
            Assert.Equal(12, Times(settings, Saturday, 60, CalendarEvent.AllDay(Saturday, Saturday.AddDays(1)) with { IsFree = true }).Count);
            // An all-day event marked Busy is a day off
            Assert.Empty(Times(settings, Saturday, 60, CalendarEvent.AllDay(Saturday, Saturday.AddDays(1))));
            // It doesn't use up the day's one session, but a booking still does
            Assert.Empty(Times(settings, Saturday, 60, dentist, Booking(Saturday, 16)));
        }

        [Fact]
        public void A_session_with_hours_of_its_own_is_offered_at_them_and_every_other_session_at_the_sites()
        {
            var settings = new BookingSettings
            {
                SessionHours =
                {
                    ["7"] = new()
                    {
                        Days = ["Saturday"], StartWindows = [new() { Start = "10:00", End = "12:00" }], LatestEnd = "14:00",
                        SlotIncrementMinutes = 60, MinimumNoticeDays = 1, HorizonMonths = 1,
                    },
                },
            };
            var own = BookingRules.FromSettings(settings, 7);

            Assert.Equal(["10:00", "11:00", "12:00"], TimesFor(own, Saturday));
            // Two hours have to finish by 2:00
            Assert.Equal(["10:00", "11:00", "12:00"], TimesFor(own, Saturday, 120));
            Assert.Equal(["10:00", "11:00"], TimesFor(own, Saturday, 180));
            Assert.Empty(TimesFor(own, Saturday.AddDays(1)));
            // Booked from tomorrow, for a month
            Assert.Equal((new DateOnly(2026, 11, 28), new DateOnly(2026, 12, 27)), (own.FirstBookableDate(Now), own.LastBookableDate(Now)));

            // Another session, and the site, are as they were
            Assert.Equal(BookingRules.FromSettings(settings).StartWindows, BookingRules.FromSettings(settings, 8).StartWindows);
            Assert.Equal(7 + 5, Times(settings, Saturday.AddDays(1)).Count);
            Assert.Equal(new DateOnly(2026, 12, 4), BookingRules.FromSettings(settings, 8).FirstBookableDate(Now));
        }

        [Fact]
        public void A_session_with_hours_of_its_own_still_shares_the_day_with_the_others()
        {
            var settings = new BookingSettings
            {
                MaxSessionsPerDay = 2, BufferMinutes = 30, OtherEvents = "BlockTime", TimeZone = "America/New_York",
                SessionHours = { ["7"] = new() { StartWindows = [new() { Start = "10:00", End = "13:00" }], SlotIncrementMinutes = 60 } },
            };
            var own = BookingRules.FromSettings(settings, 7);

            // What it leaves out is the site's: every day, finishing by 8:00, a week ahead
            Assert.Equal((7, 20, 7), (own.Days.Count, own.LatestEnd.Hour, own.MinimumNoticeDays));
            // Another session booked at 11:00 takes its time and half an hour either side
            Assert.Equal(["13:00"], TimesFor(own, Saturday, 60, Booking(Saturday, 11)));
            // And two of them fill the day for this one as well
            Assert.Empty(TimesFor(own, Saturday, 60, Booking(Saturday, 8), Booking(Saturday, 16)));
        }

        private static List<string> TimesFor(BookingRules rules, DateOnly date, int minutes = 60, params CalendarEvent[] events)
        {
            var slots = SlotCalculator.GetSlots(rules, TimeSpan.FromMinutes(minutes), date, date, events, Now);
            return slots.TryGetValue(date, out var times) ? [.. times.Select(t => t.ToOffset(Eastern).ToString("H:mm"))] : [];
        }

        [Theory]
        [InlineData("Someday", "CloseDay")]
        [InlineData("6", "CloseDay")]
        [InlineData("Saturday", "Sometimes")]
        [InlineData("Saturday", "1")]
        public void Settings_that_cannot_be_read_fail_loudly(string day, string otherEvents)
        {
            Assert.Throws<InvalidOperationException>(() => BookingRules.FromSettings(new BookingSettings { Days = [day], OtherEvents = otherEvents }));
        }
    }

    public class BookingAvailabilitySettingsTests
    {
        private readonly TestHost host = new();
        private readonly MemoryCache cache = new(new MemoryCacheOptions());

        private static SaveBookingAvailabilitySettingsCommand Valid() => new(
            ["Saturday", "friday", "Sunday"], [new("16:00", "18:30"), new("8:00", "9:00")], "20:30", 15, 2, 30, "blocktime", 2, 6, "america/chicago");

        [Fact]
        public async Task A_site_that_has_set_nothing_reads_the_defaults()
        {
            var model = await ReadAsync();

            Assert.Equal(["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"], model.Days);
            Assert.Equal([new("07:30", "10:30"), new("16:00", "18:00")], model.StartRanges);
            Assert.Equal(("20:00", 30, 1, 0, "CloseDay", 7, 3, "America/New_York"),
                (model.LatestEnd, model.SlotIncrementMinutes, model.MaxSessionsPerDay, model.BufferMinutes, model.OtherEvents, model.MinimumNoticeDays, model.HorizonMonths, model.TimeZone));
            Assert.Contains(model.TimeZones, z => z.Id == "America/Chicago");
        }

        [Fact]
        public async Task Saving_changes_what_the_site_reads_straight_away_and_leaves_its_other_settings()
        {
            host.Context.TenantSettings.Add(new TenantSetting { Section = "Booking", Json = """{"ContactEmailAddress":"studio@example.com","minimumNoticeDays":9,"maxEventsPerDay":3}""" });
            await host.Context.SaveChangesAsync();
            // Read once, so there is a copy in memory to go stale
            Assert.Equal(9, Settings().Value.MinimumNoticeDays);

            var model = await SaveAsync(Valid());

            // In the order of the week and of the day, written one way
            Assert.Equal(["Sunday", "Friday", "Saturday"], model.Days);
            Assert.Equal([new("08:00", "09:00"), new("16:00", "18:30")], model.StartRanges);
            Assert.Equal(("20:30", 15, 2, 30, "BlockTime", 2, 6, "America/Chicago"),
                (model.LatestEnd, model.SlotIncrementMinutes, model.MaxSessionsPerDay, model.BufferMinutes, model.OtherEvents, model.MinimumNoticeDays, model.HorizonMonths, model.TimeZone));

            var settings = Settings().Value;
            Assert.Equal("studio@example.com", settings.ContactEmailAddress);
            Assert.Equal(2, settings.MinimumNoticeDays);
            Assert.Equal(2, settings.StartWindows.Count);
            // Reading it back gives what saving answered with
            var read = await ReadAsync();
            Assert.Equal(model.Days, read.Days);
            Assert.Equal(model.StartRanges, read.StartRanges);
            Assert.Equal(model with { Days = read.Days, StartRanges = read.StartRanges, Sessions = read.Sessions }, read);

            var row = Assert.Single(await host.Context.TenantSettings.ToListAsync());
            // One value per setting, however it was spelled before
            Assert.DoesNotContain("minimumNoticeDays", row.Json);
            Assert.Contains("\"MinimumNoticeDays\":2", row.Json);
        }

        public static TheoryData<string, Func<SaveBookingAvailabilitySettingsCommand, SaveBookingAvailabilitySettingsCommand>> Refused => new()
        {
            { "Days", c => c with { Days = [] } },
            { "Days", c => c with { Days = null } },
            { "Days", c => c with { Days = ["Saturday", "Caturday"] } },
            { "StartRanges", c => c with { StartRanges = [] } },
            { "StartRanges", c => c with { StartRanges = [new("8:00", "9:00"), new("10:00", "11:00"), new("12:00", "13:00"), new("14:00", "15:00"), new("16:00", "17:00")] } },
            { "StartRanges", c => c with { StartRanges = [new("9:00", "8:00")] } },
            { "StartRanges", c => c with { StartRanges = [new("8:10", "9:00")] } },
            { "StartRanges", c => c with { StartRanges = [new("8:00", null)] } },
            { "StartRanges", c => c with { StartRanges = [new("8:00", "10:00"), new("10:00", "11:00")] } },
            { "LatestEnd", c => c with { LatestEnd = "08:00" } },
            { "LatestEnd", c => c with { LatestEnd = "late" } },
            { "SlotIncrementMinutes", c => c with { SlotIncrementMinutes = 20 } },
            { "MaxSessionsPerDay", c => c with { MaxSessionsPerDay = 5 } },
            { "MaxSessionsPerDay", c => c with { MaxSessionsPerDay = -1 } },
            { "BufferMinutes", c => c with { BufferMinutes = 20 } },
            { "BufferMinutes", c => c with { BufferMinutes = 255 } },
            { "OtherEvents", c => c with { OtherEvents = "Ignore" } },
            { "MinimumNoticeDays", c => c with { MinimumNoticeDays = 61 } },
            { "MinimumNoticeDays", c => c with { MinimumNoticeDays = 45, HorizonMonths = 1 } },
            { "HorizonMonths", c => c with { HorizonMonths = 0 } },
            { "HorizonMonths", c => c with { HorizonMonths = 13 } },
            { "TimeZone", c => c with { TimeZone = "Europe/London" } },
        };

        [Theory]
        [MemberData(nameof(Refused))]
        public async Task A_value_outside_what_the_page_offers_is_refused_and_nothing_is_saved(string field,
            Func<SaveBookingAvailabilitySettingsCommand, SaveBookingAvailabilitySettingsCommand> change)
        {
            var error = await Assert.ThrowsAsync<CustomValidationException>(() => SaveAsync(change(Valid())));

            Assert.Contains(field, error.Errors.Keys);
            Assert.Empty(await host.Context.TenantSettings.ToListAsync());
        }

        [Fact]
        public async Task What_is_saved_is_what_the_calendar_then_offers()
        {
            await SaveAsync(Valid() with { TimeZone = "America/New_York" });

            var rules = BookingRules.FromSettings(Settings().Value);
            var saturday = new DateOnly(2026, 12, 12);
            var slots = SlotCalculator.GetSlots(rules, TimeSpan.FromMinutes(60), saturday, saturday.AddDays(2), [], new DateTimeOffset(2026, 11, 27, 17, 0, 0, TimeSpan.Zero));

            // Saturday and Sunday, not Monday
            Assert.Equal([saturday, saturday.AddDays(1)], slots.Keys);
            // 8:00 to 9:00 and 4:00 to 6:30, every quarter of an hour
            Assert.Equal(5 + 11, slots[saturday].Count);
        }

        private static BookingSessionHours Own(int productId) => new(productId, ["monday", "Tuesday"], [new("10:00", "13:00")], "16:00", 60, 14, 2);

        private async Task AddSessionsAsync()
        {
            foreach (var (id, name) in new[] { (7, "Family"), (8, "Newborns") })
            {
                host.Context.Products.Add(new Product
                {
                    ProductId = id, SerialNumber = name.ToLowerInvariant(), Name = name, Description = "", Grade = "", Code = "", Sku = "",
                    LookupCode = "", Price = 450m, ProductTypeId = (int)ProductTypes.Session, PriceTypeId = (int)PriceTypes.Fixed,
                });
                host.Context.ProductSessions.Add(new ProductSession { ProductId = id, DurationMinutes = 60 * (id - 6), Collection = "Portraits", Location = "", SortOrder = id });
            }
            await host.Context.SaveChangesAsync();
        }

        [Fact]
        public async Task A_session_can_be_given_hours_of_its_own_and_sent_back_to_the_sites()
        {
            await AddSessionsAsync();
            // Read once, so there is a copy in memory to go stale
            Assert.Empty(Settings().Value.SessionHours);

            // Session 99 was deleted while the page was open
            var model = await SaveAsync(Valid() with { SessionHours = [Own(8), Own(99)] });

            Assert.Equal([("Family", 60, false), ("Newborns", 120, true)], model.Sessions.Select(s => (s.Name, s.DurationMinutes, s.Hours != null)));
            var hours = model.Sessions[1].Hours!;
            Assert.Equal(["Monday", "Tuesday"], hours.Days);
            Assert.Equal([new("10:00", "13:00")], hours.StartRanges);
            Assert.Equal((8, "16:00", 60, 14, 2), (hours.ProductId, hours.LatestEnd, hours.SlotIncrementMinutes, hours.MinimumNoticeDays, hours.HorizonMonths));

            // What the booking page goes by, read back from what was stored
            var settings = Settings().Value;
            Assert.Equal(["8"], settings.SessionHours.Keys);
            Assert.Equal(14, BookingRules.FromSettings(settings, 8).MinimumNoticeDays);
            Assert.Equal(2, BookingRules.FromSettings(settings, 7).MinimumNoticeDays);
            Assert.Equal(model.Sessions[1].Hours! with { Days = hours.Days, StartRanges = hours.StartRanges },
                (await ReadAsync()).Sessions[1].Hours! with { Days = hours.Days, StartRanges = hours.StartRanges });

            // A save from a page that knows nothing of sessions leaves them alone
            Assert.NotNull((await SaveAsync(Valid())).Sessions[1].Hours);
            Assert.True(Settings().Value.HasOwnHours(8));

            // Left out of the list: back to the site's hours
            Assert.All((await SaveAsync(Valid() with { SessionHours = [] })).Sessions, s => Assert.Null(s.Hours));
            Assert.Empty(Settings().Value.SessionHours);
        }

        public static TheoryData<Func<BookingSessionHours, BookingSessionHours?>> RefusedForASession => new()
        {
            { h => h with { Days = [] } },
            { h => h with { StartRanges = [new("9:00", "8:00")] } },
            { h => h with { LatestEnd = "09:00" } },
            { h => h with { SlotIncrementMinutes = 20 } },
            { h => h with { MinimumNoticeDays = 61 } },
            { h => h with { HorizonMonths = 0 } },
            { h => null },
        };

        [Theory]
        [MemberData(nameof(RefusedForASession))]
        public async Task A_sessions_hours_are_checked_like_the_sites_and_nothing_is_saved(Func<BookingSessionHours, BookingSessionHours?> change)
        {
            await AddSessionsAsync();

            var error = await Assert.ThrowsAsync<CustomValidationException>(() => SaveAsync(Valid() with { SessionHours = [Own(7), change(Own(8))] }));

            var messages = error.Errors["SessionHours"];
            // Said with the session's name, so the owner knows which one to open
            Assert.All(messages, m => Assert.True(m.StartsWith("Newborns: ") || m.StartsWith("A session's hours")));
            Assert.Empty(await host.Context.TenantSettings.ToListAsync());
        }

        [Fact]
        public async Task The_same_session_twice_is_refused()
        {
            await AddSessionsAsync();

            var error = await Assert.ThrowsAsync<CustomValidationException>(() => SaveAsync(Valid() with { SessionHours = [Own(7), Own(7)] }));

            Assert.Contains("SessionHours", error.Errors.Keys);
        }

        private Task<BookingAvailabilitySettingsModel> ReadAsync() =>
            new GetBookingAvailabilitySettingsQueryHandler(Settings(), host.Context).Handle(new(), CancellationToken.None);

        private Task<BookingAvailabilitySettingsModel> SaveAsync(SaveBookingAvailabilitySettingsCommand command) =>
            new SaveBookingAvailabilitySettingsCommandHandler(host.Context, cache, host.TenantAccessor, Settings()).Handle(command, CancellationToken.None);

        private TenantSettingsReader<BookingSettings> Settings() =>
            new(Options.Create(new BookingSettings()), host.Context, host.TenantAccessor, cache, Options.Create(new TenantSettingsOptions()));
    }
}
