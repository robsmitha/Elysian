using System.Collections.Concurrent;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Stays;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Identity;
using Finbuckle.MultiTenant;
using Finbuckle.MultiTenant.Abstractions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Payments;
using Elysian.Application.Interfaces;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Payments;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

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

        // Its payments are live, as TestHost's site's are: a site in sandbox takes no visitor's card, and these are about visitors paying
        private static readonly ElysianTenantInfo TenantA = new() { Id = "tenant-a", Identifier = "a", Name = "A", Platform = PlatformNames.Stays, Runtime = RuntimeNames.Cloud, PaymentsMode = PaymentsModes.Live };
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

        // ---- Guests booking and paying

        private readonly FakePaymentGateway gateway = new() { Status = new PaymentAccountStatus(true, false) };
        private readonly ConcurrentBag<OutgoingEmail> sent = [];

        /// <summary>A site that can take a card payment, with an address for the guest to come back to</summary>
        private async Task<Guid> PayableAsync(ElysianTenantInfo tenant)
        {
            var property = await PropertyAsync(tenant, "lake-cabin");
            var context = Context(tenant);
            context.PaymentAccounts.Add(new PaymentAccount { StripeAccountId = "acct_" + tenant.Identifier, CanTakePayments = true, ReadyAt = DateTimeOffset.UtcNow });
            context.TenantDomains.Add(new TenantDomain { Host = tenant.Identifier + ".example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
            await context.SaveChangesAsync();
            return property;
        }

        private StayPayments Payments(ElysianContext context, ElysianTenantInfo tenant)
        {
            var email = new Mock<IEmailService>();
            email.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Callback<OutgoingEmail, CancellationToken>((message, _) => sent.Add(message)).ReturnsAsync((string?)null);
            var settings = new FixedTenantSettings<BookingSettings>(new BookingSettings());
            var stripe = new StripeSettings { SecretKey = "sk_test_placeholder", AdminAppUrl = "https://manage.example.com", Tenants = "a,b" };
            var connections = new PaymentConnections(context, gateway, Options.Create(stripe), new FixedTenantAccessor(tenant), TimeProvider.System);
            var mailer = new BookingMailer(context, email.Object, settings,
                new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@example.com" }), NullLogger<BookingMailer>.Instance);
            return new StayPayments(context, gateway, connections, mailer, TimeProvider.System, NullLogger<StayPayments>.Instance);
        }

        private Task<StayBookingStartModel> GuestBooksAsync(ElysianTenantInfo tenant, DateOnly checkIn, DateOnly checkOut, string requestId, StaySettings? settings = null, string? code = null)
        {
            var context = Context(tenant);
            var human = Mock.Of<IHumanVerificationService>(h => h.VerifyAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()) == Task.FromResult(true));
            return new CreateStayBookingCommandHandler(context, Payments(context, tenant), human, new FixedTenantSettings<StaySettings>(settings ?? new StaySettings()), TimeProvider.System,
                NullLogger<CreateStayBookingCommandHandler>.Instance)
                .Handle(new CreateStayBookingCommand(checkIn, checkOut, 2, "Ana Reyes", "ana@example.com", null, null, requestId, "turnstile-token", null, Code: code) { Slug = "lake-cabin" }, default);
        }

        /// <summary>Three nights, $600, paid by card</summary>
        private async Task<Guid> PaidStayAsync()
        {
            await PayableAsync(TenantA);
            var booked = await GuestBooksAsync(TenantA, Day(4), Day(7), "request-000000000001");
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Paid;
            await StatusAsync(TenantA, booked.Token);
            var stay = await Context(TenantA).StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Confirmed, 60000L), (stay.Status, stay.PaidCents));
            return stay.StayBookingId;
        }

        private async Task ShortenAsync(Guid id)
        {
            var context = Context(TenantA);
            var property = (await context.StayProperties.AsNoTracking().SingleAsync()).StayPropertyId;
            var changes = new StayChanges(context, Payments(context, TenantA), TimeProvider.System, NullLogger<StayChanges>.Instance);
            await new ChangeStayCommandHandler(context, changes, TimeProvider.System)
                .Handle(new ChangeStayCommand(id, property, Day(4), Day(5), 2, DifferenceCents: -40000, Way: StayChangeWays.Refund), default);
        }

        [Fact]
        public async Task A_change_that_costs_less_is_kept_only_with_its_refund_and_the_refund_only_with_the_change()
        {
            if (Server == null) return;
            var id = await PaidStayAsync();

            gateway.FailRefunds = true;
            Assert.Equal(StayPayments.RefundFailed, (await Assert.ThrowsAsync<ConflictException>(() => ShortenAsync(id))).Message);
            var check = Context(TenantA);
            var stay = await check.StayBookings.SingleAsync();
            Assert.Equal((Day(7), 60000L, 0L, (long?)null), (stay.CheckOut, stay.TotalCents, stay.ReturnedCents, stay.RefundedCents));
            Assert.Equal((3, 0, 0), (await check.StayNights.CountAsync(), await check.StayRefunds.CountAsync(), await check.StayChanges.CountAsync()));

            gateway.FailRefunds = false;
            await ShortenAsync(id);
            check = Context(TenantA);
            stay = await check.StayBookings.SingleAsync();
            Assert.Equal((Day(5), 20000L, 40000L, 40000L), (stay.CheckOut, stay.TotalCents, stay.ReturnedCents, stay.RefundedCents));
            Assert.Equal((1, 1), (await check.StayNights.CountAsync(), await check.StayRefunds.CountAsync()));
            Assert.Equal(40000, Assert.Single(gateway.PartRefunds).Cents);
        }

        [Fact]
        public async Task Of_a_change_and_refunds_made_at_once_one_sends_money_and_the_rest_send_none()
        {
            if (Server == null) return;
            var id = await PaidStayAsync();

            using var start = new SemaphoreSlim(0);
            var attempts = Enumerable.Range(0, 6).Select(i => Task.Run(async () =>
            {
                await start.WaitAsync();
                try
                {
                    if (i == 0)
                    {
                        await ShortenAsync(id);
                    }
                    else
                    {
                        // Each a different amount, so that Stripe would take every one of them for a refund of its own
                        var context = Context(TenantA);
                        var payments = Payments(context, TenantA);
                        var reservations = new StayReservations(context, payments, Mock.Of<IPhotoStorage>(), new FixedTenantAccessor(TenantA), new FixedTenantSettings<StaySettings>(new StaySettings()), TimeProvider.System);
                        await new GiveBackStayCommandHandler(context, payments, reservations).Handle(new GiveBackStayCommand(id, "Sorry", 1000 + i, 0), default);
                    }
                    return true;
                }
                catch (ConflictException)
                {
                    return false;
                }
            })).ToList();
            start.Release(attempts.Count);
            var results = await Task.WhenAll(attempts);

            // Whatever went at Stripe is on the stay, once
            var stay = await Context(TenantA).StayBookings.SingleAsync();
            var gone = gateway.PartRefunds.Sum(r => r.Cents);
            Assert.Equal((gone, gone), (stay.RefundedCents ?? 0, stay.ReturnedCents));
            Assert.Equal(results.Count(r => r), gateway.PartRefunds.Count);
            Assert.Equal(stay.TotalCents, stay.NetPaidCents());
            Assert.Contains(true, results);
            Assert.Contains(false, results);
        }

        [Fact]
        public async Task A_refund_from_two_payments_that_stops_half_way_is_written_down_as_far_as_it_went()
        {
            if (Server == null) return;
            var id = await PaidStayAsync();
            var context = Context(TenantA);
            var first = await context.StayPayments.SingleAsync();
            context.StayPayments.Add(new StayPayment
            {
                StayPaymentId = Guid.NewGuid(), StayBookingId = id, Kind = StayPaymentKinds.Balance, AmountCents = 15000, IsLive = first.IsLive, StripeAccountId = first.StripeAccountId,
                CheckoutSessionId = "cs_more", StripePaymentId = "pi_more", Status = StayPaymentStatuses.Paid, Attempt = first.Attempt + 1, ExpiresAt = first.ExpiresAt, PaidAt = first.PaidAt,
            });
            var stay = await context.StayBookings.SingleAsync();
            first.AmountCents = 45000;
            await context.SaveChangesAsync();

            gateway.FailRefundsAfter = 1;
            Assert.Equal(StayPayments.RefundStopped, (await Assert.ThrowsAsync<ConflictException>(() => ShortenAsync(id))).Message);
            stay = await Context(TenantA).StayBookings.SingleAsync();
            Assert.Equal((Day(7), 60000L, 15000L, 15000L), (stay.CheckOut, stay.TotalCents, stay.ReturnedCents, stay.RefundedCents));

            // Tried again, only the rest goes
            gateway.FailRefundsAfter = null;
            await ShortenAsync(id);
            Assert.Equal([15000L, 25000L], gateway.PartRefunds.Select(r => r.Cents));
            stay = await Context(TenantA).StayBookings.SingleAsync();
            Assert.Equal((20000L, 20000L), (stay.TotalCents, stay.NetPaidCents()));
        }

        [Fact]
        public async Task Of_many_guests_with_the_last_use_of_a_code_at_once_one_has_it()
        {
            if (Server == null) return;
            await PayableAsync(TenantA);
            var context = Context(TenantA);
            context.StayCodes.Add(new StayCode { StayCodeId = Guid.NewGuid(), Code = "WINTER", Percent = 10, MostUses = 1 });
            await context.SaveChangesAsync();

            using var start = new SemaphoreSlim(0);
            var attempts = Enumerable.Range(0, 6).Select(i => Task.Run(async () =>
            {
                await start.WaitAsync();
                // Nights of their own: nothing but the code is wanted by two
                return await GuestBooksAsync(TenantA, Day(4 + (i * 4)), Day(7 + (i * 4)), $"request-{i:D12}", code: "WINTER");
            })).ToList();
            start.Release(attempts.Count);
            var results = await Task.WhenAll(attempts);

            Assert.Single(results, r => r.Outcome == StayBookingOutcomes.Pay);
            Assert.All(results.Where(r => r.Outcome != StayBookingOutcomes.Pay), r => Assert.Equal(StayQuoteProblems.Code, r.Problem));
            Assert.Equal((1, 3), (await Context(TenantA).StayBookings.CountAsync(), await Context(TenantA).StayNights.CountAsync()));
        }

        private Task<StayGuestBookingModel> StatusAsync(ElysianTenantInfo tenant, string? token)
        {
            var context = Context(tenant);
            return new GetStayBookingStatusQueryHandler(context, Payments(context, tenant), TimeProvider.System, NullLogger<GetStayBookingStatusQueryHandler>.Instance)
                .Handle(new GetStayBookingStatusQuery(token), default);
        }

        private StayRequests Requests(ElysianContext context, ElysianTenantInfo tenant) =>
            new(context, Payments(context, tenant), TimeProvider.System, NullLogger<StayRequests>.Instance);

        private Task<StayGuestBookingModel> StartPaymentAsync(ElysianTenantInfo tenant, string? token)
        {
            var context = Context(tenant);
            return new StartStayPaymentCommandHandler(context, Requests(context, tenant), TimeProvider.System).Handle(new StartStayPaymentCommand(token), default);
        }

        /// <summary>What Stripe's event and the five-minute sweep run</summary>
        private Task<string> SettleAsync(ElysianTenantInfo tenant)
        {
            var context = Context(tenant);
            return new SettleStayPaymentsCommandHandler(context, Payments(context, tenant), TimeProvider.System, NullLogger<SettleStayPaymentsCommandHandler>.Instance,
                Requests(context, tenant)).Handle(new SettleStayPaymentsCommand(), default);
        }

        private Task<StayGuestBookingModel> CancelOwnAsync(ElysianTenantInfo tenant, string? token)
        {
            var context = Context(tenant);
            return new CancelOwnStayBookingCommandHandler(context, Payments(context, tenant), Requests(context, tenant), TimeProvider.System,
                NullLogger<CancelOwnStayBookingCommandHandler>.Instance).Handle(new CancelOwnStayBookingCommand(token), default);
        }

        /// <summary>The hourly job</summary>
        private Task<string> RemindAsync(ElysianTenantInfo tenant)
        {
            var context = Context(tenant);
            return new RunStaySweepCommandHandler(context, Requests(context, tenant), TimeProvider.System, NullLogger<RunStaySweepCommandHandler>.Instance)
                .Handle(new RunStaySweepCommand(), default);
        }

        /// <summary>A year from now, so the dates are ones the default rules offer whenever this runs</summary>
        private static DateOnly Day(int day) => new DateOnly(DateTime.UtcNow.Year + 1, DateTime.UtcNow.Month, 1).AddDays(-45 + day);

        [Fact]
        public async Task Of_many_guests_booking_the_same_nights_at_once_one_is_sent_to_pay_and_the_rest_are_told_they_are_taken()
        {
            if (Server == null) return;
            await PayableAsync(TenantA);

            using var start = new SemaphoreSlim(0);
            var attempts = Enumerable.Range(0, 10).Select(i => Task.Run(async () =>
            {
                await start.WaitAsync();
                return await GuestBooksAsync(TenantA, Day(4 + (i % 3)), Day(7 + (i % 3)), $"request-{i:D12}");
            })).ToList();
            start.Release(attempts.Count);
            var results = await Task.WhenAll(attempts);

            var won = Assert.Single(results, r => r.Outcome == StayBookingOutcomes.Pay);
            Assert.All(results.Where(r => r != won), r => Assert.Equal((StayBookingOutcomes.Taken, (string?)null, (string?)null), (r.Outcome, r.Token, r.PayUrl)));

            // One stay, its three nights, and one page to pay on: nothing of the others was kept, and Stripe was asked once
            var check = Context(TenantA);
            var booking = await check.StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Held, won.Booking!.Reference), (booking.Status, booking.Reference));
            Assert.Equal(3, await check.StayNights.CountAsync());
            Assert.All(await check.StayNights.ToListAsync(), n => Assert.Equal(booking.StayBookingId, n.StayBookingId));
            Assert.Single(await check.StayPayments.ToListAsync());
            Assert.Single(gateway.Checkouts);
        }

        [Fact]
        public async Task The_same_press_of_the_button_arriving_many_times_at_once_is_one_stay_and_is_never_told_its_own_nights_are_taken()
        {
            if (Server == null) return;
            await PayableAsync(TenantA);

            using var start = new SemaphoreSlim(0);
            var attempts = Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
            {
                await start.WaitAsync();
                return await GuestBooksAsync(TenantA, Day(4), Day(8), "one-press-of-the-button");
            })).ToList();
            start.Release(attempts.Count);
            var results = await Task.WhenAll(attempts);

            Assert.Contains(results, r => r.Outcome == StayBookingOutcomes.Pay);
            Assert.DoesNotContain(results, r => r.Outcome == StayBookingOutcomes.Taken);
            var check = Context(TenantA);
            Assert.Single(await check.StayBookings.ToListAsync());
            Assert.Equal(4, await check.StayNights.CountAsync());
            Assert.Single(gateway.Checkouts);

            // And afterwards, the same press again is sent to the same page
            var again = await GuestBooksAsync(TenantA, Day(4), Day(8), "one-press-of-the-button");
            Assert.Equal((StayBookingOutcomes.Pay, FakePaymentGateway.Url("cs_test_1")), (again.Outcome, again.PayUrl));
            Assert.Single(gateway.Checkouts);
        }

        [Fact]
        public async Task A_payment_settled_by_several_askers_at_once_confirms_the_stay_and_tells_everyone_once()
        {
            if (Server == null) return;
            await PayableAsync(TenantA);
            var booked = await GuestBooksAsync(TenantA, Day(4), Day(8), "one-press-of-the-button");
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Paid;

            // The guest's page, Stripe's event and the sweep, all in the same moment
            var statuses = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => StatusAsync(TenantA, booked.Token))));

            Assert.Contains(statuses, s => s.Status == StayBookingStatuses.Confirmed);
            var check = Context(TenantA);
            var booking = await check.StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Confirmed, booking.TotalCents, StayPaidMethods.Card), (booking.Status, booking.PaidCents, booking.PaidMethod));
            Assert.Equal(StayPaymentStatuses.Paid, (await check.StayPayments.SingleAsync()).Status);
            Assert.Equal(4, await check.StayNights.CountAsync());
            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(m => m.To).Order());
            // Whoever asks next is told the same
            Assert.Equal(StayBookingStatuses.Confirmed, (await StatusAsync(TenantA, booked.Token)).Status);
        }

        [Fact]
        public async Task A_request_is_answered_paid_in_two_parts_and_chased_and_the_rest_settled_from_many_places_at_once_is_counted_and_told_once()
        {
            if (Server == null) return;
            await PayableAsync(TenantA);
            var settings = new StaySettings { ConfirmMode = StayConfirmModes.Request, PaySchedule = StayPaySchedules.Split, DepositPercent = 30, BalanceDaysBefore = 7 };

            var asked = await GuestBooksAsync(TenantA, Day(4), Day(8), "one-press-of-the-button", settings);
            Assert.Equal((StayBookingOutcomes.Requested, StayBookingStatuses.Requested), (asked.Outcome, asked.Booking!.Status));
            // Nothing has run out yet, so the sweep leaves it alone; and the other site sees none of it
            await SettleAsync(TenantA);
            await SettleAsync(TenantB);
            Assert.Equal(StayBookingStatuses.Requested, (await StatusAsync(TenantA, asked.Token)).Status);
            Assert.Equal(4, await Context(TenantA).StayNights.CountAsync());

            var owner = Context(TenantA);
            var id = (await owner.StayBookings.SingleAsync()).StayBookingId;
            var approved = await new ApproveStayBookingCommandHandler(owner, Requests(owner, TenantA)).Handle(new ApproveStayBookingCommand(id), default);
            Assert.Equal(StayBookingStatuses.Approved, approved.Status);

            // The first part, settled by Stripe's event
            Assert.Equal(FakePaymentGateway.Url("cs_test_1"), (await StartPaymentAsync(TenantA, asked.Token)).PayUrl);
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Paid;
            await SettleAsync(TenantA);
            var booking = await Context(TenantA).StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Confirmed, booking.DueNowCents), (booking.Status, booking.PaidCents));
            Assert.True(booking.PaidCents > 0 && booking.PaidCents < booking.TotalCents && booking.BalanceDueOn != null);

            // Time passes: the day for the rest was the day before yesterday
            var later = Context(TenantA);
            (await later.StayBookings.SingleAsync()).BalanceDueOn = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2);
            await later.SaveChangesAsync();
            Assert.Equal("0 reminded, 0 found overdue", await RemindAsync(TenantB));
            Assert.Equal("0 reminded, 1 found overdue", await RemindAsync(TenantA));
            Assert.Equal("0 reminded, 0 found overdue", await RemindAsync(TenantA));
            Assert.NotNull((await Context(TenantA).StayBookings.SingleAsync()).BalanceOverdueAt);

            // The guest pays the rest, and their page, Stripe's event and the sweep all learn of it in the same moment
            Assert.Equal(FakePaymentGateway.Url("cs_test_2"), (await StartPaymentAsync(TenantA, asked.Token)).PayUrl);
            gateway.CheckoutStates["cs_test_2"] = CheckoutStatus.Paid;
            sent.Clear();
            await Task.WhenAll(Enumerable.Range(0, 6).Select(i => Task.Run(() => i % 2 == 0 ? StatusAsync(TenantA, asked.Token) : (Task)SettleAsync(TenantA))));

            booking = await Context(TenantA).StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Confirmed, booking.TotalCents, (DateTimeOffset?)null), (booking.Status, booking.PaidCents, booking.BalanceOverdueAt));
            Assert.Equal([(StayPaymentKinds.Deposit, StayPaymentStatuses.Paid), (StayPaymentKinds.Balance, StayPaymentStatuses.Paid)],
                (await Context(TenantA).StayPayments.OrderBy(p => p.Attempt).ToListAsync()).Select(p => (p.Kind, p.Status)));
            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(m => m.To).Order());
            Assert.Equal(4, await Context(TenantA).StayNights.CountAsync());

            // A second request, which nobody answers: when its time is up the sweep declines it and frees its nights
            var second = await GuestBooksAsync(TenantA, Day(20), Day(23), "a-second-press-of-it", settings);
            Assert.Equal(7, await Context(TenantA).StayNights.CountAsync());
            var waiting = Context(TenantA);
            (await waiting.StayBookings.SingleAsync(b => b.Status == StayBookingStatuses.Requested)).HoldEndsAt = DateTimeOffset.UtcNow.AddMinutes(-1);
            await waiting.SaveChangesAsync();
            await SettleAsync(TenantA);
            Assert.Equal(StayBookingStatuses.Declined, (await StatusAsync(TenantA, second.Token)).Status);
            Assert.Equal(4, await Context(TenantA).StayNights.CountAsync());
        }

        [Fact]
        public async Task A_security_deposit_asked_back_from_many_places_at_once_goes_back_once_and_a_stay_its_guest_cancels_many_times_at_once_is_refunded_once()
        {
            if (Server == null) return;
            var propertyId = await PayableAsync(TenantA);
            var setup = Context(TenantA);
            (await setup.StayProperties.SingleAsync(p => p.StayPropertyId == propertyId)).SecurityDepositCents = 50000;
            await setup.SaveChangesAsync();

            var booked = await GuestBooksAsync(TenantA, Day(4), Day(8), "one-press-of-the-button");
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Paid;
            await SettleAsync(TenantA);
            var booking = await Context(TenantA).StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Confirmed, 50000L, booking.TotalCents, 50000L), (booking.Status, booking.DepositPaidCents, booking.PaidCents, booking.SecurityDepositCents));
            Assert.Equal(booking.CheckOut.AddDays(7), booking.DepositReturnOn);
            Assert.Equal(StayCancelTerms.For(StayCancelPolicies.Moderate), StayCancelTerms.Read(booking.CancelTermsJson));

            // Time passes: the stay is over and the deposit's day was the day before yesterday
            var later = Context(TenantA);
            (await later.StayBookings.SingleAsync()).DepositReturnOn = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2);
            await later.SaveChangesAsync();
            sent.Clear();
            Assert.Equal("0 reminded, 0 found overdue", await RemindAsync(TenantB));
            Assert.Empty(gateway.PartRefunds);

            // The hourly job on several machines and the owner pressing the button, all in the same moment
            var settled = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => Task.Run(async () =>
            {
                var context = Context(TenantA);
                return await Payments(context, TenantA).ReturnDepositAsync(await context.StayBookings.SingleAsync(), byOwner: i % 2 == 0, default);
            })));

            Assert.Single(settled, s => s);
            Assert.Equal(("pi_cs_test_1", 50000L), (Assert.Single(gateway.PartRefunds).PaymentId, gateway.PartRefunds[0].Cents));
            var refund = await Context(TenantA).StayRefunds.SingleAsync();
            Assert.Equal((StayRefundReasons.Deposit, StayRefundStatuses.Done, 50000L, booking.StayBookingId), (refund.Reason, refund.Status, refund.AmountCents, refund.StayBookingId));
            booking = await Context(TenantA).StayBookings.SingleAsync();
            Assert.Equal(((long?)50000, true, StayBookingStatuses.Confirmed), (booking.RefundedCents, booking.DepositReturnedAt != null, booking.Status));
            Assert.Equal((long?)50000, (await Context(TenantA).StayPayments.SingleAsync()).RefundedCents);
            Assert.Equal("ana@example.com", Assert.Single(sent).To);
            // Run again there is nothing left to do, and the database itself refuses a second return for the stay
            Assert.Equal("0 reminded, 0 found overdue", await RemindAsync(TenantA));
            var twice = Context(TenantA);
            twice.StayRefunds.Add(new StayRefund
            {
                StayRefundId = Guid.NewGuid(), StayBookingId = booking.StayBookingId, StayPaymentId = refund.StayPaymentId, AmountCents = 1, Reason = StayRefundReasons.Deposit,
                Status = StayRefundStatuses.Pending, RequestedAt = DateTimeOffset.UtcNow,
            });
            var refused = await Assert.ThrowsAsync<DbUpdateException>(() => twice.SaveChangesAsync());
            Assert.Contains(StayRefund.Configuration.DepositIndex, refused.InnerException!.Message);

            // Refunds are one site's own, even below the application's filter
            Assert.Empty(await Context(TenantB).StayRefunds.IgnoreQueryFilters().ToListAsync());
            Assert.Empty(await Context(new ElysianTenantInfo()).StayRefunds.IgnoreQueryFilters().ToListAsync());

            // A second stay, which its guest cancels with a press repeated from several tabs at once
            var second = await GuestBooksAsync(TenantA, Day(20), Day(23), "a-second-press-of-it");
            gateway.CheckoutStates["cs_test_2"] = CheckoutStatus.Paid;
            await SettleAsync(TenantA);
            var stay = await Context(TenantA).StayBookings.SingleAsync(b => b.CheckIn == Day(20));
            Assert.Equal((StayBookingStatuses.Confirmed, 50000L), (stay.Status, stay.DepositPaidCents));
            Assert.Equal(7, await Context(TenantA).StayNights.CountAsync());
            sent.Clear();

            var answers = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
            {
                try
                {
                    return (await CancelOwnAsync(TenantA, second.Token)).Status;
                }
                catch (ConflictException ex)
                {
                    return ex.Message;
                }
            })));

            Assert.Single(answers, a => a == StayBookingStatuses.Cancelled);
            Assert.All(answers.Where(a => a != StayBookingStatuses.Cancelled),
                a => Assert.Contains(a, new[] { StayBookings.Changed, CancelOwnStayBookingCommandHandler.NothingToCancel }));
            var back = Assert.Single(gateway.PartRefunds, r => r.PaymentId == "pi_cs_test_2");
            Assert.Equal(stay.TotalCents + 50000, back.Cents);
            stay = await Context(TenantA).StayBookings.SingleAsync(b => b.CheckIn == Day(20));
            Assert.Equal((StayBookingStatuses.Cancelled, (long?)(stay.TotalCents + 50000), StayCancelledBy.Guest), (stay.Status, stay.RefundedCents, stay.CancelledBy));
            Assert.Equal(stay.TotalCents + 50000, (await Context(TenantA).StayRefunds.SingleAsync(r => r.Reason == StayRefundReasons.Cancellation)).AmountCents);
            Assert.Equal(4, await Context(TenantA).StayNights.CountAsync());
            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(m => m.To).Order());
        }

        [Fact]
        public async Task One_sites_payments_and_guests_keys_are_invisible_to_another_and_stays_made_before_payments_read_as_unpaid()
        {
            if (Server == null) return;
            await PayableAsync(TenantA);
            var booked = await GuestBooksAsync(TenantA, Day(4), Day(8), "one-press-of-the-button");

            var theirs = Context(TenantB);
            Assert.Empty(await theirs.StayPayments.IgnoreQueryFilters().ToListAsync());
            Assert.Empty(await theirs.StayBookings.IgnoreQueryFilters().ToListAsync());
            Assert.Empty(await theirs.StayBookingLinks.IgnoreQueryFilters().ToListAsync());
            // A's key opens nothing on B's site, and B can use the same request id for a stay of its own
            await Assert.ThrowsAsync<NotFoundException>(() => StatusAsync(TenantB, booked.Token));
            await PayableAsync(TenantB);
            Assert.Equal(StayBookingOutcomes.Pay, (await GuestBooksAsync(TenantB, Day(4), Day(8), "one-press-of-the-button")).Outcome);
            Assert.Empty(await Context(new ElysianTenantInfo()).StayPayments.IgnoreQueryFilters().ToListAsync());

            // As the migration finds one: a stay with none of the new columns named
            var property = (await Context(TenantA).StayProperties.SingleAsync()).StayPropertyId;
            var raw = Context(new ElysianTenantInfo(), bypass: true);
            await raw.Database.ExecuteSqlRawAsync("""
                INSERT INTO StayBooking (StayBookingId, TenantId, Reference, StayPropertyId, PropertyName, PropertySlug, CheckIn, CheckOut, Guests, GuestName, Status, Source, TotalCents, Currency,
                    CreatedByUserId, CreatedAt, ModifiedByUserId, ModifiedAt, IsDeleted)
                VALUES (NEWID(), 'tenant-a', 'SOLD1', {0}, 'lake-cabin', 'lake-cabin', '2028-03-01', '2028-03-04', 2, 'Old', 'confirmed', 'owner', 60000, 'usd', 'x', SYSDATETIMEOFFSET(), 'x', SYSDATETIMEOFFSET(), 0),
                       (NEWID(), 'tenant-a', 'SOLD2', {0}, 'lake-cabin', 'lake-cabin', '2028-04-01', '2028-04-04', 2, 'Older', 'confirmed', 'owner', 60000, 'usd', 'x', SYSDATETIMEOFFSET(), 'x', SYSDATETIMEOFFSET(), 0)
                """, property);

            // Two of them, with no request id between them, sit side by side
            var old = await Context(TenantA).StayBookings.Where(b => b.Reference.StartsWith("SOLD")).ToListAsync();
            Assert.Equal(2, old.Count);
            Assert.All(old, b => Assert.Equal((0L, (string?)null, (long?)null, (string?)null, (DateTimeOffset?)null),
                (b.PaidCents, b.PaidMethod, b.RefundedCents, b.ClientRequestId, b.HoldEndsAt)));
        }

        private StayFeeds Feeds(ElysianContext context, string calendar, ConcurrentBag<OutgoingEmail> told)
        {
            var email = new Mock<IEmailService>();
            email.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Callback<OutgoingEmail, CancellationToken>((message, _) => told.Add(message)).ReturnsAsync((string?)null);
            var fetcher = new Mock<IStayFeedFetcher>();
            fetcher.Setup(f => f.FetchAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(new StayFeedFetch(calendar, null));
            var mailer = new BookingMailer(context, email.Object, new FixedTenantSettings<BookingSettings>(new BookingSettings()),
                new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@example.com" }), NullLogger<BookingMailer>.Instance);
            return new StayFeeds(context, fetcher.Object, mailer, TimeProvider.System, NullLogger<StayFeeds>.Instance);
        }

        [Fact]
        public async Task Another_sites_calendar_read_from_many_places_at_once_while_a_guest_books_the_same_nights_leaves_one_block_for_each_reservation_and_no_night_held_twice()
        {
            if (Server == null) return;
            var propertyId = await PayableAsync(TenantA);
            static string Ev(string uid, DateOnly start, DateOnly end) =>
                $"BEGIN:VEVENT\r\nUID:{uid}\r\nDTSTART;VALUE=DATE:{start:yyyyMMdd}\r\nDTEND;VALUE=DATE:{end:yyyyMMdd}\r\nSUMMARY:Reserved\r\nEND:VEVENT\r\n";
            var calendar = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\n" + Ev("r1", Day(4), Day(8)) + Ev("r2", Day(10), Day(13)) + Ev("r3", Day(20), Day(22)) + "END:VCALENDAR\r\n";
            var told = new ConcurrentBag<OutgoingEmail>();

            var setup = Context(TenantA);
            var feed = new StayFeed { StayFeedId = Guid.NewGuid(), StayPropertyId = propertyId, Name = "Airbnb", Url = "https://www.airbnb.com/calendar/ical/1.ics?s=secret" };
            setup.StayFeeds.Add(feed);
            await setup.SaveChangesAsync();

            // The job on several machines and the owner pressing "read now", and in the same moment guests asking for nights the first reservation has
            var reads = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
            {
                // One that keeps losing the race gives up and says so; none throws
                var context = Context(TenantA);
                return await Feeds(context, calendar, told).ImportAsync(await context.StayFeeds.SingleAsync(), default);
            })).ToList();
            var guests = Enumerable.Range(0, 4).Select(i => Task.Run(async () =>
            {
                try
                {
                    await BookAsync(TenantA, propertyId, Day(6), Day(9), "Guest " + i);
                    return true;
                }
                catch (ConflictException)
                {
                    return false;
                }
            })).ToList();
            var read = await Task.WhenAll(reads);
            var booked = (await Task.WhenAll(guests)).Count(b => b);
            Assert.Contains(true, read);
            Assert.InRange(booked, 0, 1);

            // Its next turn, by itself
            var again = Context(TenantA);
            Assert.True(await Feeds(again, calendar, told).ImportAsync(await again.StayFeeds.SingleAsync(), default));

            var check = Context(TenantA);
            var blocks = await check.StayBlocks.OrderBy(b => b.Start).ToListAsync();
            Assert.Equal(["r1", "r2", "r3"], blocks.Select(b => b.ExternalUid!));
            var nights = await check.StayNights.OrderBy(n => n.Night).ToListAsync();
            Assert.Equal(nights.Count, nights.Select(n => n.Night).Distinct().Count());
            // Every night another site sold is closed here, by its block or by the stay that got there first
            foreach (var block in blocks)
            {
                Assert.All(StayNights.Between(block.Start, block.End), night => Assert.Contains(nights, n => n.Night == night));
            }
            Assert.Equal(3 + 2, nights.Count(n => n.StayBlockId == blocks[1].StayBlockId || n.StayBlockId == blocks[2].StayBlockId));
            if (booked == 1)
            {
                // The same nights sold twice: flagged, and the owner told exactly once however many reads saw it
                Assert.Equal(3, nights.Count(n => n.StayBookingId != null));
                Assert.Equal([true, false, false], blocks.Select(b => b.ConflictAt != null));
                Assert.StartsWith("Needs you: lake-cabin is booked twice", Assert.Single(told).Subject);
            }
            else
            {
                Assert.Equal(4, nights.Count(n => n.StayBlockId == blocks[0].StayBlockId));
                Assert.All(blocks, b => Assert.Null(b.ConflictAt));
                Assert.Empty(told);
            }

            // The database itself refuses a second block for the same reservation
            var twice = Context(TenantA);
            twice.StayBlocks.Add(new StayBlock { StayBlockId = Guid.NewGuid(), StayPropertyId = propertyId, Start = Day(4), End = Day(8), Source = StayBlockSources.Feed, StayFeedId = feed.StayFeedId, ExternalUid = "r1" });
            await Assert.ThrowsAsync<DbUpdateException>(() => twice.SaveChangesAsync());
        }

        [Fact]
        public async Task One_sites_calendars_and_the_address_its_dates_are_read_from_are_out_of_reach_of_another_site_even_below_the_applications_own_filter()
        {
            if (Server == null) return;
            var propertyId = await PayableAsync(TenantA);
            await PayableAsync(TenantB);
            var calendar = "BEGIN:VCALENDAR\r\nVERSION:2.0\r\nEND:VCALENDAR\r\n";
            var told = new ConcurrentBag<OutgoingEmail>();

            var a = Context(TenantA);
            var added = await new AddStayFeedCommandHandler(a, Feeds(a, calendar, told)).Handle(new AddStayFeedCommand(propertyId, "Airbnb", "https://www.airbnb.com/calendar/ical/1.ics?s=secret"), default);
            var url = (await new ResetStayCalendarAddressCommandHandler(a, Feeds(a, calendar, told)).Handle(new ResetStayCalendarAddressCommand(propertyId), default)).ExportUrl!;
            Assert.StartsWith("https://a.example.com/api/stays/calendar/", url);
            var key = url[(url.LastIndexOf('/') + 1)..^4];

            // On its own site the address answers; on another site the same key finds nothing
            Assert.StartsWith("BEGIN:VCALENDAR", (await new GetStayCalendarFileQueryHandler(Context(TenantA), TimeProvider.System).Handle(new GetStayCalendarFileQuery(key), default)).Text);
            await Assert.ThrowsAsync<NotFoundException>(() => new GetStayCalendarFileQueryHandler(Context(TenantB), TimeProvider.System).Handle(new GetStayCalendarFileQuery(key), default));

            // Below the application's filter: B's connection is shown none of A's calendars, and can't read, change or remove one
            var b = Context(TenantB);
            Assert.Empty(await b.StayFeeds.IgnoreQueryFilters().ToListAsync());
            Assert.Equal(0, await b.Database.ExecuteSqlRawAsync("UPDATE StayFeed SET Url = 'https://example.org/x.ics'"));
            Assert.Equal(0, await b.Database.ExecuteSqlRawAsync("DELETE FROM StayFeed"));
            await Assert.ThrowsAsync<NotFoundException>(() => new ReadStayFeedCommandHandler(b, Feeds(b, calendar, told)).Handle(new ReadStayFeedCommand(added.Feeds[0].Id), default));
            await Assert.ThrowsAsync<NotFoundException>(() => new RemoveStayFeedCommandHandler(b, Feeds(b, calendar, told)).Handle(new RemoveStayFeedCommand(added.Feeds[0].Id), default));
            // And B's job reads only B's
            Assert.Equal("0 read, 0 not read", await new ReadStayFeedsCommandHandler(b, Feeds(b, calendar, told), NullLogger<ReadStayFeedsCommandHandler>.Instance).Handle(new ReadStayFeedsCommand(), default));
            Assert.Equal("https://www.airbnb.com/calendar/ical/1.ics?s=secret", (await Context(TenantA).StayFeeds.SingleAsync()).Url);
            // No connection without a site declared sees any
            Assert.Empty(await Context(new ElysianTenantInfo()).StayFeeds.IgnoreQueryFilters().ToListAsync());

            // As the migration finds them: dates closed before calendars existed read as the owner's own, from no calendar
            var raw = Context(new ElysianTenantInfo(), bypass: true);
            await raw.Database.ExecuteSqlRawAsync("""
                INSERT INTO StayBlock (StayBlockId, TenantId, StayPropertyId, Start, [End], Source, CreatedByUserId, CreatedAt, ModifiedByUserId, ModifiedAt, IsDeleted)
                VALUES (NEWID(), 'tenant-a', {0}, '2028-03-01', '2028-03-04', 'owner', 'x', SYSDATETIMEOFFSET(), 'x', SYSDATETIMEOFFSET(), 0),
                       (NEWID(), 'tenant-a', {0}, '2028-04-01', '2028-04-04', 'owner', 'x', SYSDATETIMEOFFSET(), 'x', SYSDATETIMEOFFSET(), 0)
                """, propertyId);
            var old = await Context(TenantA).StayBlocks.ToListAsync();
            Assert.Equal(2, old.Count);
            Assert.All(old, block => Assert.Equal(((Guid?)null, (string?)null, (DateTimeOffset?)null, (DateTimeOffset?)null), (block.StayFeedId, block.ExternalUid, block.ConflictAt, block.ConflictToldAt)));
            Assert.Null((await Context(TenantB).StayProperties.SingleAsync()).FeedKey);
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
