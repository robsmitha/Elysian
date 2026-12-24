using System.Collections.Concurrent;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Stays;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace Elysian.Tests.Stays
{
    /// <summary>
    /// The part of stays only a real database can prove: that two requests wanting the same night at the same
    /// moment can't both have it, and that one site never sees another's calendar even below the
    /// application's own filter. Set ELYSIAN_TEST_SQL to a server-level connection string (no database), as
    /// for the other SQL tests; each run creates and drops its own database. Without the variable these tests
    /// pass without doing anything.
    /// </summary>
    public sealed class StayNightSqlTests : IDisposable
    {
        private static readonly string? Server = Environment.GetEnvironmentVariable("ELYSIAN_TEST_SQL");

        private static readonly ElysianTenantInfo TenantA = new() { Id = "tenant-a", Identifier = "a", Name = "A", Platform = PlatformNames.Stays, Runtime = RuntimeNames.Cloud };
        private static readonly ElysianTenantInfo TenantB = TenantA with { Id = "tenant-b", Identifier = "b", Name = "B" };

        private readonly string database = $"Elysian_StayTest_{Guid.NewGuid():N}";
        private readonly ConcurrentBag<ElysianContext> contexts = [];

        private string ConnectionString => new SqlConnectionStringBuilder(Server) { InitialCatalog = database }.ConnectionString;

        public StayNightSqlTests()
        {
            if (Server == null)
            {
                return;
            }

            // Design time: no tenant, with the bypass, exactly as dotnet ef database update runs
            using var migrator = Context(new ElysianTenantInfo(), bypass: true);
            migrator.Database.Migrate();
        }

        public void Dispose()
        {
            foreach (var context in contexts)
            {
                context.Dispose();
            }
            if (Server == null)
            {
                return;
            }

            SqlConnection.ClearAllPools();
            using var connection = new SqlConnection(Server);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = $"IF DB_ID(N'{database}') IS NOT NULL BEGIN ALTER DATABASE [{database}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE; DROP DATABASE [{database}]; END";
            command.ExecuteNonQuery();
        }

        private sealed class FixedTenantAccessor(ElysianTenantInfo tenant) : IMultiTenantContextAccessor<ElysianTenantInfo>, IMultiTenantContextAccessor
        {
            public IMultiTenantContext<ElysianTenantInfo> MultiTenantContext { get; } = new MultiTenantContext<ElysianTenantInfo>(tenant);

            IMultiTenantContext IMultiTenantContextAccessor.MultiTenantContext => (IMultiTenantContext)MultiTenantContext;
        }

        /// <summary>A request of its own: its own connection, declared for its own tenant</summary>
        private ElysianContext Context(ElysianTenantInfo tenant, bool bypass = false)
        {
            var builder = new DbContextOptionsBuilder<ElysianContext>()
                .UseSqlServer(ConnectionString)
                .AddInterceptors(new TenantSessionContextInterceptor(bypass), new AuditableEntityInterceptor(new ClaimsPrincipalAccessor { Principal = TestHost.Principal("owner", "owner@example.com") }, TimeProvider.System));
            var context = new ElysianContext(new FixedTenantAccessor(tenant), builder.Options);
            contexts.Add(context);
            return context;
        }

        private static DateOnly Jan(int day) => new(2027, 1, day);

        private async Task<Guid> PropertyAsync(ElysianTenantInfo tenant, string slug)
        {
            var context = Context(tenant);
            var property = new StayProperty
            {
                StayPropertyId = Guid.NewGuid(), Slug = slug, Name = slug, MaxGuests = 4, Bedrooms = 1, Beds = 1, Bathrooms = 1, TimeZone = "America/New_York",
                CheckInTime = StayProperties.DefaultCheckIn, CheckOutTime = StayProperties.DefaultCheckOut, Status = StayPropertyStatuses.Listed, NightlyRateCents = 20000,
            };
            context.StayProperties.Add(property);
            await context.SaveChangesAsync();
            return property.StayPropertyId;
        }

        private Task<StayBookingModel> BookAsync(ElysianTenantInfo tenant, Guid propertyId, DateOnly checkIn, DateOnly checkOut, string guest) =>
            new CreateOwnerStayBookingCommandHandler(Context(tenant), TimeProvider.System)
                .Handle(new CreateOwnerStayBookingCommand(propertyId, checkIn, checkOut, 2, guest, null, null, null), default);

        [Fact]
        public async Task Of_many_requests_for_the_same_nights_at_once_exactly_one_gets_them()
        {
            if (Server == null) return;
            var property = await PropertyAsync(TenantA, "lake-cabin");

            // Twelve at the same moment, every one overlapping every other on the night of the 6th
            using var start = new SemaphoreSlim(0);
            var attempts = Enumerable.Range(0, 12).Select(i => Task.Run(async () =>
            {
                await start.WaitAsync();
                try
                {
                    return (Booking: (StayBookingModel?)await BookAsync(TenantA, property, Jan(4 + (i % 3)), Jan(7 + (i % 3)), $"Guest {i}"), Refused: (string?)null);
                }
                catch (ConflictException ex)
                {
                    return (Booking: null, Refused: ex.Message);
                }
            })).ToList();
            start.Release(attempts.Count);
            var results = await Task.WhenAll(attempts);

            var won = Assert.Single(results, r => r.Booking != null).Booking!;
            Assert.All(results.Where(r => r.Booking == null), r => Assert.Equal(StayNights.NotFree, r.Refused));

            // Only the winner's stay and its three nights are there: nothing of the others was half kept
            var check = Context(TenantA);
            Assert.Equal(won.Id, (await check.StayBookings.SingleAsync()).StayBookingId);
            var nights = await check.StayNights.OrderBy(n => n.Night).ToListAsync();
            Assert.Equal(StayNights.Between(won.CheckIn, won.CheckOut), nights.Select(n => n.Night));
            Assert.All(nights, n => Assert.Equal(won.Id, n.StayBookingId));
        }

        [Fact]
        public async Task The_database_itself_refuses_a_second_row_for_a_night_whatever_the_code_checked()
        {
            if (Server == null) return;
            var property = await PropertyAsync(TenantA, "lake-cabin");
            await BookAsync(TenantA, property, Jan(4), Jan(8), "Ana");

            // Straight past the courtesy check, as a request that read "free" a moment too early would be
            var late = Context(TenantA);
            late.StayNights.Add(new StayNight { StayPropertyId = property, Night = Jan(6), StayBookingId = Guid.NewGuid() });
            var refused = await Assert.ThrowsAsync<DbUpdateException>(() => late.SaveChangesAsync());
            Assert.True(StayNights.IsNightTaken(refused));

            var again = Context(TenantA);
            again.StayNights.Add(new StayNight { StayPropertyId = property, Night = Jan(6), StayBlockId = Guid.NewGuid() });
            Assert.Equal(StayNights.Taken, (await Assert.ThrowsAsync<ConflictException>(() => again.SaveNightsAsync(default))).Message);

            // Some other failure is not mistaken for it
            var broken = Context(TenantA);
            broken.StayBookings.Add(new StayBooking { StayBookingId = Guid.NewGuid(), Reference = "S2345678", StayPropertyId = property, PropertyName = "x", PropertySlug = "x", GuestName = null!, Status = "confirmed", Source = "owner", Currency = "usd" });
            var other = await Assert.ThrowsAsync<DbUpdateException>(() => broken.SaveNightsAsync(default));
            Assert.False(StayNights.IsNightTaken(other));
        }

        [Fact]
        public async Task A_stay_can_start_the_day_another_ends_and_a_cancelled_stays_nights_can_be_taken_again()
        {
            if (Server == null) return;
            var property = await PropertyAsync(TenantA, "lake-cabin");

            var first = await BookAsync(TenantA, property, Jan(4), Jan(8), "Ana");
            await BookAsync(TenantA, property, Jan(8), Jan(10), "Ben");
            await BookAsync(TenantA, property, Jan(2), Jan(4), "Cy");
            await Assert.ThrowsAsync<ConflictException>(() => BookAsync(TenantA, property, Jan(7), Jan(9), "Late"));
            await Assert.ThrowsAsync<ConflictException>(() => new CreateStayBlockCommandHandler(Context(TenantA)).Handle(new CreateStayBlockCommand(property, Jan(9), Jan(12), null), default));

            // Two cancellations of one stay at once: its nights are given back once and one of the two is told so
            var cancels = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => Task.Run(async () =>
            {
                try
                {
                    await new CancelStayBookingCommandHandler(Context(TenantA), TimeProvider.System).Handle(new CancelStayBookingCommand(first.Id), default);
                    return true;
                }
                catch (ConflictException)
                {
                    return false;
                }
            })));
            Assert.Contains(true, cancels);
            Assert.Equal(4, await Context(TenantA).StayNights.CountAsync());

            await BookAsync(TenantA, property, Jan(4), Jan(8), "Dee");
            Assert.Equal(8, await Context(TenantA).StayNights.CountAsync());
        }

        [Fact]
        public async Task One_sites_calendar_is_invisible_to_another_even_below_the_applications_own_filter()
        {
            if (Server == null) return;
            var mine = await PropertyAsync(TenantA, "lake-cabin");
            await BookAsync(TenantA, mine, Jan(4), Jan(8), "Ana");
            await new CreateStayBlockCommandHandler(Context(TenantA)).Handle(new CreateStayBlockCommand(mine, Jan(10), Jan(12), "Roof"), default);
            var seasonContext = Context(TenantA);
            seasonContext.StayRates.Add(new StayRate { StayRateId = Guid.NewGuid(), StayPropertyId = mine, Name = "Summer", FirstNight = new(2027, 6, 1), LastNight = new(2027, 8, 31), NightlyRateCents = 30000 });
            await seasonContext.SaveChangesAsync();

            // B's own connection, with the application's filters switched off: the database still shows it nothing
            var theirs = Context(TenantB);
            Assert.Empty(await theirs.StayProperties.IgnoreQueryFilters().ToListAsync());
            Assert.Empty(await theirs.StayBookings.IgnoreQueryFilters().ToListAsync());
            Assert.Empty(await theirs.StayNights.IgnoreQueryFilters().ToListAsync());
            Assert.Empty(await theirs.StayBlocks.IgnoreQueryFilters().ToListAsync());
            Assert.Empty(await theirs.StayRates.IgnoreQueryFilters().ToListAsync());
            Assert.Empty(await theirs.StayPropertyPhotos.IgnoreQueryFilters().ToListAsync());

            // B can use the same address and the same nights at a place of its own
            var same = await PropertyAsync(TenantB, "lake-cabin");
            await BookAsync(TenantB, same, Jan(4), Jan(8), "Ben");
            Assert.Equal(4, await Context(TenantB).StayNights.CountAsync());
            // And can't take a night at A's property: to B there is no such place
            await Assert.ThrowsAsync<NotFoundException>(() => BookAsync(TenantB, mine, Jan(20), Jan(22), "Ben"));

            // A connection that names no site sees nothing at all
            var nobody = Context(new ElysianTenantInfo());
            Assert.Empty(await nobody.StayNights.IgnoreQueryFilters().ToListAsync());
            Assert.Empty(await nobody.StayBookings.IgnoreQueryFilters().ToListAsync());
        }

        [Fact]
        public async Task A_property_made_before_rates_existed_gets_the_same_starting_rules_as_a_new_one()
        {
            if (Server == null) return;

            // As the migration finds it: a row with none of the new columns named
            var raw = Context(new ElysianTenantInfo(), bypass: true);
            await raw.Database.ExecuteSqlRawAsync("""
                INSERT INTO StayProperty (StayPropertyId, TenantId, Slug, Name, MaxGuests, Bedrooms, Beds, Bathrooms, Amenities, TimeZone, CheckInTime, CheckOutTime, Status, SortOrder,
                    CreatedByUserId, CreatedAt, ModifiedByUserId, ModifiedAt, IsDeleted)
                VALUES (NEWID(), 'tenant-a', 'old-place', 'Old place', 2, 1, 1, 1, '[]', 'America/New_York', '15:00', '11:00', 'draft', 0, 'x', SYSDATETIMEOFFSET(), 'x', SYSDATETIMEOFFSET(), 0)
                """);

            var property = await Context(TenantA).StayProperties.SingleAsync();
            var fresh = new StayProperty();
            Assert.Equal((fresh.MinNights, fresh.MaxNights, fresh.MinNoticeDays, fresh.MaxAdvanceDays), (property.MinNights, property.MaxNights, property.MinNoticeDays, property.MaxAdvanceDays));
            Assert.Equal(fresh.WeekendNights, property.WeekendNights);
            Assert.Equal(fresh.CheckInDays, property.CheckInDays);
            Assert.Equal((null, 0L), (property.NightlyRateCents, property.CleaningFeeCents));
        }
    }
}
