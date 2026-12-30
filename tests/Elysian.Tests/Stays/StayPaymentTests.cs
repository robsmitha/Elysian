using System.Text.RegularExpressions;
using Elysian.Application.Exceptions;
using Elysian.Application.Features.Booking;
using Elysian.Application.Features.Payments;
using Elysian.Application.Features.Platform;
using Elysian.Application.Features.Platform.Commands;
using Elysian.Application.Features.Stays;
using Elysian.Application.Features.Studio;
using Elysian.Application.Interfaces;
using Elysian.Domain.Constants;
using Elysian.Domain.Data;
using Elysian.Domain.Platforms;
using Elysian.Infrastructure.Context;
using Elysian.Infrastructure.Services;
using Elysian.Infrastructure.Settings;
using Elysian.Tests.Payments;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace Elysian.Tests.Stays
{
    /// <summary>
    /// A guest booking a stay and paying for it in full, end to end against a fake Stripe. It is 10 in the
    /// morning on Thursday 24 December 2026 in New York; the stay is Monday 4 to Friday 8 January: four nights
    /// at $200 and a $75 cleaning fee.
    /// </summary>
    public partial class StayPaymentTests : IDisposable
    {
        private const string Slug = "lake-cabin";
        private const string Site = "https://lake.example.com";
        private const long Total = 87500;

        private readonly TestHost host = new();
        private readonly FakePaymentGateway gateway = new() { Status = new PaymentAccountStatus(true, false) };
        private readonly List<OutgoingEmail> sent = [];
        private readonly Mock<IEmailService> email = new();
        private readonly Mock<IHumanVerificationService> human = new();
        private readonly MutableClock clock = new(new DateTimeOffset(2026, 12, 24, 15, 0, 0, TimeSpan.Zero));
        private readonly StripeSettings stripe = new() { SecretKey = "sk_test_placeholder", AdminAppUrl = "https://manage.example.com", Tenants = "test", SandboxAccountId = FakePaymentGateway.PracticeAccount };
        private readonly FakePaymentGateway sandbox = FakePaymentGateway.Sandbox();

        /// <summary>The site as the request sees it: live for payments unless a test puts it in sandbox</summary>
        private Finbuckle.MultiTenant.Abstractions.IMultiTenantContextAccessor<ElysianTenantInfo>? asSite;
        private Finbuckle.MultiTenant.Abstractions.IMultiTenantContextAccessor<ElysianTenantInfo> SiteNow => asSite ?? host.TenantAccessor;

        /// <summary>Puts the site's payments in sandbox, as a new site's are</summary>
        private void InSandbox() => asSite = TestHost.InSandbox(Elysian.Domain.Platforms.PlatformNames.Stays);
        private readonly Guid propertyId = Guid.NewGuid();
        private readonly StaySettings stays = new();
        private bool isHuman = true;

        public StayPaymentTests()
        {
            email.Setup(e => e.SendAsync(It.IsAny<OutgoingEmail>(), It.IsAny<CancellationToken>()))
                .Callback<OutgoingEmail, CancellationToken>((message, _) => sent.Add(message))
                .ReturnsAsync((string?)null);
            human.Setup(h => h.VerifyAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => isHuman);

            host.Context.StayProperties.Add(new StayProperty
            {
                StayPropertyId = propertyId, Slug = Slug, Name = "The Lake Cabin", MaxGuests = 6, Bedrooms = 3, Beds = 4, Bathrooms = 2.5m, TimeZone = "America/New_York",
                CheckInTime = new TimeOnly(15, 0), CheckOutTime = new TimeOnly(11, 0), Status = StayPropertyStatuses.Listed, NightlyRateCents = 20000,
                CleaningFeeCents = 7500, MinNights = 2,
            });
            host.Context.PaymentAccounts.Add(new PaymentAccount { StripeAccountId = "acct_1", CanTakePayments = true, ReadyAt = clock.Now });
            host.Context.TenantDomains.Add(new TenantDomain { Host = "lake.example.com", Kind = TenantDomainKinds.Custom, Status = TenantDomainStatuses.Active, IsPrimary = true });
            host.Context.SaveChanges();
        }

        public void Dispose() => host.Dispose();

        private static DateOnly Jan(int day) => new(2027, 1, day);

        // ---- Booking: the dates are held and the guest is sent to pay

        [Fact]
        public async Task A_guest_who_books_has_the_nights_held_and_is_sent_to_Stripe_and_nobody_is_emailed_yet()
        {
            Assert.True((await Availability()).CanBook);

            var result = await Book();

            Assert.Equal((StayBookingOutcomes.Pay, FakePaymentGateway.Url("cs_test_1")), (result.Outcome, result.PayUrl));
            Assert.True(BookingLinkTokens.IsWellFormed(result.Token));
            Assert.Equal((StayBookingStatuses.Held, "The Lake Cabin", Slug, 4, 2, Total, 0L, "15:00", "11:00"),
                (result.Booking!.Status, result.Booking.PropertyName, result.Booking.PropertySlug, result.Booking.Nights, result.Booking.Guests, result.Booking.TotalCents,
                    result.Booking.PaidCents, result.Booking.CheckInTime, result.Booking.CheckOutTime));
            Assert.Equal(clock.Now.AddMinutes(StayPayments.HoldMinutes), result.Booking.HoldEndsAt);
            Assert.Empty(sent);

            var checkout = Assert.Single(gateway.Checkouts);
            Assert.Equal(("acct_1", "test", (int)Total, "ana@example.com", NewCheckout.StayPurpose, 0),
                (checkout.AccountId, checkout.TenantIdentifier, checkout.AmountCents, checkout.CustomerEmail, checkout.Purpose, checkout.Attempt));
            Assert.Equal("The Lake Cabin: Jan 4 to Jan 8, 2027", checkout.Title);
            Assert.StartsWith("4 nights, 2 guests. Booking S", checkout.Description);
            // Stripe stops taking payment at the very moment the dates would be let go
            Assert.Equal(result.Booking.HoldEndsAt, checkout.ExpiresAt);
            // The guest's key is in neither address Stripe is given
            Assert.Equal(($"{Site}/booking?paid=1", $"{Site}/booking?cancelled=1"), (checkout.SuccessUrl, checkout.CancelUrl));

            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal(checkout.BookingId, record.StayBookingId);
            Assert.Equal((StayBookingStatuses.Held, StayBookingSources.Site, "Ana Reyes", "ana@example.com", "850 555 0100", "We arrive late.", Total, "usd"),
                (record.Status, record.Source, record.GuestName, record.GuestEmail, record.GuestPhone, record.GuestNote, record.TotalCents, record.Currency));
            // Only the key's hash is kept, and one key so far: the browser's
            var key = await host.OtherContext().StayBookingLinks.SingleAsync();
            Assert.Equal((record.StayBookingId, BookingLinkTokens.Hash(result.Token!)), (key.StayBookingId, key.TokenHash));
            Assert.Equal(Total, StayPricingRead.Quote(record.QuoteJson)!.TotalCents);

            var payment = await host.OtherContext().StayPayments.SingleAsync();
            Assert.Equal((record.StayBookingId, StayPaymentKinds.Full, Total, false, "acct_1", "cs_test_1", StayPaymentStatuses.Open, 0),
                (payment.StayBookingId, payment.Kind, payment.AmountCents, payment.IsLive, payment.StripeAccountId, payment.CheckoutSessionId, payment.Status, payment.Attempt));

            // Nobody else is offered those nights while the guest pays, and the owner sees someone is paying
            Assert.Equal([Jan(4), Jan(5), Jan(6), Jan(7)], (await Availability()).Taken);
            var upcoming = Assert.Single((await Bookings()).Items);
            Assert.Equal((StayBookingStatuses.Held, result.Booking.HoldEndsAt), (upcoming.Status, upcoming.HoldEndsAt));
        }

        [Fact]
        public async Task Paying_confirms_the_stay_and_tells_the_guest_and_the_owner_once_however_often_it_is_asked_about()
        {
            var booked = await Book();
            Pay();

            var status = await Status(booked.Token);

            Assert.Equal((StayBookingStatuses.Confirmed, Total, (string?)null, (DateTimeOffset?)null), (status.Status, status.PaidCents, status.PayUrl, status.HoldEndsAt));
            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Confirmed, Total, StayPaidMethods.Card, (DateTimeOffset?)clock.Now, (DateTimeOffset?)clock.Now, (DateTimeOffset?)null),
                (record.Status, record.PaidCents, record.PaidMethod, record.PaidAt, record.ConfirmedAt, record.HoldEndsAt));
            var payment = await host.OtherContext().StayPayments.SingleAsync();
            Assert.Equal((StayPaymentStatuses.Paid, "pi_cs_test_1", (DateTimeOffset?)clock.Now), (payment.Status, payment.StripePaymentId, payment.PaidAt));
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync());

            Assert.Equal(["ana@example.com", "owner@example.com"], sent.Select(m => m.To));
            Assert.Equal("Your stay at The Lake Cabin is confirmed: Jan 4 to Jan 8, 2027", sent[0].Subject);
            Assert.Contains("Check-in: Monday, January 4, 2027, from 3:00 PM", sent[0].TextBody);
            Assert.Contains("Check-out: Friday, January 8, 2027, by 11:00 AM", sent[0].TextBody);
            Assert.Contains("Paid: $875.00", sent[0].TextBody);
            Assert.Contains("Paid by card: $875.00", sent[1].TextBody);
            Assert.Contains("We arrive late.", sent[1].TextBody);
            Assert.Equal("ana@example.com", sent[1].ReplyTo);

            // The link in the email has a key of its own, which works, and so does the one the browser holds
            var mailed = Regex.Match(sent[0].TextBody, @"https://lake\.example\.com/booking#s=([A-Za-z0-9_-]{43})").Groups[1].Value;
            Assert.NotEqual(booked.Token, mailed);
            Assert.Equal(StayBookingStatuses.Confirmed, (await Status(mailed)).Status);
            Assert.Equal(2, await host.OtherContext().StayBookingLinks.CountAsync());

            // Asked again by the page, by Stripe's event and by the sweep: nothing more happens
            await Status(booked.Token);
            await Sweep();
            await Status(booked.Token);
            Assert.Equal(2, sent.Count);
            Assert.Equal(Total, (await host.OtherContext().StayBookings.SingleAsync()).PaidCents);
            Assert.Empty(gateway.Expired);
        }

        [Fact]
        public async Task Stripes_event_arriving_before_the_guests_page_confirms_the_stay_and_the_page_finds_it_done()
        {
            var booked = await Book();
            Pay();

            Assert.Equal("Asked about 1 held stays, 0 failed", await Sweep());
            Assert.Equal(2, sent.Count);

            Assert.Equal(StayBookingStatuses.Confirmed, (await Status(booked.Token)).Status);
            Assert.Equal(2, sent.Count);
        }

        [Fact]
        public async Task Two_things_settling_a_payment_in_the_same_moment_confirm_it_once()
        {
            var booked = await Book();
            Pay();
            // While the page's own question is with Stripe, the event's job asks too, and finishes first
            var raced = false;
            gateway.BeforeAnswer = async () =>
            {
                if (raced) return;
                raced = true;
                await using var other = host.OtherContext(audited: true);
                await Status(booked.Token, other);
            };

            var status = await Status(booked.Token);

            Assert.True(raced);
            Assert.Equal(StayBookingStatuses.Confirmed, status.Status);
            Assert.Equal(2, sent.Count);
            Assert.Equal(Total, (await host.OtherContext().StayBookings.SingleAsync()).PaidCents);
        }

        // ---- A hold that runs out

        [Fact]
        public async Task A_guest_who_never_pays_loses_the_dates_when_the_hold_runs_out_and_someone_else_can_book_them()
        {
            var first = await Book();

            // Not yet: a minute before the end the dates are still theirs
            clock.Now = clock.Now.AddMinutes(StayPayments.HoldMinutes - 1);
            await Sweep();
            Assert.Equal(StayBookingStatuses.Held, (await host.OtherContext().StayBookings.SingleAsync()).Status);
            Assert.Empty(gateway.Expired);

            clock.Now = clock.Now.AddMinutes(2);
            await Sweep();

            // The page was closed at Stripe before the dates were let go, so it can't be paid afterwards
            Assert.Equal(["cs_test_1"], gateway.Expired);
            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Expired, (DateTimeOffset?)null, 0L), (record.Status, record.HoldEndsAt, record.PaidCents));
            Assert.Equal(StayPaymentStatuses.Expired, (await host.OtherContext().StayPayments.SingleAsync()).Status);
            Assert.Empty(await host.OtherContext().StayNights.ToListAsync());
            Assert.Empty(sent);

            // Their own page says so, with nowhere to pay; the owner's lists never showed it as a stay
            var status = await Status(first.Token);
            Assert.Equal((StayBookingStatuses.Expired, (string?)null), (status.Status, status.PayUrl));
            Assert.Empty((await Bookings()).Items);
            Assert.Empty((await Bookings("past")).Items);

            var second = await Book(email: "ben@example.com", requestId: "second-request-0001");
            Assert.Equal(StayBookingOutcomes.Pay, second.Outcome);
            Assert.Equal(FakePaymentGateway.Url("cs_test_2"), second.PayUrl);
        }

        [Fact]
        public async Task A_guest_who_pays_in_the_very_moment_the_hold_runs_out_keeps_the_dates()
        {
            await Book();
            clock.Now = clock.Now.AddMinutes(StayPayments.HoldMinutes + 1);
            gateway.PayOnExpire = true;

            await Sweep();

            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal((StayBookingStatuses.Confirmed, Total), (record.Status, record.PaidCents));
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync());
            Assert.Equal(2, sent.Count);
        }

        [Fact]
        public async Task While_Stripe_cant_be_asked_the_dates_stay_held()
        {
            var booked = await Book();
            gateway.FailCheckoutReads = true;

            // The guest's page still answers, and still says held
            Assert.Equal(StayBookingStatuses.Held, (await Status(booked.Token)).Status);

            clock.Now = clock.Now.AddMinutes(StayPayments.HoldMinutes + 1);
            Assert.Equal("Asked about 0 held stays, 1 failed", await Sweep());
            Assert.Equal(StayBookingStatuses.Held, (await host.OtherContext().StayBookings.SingleAsync()).Status);
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync());

            gateway.FailCheckoutReads = false;
            await Sweep();
            Assert.Equal(StayBookingStatuses.Expired, (await host.OtherContext().StayBookings.SingleAsync()).Status);
        }

        [Fact]
        public async Task A_page_that_Stripe_has_closed_gives_the_dates_back_without_waiting_for_the_sweep()
        {
            var booked = await Book();
            gateway.CheckoutStates["cs_test_1"] = CheckoutStatus.Expired;

            Assert.Equal(StayBookingStatuses.Expired, (await Status(booked.Token)).Status);
            Assert.Empty(await host.OtherContext().StayNights.ToListAsync());
        }

        [Fact]
        public async Task A_guest_can_let_held_dates_go_and_one_who_had_paid_after_all_keeps_them()
        {
            var first = await Book();
            var released = await Release(first.Token);
            Assert.Equal(StayBookingStatuses.Expired, released.Status);
            Assert.Equal(["cs_test_1"], gateway.Expired);
            Assert.Empty(await host.OtherContext().StayNights.ToListAsync());
            // Letting go twice is nothing
            Assert.Equal(StayBookingStatuses.Expired, (await Release(first.Token)).Status);

            var second = await Book(requestId: "second-request-0001");
            gateway.PayOnExpire = true;
            Assert.Equal(StayBookingStatuses.Confirmed, (await Release(second.Token)).Status);
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync());
            Assert.Equal(2, sent.Count);
        }

        // ---- What is refused, and what is never kept

        [Fact]
        public async Task Of_two_guests_wanting_the_same_night_the_second_is_told_it_is_taken_and_nothing_of_theirs_is_kept()
        {
            await Book();

            var second = await Book(Jan(7), Jan(10), email: "ben@example.com", requestId: "second-request-0001");

            Assert.Equal((StayBookingOutcomes.Taken, StayNights.Taken, StayQuoteProblems.Taken, (string?)null, (string?)null),
                (second.Outcome, second.Message, second.Problem, second.Token, second.PayUrl));
            Assert.Single(gateway.Checkouts);
            Assert.Single(await host.OtherContext().StayBookings.ToListAsync());
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync());

            // The day the first guest leaves is a day the second can arrive
            Assert.Equal(StayBookingOutcomes.Pay, (await Book(Jan(8), Jan(10), email: "ben@example.com", requestId: "third-request-00001")).Outcome);
        }

        [Fact]
        public async Task The_same_press_of_the_button_arriving_twice_is_one_stay()
        {
            var first = await Book();
            // The human check is single use: the second arrival would fail it, and must not be asked
            isHuman = false;

            var again = await Book();

            Assert.Equal((StayBookingOutcomes.Pay, first.PayUrl), (again.Outcome, again.PayUrl));
            Assert.Single(await host.OtherContext().StayBookings.ToListAsync());
            Assert.Single(gateway.Checkouts);
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync());
            human.Verify(h => h.VerifyAsync(It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Once);
            // The first answer may never have arrived, so there is another key; whichever the browser kept, it works
            Assert.NotEqual(first.Token, again.Token);
            Assert.Equal(StayBookingStatuses.Held, (await Status(again.Token)).Status);
            Assert.Equal(StayBookingStatuses.Held, (await Status(first.Token)).Status);

            Pay();
            var paid = await Book();
            Assert.Equal((StayBookingOutcomes.Confirmed, (string?)null), (paid.Outcome, paid.PayUrl));

            // Once the hold has run out the same press can't bring it back
            isHuman = true;
            var other = await Book(Jan(11), Jan(13), requestId: "second-request-0001");
            await Release(other.Token);
            var late = await Book(Jan(11), Jan(13), requestId: "second-request-0001");
            Assert.Equal((StayBookingOutcomes.Unavailable, StayGuests.RanOut), (late.Outcome, late.Message));
        }

        [Fact]
        public async Task Stripe_refusing_to_start_a_payment_gives_the_dates_straight_back()
        {
            gateway.FailCheckouts = true;

            var result = await Book();

            Assert.Equal((StayBookingOutcomes.Unavailable, StayGuests.PaymentNotStarted, (string?)null), (result.Outcome, result.Message, result.Token));
            Assert.DoesNotContain("secret", result.Message);
            Assert.Equal(StayBookingStatuses.Expired, (await host.OtherContext().StayBookings.SingleAsync()).Status);
            Assert.Empty(await host.OtherContext().StayNights.ToListAsync());
            Assert.Empty(await host.OtherContext().StayPayments.ToListAsync());

            gateway.FailCheckouts = false;
            Assert.Equal(StayBookingOutcomes.Pay, (await Book(requestId: "second-request-0001")).Outcome);
        }

        [Fact]
        public async Task A_site_that_cant_take_a_card_payment_still_takes_bookings_as_requests_and_charges_nothing()
        {
            async Task AsksInstead()
            {
                var availability = await Availability();
                Assert.Equal((true, true, StayConfirmModes.Request), (availability.Bookable, availability.CanBook, availability.Mode));
            }
            Assert.Equal(StayConfirmModes.Instant, (await Availability()).Mode);

            // Not switched on for the public
            InSandbox();
            await AsksInstead();
            asSite = null;

            // An account Stripe hasn't cleared, or one that was disconnected
            var account = await host.Context.PaymentAccounts.SingleAsync();
            account.CanTakePayments = false;
            await host.Context.SaveChangesAsync();
            await AsksInstead();
            (account.CanTakePayments, account.DisconnectedAt) = (true, clock.Now);
            await host.Context.SaveChangesAsync();
            await AsksInstead();
            account.DisconnectedAt = null;
            await host.Context.SaveChangesAsync();

            // No Stripe key on the platform at all: the guest asks, and the owner answers
            gateway.IsConfigured = false;
            await AsksInstead();
            var result = await Book();
            Assert.Equal((StayBookingOutcomes.Requested, (string?)null, StayBookingStatuses.Requested), (result.Outcome, result.PayUrl, result.Booking!.Status));
            gateway.IsConfigured = true;

            Assert.Empty(gateway.Checkouts);
            Assert.Empty(await host.OtherContext().StayPayments.ToListAsync());
            Assert.Equal(StayConfirmModes.Instant, (await Availability()).Mode);

            // A property with no price can't be booked whatever the site can do
            var property = await host.Context.StayProperties.SingleAsync();
            property.NightlyRateCents = null;
            await host.Context.SaveChangesAsync();
            Assert.Equal((false, false), ((await Availability()).Bookable, (await Availability()).CanBook));
        }

        [Fact]
        public async Task Dates_that_break_a_rule_a_bot_and_a_failed_human_check_are_all_turned_away_before_anything_is_held()
        {
            var tooShort = await Book(Jan(4), Jan(5));
            Assert.Equal((StayBookingOutcomes.Problem, StayQuoteProblems.TooShort, "The shortest stay for these dates is 2 nights."), (tooShort.Outcome, tooShort.Problem, tooShort.Message));
            Assert.Equal(StayQuoteProblems.Guests, (await Book(guests: 7, requestId: "second-request-0001")).Problem);
            Assert.Equal(StayQuoteProblems.Past, (await Book(new(2026, 12, 20), new(2026, 12, 23), requestId: "third-request-00001")).Problem);

            // A bot is told nothing useful, and the human check is never spent on it
            var bot = await Book(website: "https://spam.example", requestId: "fourth-request-0001");
            Assert.Equal((StayBookingOutcomes.Received, (string?)null), (bot.Outcome, bot.Token));

            isHuman = false;
            var refused = await Assert.ThrowsAsync<CustomValidationException>(() => Book(requestId: "fifth-request-00001"));
            Assert.Equal(StayGuests.NotHuman, refused.Errors[nameof(CreateStayBookingCommand.TurnstileToken)].Single());
            isHuman = true;

            await Assert.ThrowsAsync<NotFoundException>(() => Book(slug: "no-such-place", requestId: "sixth-request-00001"));

            Assert.Empty(await host.OtherContext().StayBookings.ToListAsync());
            Assert.Empty(await host.OtherContext().StayNights.ToListAsync());
            Assert.Empty(gateway.Checkouts);
        }

        [Fact]
        public void A_booking_is_checked_before_it_is_looked_at_and_says_nothing_about_the_guest_in_a_log()
        {
            var validator = new CreateStayBookingCommandValidator();
            var good = new CreateStayBookingCommand(Jan(4), Jan(8), 2, "Ana Reyes", "ana@example.com", null, null, "0b0e7c1e-8a4f-4d5c-9c2e-6f1a2b3c4d5e", "turnstile-token", null);
            string[] Failed(CreateStayBookingCommand command) => [.. validator.Validate(command).Errors.Select(e => e.PropertyName).Distinct().Order()];

            Assert.Empty(Failed(good));
            Assert.Equal(["CheckIn", "CheckOut"], Failed(good with { CheckIn = null, CheckOut = null }));
            Assert.Equal(["Guests"], Failed(good with { Guests = 0 }));
            Assert.Equal(["Name"], Failed(good with { Name = "  " }));
            Assert.Equal(["Name"], Failed(good with { Name = new string('a', 121) }));
            Assert.Equal(["Email"], Failed(good with { Email = null }));
            Assert.Equal(["Email"], Failed(good with { Email = "not an address" }));
            Assert.Equal(["Phone"], Failed(good with { Phone = new string('5', 41) }));
            Assert.Equal(["Message"], Failed(good with { Message = new string('a', StayBooking.MaxNoteLength + 1) }));
            Assert.Equal(["ClientRequestId"], Failed(good with { ClientRequestId = null }));
            Assert.Equal(["ClientRequestId"], Failed(good with { ClientRequestId = "short" }));
            Assert.Equal(["ClientRequestId"], Failed(good with { ClientRequestId = "has spaces and <tags> in it" }));
            Assert.Equal(["TurnstileToken"], Failed(good with { TurnstileToken = "" }));
            // A bot gets no list of what to fix
            Assert.Empty(Failed(new CreateStayBookingCommand(null, null, 0, null, null, null, null, null, null, "https://spam.example")));

            var logged = (good with { Slug = Slug }).ToString();
            Assert.Contains(Slug, logged);
            Assert.DoesNotContain("Ana", logged);
            Assert.DoesNotContain("example.com", logged);
            Assert.DoesNotContain("turnstile", logged);
            Assert.DoesNotContain("secret-key", new GetStayBookingStatusQuery("secret-key").ToString());
            Assert.DoesNotContain("secret-key", new ReleaseStayBookingCommand("secret-key").ToString());
        }

        [Fact]
        public async Task Only_whoever_holds_a_bookings_key_sees_it_and_only_on_its_own_site()
        {
            var booked = await Book();

            await Assert.ThrowsAsync<NotFoundException>(() => Status(null));
            await Assert.ThrowsAsync<NotFoundException>(() => Status("short"));
            await Assert.ThrowsAsync<NotFoundException>(() => Status(BookingLinkTokens.New()));
            await Assert.ThrowsAsync<NotFoundException>(() => Release(BookingLinkTokens.New()));

            var (theirs, _) = host.AsTenant(new ElysianTenantInfo { Id = "tenant-2", Identifier = "other", Name = "Other" });
            await Assert.ThrowsAsync<NotFoundException>(() => Status(booked.Token, theirs));
            Assert.Empty(await theirs.StayPayments.ToListAsync());

            // What a guest is shown has nothing of the owner's notes or of anyone's contact details
            var json = System.Text.Json.JsonSerializer.Serialize(await Status(booked.Token));
            Assert.DoesNotContain("example.com/", json.Replace(FakePaymentGateway.Url("cs_test_1"), ""));
            Assert.DoesNotContain("850", json);
            Assert.DoesNotContain("ana@", json);
        }

        // ---- The owner: cancelling, refunding, recording a payment

        [Fact]
        public async Task The_owner_cancelling_with_a_refund_gives_the_money_back_first_and_tells_the_guest()
        {
            var booked = await Book();
            Pay();
            await Status(booked.Token);
            sent.Clear();
            var id = (await host.OtherContext().StayBookings.SingleAsync()).StayBookingId;

            // Stripe won't: nothing is cancelled, and nobody is told anything
            gateway.FailRefunds = true;
            Assert.Equal(StayPayments.RefundFailed, (await Assert.ThrowsAsync<ConflictException>(() => Cancel(id, refund: true))).Message);
            Assert.Equal(StayBookingStatuses.Confirmed, (await host.OtherContext().StayBookings.SingleAsync()).Status);
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync());
            Assert.Empty(sent);

            gateway.FailRefunds = false;
            var cancelled = await Cancel(id, refund: true, reason: "A pipe burst <sorry>");

            Assert.Equal((StayBookingStatuses.Cancelled, (long?)Total, Total), (cancelled.Status, cancelled.RefundedCents, cancelled.PaidCents));
            Assert.Equal([("acct_1", "pi_cs_test_1")], gateway.Refunded);
            Assert.Empty(await host.OtherContext().StayNights.ToListAsync());
            var payment = await host.OtherContext().StayPayments.SingleAsync();
            Assert.Equal((StayPaymentStatuses.Paid, (long?)Total), (payment.Status, payment.RefundedCents));

            var told = Assert.Single(sent);
            Assert.Equal(("ana@example.com", "Your stay at The Lake Cabin has been cancelled"), (told.To, told.Subject));
            Assert.Contains("$875.00 is being returned to the card you paid with", told.TextBody);
            Assert.Contains("A pipe burst &lt;sorry&gt;", told.HtmlBody);
            Assert.DoesNotContain("<sorry>", told.HtmlBody);

            // The guest's own page says so too, and the stay is in the owner's past list
            Assert.Equal((StayBookingStatuses.Cancelled, (long?)Total), ((await Status(booked.Token)).Status, (await Status(booked.Token)).RefundedCents));
            Assert.Equal([id], (await Bookings("past")).Items.Select(b => b.Id));
            Assert.Equal(StayBookings.AlreadyCancelled, (await Assert.ThrowsAsync<ConflictException>(() => Cancel(id, refund: true))).Message);
            Assert.Single(gateway.Refunded);
        }

        [Fact]
        public async Task The_owner_cancelling_without_a_refund_gives_nothing_back_and_says_so_plainly()
        {
            var booked = await Book();
            Pay();
            await Status(booked.Token);
            sent.Clear();
            var id = (await host.OtherContext().StayBookings.SingleAsync()).StayBookingId;

            var cancelled = await Cancel(id);

            Assert.Equal((StayBookingStatuses.Cancelled, (long?)null), (cancelled.Status, cancelled.RefundedCents));
            Assert.Empty(gateway.Refunded);
            var told = Assert.Single(sent);
            Assert.DoesNotContain("returned", told.TextBody);
            Assert.Contains("If you have a question about what you paid", told.TextBody);
        }

        [Fact]
        public async Task The_owner_cancelling_while_a_guest_is_paying_closes_their_page_first_and_a_guest_who_just_paid_keeps_the_stay()
        {
            var first = await Book();
            var firstId = (await host.OtherContext().StayBookings.SingleAsync()).StayBookingId;

            var cancelled = await Cancel(firstId);

            Assert.Equal(StayBookingStatuses.Cancelled, cancelled.Status);
            Assert.Equal(["cs_test_1"], gateway.Expired);
            Assert.Empty(await host.OtherContext().StayNights.ToListAsync());
            // Their own page tells them; an email about a stay they never had would only confuse
            Assert.Empty(sent);
            Assert.Equal(StayBookingStatuses.Cancelled, (await Status(first.Token)).Status);

            await Book(requestId: "second-request-0001");
            var secondId = (await host.OtherContext().StayBookings.SingleAsync(b => b.Status == StayBookingStatuses.Held)).StayBookingId;
            gateway.PayOnExpire = true;

            Assert.Equal(StayPayments.PaidJustNow, (await Assert.ThrowsAsync<ConflictException>(() => Cancel(secondId))).Message);
            var kept = await host.OtherContext().StayBookings.SingleAsync(b => b.StayBookingId == secondId);
            Assert.Equal((StayBookingStatuses.Confirmed, Total), (kept.Status, kept.PaidCents));
            Assert.Equal(4, await host.OtherContext().StayNights.CountAsync());

            // And while Stripe can't be asked, a held stay can't be cancelled out from under a payment
            gateway.PayOnExpire = false;
            await Book(Jan(11), Jan(13), requestId: "third-request-00001");
            var thirdId = (await host.OtherContext().StayBookings.SingleAsync(b => b.Status == StayBookingStatuses.Held)).StayBookingId;
            gateway.FailCheckoutReads = true;
            Assert.Equal(StayPayments.Busy, (await Assert.ThrowsAsync<ConflictException>(() => Cancel(thirdId))).Message);
            Assert.Equal(StayBookingStatuses.Held, (await host.OtherContext().StayBookings.SingleAsync(b => b.StayBookingId == thirdId)).Status);
        }

        [Fact]
        public async Task A_stay_whose_guest_never_paid_has_nothing_to_cancel()
        {
            var booked = await Book();
            await Release(booked.Token);
            var id = (await host.OtherContext().StayBookings.SingleAsync()).StayBookingId;

            Assert.Equal(StayBookings.NeverPaid, (await Assert.ThrowsAsync<ConflictException>(() => Cancel(id))).Message);
        }

        [Fact]
        public async Task A_refund_the_owner_made_in_Stripe_shows_on_the_stay()
        {
            var booked = await Book();
            Pay();
            await Status(booked.Token);

            Assert.Equal("1 stay payment(s) checked, 0 changed", await CheckRefunds());

            gateway.Refunds["pi_cs_test_1"] = 25000;
            Assert.Equal("1 stay payment(s) checked, 1 changed", await CheckRefunds());
            var record = await host.OtherContext().StayBookings.SingleAsync();
            Assert.Equal(((long?)25000, StayBookingStatuses.Confirmed), (record.RefundedCents, record.Status));
            Assert.Equal(25000, (await host.OtherContext().StayPayments.SingleAsync()).RefundedCents);
            Assert.Equal("1 stay payment(s) checked, 0 changed", await CheckRefunds());

            // Cancelling with a refund now gives back what is left, and says how much
            sent.Clear();
            var cancelled = await Cancel(record.StayBookingId, refund: true);
            Assert.Equal((long?)Total, cancelled.RefundedCents);
            Assert.Contains("$625.00 is being returned", Assert.Single(sent).TextBody);

            // What couldn't be asked is asked again: the queue runs the job again
            gateway.FailRefundReads = true;
            await Assert.ThrowsAsync<PaymentGatewayException>(CheckRefunds);
        }

        [Fact]
        public async Task The_owner_can_record_once_that_a_stay_they_entered_was_paid_some_other_way()
        {
            var stay = await new CreateOwnerStayBookingCommandHandler(host.Context, clock)
                .Handle(new CreateOwnerStayBookingCommand(propertyId, Jan(4), Jan(8), 2, "Family", null, null, null), default);
            Assert.Equal((0L, (string?)null), (stay.PaidCents, stay.PaidMethod));

            var paid = await MarkPaid(stay.Id);

            Assert.Equal((Total, StayPaidMethods.Other, (DateTimeOffset?)clock.Now), (paid.PaidCents, paid.PaidMethod, paid.PaidAt));
            Assert.Equal(StayBookings.AlreadyPaid, (await Assert.ThrowsAsync<ConflictException>(() => MarkPaid(stay.Id))).Message);

            // Cancelling it asks nothing of Stripe, whatever is ticked: there is no card to give anything back to
            var cancelled = await Cancel(stay.Id, refund: true);
            Assert.Equal((StayBookingStatuses.Cancelled, (long?)null), (cancelled.Status, cancelled.RefundedCents));
            Assert.Empty(gateway.Refunded);
            Assert.Empty(sent);
            Assert.Equal(StayBookings.NotConfirmed, (await Assert.ThrowsAsync<ConflictException>(() => MarkPaid(stay.Id))).Message);

            // A stay paid by card can't be marked again
            var booked = await Book();
            Pay();
            await Status(booked.Token);
            var id = (await host.OtherContext().StayBookings.SingleAsync(b => b.Source == StayBookingSources.Site)).StayBookingId;
            Assert.Equal(StayBookings.AlreadyPaid, (await Assert.ThrowsAsync<ConflictException>(() => MarkPaid(id))).Message);
        }

        [Fact]
        public async Task What_a_guest_typed_is_encoded_in_every_email_and_is_in_no_subject_line()
        {
            var booked = await Book(name: "<b>Ana</b>", message: "<script>alert(1)</script> & see you");
            Pay();
            await Status(booked.Token);
            await Cancel((await host.OtherContext().StayBookings.SingleAsync()).StayBookingId, refund: true);

            Assert.Equal(3, sent.Count);
            Assert.All(sent, message =>
            {
                Assert.DoesNotContain("<script>", message.HtmlBody);
                Assert.DoesNotContain("<b>Ana</b>", message.HtmlBody);
                Assert.DoesNotContain("Ana", message.Subject);
                Assert.DoesNotContain("script", message.Subject);
            });
            Assert.Contains("&lt;b&gt;Ana&lt;/b&gt;", sent[0].HtmlBody);
            Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt; &amp; see you", sent[1].HtmlBody);
        }

        // ---- Stripe's part: the checkout, its events and the sweep

        [Fact]
        public void A_stays_checkout_is_named_for_the_stay_and_a_deposits_and_an_invoices_are_named_as_they_always_were()
        {
            var id = Guid.Parse("0b0e7c1e-8a4f-4d5c-9c2e-6f1a2b3c4d5e");
            NewCheckout Checkout(string? purpose, int attempt) =>
                new("acct_1", id, "test", 87500, "Title", "Description", "ana@example.com", "https://x/ok", "https://x/back", DateTimeOffset.UtcNow.AddMinutes(31), attempt, purpose);

            Assert.Equal("stay-0b0e7c1e8a4f4d5c9c2e6f1a2b3c4d5e-0", StripePaymentGateway.IdempotencyKey(Checkout(NewCheckout.StayPurpose, 0)));
            Assert.Equal("stay-0b0e7c1e8a4f4d5c9c2e6f1a2b3c4d5e-2", StripePaymentGateway.IdempotencyKey(Checkout(NewCheckout.StayPurpose, 2)));
            Assert.Equal("deposit-0b0e7c1e8a4f4d5c9c2e6f1a2b3c4d5e", StripePaymentGateway.IdempotencyKey(Checkout(null, 0)));
            Assert.Equal("deposit-0b0e7c1e8a4f4d5c9c2e6f1a2b3c4d5e-1", StripePaymentGateway.IdempotencyKey(Checkout(null, 1)));
            Assert.Equal("invoice-0b0e7c1e8a4f4d5c9c2e6f1a2b3c4d5e-0", StripePaymentGateway.IdempotencyKey(Checkout(NewCheckout.InvoicePurpose, 0)));

            var stay = StripePaymentGateway.CheckoutOptions(Checkout(NewCheckout.StayPurpose, 0));
            Assert.Equal(new Dictionary<string, string> { ["tenant"] = "test", ["stay"] = id.ToString() }, stay.Metadata);
            Assert.Equal(stay.Metadata, stay.PaymentIntentData.Metadata);
            Assert.Equal((87500L, "payment"), (stay.LineItems.Single().PriceData.UnitAmount!.Value, stay.Mode));
            // Cards only: a bank payment can take days, and held dates can't wait that long
            Assert.Equal(["card"], stay.AllowedPaymentMethodTypes);
            Assert.Equal(new Dictionary<string, string> { ["tenant"] = "test", ["booking"] = id.ToString() }, StripePaymentGateway.CheckoutOptions(Checkout(null, 0)).Metadata);
            Assert.Equal(new Dictionary<string, string> { ["tenant"] = "test", ["invoicePayment"] = id.ToString() },
                StripePaymentGateway.CheckoutOptions(Checkout(NewCheckout.InvoicePurpose, 0)).Metadata);
        }

        [Fact]
        public async Task Stripes_events_queue_the_stays_jobs_beside_the_others_and_the_sweep_finds_sites_with_a_hold_that_has_run_out()
        {
            var settle = TenantJobCatalog.Find(TenantJobCatalog.StayPaymentSettle)!;
            Assert.Equal((true, ModuleNames.Stays), (settle.OnRequest, settle.Module));
            Assert.IsType<SettleStayPaymentsCommand>(settle.CreateRequest());
            var refunds = TenantJobCatalog.Find(TenantJobCatalog.StayRefundCheck)!;
            Assert.Equal((true, ModuleNames.Stays), (refunds.OnRequest, refunds.Module));
            Assert.IsType<CheckStayRefundsCommand>(refunds.CreateRequest());

            async Task<List<string>> Queued(string type)
            {
                await using var events = Platform();
                events.Tenants.Add(new ElysianTenantInfo { Id = TestHost.Tenant.Id, Identifier = TestHost.Tenant.Identifier });
                events.PaymentAccounts.Add(PlatformContext.Stamp(new PaymentAccount { TenantId = TestHost.Tenant.Id!, StripeAccountId = "acct_1" }, "test", clock.Now));
                await events.SaveChangesAsync();
                gateway.Event = new PaymentEvent("evt_1", type, "acct_1", IsLive: false);
                var received = new RecordingQueue();
                await new HandlePaymentEventCommandHandler(gateway, events, received, NullLogger<HandlePaymentEventCommandHandler>.Instance)
                    .Handle(new HandlePaymentEventCommand("{}", "good"), default);
                return [.. received.Messages.Select(m => m.Job)];
            }
            Assert.Equal([TenantJobCatalog.PaymentSettle, TenantJobCatalog.InvoicePaymentSettle, TenantJobCatalog.StayPaymentSettle, TenantJobCatalog.ShopOrderSettle], await Queued("checkout.session.completed"));
            Assert.Equal([TenantJobCatalog.PaymentRefundCheck, TenantJobCatalog.InvoiceRefundCheck, TenantJobCatalog.StayRefundCheck, TenantJobCatalog.ShopRefundCheck], await Queued("charge.refunded"));
            Assert.Equal([TenantJobCatalog.PaymentAccountCheck], await Queued("account.updated"));

            await using var platform = Platform();
            platform.Tenants.AddRange(
                new ElysianTenantInfo { Id = "t-due", Identifier = "due" },
                new ElysianTenantInfo { Id = "t-paying", Identifier = "paying" },
                new ElysianTenantInfo { Id = "t-done", Identifier = "done" });
            platform.StayBookings.AddRange(
                Row("t-due", StayBookingStatuses.Held, clock.Now.AddMinutes(-1)),
                Row("t-due", StayBookingStatuses.Held, clock.Now.AddMinutes(-5)),
                Row("t-paying", StayBookingStatuses.Held, clock.Now.AddMinutes(20)),
                Row("t-done", StayBookingStatuses.Confirmed, null),
                Row("t-done", StayBookingStatuses.Expired, null));
            await platform.SaveChangesAsync();

            var queue = new RecordingQueue();
            var result = await new EnqueueDuePaymentSettlesCommandHandler(platform, queue, clock, NullLogger<EnqueueDuePaymentSettlesCommandHandler>.Instance)
                .Handle(new EnqueueDuePaymentSettlesCommand(), default);

            Assert.Equal(new EnqueueTenantJobsResult(1, 0), result);
            Assert.Equal(new TenantJobMessage("due", TenantJobCatalog.StayPaymentSettle), Assert.Single(queue.Messages));
        }

        // ---- In sandbox

        [Fact]
        public async Task In_sandbox_the_public_asks_and_the_test_key_books_and_pays_in_the_sandbox_marked_as_a_test()
        {
            InSandbox();
            var key = BookingLinkTokens.New();
            bookingSettings.PaymentsPreviewKeyHash = BookingLinkTokens.Hash(key);

            // The public, and anyone with a key that isn't the site's: a request, as on a site with no payments
            foreach (var given in new string?[] { null, "", "not-a-key", BookingLinkTokens.New() })
            {
                var open = await Availability(given);
                Assert.Equal((StayConfirmModes.Request, false), (open.Mode, open.IsTest));
            }
            var mine = await Availability(key);
            Assert.Equal((StayConfirmModes.Instant, true), (mine.Mode, mine.IsTest));

            var result = await Book(testKey: key);

            Assert.Equal((StayBookingOutcomes.Pay, FakePaymentGateway.Url($"{FakePaymentGateway.SandboxPrefix}1")), (result.Outcome, result.PayUrl));
            Assert.True(result.Booking!.IsTest);
            // Never the site's own account
            Assert.Empty(gateway.Checkouts);
            var checkout = Assert.Single(sandbox.Checkouts);
            Assert.Equal((FakePaymentGateway.PracticeAccount, true, "test"), (checkout.AccountId, checkout.Test, checkout.TenantIdentifier));
            Assert.True((await host.OtherContext().StayBookings.SingleAsync()).IsTest);
            var payment = await host.OtherContext().StayPayments.SingleAsync();
            Assert.Equal((true, false, FakePaymentGateway.PracticeAccount), (payment.IsTest, payment.IsLive, payment.StripeAccountId));

            sandbox.CheckoutStates[$"{FakePaymentGateway.SandboxPrefix}1"] = CheckoutStatus.Paid;
            var status = await Status(result.Token);

            Assert.Equal((StayBookingStatuses.Confirmed, true), (status.Status, status.IsTest));
            Assert.Equal(2, sent.Count);
            Assert.All(sent, m =>
            {
                Assert.StartsWith(TestMarks.SubjectPrefix, m.Subject);
                Assert.StartsWith(TestMarks.StayLine, m.TextBody);
            });
            var list = await Bookings();
            Assert.Equal(1, list.Tests);
            Assert.True(Assert.Single(list.Items).IsTest);

            // Made live in the meantime: it is still a test, still asked about in the sandbox, and nothing of it is the public's
            asSite = null;
            Assert.True((await Status(result.Token)).IsTest);
            Assert.Empty(gateway.Checkouts);

            // Removed, its nights open again
            var removed = await new RemoveTestBookingsCommandHandler(new TestCleanup(host.Context, Connections(host.Context), NullLogger<TestCleanup>.Instance))
                .Handle(new RemoveTestBookingsCommand(), default);
            Assert.Equal((0, 1), (removed.Bookings, removed.Stays));
            Assert.Empty(await host.OtherContext().StayBookings.ToListAsync());
            Assert.Empty(await host.OtherContext().StayNights.ToListAsync());
            Assert.Empty(await host.OtherContext().StayPayments.ToListAsync());
            Assert.Empty(await host.OtherContext().StayBookingLinks.ToListAsync());
            Assert.Empty((await Availability()).Taken);
        }

        [Fact]
        public async Task In_sandbox_a_guest_without_the_key_is_never_sent_to_pay_and_their_request_is_real()
        {
            InSandbox();
            bookingSettings.PaymentsPreviewKeyHash = BookingLinkTokens.Hash(BookingLinkTokens.New());

            var result = await Book(testKey: BookingLinkTokens.New());

            Assert.Equal((StayBookingOutcomes.Requested, (string?)null), (result.Outcome, result.PayUrl));
            Assert.False(result.Booking!.IsTest);
            Assert.False((await host.OtherContext().StayBookings.SingleAsync()).IsTest);
            Assert.Empty(gateway.Checkouts);
            Assert.Empty(sandbox.Checkouts);
            Assert.Equal(0, (await Bookings()).Tests);
            Assert.All(sent, m => Assert.DoesNotContain("[Test]", m.Subject));
        }

        [Fact]
        public async Task A_live_sites_guest_pays_for_real_whatever_key_they_hold()
        {
            var key = BookingLinkTokens.New();
            bookingSettings.PaymentsPreviewKeyHash = BookingLinkTokens.Hash(key);

            Assert.False((await Availability(key)).IsTest);
            var result = await Book(testKey: key);

            Assert.False(result.Booking!.IsTest);
            Assert.Equal("acct_1", Assert.Single(gateway.Checkouts).AccountId);
            Assert.Empty(sandbox.Checkouts);
        }

        [Fact]
        public async Task A_stays_sites_test_link_leads_to_a_place_that_can_be_booked()
        {
            InSandbox();
            // Listed first, but with no price: nothing can be booked on its page, so a test link there would be a dead end
            host.Context.StayProperties.Add(new StayProperty
            {
                StayPropertyId = Guid.NewGuid(), Slug = "a-barn", Name = "A Barn", MaxGuests = 2, TimeZone = "America/New_York", Status = StayPropertyStatuses.Listed, SortOrder = -1,
            });
            // Priced, but not on the site
            host.Context.StayProperties.Add(new StayProperty
            {
                StayPropertyId = Guid.NewGuid(), Slug = "a-draft", Name = "A Draft", MaxGuests = 2, TimeZone = "America/New_York", Status = StayPropertyStatuses.Draft, NightlyRateCents = 9000, SortOrder = -2,
            });
            await host.Context.SaveChangesAsync();

            var link = await TestLink();

            Assert.Matches($@"^https://lake\.example\.com/stays/{Slug}\?paypreview=[A-Za-z0-9_-]{{43}}$", link.Url);
        }

        [Fact]
        public async Task A_stays_site_with_no_place_listed_is_told_to_list_one_before_it_is_given_a_test_link()
        {
            InSandbox();
            (await host.Context.StayProperties.SingleAsync()).Status = StayPropertyStatuses.Draft;
            await host.Context.SaveChangesAsync();

            var refused = await Assert.ThrowsAsync<CustomValidationException>(TestLink);

            Assert.Contains(CreatePaymentsPreviewLinkCommandHandler.NoProperty, refused.Errors.SelectMany(e => e.Value));
        }

        [Fact]
        public async Task A_guest_joins_the_people_once_their_stay_is_paid_for_and_their_email_has_the_owners_note()
        {
            host.Context.TenantModules.Add(new TenantModule { ModuleKey = Elysian.Domain.Platforms.ModuleNames.Studio, Status = TenantModuleStatus.Active });
            host.Context.EmailNotes.AddRange(new EmailNote { EmailNoteId = Guid.NewGuid(), Email = NotedEmails.StayConfirmed, Text = "General" },
                new EmailNote { EmailNoteId = Guid.NewGuid(), Email = NotedEmails.StayConfirmed, PlaceId = propertyId, Text = "Bring <wood>" });
            await host.Context.SaveChangesAsync();

            var booked = await Book();
            Assert.Empty(await host.OtherContext().StudioContacts.ToListAsync());
            Pay();
            await Status(booked.Token);
            await Status(booked.Token);

            var person = await host.OtherContext().StudioContacts.SingleAsync();
            Assert.Equal(("Ana Reyes", "ana@example.com", StudioContactSources.Stay, StudioContactStatuses.Client), (person.Name, person.Email, person.Source, person.Status));
            var guest = Assert.Single(sent, e => e.To == "ana@example.com");
            Assert.Contains("Bring &lt;wood&gt;", guest.HtmlBody);
            Assert.DoesNotContain("General", guest.HtmlBody);
            Assert.DoesNotContain("Bring", Assert.Single(sent, e => e.To == "owner@example.com").HtmlBody);

            // The same guest again is the same person
            var again = await Book(Jan(12), Jan(15), requestId: "second-request-00001");
            Pay();
            await Status(again.Token);
            Assert.Single(await host.OtherContext().StudioContacts.ToListAsync());
        }

        // ---- Helpers

        private Task<PaymentsPreviewLinkModel> TestLink() =>
            new CreatePaymentsPreviewLinkCommandHandler(host.Context, new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
                Connections(host.Context), SiteNow).Handle(new CreatePaymentsPreviewLinkCommand(), default);

        private readonly BookingSettings bookingSettings = new();

        private PaymentConnections Connections(ElysianContext context) =>
            new(context, gateway, Options.Create(stripe), SiteNow, clock, new FakePaymentGateways(gateway, sandbox));

        private StayPayments Payments(ElysianContext context)
        {
            var settings = new FixedTenantSettings<BookingSettings>(bookingSettings);
            var connections = Connections(context);
            var mailer = new BookingMailer(context, email.Object, settings,
                new FixedTenantSettings<ResendSettings>(new ResendSettings { ToEmailAddress = "owner@example.com" }), NullLogger<BookingMailer>.Instance);
            return new StayPayments(context, gateway, connections, mailer, clock, NullLogger<StayPayments>.Instance);
        }

        private Task<StayBookingStartModel> Book(DateOnly? checkIn = null, DateOnly? checkOut = null, int guests = 2, string name = "Ana Reyes", string email = "ana@example.com",
            string? message = "We arrive late.", string requestId = "first-request-00001", string? website = null, string slug = Slug, string? testKey = null) =>
            new CreateStayBookingCommandHandler(host.Context, Payments(host.Context), human.Object, new FixedTenantSettings<StaySettings>(stays), clock,
                    NullLogger<CreateStayBookingCommandHandler>.Instance)
                .Handle(new CreateStayBookingCommand(checkIn ?? Jan(4), checkOut ?? Jan(8), guests, name, $" {email.ToUpperInvariant()} ", "850  555 0100", message, requestId,
                    "turnstile-token", website) { Slug = slug, RemoteIp = "203.0.113.7", TestKey = testKey }, default);

        private void Pay() => gateway.CheckoutStates[$"cs_test_{gateway.Checkouts.Count}"] = CheckoutStatus.Paid;

        private Task<StayGuestBookingModel> Status(string? token, ElysianContext? context = null) =>
            new GetStayBookingStatusQueryHandler(context ?? host.Context, Payments(context ?? host.Context), clock, NullLogger<GetStayBookingStatusQueryHandler>.Instance)
                .Handle(new GetStayBookingStatusQuery(token), default);

        private Task<StayGuestBookingModel> Release(string? token) =>
            new ReleaseStayBookingCommandHandler(host.Context, Payments(host.Context), clock, Requests(host.Context)).Handle(new ReleaseStayBookingCommand(token), default);

        private Task<string> Sweep() =>
            new SettleStayPaymentsCommandHandler(host.Context, Payments(host.Context), clock, NullLogger<SettleStayPaymentsCommandHandler>.Instance, Requests(host.Context))
                .Handle(new SettleStayPaymentsCommand(), default);

        private Task<string> CheckRefunds() => new CheckStayRefundsCommandHandler(Payments(host.Context)).Handle(new CheckStayRefundsCommand(), default);

        private Task<StayBookingModel> Cancel(Guid id, bool refund = false, string? reason = null) =>
            new CancelStayBookingCommandHandler(host.Context, clock, Payments(host.Context)).Handle(new CancelStayBookingCommand(id, reason, refund), default);

        private Task<StayBookingModel> MarkPaid(Guid id) =>
            new MarkStayBookingPaidCommandHandler(host.Context, clock, Payments(host.Context)).Handle(new MarkStayBookingPaidCommand(id), default);

        private StayRequests Requests(ElysianContext context) => new(context, Payments(context), clock, NullLogger<StayRequests>.Instance);

        private Task<StayAvailabilityModel> Availability(string? testKey = null) =>
            new GetStayAvailabilityQueryHandler(host.Context, clock, Payments(host.Context), new FixedTenantSettings<StaySettings>(stays))
                .Handle(new GetStayAvailabilityQuery(Slug, testKey), default);

        private Task<StayBookingListModel> Bookings(string? range = null) =>
            new GetStayBookingsQueryHandler(host.OtherContext(), clock).Handle(new GetStayBookingsQuery(range), default);

        private static PlatformContext Platform() =>
            new(new DbContextOptionsBuilder<PlatformContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

        private StayBooking Row(string tenantId, string status, DateTimeOffset? holdEnds) =>
            PlatformContext.Stamp(new StayBooking
            {
                StayBookingId = Guid.NewGuid(), TenantId = tenantId, Reference = StayBookings.NewReference(), StayPropertyId = Guid.NewGuid(), PropertyName = "P", PropertySlug = "p",
                CheckIn = Jan(4), CheckOut = Jan(8), Guests = 2, GuestName = "G", Status = status, Source = StayBookingSources.Site, Currency = "usd", HoldEndsAt = holdEnds,
            }, "test", clock.Now);

        private sealed class MutableClock(DateTimeOffset now) : TimeProvider
        {
            public DateTimeOffset Now { get; set; } = now;

            public override DateTimeOffset GetUtcNow() => Now;
        }

        private sealed class RecordingQueue : ITenantJobQueue
        {
            public List<TenantJobMessage> Messages { get; } = [];

            public Task EnqueueAsync(TenantJobMessage message, CancellationToken cancellationToken = default)
            {
                Messages.Add(message);
                return Task.CompletedTask;
            }
        }
    }
}
